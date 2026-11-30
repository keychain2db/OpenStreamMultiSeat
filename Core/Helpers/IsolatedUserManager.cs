using Microsoft.Win32;
using OpenStreamMS.Services;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using OpenStreamMS.Services.Localization;

namespace OpenStreamMS.Core.Helpers;

/// <summary>
/// Aislamiento nativo de sesiones SIN software de terceros: cada sesión de stream
/// marcada como aislada corre bajo un usuario local dedicado (<c>osms-xxxxxxxxxxxx</c>)
/// que el servicio crea y gestiona automáticamente.
///
/// QUÉ APORTA:
///   - Perfil propio (C:\Users\osms-...) → filesystem aislado con ACLs NTFS reales,
///     sin virtualización.
///   - HKCU propio → registro aislado de verdad.
///   - Sesión WTS, audio y desktop propios → el mismo aislamiento que dos usuarios
///     físicos distintos. Steam/Chrome/etc. corren en paralelo sin lock files.
///   - Sin driver kernel, sin licencias, sin binarios externos.
///
/// SEGURIDAD:
///   - Contraseña aleatoria (24 chars, 4 clases), guardada como secreto local de LSA
///     (<see cref="IsolatedUserSecret"/>, protegido por LSA junto con el SID) y reutilizada en cada
///     arranque. No se rota: restablecer la contraseña de una cuenta local deja inservibles
///     sus claves DPAPI, y con ellas el inicio de sesión guardado de Steam y las contraseñas
///     de los navegadores. Si no se puede verificar el secreto y SID, se requiere revisión manual.
///   - Usuario oculto de la pantalla de login (SpecialAccounts\UserList).
///   - Miembro únicamente de Users + Remote Desktop Users. Donde no existe ese grupo
///     (Windows Home), recibe directamente el derecho de inicio de sesión remoto y
///     acceso a la escucha RDP-Tcp; se le quitan al borrar la cuenta.
///
/// CICLO DE VIDA:
///   - EnsureUser            → crea el usuario (o reutiliza su contraseña si ya existe).
///   - TryDeleteProfile      → borra C:\Users\osms-... + hive de registro (modo efímero).
///   - RemoveUser            → perfil + cuenta + entrada de registro (al eliminar la sesión,
///                             salvo que se pida conservarlo para reutilizarlo en otra).
///   - ListOrphans/DeleteOrphan → usuarios y perfiles osms-* que ya no usa ninguna sesión.
///
/// El nombre sale del Guid de la sesión (<see cref="GetUsername"/>) salvo que la sesión
/// reutilice un usuario conservado (StreamSession.IsolatedUsername).
/// </summary>
internal static class IsolatedUserManager
{
    internal sealed record IsolatedCredentials(string Username, string Password);

    // ── P/Invoke ─────────────────────────────────────────────────────────────

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    static extern int NetUserAdd(string? servername, int level, ref USER_INFO_1 buf, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    static extern int NetUserDel(string? servername, string username);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    static extern int NetLocalGroupAddMembers(string? servername, string groupname, int level,
                                              ref LOCALGROUP_MEMBERS_INFO_3 buf, int totalentries);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    static extern int NetUserEnum(string? servername, int level, int filter, out IntPtr bufptr, int prefmaxlen,
                                  out int entriesread, out int totalentries, ref int resumeHandle);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    static extern int NetUserGetLocalGroups(string? servername, string username, int level, int flags,
                                            out IntPtr bufptr, int prefmaxlen, out int entriesread, out int totalentries);

    [DllImport("netapi32.dll")]
    static extern int NetApiBufferFree(IntPtr buffer);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool LogonUser(string user, string domain, string password, int logonType, int provider, out IntPtr token);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);

    const int LOGON32_LOGON_NETWORK    = 3;
    const int LOGON32_PROVIDER_DEFAULT = 0;

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool DeleteProfile(string lpSidString, string? lpProfilePath, string? lpComputerName);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct USER_INFO_1
    {
        public string  usri1_name;
        public string  usri1_password;
        public uint    usri1_password_age;
        public uint    usri1_priv;
        public string? usri1_home_dir;
        public string? usri1_comment;
        public uint    usri1_flags;
        public string? usri1_script_path;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct USER_INFO_20
    {
        public string? usri20_name;
        public string? usri20_full_name;
        public string? usri20_comment;
        public uint    usri20_flags;
        public uint    usri20_user_id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct LOCALGROUP_MEMBERS_INFO_3
    {
        public string lgrmi3_domainandname;
    }

    const int  NERR_Success          = 0;
    const int  NERR_UserNotFound     = 2221;
    const int  ERROR_MEMBER_IN_ALIAS = 1378;   // ya es miembro del grupo
    const int  ERROR_FILE_NOT_FOUND  = 2;
    const int  ERROR_ACCESS_DENIED   = 5;
    const int  ERROR_MORE_DATA       = 234;
    const int  FILTER_NORMAL_ACCOUNT = 2;
    const int  MAX_PREFERRED_LENGTH  = -1;
    const uint USER_PRIV_USER        = 1;
    const uint UF_SCRIPT             = 0x0001;  // obligatorio en NetUserAdd
    const uint UF_ACCOUNTDISABLE     = 0x0002;
    const uint UF_LOCKOUT            = 0x0010;
    const uint UF_DONT_EXPIRE_PASSWD = 0x10000;

    private static readonly object AccountGate = new();

    const string UserListKey =
        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon\SpecialAccounts\UserList";

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>
    /// Nombre SAM determinista del usuario aislado de una sesión:
    /// "osms-" + 12 hex del SHA-256 del Guid (17 chars, bajo el límite SAM de 20).
    /// </summary>
    internal static string GetUsername(Guid sessionId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sessionId.ToString("N")));
        return "osms-" + Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
    }

    /// <summary>
    /// Crea el usuario local dedicado de la sesión (o reutiliza su contraseña guardada si ya
    /// existe), lo añade a Users + Remote Desktop Users y lo oculta de la pantalla de login.
    /// Devuelve credenciales listas para FreeRDP. Ver <see cref="IsolatedUserSecret"/>.
    /// </summary>
    internal static IsolatedCredentials EnsureUser(string username, string sessionName)
    {
        if (!IsManagedName(username))
            throw new InvalidOperationException(BackendText.Get("isolatedUser.notManaged", username));
        lock (AccountGate)
        {
            var owned = IsolatedUserSecret.TryGet(username);
            var sid = ResolveLocalAccountSid(username);
            string password;
            if (sid is not null)
            {
                if (owned is null || !owned.Matches(sid))
                    throw new InvalidOperationException("Existing local account has no matching OpenStreamMS ownership record. Manual review required.");
                password = owned.Password;
                // Never reset a password based on a name, a failed authentication or a policy error.
                RequirePasswordIdentity(username, password, sid);
                Logger.Log(BackendText.Get("isolatedUser.passwordKept", username));
            }
            else
            {
                if (owned is not null)
                    throw new InvalidOperationException("The recorded dedicated account is missing. Manual review required before recreating it.");
                password = GeneratePassword();
                var info = new USER_INFO_1
                {
                    usri1_name = username,
                    usri1_password = password,
                    usri1_priv = USER_PRIV_USER,
                    usri1_flags = UF_SCRIPT | UF_DONT_EXPIRE_PASSWD,
                    usri1_comment = $"OpenStreamMS: usuario aislado de la sesión de stream '{sessionName}'."
                };
                int rc = NetUserAdd(null, 1, ref info, out _);
                if (rc != NERR_Success)
                    throw new InvalidOperationException(BackendText.Get("isolatedUser.netUserAddFailed", username, rc));
                sid = ResolveLocalAccountSid(username) ??
                    throw new InvalidOperationException("Could not resolve the newly created account SID.");
                RequirePasswordIdentity(username, password, sid);
                IsolatedUserSecret.Store(username, sid, password); // Failure must stop provisioning.
                Logger.Log(BackendText.Get("isolatedUser.userCreated", username, sessionName));
            }
            // No local rights, profile or login-screen changes before ownership is established.
            RequireOwnedAccount(username);
            AddToLocalGroup(username, WellKnownSidType.BuiltinUsersSid, required: true);
            if (!AddToLocalGroup(username, WellKnownSidType.BuiltinRemoteDesktopUsersSid, required: false))
                GrantRemoteLogonRight(username);
            HideFromLoginScreen(username);
            RemoveLegacySteamDeny(username);
            return new IsolatedCredentials(username, password);
        }
    }

    internal static SecurityIdentifier RequireOwnedAccount(string username)
    {
        var sid = IsManagedName(username) ? ResolveLocalAccountSid(username) : null;
        if (sid is null || IsolatedUserSecret.TryGet(username) is not { } record || !record.Matches(sid))
            throw new InvalidOperationException("The local account is not bound to an OpenStreamMS ownership record.");
        return sid;
    }

    static void RequirePasswordIdentity(string username, string password, SecurityIdentifier expectedSid)
    {
        if (!LogonUser(username, ".", password, LOGON32_LOGON_NETWORK, LOGON32_PROVIDER_DEFAULT, out var token))
            throw new InvalidOperationException("Could not authenticate the dedicated local account; password was not reset.");
        try
        {
            using var identity = new WindowsIdentity(token);
            if (!expectedSid.Equals(identity.User) || !expectedSid.Equals(ResolveLocalAccountSid(username)))
                throw new InvalidOperationException("Dedicated account identity changed during authentication.");
        }
        finally { CloseHandle(token); }
    }

    /// <summary>
    /// Borra el perfil del usuario aislado (directorio + hive NTUSER.DAT) vía
    /// DeleteProfileW. Devuelve true si el perfil quedó eliminado o no existía.
    /// Falla (false + error) mientras el perfil siga cargado tras el logoff.
    /// </summary>
    internal static bool TryDeleteProfile(string username, out string? error)
    {
        lock (AccountGate)
        {
            error = null;
            if (ResolveLocalAccountSid(username) is null) return true;
            var sid = RequireOwnedAccount(username);
            RdpSessionCreator.RequireNoLocalAccountSessions(username);
            if (!sid.Equals(RequireOwnedAccount(username)))
                throw new InvalidOperationException("Dedicated account identity changed before profile deletion.");
            return TryDeleteProfileBySid(sid.Value, out error);
        }
    }

    /// <summary>
    /// Borra un perfil por su SID. Sirve también cuando la cuenta ya no existe: el perfil
    /// sigue registrado en ProfileList con el SID de la cuenta borrada.
    /// </summary>
    static bool TryDeleteProfileBySid(string sid, out string? error)
    {
        error = null;
        if (DeleteProfile(sid, null, null))
            return true;

        int err = Marshal.GetLastWin32Error();
        if (err == ERROR_FILE_NOT_FOUND)
            return true; // sin perfil en disco: nada que borrar

        error = err == ERROR_ACCESS_DENIED
            ? $"error {err} (perfil aún cargado, el logoff no ha terminado)"
            : $"error {err}";
        return false;
    }

    /// <summary>
    /// Elimina por completo el usuario aislado: perfil, cuenta local y entrada
    /// de ocultación del login. Para usar al borrar la sesión de stream.
    /// </summary>
    internal static void RemoveUser(string username)
    {
        if (!IsManagedName(username))
            throw new InvalidOperationException(BackendText.Get("isolatedUser.notManaged", username));
        lock (AccountGate)
        {
            if (ResolveLocalAccountSid(username) is null) return;
            var sid = RequireOwnedAccount(username);
            RdpSessionCreator.LogoffLocalAccountSessions(username, sid);
            if (!sid.Equals(RequireOwnedAccount(username)))
                throw new InvalidOperationException("The dedicated Windows account changed during cleanup.");
            if (!TryDeleteProfileBySid(sid.Value, out var error))
                throw new InvalidOperationException($"Dedicated profile cleanup failed; account retained: {error}");

            RemoveLegacySteamDeny(username);
            using (var policy = LsaPolicy.Open()) policy.RemoveAll(sid);
            SetWinStationAccess(sid, grant: false);
            RdpSessionCreator.RequireNoLocalAccountSessions(username);
            if (!sid.Equals(RequireOwnedAccount(username)))
                throw new InvalidOperationException("The dedicated Windows account changed before deletion.");
            int rc = NetUserDel(null, username);
            if (rc != NERR_Success)
                throw new InvalidOperationException(BackendText.Get("isolatedUser.netUserDelFailed", username, rc));
            UnhideFromLoginScreen(username);
            IsolatedUserSecret.Delete(username);
            Logger.Log(BackendText.Get("isolatedUser.userDeleted", username));
        }
    }

    // ── Usuarios y perfiles sin sesión ────────────────────────────────────────

    /// <summary>
    /// Cuenta dedicada con SID registrado que ya no usa ninguna sesión.
    /// </summary>
    internal sealed record OrphanEntry(string Key, string Name, bool AccountExists,
                                       string? ProfilePath, long? SizeBytes, bool SignedIn);

    /// <summary>
    /// Nombres de usuario que OpenStreamMS crea y puede gestionar: "osms-" y hasta 20 caracteres
    /// SAM sin separadores. Nada fuera de este patrón se crea, reutiliza ni borra.
    /// </summary>
    internal static bool IsManagedName(string? username) =>
        !string.IsNullOrEmpty(username) && username.Length is > 5 and <= 20 &&
        username.StartsWith("osms-", StringComparison.OrdinalIgnoreCase) &&
        username.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|', '@', '.', ' ']) < 0;

    /// <summary>Cuentas locales osms-* que existen ahora mismo.</summary>
    internal static List<string> ListManagedAccounts() => ListReservedAccounts().Where(IsOwnedAccount).ToList();

    internal static List<string> ListUnverifiedManagedAccounts() => ListReservedAccounts().Where(name => !IsOwnedAccount(name)).ToList();

    private static bool IsOwnedAccount(string username)
    {
        var sid = ResolveLocalAccountSid(username);
        return sid is not null && IsolatedUserSecret.TryGet(username) is { } record && record.Matches(sid);
    }

    private static List<string> ListReservedAccounts()
    {
        var names = new List<string>();
        int resume = 0, rc;
        do
        {
            rc = NetUserEnum(null, 0, FILTER_NORMAL_ACCOUNT, out var buf, MAX_PREFERRED_LENGTH,
                             out int read, out _, ref resume);
            if (rc is not (NERR_Success or ERROR_MORE_DATA))
                throw new InvalidOperationException($"Could not enumerate local accounts: {rc}");
            try
            {
                for (int i = 0; i < read; i++)
                {
                    var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(buf, i * IntPtr.Size));
                    if (IsManagedName(name)) names.Add(name!);
                }
            }
            finally { NetApiBufferFree(buf); }
        } while (rc == ERROR_MORE_DATA);
        return names;
    }

    /// <summary>Cuenta local de Windows que se puede elegir para una sesión RDP.</summary>
    internal sealed record LocalAccount(string Name, string FullName);

    /// <summary>
    /// Cuentas locales normales habilitadas y sin bloquear, sin las osms-* que gestiona
    /// OpenStreamMS (esas van por la sesión aislada). Ordenadas por nombre.
    /// </summary>
    internal static List<LocalAccount> ListLocalAccounts()
    {
        var result = new List<LocalAccount>();
        int resume = 0, rc;
        int size = Marshal.SizeOf<USER_INFO_20>();
        do
        {
            rc = NetUserEnum(null, 20, FILTER_NORMAL_ACCOUNT, out var buf, MAX_PREFERRED_LENGTH,
                             out int read, out _, ref resume);
            if (rc is not (NERR_Success or ERROR_MORE_DATA)) break;
            try
            {
                for (int i = 0; i < read; i++)
                {
                    var u = Marshal.PtrToStructure<USER_INFO_20>(buf + i * size);
                    if (string.IsNullOrEmpty(u.usri20_name) || IsManagedName(u.usri20_name)) continue;
                    if ((u.usri20_flags & (UF_ACCOUNTDISABLE | UF_LOCKOUT)) != 0) continue;
                    result.Add(new LocalAccount(u.usri20_name, u.usri20_full_name ?? ""));
                }
            }
            finally { NetApiBufferFree(buf); }
        } while (rc == ERROR_MORE_DATA);
        result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    /// <summary>
    /// Usuarios dedicados verificados sin sesión. <paramref name="inUse"/>: usuarios de las sesiones.
    /// </summary>
    internal static List<OrphanEntry> ListOrphans(IEnumerable<string> inUse, bool withSizes)
    {
        var used = new HashSet<string>(inUse, StringComparer.OrdinalIgnoreCase);
        var result = new List<OrphanEntry>();
        foreach (var name in ListManagedAccounts())
        {
            if (used.Contains(name)) continue;
            var sid = RequireOwnedAccount(name);
            using var profile = Registry.LocalMachine.OpenSubKey($@"{ProfileListKey}\{sid.Value}");
            var path = profile?.GetValue("ProfileImagePath") is string raw ? Environment.ExpandEnvironmentVariables(raw) : null;
            result.Add(new OrphanEntry($"user:{name}", name, true, path,
                                       withSizes ? DirectorySize(path) : null,
                                       RdpSessionCreator.FindUserSessions(name).Count > 0));
        }
        // A folder or profile name is not proof of account ownership. Unbound
        // remnants require manual inventory, never automatic recursive removal.
        return result;
    }

    /// <summary>
    /// Borra un elemento de <see cref="ListOrphans"/>. La clave se valida contra la lista
    /// recién calculada: nunca se borra nada que no sea un usuario o perfil osms-* sin sesión.
    /// </summary>
    internal static void DeleteOrphan(string key, IEnumerable<string> inUse)
    {
        var entry = ListOrphans(inUse, withSizes: false).FirstOrDefault(e => e.Key == key)
            ?? throw new InvalidOperationException(BackendText.Get("isolatedUser.cannotDelete"));
        if (entry.SignedIn)
            throw new InvalidOperationException(BackendText.Get("isolatedUser.signedIn", entry.Name));

        if (!entry.AccountExists || !key.StartsWith("user:", StringComparison.Ordinal))
            throw new InvalidOperationException("Unbound profiles require manual review.");
        RemoveUser(entry.Name);
    }

    /// <summary>Ruta del perfil de un usuario (null si nunca ha iniciado sesión o no existe).</summary>
    internal static string? GetProfilePath(string accountName)
    {
        var sid = TryGetSid(accountName);
        if (sid is null) return null;
        using var key = Registry.LocalMachine.OpenSubKey($@"{ProfileListKey}\{sid}");
        return key?.GetValue("ProfileImagePath") is string p ? Environment.ExpandEnvironmentVariables(p) : null;
    }

    internal static SecurityIdentifier? ResolveLocalAccountSid(string username)
    {
        try { return (SecurityIdentifier)new NTAccount(Environment.MachineName, username).Translate(typeof(SecurityIdentifier)); }
        catch (IdentityNotMappedException) { return null; }
    }

    static string? TryGetSid(string accountName)
    {
        try { return ((SecurityIdentifier)new NTAccount(accountName).Translate(typeof(SecurityIdentifier))).Value; }
        catch (IdentityNotMappedException) { return null; }
        catch (SystemException) { return null; }
    }

    const string ProfileListKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";

    /// <summary>Tamaño en bytes sin seguir uniones (Application Data, etc.). Null si falla.</summary>
    static long? DirectorySize(string? path)
    {
        if (path is null || !Directory.Exists(path)) return null;
        try
        {
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible    = true,
                AttributesToSkip      = FileAttributes.ReparsePoint,
            };
            long total = 0;
            foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", opts)) total += f.Length;
            return total;
        }
        catch { return null; }
    }

    /// <summary>
    /// Sesión con la cuenta propia del usuario (no aislada): Windows solo deja iniciar sesión
    /// por Escritorio remoto a Administradores y a Remote Desktop Users. Una cuenta estándar
    /// fuera de ese grupo era rechazada (FreeRDP ERRCONNECT_ACCESS_DENIED, 0x20016) y la sesión
    /// no arrancaba. Si la cuenta es local y no tiene acceso, se añade a Remote Desktop Users
    /// (o, sin ese grupo, se le da el derecho). Las cuentas de dominio o de Microsoft no se tocan.
    /// </summary>
    internal static void EnsureRemoteLogonForOwnAccount(string username, string? domain)
    {
        if (string.IsNullOrWhiteSpace(username) || username.Contains('@') || username.Contains('\\')) return;
        if (!string.IsNullOrEmpty(domain) && domain != "." &&
            !domain.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var groups = LocalGroupsOf(username);
            if (groups is null) return;   // no es una cuenta local de este equipo
            if (groups.Contains(GroupName(WellKnownSidType.BuiltinAdministratorsSid) ?? "") ||
                groups.Contains(GroupName(WellKnownSidType.BuiltinRemoteDesktopUsersSid) ?? "")) return;

            Logger.Log($"[RDP] '{username}' no es administrador ni está en Remote Desktop Users: se le da acceso por Escritorio remoto para que la sesión pueda iniciarse.");
            if (!AddToLocalGroup(username, WellKnownSidType.BuiltinRemoteDesktopUsersSid, required: false))
                GrantRemoteLogonRight(username);
        }
        catch (Exception ex)
        {
            Logger.Warning($"[RDP] No se pudo comprobar el acceso por Escritorio remoto de '{username}': {ex.Message}");
        }
    }

    /// <summary>Grupos locales (también indirectos) de una cuenta local, o null si no existe.</summary>
    static HashSet<string>? LocalGroupsOf(string username)
    {
        const int LG_INCLUDE_INDIRECT = 1;
        int rc = NetUserGetLocalGroups(null, username, 0, LG_INCLUDE_INDIRECT, out var buf,
                                       MAX_PREFERRED_LENGTH, out int read, out _);
        try
        {
            if (rc == NERR_UserNotFound) return null;
            if (rc != NERR_Success) throw new InvalidOperationException($"NetUserGetLocalGroups={rc}");
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < read; i++)
                if (Marshal.PtrToStringUni(Marshal.ReadIntPtr(buf, i * IntPtr.Size)) is { } name) set.Add(name);
            return set;
        }
        finally { if (buf != IntPtr.Zero) NetApiBufferFree(buf); }
    }

    /// <summary>Nombre localizado de un grupo integrado, o null si este Windows no lo tiene.</summary>
    static string? GroupName(WellKnownSidType groupSid)
    {
        try
        {
            var account = ((NTAccount)new SecurityIdentifier(groupSid, null).Translate(typeof(NTAccount))).Value;
            return account.Contains('\\') ? account[(account.IndexOf('\\') + 1)..] : account;
        }
        catch (IdentityNotMappedException) { return null; }
    }

    // ── Privados ──────────────────────────────────────────────────────────────

    /// <summary>Devuelve false si este Windows no tiene el grupo (Home, versiones "aligeradas").</summary>
    static bool AddToLocalGroup(string username, WellKnownSidType groupSid, bool required)
    {
        // Resolver el nombre LOCALIZADO del grupo desde su SID well-known
        // ("Remote Desktop Users" es "Usuarios de escritorio remoto" en es-ES).
        var sid = new SecurityIdentifier(groupSid, null);
        string group;
        try
        {
            var account = ((NTAccount)sid.Translate(typeof(NTAccount))).Value;
            group = account.Contains('\\') ? account[(account.IndexOf('\\') + 1)..] : account;
        }
        catch (IdentityNotMappedException)
        {
            // Hay Windows "aligerados" (Tiny11, Atlas, ReviOS…) que borran grupos integrados.
            // Antes esto subía tal cual ("Some or all identity references could not be
            // translated") y la sesión no arrancaba sin decir qué faltaba.
            var msg = BackendText.Get("isolatedUser.missingGroup", GroupLabel(groupSid), sid.Value, username);
            if (required) throw new InvalidOperationException(msg);
            Logger.Log(msg + " " + BackendText.Get("isolatedUser.grantingRemoteLogon"));
            return false;
        }

        var member = new LOCALGROUP_MEMBERS_INFO_3
        {
            lgrmi3_domainandname = $"{Environment.MachineName}\\{username}"
        };

        int rc = NetLocalGroupAddMembers(null, group, 3, ref member, 1);
        if (rc is not (NERR_Success or ERROR_MEMBER_IN_ALIAS))
            throw new InvalidOperationException(BackendText.Get("isolatedUser.errorAddingToGroup", username, group, rc));
        return true;
    }

    /// <summary>
    /// Windows Home (y algunos Windows "aligerados") no tiene el grupo Remote Desktop Users
    /// (S-1-5-32-555), que es quien tiene "Permitir inicio de sesión a través de Servicios de
    /// Escritorio remoto" (SeRemoteInteractiveLogonRight). Sin él, termsrv rechaza el inicio de
    /// sesión del usuario aislado y la sesión nunca aparece. El derecho se da a la cuenta.
    /// Se quita al borrarla (<see cref="RemoveUser"/>).
    /// </summary>
    static void GrantRemoteLogonRight(string username)
    {
        const string right = "SeRemoteInteractiveLogonRight";
        try
        {
            var sid = ResolveLocalAccountSid(username) ?? throw new InvalidOperationException("Local account SID unavailable.");
            using var policy = LsaPolicy.Open();
            if (!policy.Has(sid, right)) policy.Add(sid, right);
            if (policy.Has(sid, "SeDenyRemoteInteractiveLogonRight"))
                Logger.Warning(BackendText.Get("isolatedUser.cannotGrantRemoteLogon", username, "policy"));
            SetWinStationAccess(sid, grant: true);
            Logger.Log(BackendText.Get("isolatedUser.remoteLogonGranted", username, right));
        }
        catch (Exception ex)
        {
            Logger.Error(BackendText.Get("isolatedUser.cannotGrantRemoteLogon", username, ex.Message));
        }
    }

    const string WinStationsKey = @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations";
    const string RdpTcpKey = WinStationsKey + @"\RDP-Tcp";
    // Lo mismo que tiene Remote Desktop Users por defecto: WINSTATION_QUERY | LOGON | CONNECT ("Acceso de usuario").
    const int WinStationUserAccess = 0x121;

    /// <summary>
    /// Además del derecho, termsrv comprueba los permisos de la escucha RDP-Tcp (los de
    /// WinStations\DefaultSecurity si RDP-Tcp no tiene "Security" propio). Por defecto solo
    /// Administradores y Remote Desktop Users pueden iniciar sesión; sin ese grupo, se da
    /// "Acceso de usuario" a la cuenta. Al quitarlo, si RDP-Tcp vuelve a ser igual que el
    /// predeterminado se borra su "Security" para dejarlo como estaba.
    /// </summary>
    static void SetWinStationAccess(SecurityIdentifier sid, bool grant)
    {
        using var root = Registry.LocalMachine.OpenSubKey(WinStationsKey)
            ?? throw new InvalidOperationException($"no existe HKLM\\{WinStationsKey}");
        using var rdpTcp = Registry.LocalMachine.OpenSubKey(RdpTcpKey, writable: true)
            ?? throw new InvalidOperationException($"no existe HKLM\\{RdpTcpKey}");

        var defaultBytes = root.GetValue("DefaultSecurity") as byte[];
        var currentBytes = rdpTcp.GetValue("Security") as byte[] ?? defaultBytes;
        if (currentBytes is null)
        {
            Logger.Warning("[IsolatedUser] RDP-Tcp no tiene permisos legibles (ni Security ni DefaultSecurity); no se tocan.");
            return;
        }

        var sd = new RawSecurityDescriptor(currentBytes, 0);
        var acl = sd.DiscretionaryAcl ?? new RawAcl(GenericAcl.AclRevision, 0);
        bool has = false;
        for (int i = acl.Count - 1; i >= 0; i--)
        {
            if (acl[i] is not CommonAce ace || ace.SecurityIdentifier != sid) continue;
            if (grant && ace.AceQualifier == AceQualifier.AccessAllowed && (ace.AccessMask & WinStationUserAccess) == WinStationUserAccess)
                has = true;
            else if (!grant)
                acl.RemoveAce(i);
        }
        if (grant && has) return;
        if (!grant && acl.Count == (sd.DiscretionaryAcl?.Count ?? 0)) return;   // no había nada suyo

        if (grant)
            acl.InsertAce(acl.Count, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed,
                                                   WinStationUserAccess, sid, false, null));
        sd.DiscretionaryAcl = acl;
        sd.SetFlags(sd.ControlFlags | ControlFlags.DiscretionaryAclPresent);

        var bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        if (!grant && defaultBytes is not null && bytes.AsSpan().SequenceEqual(defaultBytes))
            rdpTcp.DeleteValue("Security", throwOnMissingValue: false);
        else
            rdpTcp.SetValue("Security", bytes, RegistryValueKind.Binary);
    }

    static string GroupLabel(WellKnownSidType groupSid) => groupSid switch
    {
        WellKnownSidType.BuiltinUsersSid              => "'Users'",
        WellKnownSidType.BuiltinRemoteDesktopUsersSid => "'Remote Desktop Users'",
        _                                             => groupSid.ToString(),
    };

    static void HideFromLoginScreen(string username)
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(UserListKey, writable: true);
            key?.SetValue(username, 0, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            Logger.Warning($"[IsolatedUser] No se pudo ocultar '{username}' de la pantalla de login: {ex.Message}");
        }
    }

    static void UnhideFromLoginScreen(string username)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(UserListKey, writable: true);
            key?.DeleteValue(username, throwOnMissingValue: false);
        }
        catch { /* no crítico */ }
    }

    const string SteamMachineKey = @"SOFTWARE\WOW6432Node\Valve\Steam";

    /// <summary>
    /// Quita la regla Deny que una versión anterior ponía al usuario aislado sobre
    /// <see cref="SteamMachineKey"/>: sin poder leer esa clave su Steam no arranca.
    /// El aislamiento entre Steams lo hace ahora osms-steamhook.dll. Idempotente.
    /// </summary>
    static void RemoveLegacySteamDeny(string username) =>
        EditSteamKeyAcl(username, (security, rule) => security.RemoveAccessRuleSpecific(rule));

    static void EditSteamKeyAcl(string username, Action<RegistrySecurity, RegistryAccessRule> edit)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(SteamMachineKey,
                RegistryKeyPermissionCheck.ReadWriteSubTree,
                RegistryRights.ReadPermissions | RegistryRights.ChangePermissions);
            if (key is null) return;   // Steam no instalado

            var sid = ResolveLocalAccountSid(username) ?? throw new InvalidOperationException("Local account SID unavailable.");
            var rule = new RegistryAccessRule(sid, RegistryRights.QueryValues | RegistryRights.SetValue,
                InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny);

            var security = key.GetAccessControl();
            edit(security, rule);
            key.SetAccessControl(security);
        }
        catch (Exception ex)
        {
            Logger.Warning($"[IsolatedUser] No se pudo ajustar el acceso de '{username}' al registro de Steam: {ex.Message}");
        }
    }

    /// <summary>
    /// Contraseña aleatoria de 24 chars con las 4 clases garantizadas (cumple la
    /// política de complejidad por defecto de Windows). Sin caracteres ambiguos.
    /// </summary>
    static string GeneratePassword()
    {
        const string upper   = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string lower   = "abcdefghijkmnpqrstuvwxyz";
        const string digits  = "23456789";
        const string symbols = "!@#$%^*-_=+";
        const string all     = upper + lower + digits + symbols;

        var chars = new char[24];
        chars[0] = Pick(upper);
        chars[1] = Pick(lower);
        chars[2] = Pick(digits);
        chars[3] = Pick(symbols);
        for (int i = 4; i < chars.Length; i++)
            chars[i] = Pick(all);

        // Fisher-Yates con RNG criptográfico para no dejar las clases fijas al inicio
        for (int i = chars.Length - 1; i > 0; i--)
        {
            int j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }

        return new string(chars);

        static char Pick(string set) => set[RandomNumberGenerator.GetInt32(set.Length)];
    }
}
