using System.Text.Json;
using System.Security.Cryptography;
using OpenStreamMS.Core.Helpers;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class ProtectedSecretTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public void LegacyConfigurationIsMigratedAndRoundTrips()
    {
        var file = Path.Combine(_dir, "config.json");
        File.WriteAllText(file, """{"StreamUser":{"Password":"test-secret-123"},"AuthSecret":"test-auth-secret","ApiPort":5012}""");
        var cfg = ServiceConfig.Load(file);
        Assert.Equal("test-secret-123", cfg.StreamUser.Password);
        Assert.Equal("test-auth-secret", cfg.AuthSecret);
        var json = File.ReadAllText(file);
        Assert.DoesNotContain("test-secret-123", json);
        Assert.DoesNotContain("test-auth-secret", json);
        Assert.Contains("dpapiCurrentUser", json);
        Assert.Equal(5012, ServiceConfig.Load(file).ApiPort);
        Assert.Equal("test-secret-123", ServiceConfig.Load(file).StreamUser.Password);
        Assert.Equal(json, File.ReadAllText(file)); // No repeated migration.
    }

    [Fact]
    public void InvalidProtectedDataNeverFallsBackToPlaintext()
    {
        var file = Path.Combine(_dir, "config.json");
        const string json = """{"StreamUser":{"Password":{"dpapiCurrentUser":"AAAA"}}}""";
        File.WriteAllText(file, json);
        Assert.Throws<CryptographicException>(() => ServiceConfig.Load(file));
        Assert.Equal(json, File.ReadAllText(file));
    }

    [Fact]
    public void EmptyAndLegacyStringValuesAreUnambiguous()
    {
        var options = new JsonSerializerOptions();
        options.Converters.Add(new ProtectedSecretConverter());
        Assert.Equal("", JsonSerializer.Deserialize<string>("\"\"", options));
        Assert.Equal("dpapiCurrentUser", JsonSerializer.Deserialize<string>("\"dpapiCurrentUser\"", options));
        var encrypted = JsonSerializer.Serialize("dpapiCurrentUser", options);
        Assert.Equal("dpapiCurrentUser", JsonSerializer.Deserialize<string>(encrypted, options));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
