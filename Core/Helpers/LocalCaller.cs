using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace OpenStreamMS.Core.Helpers
{
    /// <summary>
    /// Identifica el proceso local al otro lado de una conexión (TCP de loopback o tubería) y su
    /// sesión de Windows. En este equipo conviven la consola, las sesiones de streaming y los
    /// puestos, cada una con un usuario distinto: "viene de este PC" no basta para confiar.
    /// </summary>
    public static class LocalCaller
    {
        [DllImport("kernel32.dll")]
        static extern uint WTSGetActiveConsoleSessionId();

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetNamedPipeClientProcessId(SafeHandle pipe, out uint clientProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetNamedPipeServerProcessId(SafeHandle pipe, out uint serverProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetNamedPipeServerSessionId(SafeHandle pipe, out uint serverSessionId);

        [DllImport("iphlpapi.dll", SetLastError = true)]
        static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort,
                                               int af, int tableClass, uint reserved);

        const int AF_INET  = 2;
        const int AF_INET6 = 23;
        const int TCP_TABLE_OWNER_PID_CONNECTIONS = 4;
        const uint ERROR_INSUFFICIENT_BUFFER = 122;
        const int MaximumTcpTableBytes = 16 * 1024 * 1024;

        /// <summary>Sesión de un proceso, o null si ya no existe.</summary>
        public static uint? SessionOf(int pid) =>
            pid > 0 && ProcessIdToSessionId((uint)pid, out var sid) ? sid : null;

        /// <summary>true si el proceso corre en la sesión de la consola física.</summary>
        public static bool IsInConsoleSession(int pid)
        {
            var console = WTSGetActiveConsoleSessionId();
            return console != 0xFFFFFFFF && SessionOf(pid) == console;
        }

        public static int PipeClientPid(NamedPipeServerStream pipe) =>
            GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) ? (int)pid : 0;

        public static int PipeServerPid(NamedPipeClientStream pipe) =>
            GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) ? (int)pid : 0;

        /// <summary>
        /// Sesión del servidor de la tubería. Un usuario normal no puede abrir el proceso del
        /// servicio (SYSTEM) para preguntarle la sesión, pero la tubería sí la dice.
        /// </summary>
        public static uint? PipeServerSession(NamedPipeClientStream pipe) =>
            GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var sid) ? sid : null;

        /// <summary>
        /// PID del proceso local que abrió la conexión TCP <paramref name="remote"/> → <paramref name="local"/>
        /// (vistas desde el servidor). 0 si no es de loopback o no aparece en la tabla.
        /// </summary>
        public static int TcpClientPid(IPAddress? remote, int remotePort, IPAddress? local, int localPort)
        {
            if (remote is null || local is null || remotePort is < 1 or > 65535 || localPort is < 1 or > 65535)
                return 0;
            if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
            if (local.IsIPv4MappedToIPv6) local = local.MapToIPv4();
            if (!IPAddress.IsLoopback(remote) || !IPAddress.IsLoopback(local) || remote.AddressFamily != local.AddressFamily)
                return 0;

            // The client row reverses both endpoints as seen by the HTTP server.
            bool ipv4 = remote.AddressFamily == AddressFamily.InterNetwork;
            var clientAddress = remote.GetAddressBytes();
            var serverAddress = local.GetAddressBytes();
            var observed = new byte[clientAddress.Length];
            return ipv4
                ? FindOwner(AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS, 24, 20, row =>
                    Port(row + 8) == remotePort && Port(row + 16) == localPort &&
                    AddressMatches(row + 4, clientAddress, observed) && AddressMatches(row + 12, serverAddress, observed))
                : FindOwner(AF_INET6, TCP_TABLE_OWNER_PID_CONNECTIONS, 56, 52, row =>
                    Port(row + 20) == remotePort && Port(row + 44) == localPort &&
                    AddressMatches(row, clientAddress, observed) && AddressMatches(row + 24, serverAddress, observed));
        }

        /// <summary>
        /// Reads a bounded snapshot of the Windows TCP owner table.
        /// </summary>
        static int FindOwner(int af, int tableClass, int rowSize, int pidAt, Predicate<IntPtr> matches)
        {
            int size = 0;
            if (GetExtendedTcpTable(IntPtr.Zero, ref size, false, af, tableClass, 0) != ERROR_INSUFFICIENT_BUFFER)
                return 0;
            for (int attempt = 0; attempt < 3 && size is >= 4 and <= MaximumTcpTableBytes; attempt++)
            {
                int allocated = size;
                var buf = Marshal.AllocHGlobal(allocated);
                try
                {
                    uint rc = GetExtendedTcpTable(buf, ref size, false, af, tableClass, 0);
                    if (rc == ERROR_INSUFFICIENT_BUFFER) continue;
                    if (rc != 0) return 0;

                    int rows = Marshal.ReadInt32(buf);
                    if (rows < 0 || rows > (allocated - 4) / rowSize) return 0;
                    for (int i = 0; i < rows; i++)
                    {
                        var row = buf + 4 + i * rowSize;
                        if (matches(row))
                            return Marshal.ReadInt32(row + pidAt);
                    }
                    return 0;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            return 0;
        }

        static int Port(IntPtr p) => (Marshal.ReadByte(p) << 8) | Marshal.ReadByte(p + 1);

        static bool AddressMatches(IntPtr p, byte[] expected, byte[] observed)
        {
            Marshal.Copy(p, observed, 0, observed.Length);
            return observed.AsSpan().SequenceEqual(expected);
        }
    }
}
