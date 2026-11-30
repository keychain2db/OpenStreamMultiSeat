using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace OpenStreamMS.Services.Seats;

/// <summary>One native reader owns its handles until actual completion. Stop is a
/// signal, not permission for another thread to free a pending request.</summary>
internal sealed unsafe class UsbReaderLifetime
{
    private readonly object _gate = new();
    private readonly ManualResetEvent _stop = new(false);
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _stopping;
    private bool _finished;

    internal bool Stopping => _stopping;
    internal Task Completion => _completion.Task;
    internal void RequestStop()
    {
        lock (_gate)
        {
            _stopping = true;
            if (!_finished) _stop.Set();
        }
    }

    // Never publish successful completion if the worker failed during retirement.
    internal void RunWorker(Action run)
    {
        Exception? failure = null;
        try { run(); }
        catch (Exception ex) { failure = ex; }
        Complete(failure);
    }

    private void Complete(Exception? failure)
    {
        lock (_gate)
        {
            _finished = true;
            _stop.Dispose();
        }
        if (failure is null) _completion.TrySetResult();
        else _completion.TrySetException(failure);
    }

    internal void RetryDelay() { if (!Stopping) _stop.WaitOne(1000); }

    internal ReadRequest CreateReadRequest() => new(this);

    internal sealed class ReadRequest : IDisposable
    {
        private readonly UsbReaderLifetime _owner;
        private readonly ManualResetEvent _ready = new(false);
        private readonly WaitHandle[] _wait;

        internal ReadRequest(UsbReaderLifetime owner)
        {
            _owner = owner;
            _wait = [owner._stop, _ready]; // Stop wins if both are signaled.
        }

        // Single caller, one outstanding request, one reused event. The caller
        // pins the buffer for the entire call including cancellation drain.
        internal bool Read(SafeFileHandle file, IntPtr usb, byte pipe, byte* buffer, int length,
                           out int read, out int error)
        {
            read = 0;
            error = 0;
            if (_owner.Stopping) return false;
            _ready.Reset();
            var operation = new NativeOverlapped { EventHandle = _ready.SafeWaitHandle.DangerousGetHandle() };
            bool immediate = WinUsb_ReadPipe(usb, pipe, buffer, length, IntPtr.Zero, &operation);
            if (!immediate)
            {
                error = Marshal.GetLastWin32Error();
                if (error != 997 /* ERROR_IO_PENDING */) return false;
            }

            bool completed = immediate;
            try
            {
                if (!immediate && (WaitHandle.WaitAny(_wait) != 1 || _owner.Stopping)) return false;
                bool ok = WinUsb_GetOverlappedResult(usb, &operation, out read, false);
                error = ok ? 0 : Marshal.GetLastWin32Error();
                completed = ok || error != 996 /* ERROR_IO_INCOMPLETE */;
                return ok && !_owner.Stopping;
            }
            finally
            {
                if (!completed)
                {
                    // CancelIoEx requests cancellation, but the kernel can still
                    // access the OVERLAPPED and buffer until completion is drained.
                    try { CancelIoEx(file, &operation); }
                    finally { WinUsb_GetOverlappedResult(usb, &operation, out _, true); }
                }
            }
        }

        public void Dispose() => _ready.Dispose();
    }

    [DllImport("winusb", SetLastError = true)]
    private static extern bool WinUsb_ReadPipe(IntPtr usb, byte pipe, byte* buffer, int length, IntPtr read, NativeOverlapped* operation);
    [DllImport("winusb", SetLastError = true)]
    private static extern bool WinUsb_GetOverlappedResult(IntPtr usb, NativeOverlapped* operation, out int transferred, bool wait);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle file, NativeOverlapped* operation);
}
