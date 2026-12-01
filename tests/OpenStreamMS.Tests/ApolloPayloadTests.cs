using System.Security.Cryptography;
using System.Text.Json;
using OpenStreamMS.Core.Helpers;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class ApolloPayloadTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "osms-apollo-" + Guid.NewGuid().ToString("N"));
    public ApolloPayloadTests() => Directory.CreateDirectory(root);
    public void Dispose() => Directory.Delete(root, true);

    [Theory]
    [InlineData("sunshine.exe", true)] // Inherited Apollo executable name.
    [InlineData("assets/web/index.html", true)]
    [InlineData("scripts/install-service.bat", false)]
    [InlineData("drivers/sudovda/driver.inf", false)]
    [InlineData("assets/../sunshine.exe", false)]
    [InlineData("assets/other.exe", false)]
    [InlineData("config/sunshine.conf", false)]
    [InlineData("assets/x:stream", false)]
    public void PayloadPathIsRestricted(string path, bool allowed) => Assert.Equal(allowed, ApolloPayload.IsPayloadPath(path));

    [Fact]
    public void RejectsTamperedOrUnlistedPayload()
    {
        var files = new Dictionary<string, string>();
        foreach (string path in new[] { "sunshine.exe", "LICENSE", "assets/apps.json", "assets/web/index.html" })
        {
            var full = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, path);
            files[path] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(full)));
        }
        File.WriteAllText(Path.Combine(root, ApolloPayload.ManifestName), JsonSerializer.Serialize(new { upstreamCommit = ApolloPayload.UpstreamCommit, files }));
        Assert.Throws<InvalidDataException>(() => ApolloPayload.ValidateTemplate(root));
        File.WriteAllText(Path.Combine(root, ApolloPayload.ManifestName), JsonSerializer.Serialize(new { upstreamCommit = ApolloPayload.UpstreamCommit, integrationContract = "old", files }));
        Assert.Throws<InvalidDataException>(() => ApolloPayload.ValidateTemplate(root));
        File.WriteAllText(Path.Combine(root, ApolloPayload.ManifestName), JsonSerializer.Serialize(new { upstreamCommit = ApolloPayload.UpstreamCommit, companionCommit = "wrong", companionTree = ApolloPayload.CompanionTree, integrationContract = ApolloPayload.IntegrationContract, files }));
        Assert.Throws<InvalidDataException>(() => ApolloPayload.ValidateTemplate(root));
        File.WriteAllText(Path.Combine(root, ApolloPayload.ManifestName), JsonSerializer.Serialize(new { upstreamCommit = ApolloPayload.UpstreamCommit, companionCommit = ApolloPayload.CompanionCommit, companionTree = "wrong", integrationContract = ApolloPayload.IntegrationContract, files }));
        Assert.Throws<InvalidDataException>(() => ApolloPayload.ValidateTemplate(root));
        File.WriteAllText(Path.Combine(root, ApolloPayload.ManifestName), JsonSerializer.Serialize(new { upstreamCommit = ApolloPayload.UpstreamCommit, companionCommit = ApolloPayload.CompanionCommit, companionTree = ApolloPayload.CompanionTree, integrationContract = ApolloPayload.IntegrationContract, files }));
        Assert.Equal(4, ApolloPayload.ValidateTemplate(root).Count);
        File.WriteAllText(Path.Combine(root, "unexpected.dll"), "not in manifest");
        Assert.Throws<InvalidDataException>(() => ApolloPayload.ValidateTemplate(root));
        File.Delete(Path.Combine(root, "unexpected.dll"));
        File.WriteAllText(Path.Combine(root, "sunshine.exe"), "changed");
        Assert.Throws<InvalidDataException>(() => ApolloPayload.ValidateTemplate(root));
    }
}
