using OpenStreamMS.Services.Sunshine;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class SunshinePrivilegeTests
{
    [Fact]
    public void PrivilegedSunshineIsRejectedBeforeConfigurationOrLaunch()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new SunshineManager(
            "sunshine.exe", false, new SunshineConfigurator.SunshineConfig(47989), runAsSystem: true));
        Assert.Equal(SunshineManager.PrivilegedCaptureUnavailable, error.Message);
    }

    [Fact]
    public void OrdinarySunshineCanStillBeConstructed()
    {
        Assert.NotNull(new SunshineManager("sunshine.exe", false,
            new SunshineConfigurator.SunshineConfig(47989)));
    }
    [Fact]
    public void RetiredManagerCannotRestartFromDelayedMonitorCallback()
    {
        var manager = new SunshineManager("unused.exe", false,
            new SunshineConfigurator.SunshineConfig(47989));
        manager.Stop();
        var result = manager.EnsureRunning(42);
        Assert.Equal(SunshineRunStatus.LaunchFailed, result.Status);
        Assert.Equal("Sunshine manager has been retired.", result.Message);
        manager.Stop(); // idempotent without a running process
    }
}
