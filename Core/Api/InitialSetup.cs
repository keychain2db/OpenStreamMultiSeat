using System.Security.Cryptography;
using System.Text;
using OpenStreamMS.Core.Helpers;
using OpenStreamMS.Services;

namespace OpenStreamMS.Core.Api;

/// <summary>La consola física no acredita privilegios de administrador. Exigir además un
/// código de un solo uso accesible solo desde el fichero protegido de instalación.</summary>
internal sealed class InitialSetup
{
    private readonly ServiceConfig _config;
    private readonly string _codePath;
    private readonly object _gate = new();
    private string? _code;

    internal InitialSetup(ServiceConfig config, string codePath)
    {
        _config = config;
        _codePath = codePath;
        if (string.IsNullOrEmpty(config.AdminUsername))
        {
            _code = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            SecureFile.WriteAllText(codePath, _code);
        }
        else RemoveCodeFile();
    }

    internal bool TryComplete(string code, string username, string password, string? configPath = null)
    {
        lock (_gate)
        {
            if (_code is null || code.Length != _code.Length ||
                !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(_code), Encoding.UTF8.GetBytes(code)))
                return false;
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password) || password.Length < 8)
                return false;
            if (!_config.TryInitializeAdmin(username, AuthService.HashPassword(password),
                    Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), configPath))
                return false;
            _code = null;
            RemoveCodeFile();
            return true;
        }
    }

    private void RemoveCodeFile()
    {
        try { File.Delete(_codePath); }
        catch (Exception ex) { Logger.Warning($"[Auth] No se pudo borrar el fichero de configuración inicial: {ex.Message}"); }
    }
}
