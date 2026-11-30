using OpenStreamMS.Services.Seats;

namespace OpenStreamMS.Tests;

public sealed class UsbReaderLifetimeTests
{
    [Fact]
    public async Task StopSignalIsNotCompletion()
    {
        var lifetime = new UsbReaderLifetime();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var worker = Task.Run(() => lifetime.RunWorker(() =>
        {
            started.Set();
            release.Wait();
        }));
        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
            lifetime.RequestStop();
            Assert.True(lifetime.Stopping);
            Assert.False(lifetime.Completion.IsCompleted);
        }
        finally { release.Set(); }
        await worker;
        await lifetime.Completion;
        lifetime.RequestStop(); // completion disposed its stop event
    }

    [Fact]
    public async Task RetirementFailureDoesNotAuthorizeCleanup()
    {
        var lifetime = new UsbReaderLifetime();
        lifetime.RunWorker(() => throw new IOException("retirement failed"));
        await Assert.ThrowsAsync<IOException>(() => lifetime.Completion);
        Assert.False(lifetime.Completion.IsCompletedSuccessfully);
        lifetime.RequestStop();
    }
}
