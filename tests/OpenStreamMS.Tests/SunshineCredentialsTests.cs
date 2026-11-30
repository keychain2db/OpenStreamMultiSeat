using System.Text.Json.Nodes;
using OpenStreamMS.Services.Sunshine;

namespace OpenStreamMS.Tests;

public sealed class SunshineCredentialsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "osms-creds-" + Guid.NewGuid().ToString("N"));
    private string Exe => Path.Combine(_dir, "sunshine.exe");
    private string State => Path.Combine(_dir, "config", "sunshine_state.json");
    private string Credentials => Path.Combine(_dir, "config", "credentials", "sunshine_creds.json");

    public SunshineCredentialsTests() => Directory.CreateDirectory(Path.GetDirectoryName(State)!);
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void MatchesSunshineReverseUppercaseHashFormat()
    {
        Assert.Equal("997B60F3DD238B10ECDEDC2805F9E3DCB42A5AFAC089909AC1EA18895CB8377A",
            SunshineConfigurator.CredentialHash("password", "salt"));
    }

    [Fact]
    public void WritesSeparateCredentialsAndPreservesPairingState()
    {
        const string pairing = "{\"root\":{\"named_devices\":[{\"name\":\"test\"}]}}";
        File.WriteAllText(State, pairing);
        var creds = new SunshineConfigurator.SunshineCredentials("test-user", "a secret password");
        SunshineConfigurator.WriteCredentials(Exe, creds);
        string raw = File.ReadAllText(Credentials);
        var parsed = JsonNode.Parse(raw)!;
        Assert.Equal(creds.Username, parsed["username"]!.GetValue<string>());
        Assert.Equal(SunshineConfigurator.CredentialHash(creds.PlainPassword, parsed["salt"]!.GetValue<string>()),
            parsed["password"]!.GetValue<string>());
        Assert.DoesNotContain(creds.PlainPassword, raw);
        SunshineConfigurator.WriteCredentials(Exe, creds);
        Assert.Equal(raw, File.ReadAllText(Credentials));
        Assert.Equal(pairing, File.ReadAllText(State));
    }

    [Fact]
    public void InvalidCredentialFileIsNotOverwritten()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Credentials)!);
        File.WriteAllText(Credentials, "not json");
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => SunshineConfigurator.WriteCredentials(Exe, new("user", "secret")));
        Assert.Equal("not json", File.ReadAllText(Credentials));
    }
}
