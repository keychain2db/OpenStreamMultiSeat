using OpenStreamMS.Core.Helpers;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class ServiceImagePathTests
{
    private const string Executable = @"C:\Program Files\OpenStreamMS\OpenStreamMS.exe";

    [Fact]
    public void RegistrationKeepsTheExecutableAndRunArgumentSeparate()
    {
        Assert.Equal(@"""C:\Program Files\OpenStreamMS\OpenStreamMS.exe"" --run", ServiceImagePath.Command(Executable));
        Assert.True(ServiceImagePath.Matches(ServiceImagePath.Command(Executable), Executable));
        Assert.False(ServiceImagePath.Matches(Executable + " --run", Executable));
    }

    [Fact]
    public void UpgradeAcceptsOnlyThisInstallationsKnownRegistrationFormats()
    {
        Assert.True(ServiceImagePath.CanUpgrade(ServiceImagePath.Command(Executable), Executable));
        Assert.True(ServiceImagePath.CanUpgrade(Executable.ToLowerInvariant() + " --run", Executable));
        Assert.False(ServiceImagePath.CanUpgrade(ServiceImagePath.Command(@"D:\Other\OpenStreamMS.exe"), Executable));
        Assert.False(ServiceImagePath.CanUpgrade(ServiceImagePath.Command(Executable) + " --other", Executable));
        Assert.False(ServiceImagePath.CanUpgrade(Executable, Executable));
    }
}
