using System.Security.Cryptography;
using OpenStreamMS.Services.Drivers;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class ControllerDependencyTests
{
    [Theory]
    [InlineData("ViGEmBus", "ViGEmBus_1.22.0_x64_x86_arm64.exe")]
    [InlineData("HidHide", "HidHide_1.5.230_x64.exe")]
    public void DependencyIsPinned(string name, string fileName)
    {
        var dependency = NefariusDriverManager.GetPinnedDependency(name);
        Assert.Equal(fileName, dependency.FileName);
        Assert.EndsWith("/" + fileName, dependency.Url);
        Assert.Equal(32, Convert.FromHexString(dependency.Sha256).Length);
    }

    [Fact]
    public void ModifiedInstallerIsRejected()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "original");
            var expected = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            using (var verified = NefariusDriverManager.OpenVerifiedInstaller(path, expected))
                Assert.Equal(0L, verified.Position);
            File.WriteAllText(path, "modified");
            Assert.Throws<InvalidDataException>(() => NefariusDriverManager.OpenVerifiedInstaller(path, expected));
        }
        finally { File.Delete(path); }
    }
}
