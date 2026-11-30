using OpenStreamMS.Core.Api;
using OpenStreamMS.Core.Helpers;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class InitialSetupTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public void CodeIsRequiredAndOnlyOneSetupSucceeds()
    {
        var cfg = new ServiceConfig();
        var codePath = Path.Combine(_dir, "setup-code.txt");
        var configPath = Path.Combine(_dir, "config.json");
        var setup = new InitialSetup(cfg, codePath);
        var code = File.ReadAllText(codePath);
        Assert.False(setup.TryComplete("wrong", "admin", "password1", configPath));
        Assert.False(File.Exists(configPath));
        var outcomes = new bool[2];
        Parallel.Invoke(() => outcomes[0] = setup.TryComplete(code, "first", "password1", configPath),
                        () => outcomes[1] = setup.TryComplete(code, "second", "password2", configPath));
        Assert.Single(outcomes.Where(x => x));
        Assert.False(File.Exists(codePath));
        Assert.False(setup.TryComplete(code, "other", "password3", configPath));
        Assert.True(AuthService.VerifyPassword(cfg, cfg.AdminUsername, outcomes[0] ? "password1" : "password2"));
    }

    [Fact]
    public void FailedPersistenceDoesNotPublishCredentialsOrConsumeCode()
    {
        var cfg = new ServiceConfig();
        var codePath = Path.Combine(_dir, "setup-code.txt");
        var setup = new InitialSetup(cfg, codePath);
        var code = File.ReadAllText(codePath);
        Assert.ThrowsAny<IOException>(() => setup.TryComplete(code, "admin", "password1", Path.Combine(_dir, "missing", "config.json")));
        Assert.Empty(cfg.AdminUsername);
        Assert.True(setup.TryComplete(code, "admin", "password1", Path.Combine(_dir, "config.json")));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
