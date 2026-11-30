using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace OpenStreamMS.Core.Helpers;

/// <summary>One overlapped request on a dedicated device handle. A timed-out
/// handle is retired; buffers survive until Windows signals actual completion.</summary>
internal static class BoundedDeviceIo
{
    internal const uint OverlappedFlag = 0x40000000;
    private const int ErrorIoPending = 997;
    private const int ErrorIoIncomplete = 996;
    private const int TimeoutMilliseconds = 1000;
    // Reserve capacity before allocating or issuing I/O. A timed-out request
    // retains its slot until confirmed completion, even when cancellation stalls.
    private static readonly SemaphoreSlim RequestSlots = new(16, 16);
    // Root timed-out requests even if registration itself fails. The kernel
    // may still own their buffers and event handles. Fail closed on backlog.
    private static readonly ConcurrentDictionary<PendingRequest, byte> RetiredRequests = new();
    // SafeHandle may defer closing while a dangerous reference is retained.
    // Keep explicit retirement state independent of the native close timing.
    private static readonly ConditionalWeakTable<SafeFileHandle, object> RetiredHandles = new();
    internal static bool IsRetired(SafeFileHandle device) => RetiredHandles.TryGetValue(device, out _);

    internal static int Invoke(SafeFileHandle device, uint code, byte[]? input, byte[]? output)
    {
        if (IsRetired(device) || device.IsClosed || device.IsInvalid)
            throw new InvalidOperationException("RemoteIdd device handle is unavailable.");
        if (!RequestSlots.Wait(0))
            throw new InvalidOperationException("RemoteIdd device request capacity exhausted; retry or review stalled I/O.");
        PendingRequest request;
        try { request = new PendingRequest(device, input, output?.Length ?? 0); }
        catch { RequestSlots.Release(); throw; }
        bool pending = false;
        try
        {
            if (!DeviceIoControl(request.Handle, code, request.Input, input?.Length ?? 0,
                request.Output, output?.Length ?? 0, IntPtr.Zero, request.Overlapped))
            {
                int error = Marshal.GetLastWin32Error();
                if (error != ErrorIoPending) throw new Win32Exception(error);
                pending = true;
                if (!request.Completed.WaitOne(TimeoutMilliseconds))
                    throw new TimeoutException("RemoteIdd device request timed out; handle retired.");
            }
            if (!GetOverlappedResult(request.Handle, request.Overlapped, out int count, false))
            {
                int error = Marshal.GetLastWin32Error();
                // A signaled event should imply completion. Never free the native
                // storage if the kernel still reports an in-flight request.
                pending = error == ErrorIoIncomplete;
                throw new Win32Exception(error);
            }
            pending = false;
            if (count < 0 || count > (output?.Length ?? 0))
                throw new InvalidOperationException("Unexpected RemoteIdd response length.");
            if (count != 0) Marshal.Copy(request.Output, output!, 0, count);
            return count;
        }
        finally
        {
            if (pending)
            {
                // Cancellation is a request, not completion. Do not reuse this
                // handle or free any memory until completion is established.
                RetiredRequests.TryAdd(request, 0);
                RetiredHandles.GetValue(device, _ => new object());
                try { CancelIoEx(request.Handle, request.Overlapped); }
                finally
                {
                    device.Dispose();
                    request.ReleaseWhenCompleted();
                }
            }
            else request.Dispose();
        }
    }

    private sealed class PendingRequest : IDisposable
    {
        private readonly SafeFileHandle _device;
        private bool _reference;
        private int _disposed;
        internal IntPtr Handle { get; private set; }
        internal IntPtr Input { get; private set; }
        internal IntPtr Output { get; private set; }
        internal IntPtr Overlapped { get; private set; }
        internal EventWaitHandle Completed { get; } = new(false, EventResetMode.ManualReset);

        internal PendingRequest(SafeFileHandle device, byte[]? input, int outputSize)
        {
            _device = device;
            try
            {
                device.DangerousAddRef(ref _reference);
                Handle = device.DangerousGetHandle();
                if (input is { Length: > 0 })
                {
                    Input = Marshal.AllocHGlobal(input.Length);
                    Marshal.Copy(input, 0, Input, input.Length);
                }
                if (outputSize > 0) Output = Marshal.AllocHGlobal(outputSize);
                Overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlappedData>());
                Marshal.StructureToPtr(new NativeOverlappedData { Event = Completed.SafeWaitHandle.DangerousGetHandle() }, Overlapped, false);
            }
            catch { ReleaseResources(); throw; }
        }

        internal void ReleaseWhenCompleted()
        {
            // A stuck driver may retain these resources until process exit; a
            // timeout must not create a use-after-free in kernel I/O completion.
            ThreadPool.RegisterWaitForSingleObject(Completed, (state, timedOut) =>
            {
                // A signaled event alone is not sufficient if the result still
                // says the request is incomplete. Retain the rooted request and
                // slot in that abnormal case rather than free live kernel storage.
                if (!GetOverlappedResult(Handle, Overlapped, out _, false) &&
                    Marshal.GetLastWin32Error() == ErrorIoIncomplete) return;
                Dispose();
                RetiredRequests.TryRemove(this, out _);
            }, null, Timeout.Infinite, executeOnlyOnce: true);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { ReleaseResources(); }
            finally { RequestSlots.Release(); }
        }

        private void ReleaseResources()
        {
            Marshal.FreeHGlobal(Input);
            Marshal.FreeHGlobal(Output);
            Marshal.FreeHGlobal(Overlapped);
            Completed.Dispose();
            if (_reference) { _device.DangerousRelease(); _reference = false; }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeOverlappedData
    {
        internal UIntPtr Internal, InternalHigh;
        internal uint Offset, OffsetHigh;
        internal IntPtr Event;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr device, uint code, IntPtr input, int inputSize,
        IntPtr output, int outputSize, IntPtr returned, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(IntPtr device, IntPtr overlapped, out int count, bool wait);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(IntPtr device, IntPtr overlapped);
}
