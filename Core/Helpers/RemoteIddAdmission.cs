using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace OpenStreamMS.Core.Helpers;

/// <summary>Experimental service-to-driver admission. Not enabled in normal session startup.
/// The handle identifies the queried device for its lifetime; the logon cannot be rebound.
/// A runtime-only timer renews before the five-second driver lease expires.</summary>
internal sealed class RemoteIddAdmission : IDisposable
{
    private static readonly Guid InterfaceId = new("3f1d5a7e-6c2b-4e8a-9b41-0d7e2c5a9f13");
    private const uint QueryCode = (0x22u << 16) | (1u << 14) | (0x902u << 2);
    private const uint AdmitCode = (0x22u << 16) | (2u << 14) | (0x903u << 2);
    private const uint RevokeCode = (0x22u << 16) | (2u << 14) | (0x904u << 2);
    private const uint ReplaceChannelCode = (0x22u << 16) | (2u << 14) | (0x906u << 2);
    private const uint MonitorTargetCode = (0x22u << 16) | (1u << 14) | (0x905u << 2);
    private readonly SafeFileHandle _device;
    private readonly RdpSessionCreator.RdpLogonBinding _binding;
    private readonly byte[] _grant;
    private readonly object _sync = new();
    private bool _disposed, _admitted;
    private long _renewedAt = -1;
    private uint _retiredMask;
    private System.Threading.Timer? _renewal;
    private RemoteIddAdmission(SafeFileHandle device, RdpSessionCreator.RdpLogonBinding binding, byte[] grant)
    { _device = device; _binding = binding; _grant = grant; }

    internal static byte[] Encode(uint session, ulong logon, uint high, uint low, int monitorCount, string channel)
    {
        if (session == 0 || logon == 0 || (high == 0 && low == 0) || monitorCount is < 1 or > 2 ||
            channel.Length != 32 || channel.All(c => c == '0') || channel.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ArgumentException("Invalid RemoteIdd capture admission.");
        byte[] record = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(0), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(4), session);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(8), (uint)monitorCount);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(16), logon);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(24), high);
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(28), low);
        Encoding.ASCII.GetBytes(channel, record.AsSpan(32, 32));
        return record;
    }

    internal static bool LeaseIsCurrent(long renewedAt, long now) =>
        renewedAt >= 0 && now >= renewedAt && now - renewedAt < 5000;

    internal int MonitorCount => (int)BinaryPrimitives.ReadUInt32LittleEndian(_grant.AsSpan(8));

    internal bool IsLive
    {
        get
        {
            lock (_sync)
                return !_disposed && !_device.IsClosed && !BoundedDeviceIo.IsRetired(_device) &&
                    LeaseIsCurrent(_renewedAt, Environment.TickCount64);
        }
    }

    internal enum AdmissionPhase : uint { Unused = 1, Live = 2, Terminal = 3 }

    internal readonly record struct CaptureStatus(uint SessionId, uint MonitorCount, uint ReadyMask, uint RetiredMask, AdmissionPhase Phase);

    internal static CaptureStatus DecodeCaptureStatus(ReadOnlySpan<byte> response)
    {
        if (response.Length != 24 || BinaryPrimitives.ReadUInt32LittleEndian(response) != 5)
            throw new InvalidOperationException("Invalid RemoteIdd capture status version or size.");
        uint session = BinaryPrimitives.ReadUInt32LittleEndian(response[4..]);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(response[8..]);
        uint ready = BinaryPrimitives.ReadUInt32LittleEndian(response[12..]);
        uint retired = BinaryPrimitives.ReadUInt32LittleEndian(response[16..]);
        var phase = (AdmissionPhase)BinaryPrimitives.ReadUInt32LittleEndian(response[20..]);
        if (session == 0 || count is < 1 or > 2 || ready > 1 || (retired & ~((1u << (int)count) - 1)) != 0 || (ready & retired) != 0 ||
            phase is not (AdmissionPhase.Unused or AdmissionPhase.Live or AdmissionPhase.Terminal) ||
            (phase != AdmissionPhase.Live && ready != 0) ||
            (phase == AdmissionPhase.Terminal && retired != ((1u << (int)count) - 1)))
            throw new InvalidOperationException("Invalid RemoteIdd capture status identity, phase or masks.");
        return new CaptureStatus(session, count, ready, retired, phase);
    }

    internal static byte[] EncodeReplacement(byte[] expected, string channel)
    {
        if (expected.Length != 64 || BinaryPrimitives.ReadUInt32LittleEndian(expected) != 2 ||
            BinaryPrimitives.ReadUInt32LittleEndian(expected.AsSpan(8)) is < 1 or > 2 ||
            channel.Length != 32 || channel.All(c => c == '0') ||
            channel.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')) ||
            Encoding.ASCII.GetString(expected, 32, 32) == channel)
            throw new ArgumentException("Invalid RemoteIdd channel replacement.");
        byte[] request = new byte[104];
        BinaryPrimitives.WriteUInt32LittleEndian(request, 2);
        expected.CopyTo(request, 8);
        Encoding.ASCII.GetBytes(channel, request.AsSpan(72, 32));
        return request;
    }

    // The caller must have confirmed the owned Apollo process stopped. Only
    // this authenticated operation can clear primary capture retirement.
    // Uncertain IOCTL completion retires the handle in BoundedDeviceIo.
    internal void ReplaceRetiredMonitor(RdpSessionCreator.RdpLogonBinding binding)
    {
        lock (_sync)
        {
            var status = ReadStatus(binding);
            if ((status.RetiredMask & 1u) == 0)
                throw new InvalidOperationException("RemoteIdd monitor is not retired.");
            var sid = ProcessInSession.GetCaptureLogonSid(binding);
            if (sid.High != BinaryPrimitives.ReadUInt32LittleEndian(_grant.AsSpan(24)) ||
                sid.Low != BinaryPrimitives.ReadUInt32LittleEndian(_grant.AsSpan(28)))
                throw new InvalidOperationException("Capture admission logon SID changed.");
            var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var request = EncodeReplacement(_grant, id);
            BoundedDeviceIo.Invoke(_device, ReplaceChannelCode, request, null);
            // Commit locally only after acknowledged replacement; renewal must
            // use exactly this revised grant, never the old channel identity.
            request.AsSpan(72, 32).CopyTo(_grant.AsSpan(32, 32));
            _retiredMask &= ~1u;
            ReadStatus(binding);
        }
    }

    internal bool IsMonitorRetired()
    {
        lock (_sync) return (_retiredMask & 1u) != 0;
    }

    private CaptureStatus ReadStatus(RdpSessionCreator.RdpLogonBinding binding)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_binding != binding || !IsLive)
                throw new InvalidOperationException("Capture grant is not live for the requested logon.");
            RdpSessionCreator.RequireBoundLogon(_binding, _binding.SessionId);
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(_grant.AsSpan(8));
            var response = Query(_device);
            if (!IsLive) throw new InvalidOperationException("Capture grant expired during status query.");
            if (response.SessionId != _binding.SessionId || response.MonitorCount != count || response.Phase != AdmissionPhase.Live ||
                (response.RetiredMask & _retiredMask) != _retiredMask)
                throw new InvalidOperationException("RemoteIdd device identity or retirement response changed.");
            _retiredMask = response.RetiredMask;
            return response;
        }
    }

    // Wait outside the admission lock so renewal can continue while the first
    // desktop frames arrive. No channel names are exposed on failed startup.
    internal void WaitUntilMonitorReady(RdpSessionCreator.RdpLogonBinding binding, Func<bool> stillWanted)
    {
        var elapsed = Stopwatch.StartNew();
        while (stillWanted() && elapsed.Elapsed < TimeSpan.FromSeconds(10))
        {
            var status = ReadStatus(binding);
            if ((status.RetiredMask & 1u) != 0) throw new InvalidOperationException("Required RemoteIdd monitor retired.");
            if ((status.ReadyMask & 1u) != 0 && stillWanted()) return;
            Thread.Sleep(100);
        }
        throw new InvalidOperationException("RemoteIdd monitor readiness timed out or startup was cancelled.");
    }

    // The channel ID and driver-reported target are delivered together only
    // after the bound logon and monitor readiness have been checked.
    internal (string Channel, MonitorTarget Target) GetReadyCapture(RdpSessionCreator.RdpLogonBinding binding)
    {
        lock (_sync)
        {
            var target = QueryMonitorTarget(binding);
            if (!IsLive) throw new InvalidOperationException("RemoteIdd capture admission expired.");
            return (Encoding.ASCII.GetString(_grant, 32, 32), target);
        }
    }

    internal readonly record struct MonitorTarget(ulong AdapterLuid, uint TargetId, ulong RenderAdapterLuid, Guid ContainerId);

    internal static MonitorTarget DecodeMonitorTarget(ReadOnlySpan<byte> response)
    {
        if (response.Length != 48 ||
            BinaryPrimitives.ReadUInt32LittleEndian(response) != 3 ||
            BinaryPrimitives.ReadUInt32LittleEndian(response[4..]) != 0 ||
            BinaryPrimitives.ReadUInt32LittleEndian(response[20..]) != 0)
            throw new InvalidOperationException("Invalid RemoteIdd monitor target response.");
        ulong luid = BinaryPrimitives.ReadUInt64LittleEndian(response[8..]);
        ulong render = BinaryPrimitives.ReadUInt64LittleEndian(response[24..]);
        var container = new Guid(response[32..48]);
        if (container == Guid.Empty || luid == 0 || render == 0) throw new InvalidOperationException("Missing RemoteIdd display or render adapter identity.");
        return new MonitorTarget(luid, BinaryPrimitives.ReadUInt32LittleEndian(response[16..]), render, container);
    }

    // The driver reports the OS target and actual swapchain render adapter separately.
    private MonitorTarget QueryMonitorTarget(RdpSessionCreator.RdpLogonBinding binding)
    {
        lock (_sync)
        {
            if ((ReadStatus(binding).ReadyMask & 1u) == 0 || !IsLive)
                throw new InvalidOperationException("RemoteIdd monitor target is not ready.");
            return ReadMonitorTarget();
        }
    }

    // Caller holds _sync and has verified the original logon. The driver
    // verifies current admission and readiness atomically with target lookup.
    private MonitorTarget ReadMonitorTarget()
    {
        byte[] response = new byte[48];
        if (BoundedDeviceIo.Invoke(_device, MonitorTargetCode, null, response) != response.Length)
            throw new InvalidOperationException("Incomplete RemoteIdd monitor target response.");
        return DecodeMonitorTarget(response);
    }

    private static CaptureStatus Query(SafeFileHandle handle)
    {
        byte[] response = new byte[24];
        if (handle.IsInvalid || BoundedDeviceIo.Invoke(handle, QueryCode, null, response) != response.Length)
            throw new InvalidOperationException("RemoteIdd interface cannot be authenticated or queried.");
        return DecodeCaptureStatus(response);
    }

    // Only explicit terminal recovery may skip a confirmed terminal device.
    // A live admission, even with all connectors retired, is not a fresh device.
    internal static bool IsFreshCandidate(CaptureStatus response, uint session, int monitorCount, bool terminalRecovery)
    {
        if (response.SessionId != session) return false;
        if (response.MonitorCount != monitorCount)
            throw new InvalidOperationException("Unexpected RemoteIdd device topology.");
        if (terminalRecovery && response.Phase == AdmissionPhase.Terminal) return false;
        if (response.Phase != AdmissionPhase.Unused || response.RetiredMask != 0)
            throw new InvalidOperationException("RemoteIdd device is not unused and available.");
        return true;
    }

    internal const long DiscoveryBudgetMs = 10000;

    internal static void RequireDiscoveryCurrent(long started, long now, bool stillWanted)
    {
        if (!stillWanted || now < started || now - started >= DiscoveryBudgetMs)
            throw new InvalidOperationException("RemoteIdd discovery timed out or startup was cancelled.");
    }

    internal static RemoteIddAdmission Create(RdpSessionCreator.RdpLogonBinding binding, int monitorCount,
        Func<bool> stillWanted, bool terminalRecovery = false)
    {
        long started = Environment.TickCount64;
        void CheckDiscovery() => RequireDiscoveryCurrent(started, Environment.TickCount64, stillWanted());
        CheckDiscovery();
        using var identity = WindowsIdentity.GetCurrent();
        if (!identity.IsSystem || monitorCount is < 1 or > 2)
            throw new InvalidOperationException("Capture admission requires LocalSystem and a valid monitor count.");
        var sid = ProcessInSession.GetCaptureLogonSid(binding);
        SafeFileHandle? selected = null;
        try
        {
            Guid guid = InterfaceId;
            if (CM_Get_Device_Interface_List_SizeW(out int length, ref guid, null, 0) != 0 || length < 2 || length > 65536)
                throw new InvalidOperationException("No bounded RemoteIdd interface list.");
            CheckDiscovery();
            var paths = new char[length];
            if (CM_Get_Device_Interface_ListW(ref guid, null, paths, length, 0) != 0)
                throw new InvalidOperationException("RemoteIdd interface enumeration changed.");
            foreach (string path in new string(paths).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                CheckDiscovery();
                // SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION; never delegate SYSTEM privileges.
                var handle = CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x00110000 | BoundedDeviceIo.OverlappedFlag, IntPtr.Zero);
                try
                {
                    CheckDiscovery();
                    var response = Query(handle);
                    CheckDiscovery();
                    if (!IsFreshCandidate(response, binding.SessionId, monitorCount, terminalRecovery)) continue;
                    if (selected != null)
                        throw new InvalidOperationException("Ambiguous RemoteIdd device or unexpected topology.");
                    selected = handle; handle = null!;
                }
                finally { handle?.Dispose(); }
            }
            CheckDiscovery();
            if (selected == null) throw new InvalidOperationException("No RemoteIdd device for the bound logon.");
            var channel = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var grant = Encode(binding.SessionId, binding.LogonId, sid.High, sid.Low, monitorCount, channel);
            var result = new RemoteIddAdmission(selected, binding, grant);
            selected = null;
            try
            {
                CheckDiscovery();
                result.Renew(CheckDiscovery);
                CheckDiscovery();
                result._renewal = new System.Threading.Timer(_ => result.RenewOrRevoke(), null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
                return result;
            }
            catch { try { result.Dispose(); } catch (Exception) { } throw; }
        }
        finally { selected?.Dispose(); }
    }

    internal void Renew(Action? beforeRequest = null)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // A delayed timer must not resurrect a lease that managed callers
            // already observed as expired, even if the driver deadline is later.
            if (_admitted && !IsLive)
                throw new InvalidOperationException("RemoteIdd capture admission expired.");
            var sid = ProcessInSession.GetCaptureLogonSid(_binding);
            if (sid.High != BinaryPrimitives.ReadUInt32LittleEndian(_grant.AsSpan(24)) ||
                sid.Low != BinaryPrimitives.ReadUInt32LittleEndian(_grant.AsSpan(28)))
                throw new InvalidOperationException("Capture admission logon SID changed.");
            // A local deadline must never outlive the driver's monotonic lease.
            beforeRequest?.Invoke();
            long started = Environment.TickCount64;
            if (_admitted && !LeaseIsCurrent(_renewedAt, started))
                throw new InvalidOperationException("RemoteIdd capture admission expired during renewal.");
            BoundedDeviceIo.Invoke(_device, AdmitCode, _grant, null);
            _admitted = true; // Only an acknowledged initial grant authorizes revocation.
            _renewedAt = started;
            // Refresh terminal per-monitor state independently of Apollo lifetime.
            ReadStatus(_binding);
        }
    }

    private void RenewOrRevoke()
    {
        lock (_sync)
        {
            if (_disposed) return;
            try
            {
                Renew();
                _renewal?.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
            }
            catch (Exception)
            {
                // No overlapping periodic callbacks and no re-admission after a failure.
                // Even if revocation cannot reach the driver, its lease expires.
                try { Dispose(); } catch (Exception) { }
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                _renewal?.Dispose();
            }
            finally
            {
                _renewal = null;
                // Uncertain acquisition still expires. Always close the device.
                try { if (_admitted && !_device.IsClosed && !_device.IsInvalid && !BoundedDeviceIo.IsRetired(_device)) BoundedDeviceIo.Invoke(_device, RevokeCode, _grant, null); }
                finally { _device.Dispose(); }
            }
        }
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List_SizeW(out int length, ref Guid guid, string? device, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_ListW(ref Guid guid, string? device, [Out] char[] list, int length, int flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
}
