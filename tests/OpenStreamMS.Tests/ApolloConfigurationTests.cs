using OpenStreamMS.Services.Sunshine;
using OpenStreamMS.Core.Helpers;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class ApolloConfigurationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "osms-apollo-" + Guid.NewGuid().ToString("N"));
    private string Exe => Path.Combine(_dir, "sunshine.exe");
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    [Fact]
    public void IsolatedSeatUsesExternalDisplayAndLoopbackManagement()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "config"));
        File.WriteAllLines(Path.Combine(_dir, "config", "sunshine.conf"),
            ["gamepad_driver = osmspad", "stream_protocol = both", "webrtc_port = 8000", "remoteidd_channel = old", "remoteidd_display_binding = stale", "gamepad = ds4"]);
        SunshineConfigurator.WriteConfig(Exe, new(StreamPort: 47989, ExternalDisplay: true));
        Assert.Equal("enabled", SunshineConfigurator.ReadConfigValue(Exe, "external_display"));
        Assert.Equal("pc", SunshineConfigurator.ReadConfigValue(Exe, "origin_web_ui_allowed"));
        Assert.Equal("disabled", SunshineConfigurator.ReadConfigValue(Exe, "upnp"));
        Assert.Null(SunshineConfigurator.ReadConfigValue(Exe, "gamepad_driver"));
        Assert.Null(SunshineConfigurator.ReadConfigValue(Exe, "stream_protocol"));
        Assert.Null(SunshineConfigurator.ReadConfigValue(Exe, "webrtc_port"));
        Assert.Null(SunshineConfigurator.ReadConfigValue(Exe, "remoteidd_channel"));
        Assert.Null(SunshineConfigurator.ReadConfigValue(Exe, "remoteidd_display_binding"));
        Assert.Equal("ds4", SunshineConfigurator.ReadConfigValue(Exe, "gamepad"));
    }
    [Fact]
    public void QualificationConfigurationDropsUntrustedOutputName()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "config"));
        File.WriteAllText(Path.Combine(_dir, "config", "sunshine.conf"), "output_name = stale\n");
        SunshineConfigurator.WriteConfig(Exe, new(StreamPort: 47989, Capture: "remoteidd",
            ExternalDisplay: true, AdapterName: "Lab adapter", OutputName: @"\\.\DISPLAY2"));
        Assert.Equal("Lab adapter", SunshineConfigurator.ReadConfigValue(Exe, "adapter_name"));
        Assert.Null(SunshineConfigurator.ReadConfigValue(Exe, "output_name"));
    }
    [Fact]
    public void CaptureLaunchOverrideIncludesValidatedMonitorChannelAndTarget()
    {
        const string id = "0123456789abcdef0123456789abcdef";
        var target = new RemoteIddAdmission.MonitorTarget(0x89abcdef01234567UL, 0, 0xfedcba9876543210UL, new Guid("12345678-1234-4567-89ab-cdef01234567"));
        Assert.Equal($" capture=remoteidd remoteidd_channel={id} remoteidd_display_binding=89abcdef01234567:00000000:fedcba9876543210:785634123412674589abcdef01234567",
            SunshineManager.RemoteIddLaunchArguments(id, target));
        Assert.Throws<ArgumentException>(() => SunshineManager.RemoteIddLaunchArguments(id + " capture=wgc", target));
        Assert.Throws<ArgumentException>(() => SunshineManager.RemoteIddLaunchArguments(new string('0', 32), target));
        Assert.Throws<ArgumentException>(() => SunshineManager.RemoteIddLaunchArguments(id, target with { RenderAdapterLuid = 0 }));
        Assert.Throws<ArgumentException>(() => SunshineManager.RemoteIddLaunchArguments(id, target with { ContainerId = Guid.Empty }));
    }
}
