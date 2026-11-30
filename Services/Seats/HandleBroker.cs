using Microsoft.Win32.SafeHandles;
using OpenStreamMS.Core.Helpers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Vortice.DXGI;

namespace OpenStreamMS.Services.Seats;

/// <summary>Retain exact process objects across presentation setup and restart.
/// A numeric PID is never used to reopen a texture-transfer endpoint.</summary>
internal static class HandleBroker
{
    private const uint PeerAccess = 0x0040 | 0x1000 | 0x00100000; // DUP_HANDLE | QUERY_LIMITED_INFORMATION | SYNCHRONIZE
    // Match the access mask used by SeatAgent.CreateSharedHandle. Do not
    // preserve arbitrary rights from a handle chosen by the remote process.
    private const uint TextureAccess = 0x80000001; // DXGI_SHARED_RESOURCE_READ | WRITE
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetProcessId(SafeProcessHandle process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "DuplicateHandle")]
    private static extern bool StageHandle(SafeProcessHandle source, IntPtr handle, IntPtr target,
        out SafeFileHandle duplicate, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "DuplicateHandle")]
    private static extern bool PublishHandle(IntPtr source, SafeFileHandle handle, SafeProcessHandle target,
        out IntPtr duplicate, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "DuplicateHandle")]
    private static extern bool DuplicateLocalHandle(IntPtr source, SafeProcessHandle handle, IntPtr target,
        out SafeProcessHandle duplicate, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "DuplicateHandle")]
    private static extern bool CloseUnpublishedHandle(SafeProcessHandle source, IntPtr handle, IntPtr target,
        IntPtr duplicate, uint access, bool inherit, uint options);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder name, ref int size);

    internal static bool IsLivePeer(SafeProcessHandle process, int pid) =>
        pid > 0 && !process.IsClosed && !process.IsInvalid && GetProcessId(process) == (uint)pid &&
        WaitForSingleObject(process, 0) == 0x102; // WAIT_TIMEOUT, not signaled

    internal static int LivePid(SafeProcessHandle process)
    {
        int pid = checked((int)GetProcessId(process));
        if (!IsLivePeer(process, pid)) throw new InvalidOperationException("Presentation process is no longer live.");
        return pid;
    }

    internal static RdpSessionCreator.RdpLogonBinding CaptureConsole()
    {
        if (!ConsoleSession.TryGetUser(out uint session, out string domain, out string user) || session == 0)
            throw new InvalidOperationException("No active physical console logon.");
        var sid = (SecurityIdentifier)new NTAccount(domain, user).Translate(typeof(SecurityIdentifier));
        var logon = ProcessInSession.GetSessionLogonId(session, sid) ??
            throw new InvalidOperationException("Cannot bind the physical console logon.");
        var binding = new RdpSessionCreator.RdpLogonBinding(session, sid, logon);
        RequireConsole(binding);
        return binding;
    }

    internal static void RequireConsole(RdpSessionCreator.RdpLogonBinding binding)
    {
        if (!ConsoleSession.TryGetUser(out uint session, out _, out _) || session != binding.SessionId ||
            ProcessInSession.GetSessionLogonId(session, binding.AccountSid) != binding.LogonId)
            throw new InvalidOperationException("Physical console logon changed.");
    }

    // Only the pre-existing tray control connection needs a PID lookup. Bind
    // once to the kernel-reported peer, and check its token and installed image.
    // Same-logon code injection or an administrator is outside this boundary.
    internal static SafeProcessHandle BindTray(int pid, RdpSessionCreator.RdpLogonBinding binding)
    {
        var process = OpenProcess(PeerAccess, false, pid);
        try
        {
            RequirePresenter(process, binding);
            if (!IsLivePeer(process, pid)) throw new InvalidOperationException("Tray process changed.");
            return process;
        }
        catch { process.Dispose(); throw; }
    }

    internal static void RequirePresenter(SafeProcessHandle process, RdpSessionCreator.RdpLogonBinding binding)
    {
        _ = LivePid(process);
        RequireConsole(binding);
        if (!OpenProcessToken(process, 0x0008, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot inspect presenter token.");
        using (token)
            if (!ProcessInSession.MatchesBoundToken(token, binding))
                throw new UnauthorizedAccessException("Presenter token does not match the physical console logon.");
        var image = new StringBuilder(32768);
        int size = image.Capacity;
        if (!QueryFullProcessImageName(process, 0, image, ref size) ||
            !string.Equals(image.ToString(), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Presenter is not the expected installed executable.");
        _ = LivePid(process);
        RequireConsole(binding);
    }

    internal static SafeProcessHandle Retain(SafeProcessHandle process)
    {
        _ = LivePid(process);
        var self = GetCurrentProcess();
        if (!DuplicateLocalHandle(self, process, self, out var copy, PeerAccess, false, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot retain presentation process.");
        return copy;
    }

    internal static bool ValidAdapter(uint low, int high) => low != 0 || high != 0;

    internal static bool MatchesAdapter(uint expectedLow, int expectedHigh, uint actualLow, int actualHigh) =>
        ValidAdapter(expectedLow, expectedHigh) && expectedLow == actualLow && expectedHigh == actualHigh;

    private static long[] DuplicateRing(SafeProcessHandle source, long[] handles, TransferTarget destination,
        uint luidLow, int luidHigh)
    {
        if (handles.Length != 3 || handles.Any(h => h <= 0) || handles.Distinct().Count() != 3 ||
            !ValidAdapter(luidLow, luidHigh))
            throw new InvalidDataException("Invalid source texture ring or adapter.");
        var target = destination.Process;
        _ = LivePid(source);
        _ = LivePid(target);
        var self = GetCurrentProcess();
        var staged = new SafeFileHandle?[handles.Length];
        var duplicated = new long[handles.Length];
        int completed = 0;
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory2>();
            // Hold local references before inspecting them. A source handle
            // number can change at any time; never duplicate it a second time
            // after checking a different kernel object. No presenter handles
            // are created until all three DXGI queries succeed.
            for (int i = 0; i < handles.Length; i++)
            {
                if (!StageHandle(source, new IntPtr(handles[i]), self, out var local, TextureAccess, false, 0))
                {
                    int error = Marshal.GetLastWin32Error();
                    local?.Dispose();
                    throw new Win32Exception(error, "Cannot stage presentation texture handle.");
                }
                staged[i] = local;
                var adapter = factory.GetSharedResourceAdapterLuid(local.DangerousGetHandle());
                if (!MatchesAdapter(luidLow, luidHigh, adapter.LowPart, adapter.HighPart))
                    throw new InvalidDataException("Shared presentation resource is on an unexpected adapter.");
            }
            _ = LivePid(source);
            _ = LivePid(target);
            for (; completed < handles.Length; completed++)
            {
                if (!PublishHandle(self, staged[completed]!, target, out var duplicate, TextureAccess, false, 0))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot transfer presentation texture handle.");
                duplicated[completed] = duplicate.ToInt64();
            }
            return duplicated;
        }
        catch
        {
            // The array has not been delivered to the presenter. Close only
            // the handles created by this failed batch in the retained target.
            // Never close a remote numeric handle after delivery may have begun.
            RollBackUnpublished(destination, duplicated, completed);
            throw;
        }
        finally
        {
            foreach (var local in staged) local?.Dispose();
        }
    }

    // The same tray can host several seats. Serialize only transfer setup per
    // retained presenter object; a failed delivery must not permit unbounded
    // retries into a surviving tray. Never close a possibly consumed handle.
    private static readonly object TransferGate = new();
    private static readonly Dictionary<int, TransferTarget> Targets = [];

    internal sealed class TransferTarget(SafeProcessHandle process)
    {
        internal readonly SafeProcessHandle Process = process;
        internal readonly SemaphoreSlim Permit = new(1, 1);
        internal int Users;
        internal volatile bool Quarantined;
    }

    internal static TextureDelivery BeginTextureDelivery(SafeProcessHandle presenter, CancellationToken cancellationToken)
    {
        int pid = LivePid(presenter);
        TransferTarget destination;
        lock (TransferGate)
        {
            // A signaled retained process object cannot be confused with a
            // new process using its old PID. Do not evict active waiters.
            foreach (var (id, state) in Targets.ToArray())
                if (state.Users == 0 && WaitForSingleObject(state.Process, 0) == 0)
                {
                    Targets.Remove(id);
                    state.Process.Dispose();
                    state.Permit.Dispose();
                }
            if (!Targets.TryGetValue(pid, out destination!))
            {
                destination = new TransferTarget(Retain(presenter));
                Targets.Add(pid, destination);
            }
            if (!IsLivePeer(destination.Process, pid) || destination.Quarantined)
                throw new InvalidOperationException("Presenter texture delivery requires a fresh presenter process.");
            destination.Users++;
        }
        bool entered = false;
        try
        {
            destination.Permit.Wait(cancellationToken);
            entered = true;
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsLivePeer(destination.Process, pid) || !IsLivePeer(presenter, pid) || destination.Quarantined)
                throw new InvalidOperationException("Presenter texture delivery requires a fresh presenter process.");
            return new TextureDelivery(destination);
        }
        catch
        {
            ReleaseTarget(destination, entered);
            throw;
        }
    }

    private static void ReleaseTarget(TransferTarget destination, bool entered)
    {
        if (entered) destination.Permit.Release();
        lock (TransferGate) destination.Users--;
    }

    private static void RollBackUnpublished(TransferTarget destination, long[] handles, int count)
    {
        for (int i = 0; i < count; i++)
            if (!CloseUnpublishedHandle(destination.Process, new IntPtr(handles[i]), IntPtr.Zero,
                IntPtr.Zero, 0, false, 1 /* DUPLICATE_CLOSE_SOURCE */))
            {
                destination.Quarantined = true;
                Logger.Warning("[Seats] Unpublished texture rollback could not be confirmed; further transfers refused.");
            }
    }

    internal sealed class TextureDelivery(TransferTarget destination) : IDisposable
    {
        private long[]? _handles;
        private bool _attempted, _published, _acknowledged, _disposed;

        internal long[] StageRing(SafeProcessHandle source, long[] handles, uint luidLow, int luidHigh)
        {
            if (_disposed || _attempted || destination.Quarantined) throw new InvalidOperationException("Texture delivery is unavailable or already used.");
            _attempted = true;
            return _handles = DuplicateRing(source, handles, destination, luidLow, luidHigh);
        }

        internal void MarkPublished()
        {
            if (_disposed || _published || _handles is null) throw new InvalidOperationException("No unpublished texture ring.");
            _published = true; // before the first byte may be written
        }

        internal void MarkAcknowledged()
        {
            if (_disposed || !_published || _acknowledged) throw new InvalidOperationException("No pending published texture ring.");
            _acknowledged = true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_handles is not null && !_published)
                    RollBackUnpublished(destination, _handles, _handles.Length);
                else if (_published && !_acknowledged)
                {
                    destination.Quarantined = true;
                    Logger.Warning("[Seats] Ambiguous texture delivery; further transfers to this presenter process refused.");
                }
            }
            finally { ReleaseTarget(destination, entered: true); }
        }
    }
}
