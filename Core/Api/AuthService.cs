using OpenStreamMS.Core.Helpers;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace OpenStreamMS.Core.Api;

/// <summary>
/// Gestiona autenticación: hashing de contraseñas (PBKDF2), tokens de sesión revocables,
/// validación de credenciales desde cookie o HTTP Basic Auth y freno a la fuerza bruta.
/// </summary>
public static class AuthService
{
    private const string CookieName = "osm_auth";
    private const int    TokenDays  = 30;

    // PBKDF2-SHA256: "pbkdf2$<iteraciones>$<sal base64>$<hash base64>"
    private const string HashPrefix = "pbkdf2$";
    private const int    Iterations = 210_000;

    // ── Contraseñas ───────────────────────────────────────────────────────────

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"{HashPrefix}{Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    /// <summary>Formato anterior: SHA-256 sin sal de "usuario:contraseña". Solo para migrar.</summary>
    private static string LegacyHash(string username, string password) =>
        Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{username.ToLowerInvariant()}:{password}"))).ToLower();

    public static bool VerifyPassword(ServiceConfig config, string username, string password)
    {
        if (string.IsNullOrEmpty(config.AdminUsername) ||
            !string.Equals(config.AdminUsername, username, StringComparison.OrdinalIgnoreCase))
            return false;

        var stored = config.AdminPasswordHash ?? "";
        if (stored.StartsWith(HashPrefix, StringComparison.Ordinal))
            return VerifyPbkdf2(stored, password);

        // Hash antiguo: si coincide, se sustituye por PBKDF2 en el momento.
        if (!FixedTimeEquals(stored, LegacyHash(username, password))) return false;
        config.AdminPasswordHash = HashPassword(password);
        try { config.Save(); } catch { /* se reintenta en el próximo login */ }
        return true;
    }

    private static bool VerifyPbkdf2(string stored, string password)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || !int.TryParse(parts[1], out var iterations) || iterations is <= 0 or > 2_000_000)
            return false;
        try
        {
            var salt     = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            if (salt.Length != 16 || expected.Length != 32) return false;
            var actual   = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException) { return false; }
    }

    private static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    // ── Freno a la fuerza bruta ───────────────────────────────────────────────

    private const int FreeAttempts = 5;
    private static readonly TimeSpan MaxLockout = TimeSpan.FromMinutes(15);
    private static readonly ConcurrentDictionary<IPAddress, (int Failures, DateTime LockedUntil)> _failures = new();

    /// <summary>true si esa IP debe esperar antes de volver a probar una contraseña.</summary>
    public static bool IsLockedOut(IPAddress? ip) =>
        ip is not null && _failures.TryGetValue(ip, out var f) && f.LockedUntil > DateTime.UtcNow;

    /// <summary>
    /// Registra el resultado de un intento. Tras <see cref="FreeAttempts"/> fallos la espera se
    /// dobla en cada fallo (1 s, 2 s, 4 s… hasta 15 min); un acierto la borra.
    /// </summary>
    public static void RecordAttempt(IPAddress? ip, bool success)
    {
        if (ip is null) return;
        if (success) { _failures.TryRemove(ip, out _); return; }

        _failures.AddOrUpdate(ip,
            _ => (1, DateTime.MinValue),
            (_, f) =>
            {
                int n = f.Failures + 1;
                if (n <= FreeAttempts) return (n, DateTime.MinValue);
                var wait = TimeSpan.FromSeconds(Math.Min(Math.Pow(2, n - FreeAttempts - 1), MaxLockout.TotalSeconds));
                return (n, DateTime.UtcNow + wait);
            });

        // Que una lluvia de IPs no haga crecer el diccionario sin límite.
        if (_failures.Count > 10_000)
            foreach (var (key, f) in _failures)
                if (f.LockedUntil < DateTime.UtcNow - MaxLockout) _failures.TryRemove(key, out _);
    }

    // ── Tokens de sesión (cookie) ─────────────────────────────────────────────

    private sealed record LoginSession(string Username, string CredentialStamp, DateTimeOffset Expires);
    private const int MaxSessions = 4096;
    private static readonly object SessionLock = new();
    private static readonly Dictionary<string, LoginSession> Sessions = new();

    private static string TokenKey(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string CredentialStamp(ServiceConfig config) =>
        TokenKey(config.AdminPasswordHash + "\n" + config.AuthSecret);

    public static string CreateToken(ServiceConfig config, string username)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var now = DateTimeOffset.UtcNow;
        lock (SessionLock)
        {
            foreach (var key in Sessions.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToArray())
                Sessions.Remove(key);
            if (Sessions.Count >= MaxSessions)
                Sessions.Remove(Sessions.MinBy(p => p.Value.Expires).Key);
            Sessions.Add(TokenKey(token), new LoginSession(username, CredentialStamp(config), now.AddDays(TokenDays)));
        }
        return token;
    }

    public static bool ValidateToken(ServiceConfig config, string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length != 44 || string.IsNullOrEmpty(config.AdminUsername))
            return false;
        lock (SessionLock)
        {
            var key = TokenKey(token);
            if (!Sessions.TryGetValue(key, out var session)) return false;
            if (session.Expires <= DateTimeOffset.UtcNow)
            {
                Sessions.Remove(key);
                return false;
            }
            return string.Equals(session.Username, config.AdminUsername, StringComparison.OrdinalIgnoreCase) &&
                   FixedTimeEquals(session.CredentialStamp, CredentialStamp(config));
        }
    }

    public static void RevokeToken(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length != 44) return;
        lock (SessionLock) Sessions.Remove(TokenKey(token));
    }

    // ── HTTP ─────────────────────────────────────────────────────────────────

    private static readonly TimeSpan BasicCacheTime = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<string, DateTime> _basicCache = new();

    private static string BasicCacheKey(ServiceConfig config, string authorization) =>
        TokenKey(authorization + "\n" + config.AdminUsername + "\n" + CredentialStamp(config));

    public static bool IsAuthenticated(HttpContext ctx, ServiceConfig config)
    {
        if (string.IsNullOrEmpty(config.AdminUsername)) return false;
        var request = ctx.Request;

        // Cookie
        if (request.Cookies.TryGetValue(CookieName, out var cookie)
            && ValidateToken(config, cookie))
            return true;

        // Basic Auth (para clientes de API)
        var auth = request.Headers.Authorization.ToString();
        if (auth.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            // PBKDF2 cuesta ~0,1 s a propósito: una credencial ya comprobada se recuerda unos
            // minutos para no pagarlo en cada petición. La clave incluye la identidad y
            // las credenciales actuales; un cambio invalida las entradas anteriores.
            var cacheKey = BasicCacheKey(config, auth);
            if (_basicCache.TryGetValue(cacheKey, out var until) && until > DateTime.UtcNow) return true;

            var ip = ctx.Connection.RemoteIpAddress;
            if (IsLockedOut(ip)) return false;
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(auth[6..]));
                var sep     = decoded.IndexOf(':');
                if (sep > 0)
                {
                    bool ok = VerifyPassword(config, decoded[..sep], decoded[(sep + 1)..]);
                    RecordAttempt(ip, ok);
                    if (ok)
                    {
                        if (_basicCache.Count > 100) _basicCache.Clear();
                        _basicCache[BasicCacheKey(config, auth)]
                            = DateTime.UtcNow + BasicCacheTime;
                    }
                    return ok;
                }
            }
            catch { /* credencial malformada */ }
        }

        return false;
    }

    public static void SetAuthCookie(HttpResponse response, ServiceConfig config, string username)
    {
        var token = CreateToken(config, username);
        response.Cookies.Append(CookieName, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure   = response.HttpContext.Request.IsHttps,
            Expires  = DateTimeOffset.UtcNow.AddDays(TokenDays),
        });
    }

    public static void ClearAuthCookie(HttpResponse response)
    {
        if (response.HttpContext.Request.Cookies.TryGetValue(CookieName, out var token))
            RevokeToken(token);
        response.Cookies.Delete(CookieName);
    }

    // ── Configuración ─────────────────────────────────────────────────────────

    public static void SetCredentials(ServiceConfig config, string username, string password)
    {
        config.AdminUsername     = username;
        config.AdminPasswordHash = HashPassword(password);
        // Clave nueva: cualquier cookie emitida antes deja de valer.
        config.AuthSecret        = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        config.Save();
    }

}
