using OpenStreamMS.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using System.Text;

namespace OpenStreamMS.Core.Helpers
{
    public class ProcessInSession
    {
        [DllImport("wtsapi32.dll", SetLastError = true)]
        static extern bool WTSQueryUserToken(uint sessionId, out IntPtr Token);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool LookupPrivilegeValue(string? lpSystemName, string lpName, out LUID lpLuid);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool AdjustTokenPrivileges(IntPtr TokenHandle, bool DisableAllPrivileges,
            ref TOKEN_PRIVILEGES NewState, uint BufferLength, IntPtr PreviousState, IntPtr ReturnLength);

        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool CreateProcessAsUser(
            IntPtr hToken,
            string? lpApplicationName,
            string? lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("userenv.dll", SetLastError = true)]
        static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool bInherit);

        [DllImport("userenv.dll", SetLastError = true)]
        static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetExitCodeProcess(IntPtr hProcess, out uint exitCode);

        /// <summary>Con <c>waitForExit</c>: código de salida del proceso, o null si no terminó a tiempo.</summary>
        public uint? ExitCode { get; private set; }

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool DuplicateTokenEx(IntPtr existing, uint access, IntPtr attributes, int impersonationLevel,
                                            int tokenType, out IntPtr newToken);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool SetTokenInformation(IntPtr token, int infoClass, ref uint info, int length);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass,
                                               out TOKEN_STATISTICS info, uint length, out uint returnLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass,
                                               IntPtr info, uint length, out uint returnLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass,
                                               out uint info, uint length, out uint returnLength);

        const uint MAXIMUM_ALLOWED       = 0x02000000;
        const int  SecurityImpersonation = 2, TokenPrimary = 1, TokenSessionId = 12;

        const uint WAIT_TIMEOUT               = 0x00000102;
        const uint CREATE_NO_WINDOW           = 0x08000000;
        const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
        public const uint ABOVE_NORMAL_PRIORITY_CLASS = 0x00008000;
        const int  STARTF_USESHOWWINDOW       = 0x00000001;
        const short SW_HIDE                   = 0;
        const uint TOKEN_ADJUST_PRIVILEGES    = 0x0020;
        const uint TOKEN_QUERY                = 0x0008;
        const uint SE_PRIVILEGE_ENABLED       = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        struct TOKEN_STATISTICS
        {
            public LUID TokenId, AuthenticationId;
            public long ExpirationTime;
            public int TokenType, ImpersonationLevel;
            public uint DynamicCharged, DynamicAvailable, GroupCount, PrivilegeCount;
            public LUID ModifiedId;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct LUID_AND_ATTRIBUTES { public LUID Luid; public uint Attributes; }

        [StructLayout(LayoutKind.Sequential)]
        struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID_AND_ATTRIBUTES Privileges;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct STARTUPINFO
        {
            public int cb;
            public string? lpReserved;
            public string? lpDesktop;
            public string? lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        static void EnablePrivilege(string name)
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out IntPtr hToken))
                return;
            try
            {
                if (!LookupPrivilegeValue(null, name, out LUID luid)) return;
                var tp = new TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Privileges     = new LUID_AND_ATTRIBUTES { Luid = luid, Attributes = SE_PRIVILEGE_ENABLED }
                };
                AdjustTokenPrivileges(hToken, false, ref tp, (uint)Marshal.SizeOf(tp), IntPtr.Zero, IntPtr.Zero);
            }
            finally { CloseHandle(hToken); }
        }

        /// <summary>
        /// Lanza <paramref name="exe"/> en la sesión indicada y devuelve el PID del proceso creado.
        /// Si <paramref name="arguments"/> no es null, se pasa como línea de comandos (formato Win32:
        /// ya quoteado por el llamador). Si <paramref name="envOverrides"/> no es null, sobreescribe
        /// esas variables de entorno en el bloque del usuario antes de crear el proceso.
        /// </summary>
        public int LaunchInSession(uint sessionId, string exe,
                                   string? arguments = null,
                                   Dictionary<string, string>? envOverrides = null,
                                   bool waitForExit = false,
                                   uint waitTimeoutMs = 30_000,
                                   uint priorityClass = 0,
                                   bool asSystem = false,
                                   bool visible = false,
                                   SecurityIdentifier? expectedAccountSid = null,
                                   ulong? expectedLogonId = null,
                                   Action<SafeProcessHandle>? retainProcessHandle = null)
        {
            if ((expectedAccountSid is not null) != expectedLogonId.HasValue ||
                (asSystem && expectedAccountSid is not null))
                throw new ArgumentException("A bound user launch requires both account SID and logon ID.");
            EnablePrivilege("SeTcbPrivilege");
            EnablePrivilege("SeAssignPrimaryTokenPrivilege");
            EnablePrivilege("SeIncreaseQuotaPrivilege");

            using var tokenHandle = new SafeAccessTokenHandle(asSystem ? SystemTokenForSession(sessionId) : UserToken(sessionId));
            IntPtr token = tokenHandle.DangerousGetHandle();
            if (expectedAccountSid is not null &&
                (!MatchesLogonId(GetTokenLogonId(tokenHandle, expectedAccountSid), expectedLogonId) ||
                 !TokenBelongsToSession(tokenHandle, sessionId)))
                throw new InvalidOperationException("The launch token does not belong to the expected Windows logon.");

            IntPtr envBlock     = IntPtr.Zero;
            bool   customBlock  = false;
            try
            {
                if (!CreateEnvironmentBlock(out envBlock, token, false))
                {
                    envBlock = IntPtr.Zero;
                    Logger.Warning($"[ProcessInSession] CreateEnvironmentBlock falló (error {Marshal.GetLastWin32Error()}), usando entorno vacío");
                }

                if (envOverrides is { Count: > 0 } && envBlock != IntPtr.Zero)
                {
                    var vars = ParseEnvBlock(envBlock);
                    DestroyEnvironmentBlock(envBlock);
                    envBlock = IntPtr.Zero;
                    foreach (var (k, v) in envOverrides)
                        vars[k] = v;
                    envBlock    = BuildEnvBlock(vars);
                    customBlock = true;
                }

                var si = new STARTUPINFO
                {
                    cb          = Marshal.SizeOf<STARTUPINFO>(),
                    lpDesktop   = "winsta0\\default",
                    // visible: sin STARTF_USESHOWWINDOW el programa abre sus ventanas como siempre.
                    dwFlags     = visible ? 0 : STARTF_USESHOWWINDOW,
                    wShowWindow = SW_HIDE
                };

                uint flags = (visible ? 0 : CREATE_NO_WINDOW) | priorityClass;
                if (envBlock != IntPtr.Zero)
                    flags |= CREATE_UNICODE_ENVIRONMENT;

                // GetDirectoryName devuelve "" (NO null) para nombres sin ruta como
                // "powershell.exe", y CreateProcessAsUser con workDir vacío falla con
                // ERROR_INVALID_NAME (123). Tratamos vacío y null igual.
                var dir = Path.GetDirectoryName(exe);
                string workDir = string.IsNullOrEmpty(dir) ? Environment.SystemDirectory : dir;

                // CreateProcessAsUserW puede modificar lpCommandLine in-place, así que nunca pasamos
                // una literal. Construimos "<exe quoted> <args>" o null si no hay args.
                string? cmdLine = arguments is null
                    ? null
                    : $"\"{exe}\" {arguments}";

                if (!CreateProcessAsUser(
                        token, exe, cmdLine,
                        IntPtr.Zero, IntPtr.Zero, false,
                        flags, envBlock, workDir,
                        ref si, out PROCESS_INFORMATION pi))
                    throw new Exception($"CreateProcessAsUser falló para '{exe}': error {Marshal.GetLastWin32Error()}");

                CloseHandle(pi.hThread);
                SafeProcessHandle? processHandle = new SafeProcessHandle(pi.hProcess, ownsHandle: true);
                try
                {
                    if (waitForExit)
                    {
                        var result = WaitForSingleObject(pi.hProcess, waitTimeoutMs);
                        if (result == WAIT_TIMEOUT)
                            Logger.Warning($"[ProcessInSession] WaitForSingleObject timeout ({waitTimeoutMs}ms) para '{exe}'");
                        else if (GetExitCodeProcess(pi.hProcess, out uint code))
                            ExitCode = code;
                    }

                    // Transfer ownership only to an explicit caller. The creation handle
                    // identifies the exact process, even after Windows recycles its PID.
                    if (retainProcessHandle is not null)
                    {
                        retainProcessHandle(processHandle);
                        processHandle = null;
                    }
                }
                finally { processHandle?.Dispose(); }
                return pi.dwProcessId;
            }
            finally
            {
                if (envBlock != IntPtr.Zero)
                {
                    if (customBlock) Marshal.FreeHGlobal(envBlock);
                    else             DestroyEnvironmentBlock(envBlock);
                }
            }
        }

        internal static void RunAsSessionUser(uint sessionId, Action action)
        {
            EnablePrivilege("SeTcbPrivilege");
            using var token = new SafeAccessTokenHandle(UserToken(sessionId));
            WindowsIdentity.RunImpersonated(token, action);
        }

        // The exact token used for environment discovery and the callback must
        // match the retained logon. Never perform user-directed filesystem work as SYSTEM.
        internal static T RunAsBoundSessionUser<T>(RdpSessionCreator.RdpLogonBinding binding,
                                                    Func<Dictionary<string, string>, T> action)
        {
            RdpSessionCreator.RequireBoundLogon(binding, binding.SessionId);
            EnablePrivilege("SeTcbPrivilege");
            using var token = new SafeAccessTokenHandle(UserToken(binding.SessionId));
            if (!MatchesBoundToken(token, binding))
                throw new InvalidOperationException("The profile operation token does not match the original logon.");
            if (!CreateEnvironmentBlock(out IntPtr envBlock, token.DangerousGetHandle(), false))
                throw new InvalidOperationException("Could not obtain the bound logon environment.");
            Dictionary<string, string> env;
            try { env = ParseEnvBlock(envBlock); }
            finally { DestroyEnvironmentBlock(envBlock); }
            return WindowsIdentity.RunImpersonated(token, () => action(env));
        }

        // The authentication LUID identifies the actual logon, not just the user or
        // the reusable numeric WTS session ID. Read it from the same token as its SID.
        internal static ulong? GetSessionLogonId(uint sessionId, SecurityIdentifier expected)
        {
            if (sessionId == 0) return null;
            EnablePrivilege("SeTcbPrivilege");
            if (!WTSQueryUserToken(sessionId, out IntPtr raw)) return null;
            using var token = new SafeAccessTokenHandle(raw);
            return GetTokenLogonId(token, expected);
        }

        // Read the SID and authentication ID from the token actually used for the operation.
        internal static ulong? GetTokenLogonId(SafeAccessTokenHandle token, SecurityIdentifier expected)
        {
            try
            {
                using var identity = new WindowsIdentity(token.DangerousGetHandle());
                if (identity.User is not { } sid || !sid.Equals(expected) ||
                    !GetTokenInformation(token, 10 /* TokenStatistics */, out TOKEN_STATISTICS stats,
                        (uint)Marshal.SizeOf<TOKEN_STATISTICS>(), out _)) return null;
                return ((ulong)(uint)stats.AuthenticationId.HighPart << 32) | stats.AuthenticationId.LowPart;
            }
            catch (SystemException)
            {
                return null;
            }
        }

        // Query the enabled logon SID on the same token whose account and LUID
        // match the retained session binding. Never substitute an account SID.
        internal static (uint High, uint Low) GetCaptureLogonSid(RdpSessionCreator.RdpLogonBinding binding)
        {
            RdpSessionCreator.RequireBoundLogon(binding, binding.SessionId);
            EnablePrivilege("SeTcbPrivilege");
            using var token = new SafeAccessTokenHandle(UserToken(binding.SessionId));
            if (GetTokenLogonId(token, binding.AccountSid) != binding.LogonId ||
                !GetTokenInformation(token, TokenSessionId, out uint session, sizeof(uint), out _) || session != binding.SessionId)
                throw new InvalidOperationException("Capture token logon changed.");
            const int TokenLogonSid = 28;
            if (GetTokenInformation(token, TokenLogonSid, IntPtr.Zero, 0, out uint size) ||
                Marshal.GetLastWin32Error() != 122 || size < (uint)(2 * IntPtr.Size + sizeof(uint)) || size > 65536)
                throw new InvalidOperationException("Capture token logon SID is unavailable.");
            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (!GetTokenInformation(token, TokenLogonSid, buffer, size, out _) || Marshal.ReadInt32(buffer) != 1)
                    throw new InvalidOperationException("Capture token has no unique logon SID.");
                int offset = IntPtr.Size; // TOKEN_GROUPS.Groups alignment
                IntPtr sid = Marshal.ReadIntPtr(buffer, offset);
                uint attributes = unchecked((uint)Marshal.ReadInt32(buffer, offset + IntPtr.Size));
                if (sid == IntPtr.Zero || (attributes & 0xC0000000u) != 0xC0000000u ||
                    (attributes & 4) == 0 || (attributes & 0x10) != 0)
                    throw new InvalidOperationException("Capture token logon SID is not enabled.");
                var parts = new SecurityIdentifier(sid).Value.Split('-');
                if (parts.Length != 6 || string.Join("-", parts, 0, 4) != "S-1-5-5" ||
                    !uint.TryParse(parts[4], out uint high) || !uint.TryParse(parts[5], out uint low) || (high == 0 && low == 0))
                    throw new InvalidOperationException("Capture token logon SID is invalid.");
                RdpSessionCreator.RequireBoundLogon(binding, binding.SessionId);
                return (high, low);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        internal static bool TokenBelongsToSession(SafeAccessTokenHandle token, uint sessionId) =>
            GetTokenInformation(token, TokenSessionId, out uint actual, sizeof(uint), out _) && actual == sessionId;

        internal static bool MatchesBoundToken(SafeAccessTokenHandle token, RdpSessionCreator.RdpLogonBinding binding) =>
            binding.SessionId != 0 && binding.LogonId != 0 && TokenBelongsToSession(token, binding.SessionId) &&
            GetTokenLogonId(token, binding.AccountSid) == binding.LogonId;

        internal static bool HasSessionUserSid(uint sessionId, SecurityIdentifier expected, ulong? expectedLogonId = null) =>
            MatchesLogonId(GetSessionLogonId(sessionId, expected), expectedLogonId);

        internal static bool MatchesLogonId(ulong? actual, ulong? expected) =>
            actual.HasValue && (!expected.HasValue || actual.Value == expected.Value);

        static IntPtr UserToken(uint sessionId) =>
            WTSQueryUserToken(sessionId, out IntPtr token)
                ? token
                : throw new Exception($"WTSQueryUserToken falló para sesión {sessionId}: error {Marshal.GetLastWin32Error()}");

        /// <summary>
        /// Token de SYSTEM (el del servicio) trasladado a otra sesión: el proceso corre como SYSTEM
        /// dentro de ella, como las herramientas de escritorio remoto, y puede pasar al escritorio
        /// seguro (pantalla de bloqueo, UAC) para capturarlo e inyectarle entrada.
        /// </summary>
        static IntPtr SystemTokenForSession(uint sessionId)
        {
            if (!OpenProcessToken(GetCurrentProcess(), MAXIMUM_ALLOWED, out IntPtr own))
                throw new Exception($"OpenProcessToken falló: error {Marshal.GetLastWin32Error()}");
            try
            {
                if (!DuplicateTokenEx(own, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out IntPtr dup))
                    throw new Exception($"DuplicateTokenEx falló: error {Marshal.GetLastWin32Error()}");
                uint sid = sessionId;
                if (!SetTokenInformation(dup, TokenSessionId, ref sid, sizeof(uint)))
                {
                    int err = Marshal.GetLastWin32Error();
                    CloseHandle(dup);
                    throw new Exception($"SetTokenInformation(TokenSessionId) falló: error {err}");
                }
                return dup;
            }
            finally { CloseHandle(own); }
        }

        /// <summary>
        /// Devuelve un diccionario con las variables de entorno del usuario de la sesión indicada.
        /// </summary>
        public Dictionary<string, string> GetSessionEnvVars(uint sessionId)
        {
            EnablePrivilege("SeTcbPrivilege");
            if (!WTSQueryUserToken(sessionId, out IntPtr token))
                return new();
            try
            {
                if (!CreateEnvironmentBlock(out IntPtr envBlock, token, false))
                    return new();
                try   { return ParseEnvBlock(envBlock); }
                finally { DestroyEnvironmentBlock(envBlock); }
            }
            finally { CloseHandle(token); }
        }

        // ── Env block helpers ─────────────────────────────────────────────────

        static Dictionary<string, string> ParseEnvBlock(IntPtr block)
        {
            var vars   = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int offset = 0;
            while (true)
            {
                var entry = Marshal.PtrToStringUni(IntPtr.Add(block, offset * 2));
                if (string.IsNullOrEmpty(entry)) break;
                var eq = entry.IndexOf('=');
                if (eq > 0) vars[entry[..eq]] = entry[(eq + 1)..];
                offset += entry.Length + 1;
            }
            return vars;
        }

        static IntPtr BuildEnvBlock(Dictionary<string, string> vars)
        {
            var sb = new StringBuilder();
            foreach (var (k, v) in vars.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
                sb.Append(k).Append('=').Append(v).Append('\0');
            sb.Append('\0');

            string  s     = sb.ToString();
            IntPtr  block = Marshal.AllocHGlobal(s.Length * 2);
            for (int i = 0; i < s.Length; i++)
                Marshal.WriteInt16(block, i * 2, s[i]);
            return block;
        }
    }
}
