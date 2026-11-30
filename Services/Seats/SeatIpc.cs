using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenStreamMS.Services.Seats;

/// <summary>Tipos de mensaje entre servicio, anfitrión (consola) y agentes (sesiones).</summary>
internal enum SeatMsg : byte
{
    Json        = 1,   // control: objeto JSON con "op"
    Frame       = 2,   // agente → anfitrión: [int índice][long qpc]
    Audio       = 3,   // agente → anfitrión: PCM en el formato anunciado
    Input       = 4,   // anfitrión → agente: SeatInputEvent
    CursorShape = 5,   // agente → anfitrión: [int tipo][int w][int h][int pitch][int hotX][int hotY][bytes]
    CursorPos   = 6,   // agente → anfitrión: [int x][int y][int visible][long qpc de lectura del ratón, 0 = sin marca]
}

/// <summary>Evento de entrada de un teclado o ratón físico (24 bytes).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct SeatInputEvent
{
    public const byte Mouse = 1, Keyboard = 2;

    public byte   Kind;
    public byte   Reserved;
    /// <summary>Ratón: botones RI_MOUSE_*. Teclado: flags RI_KEY_* (BREAK, E0, E1).</summary>
    public ushort Flags;
    /// <summary>Ratón: rueda (ya en unidades WHEEL_DELTA).</summary>
    public short  Data;
    /// <summary>Teclado: scancode (MakeCode).</summary>
    public ushort Code;
    public int    Dx;
    public int    Dy;
    /// <summary>QPC de cuando se leyó del aparato (servicio o consola); 0 = sin marca. Solo para medir latencia.</summary>
    public long   Qpc;

    public static readonly int Size = Marshal.SizeOf<SeatInputEvent>();
}

/// <summary>
/// Canal de mensajes sobre una tubería: <c>[int32 longitud][byte tipo][datos]</c>.
/// Las escrituras se serializan con un cerrojo; las lecturas, desde un solo hilo.
/// </summary>
internal sealed class SeatChannel(Stream stream) : IDisposable
{
    public const int MaxMessage = 64 * 1024 * 1024;
    private readonly object _write = new();
    private readonly byte[] _header = new byte[5];

    public Stream Stream => stream;

    public void Send(SeatMsg type, ReadOnlySpan<byte> payload)
    {
        Span<byte> hdr = stackalloc byte[5];
        BinaryPrimitives.WriteInt32LittleEndian(hdr, payload.Length);
        hdr[4] = (byte)type;
        lock (_write)
        {
            stream.Write(hdr);
            stream.Write(payload);
            stream.Flush();
        }
    }

    /// <summary>Igual que <see cref="Send"/> pero con un prefijo (p. ej. el id del puesto).</summary>
    public void Send(SeatMsg type, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> payload)
    {
        Span<byte> hdr = stackalloc byte[5];
        BinaryPrimitives.WriteInt32LittleEndian(hdr, prefix.Length + payload.Length);
        hdr[4] = (byte)type;
        lock (_write)
        {
            stream.Write(hdr);
            stream.Write(prefix);
            stream.Write(payload);
            stream.Flush();
        }
    }

    public void SendJson(JsonObject obj) => Send(SeatMsg.Json, JsonSerializer.SerializeToUtf8Bytes(obj));

    // Management messages have one nominal budget covering both lock contention
    // and the overlapped write. A partial packet cannot be retried on this stream.
    internal void SendControlJson(JsonObject obj, int timeoutMs = 5000)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(obj);
        if (payload.Length is <= 0 or > MaxHandshake || timeoutMs <= 0)
            throw new InvalidDataException("Invalid seat control message or deadline.");
        var packet = new byte[5 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet, payload.Length);
        packet[4] = (byte)SeatMsg.Json;
        payload.CopyTo(packet, 5);
        using var deadline = new CancellationTokenSource(timeoutMs);
        bool entered = false;
        try
        {
            entered = Monitor.TryEnter(_write, timeoutMs);
            if (!entered) throw new TimeoutException("Seat control writer is busy.");
            deadline.Token.ThrowIfCancellationRequested();
            stream.WriteAsync(packet.AsMemory(), deadline.Token).AsTask().GetAwaiter().GetResult();
            stream.FlushAsync(deadline.Token).GetAwaiter().GetResult();
            deadline.Token.ThrowIfCancellationRequested();
        }
        catch
        {
            // Closing the channel also interrupts a competing media writer.
            // Native cancellation/disposal may outlast the nominal deadline.
            try { stream.Dispose(); } catch { }
            throw;
        }
        finally { if (entered) Monitor.Exit(_write); }
    }

    internal static bool ControlHeader(SeatMsg type, int length) =>
        type == SeatMsg.Json && length is > 0 and <= MaxHandshake;


    /// <summary>Bloquea hasta el siguiente mensaje; null si la tubería se cerró.</summary>
    public (SeatMsg Type, byte[] Data)? Receive(Func<SeatMsg, int, bool>? allowHeader = null)
    {
        if (!ReadExactly(_header)) return null;
        int len = BinaryPrimitives.ReadInt32LittleEndian(_header);
        if (len < 0 || len > MaxMessage || (allowHeader is not null && !allowHeader((SeatMsg)_header[4], len)))
            throw new InvalidDataException("Invalid seat message type or length.");
        var data = new byte[len];
        if (len > 0 && !ReadExactly(data)) return null;
        return ((SeatMsg)_header[4], data);
    }

    // Startup messages are small control records, never frame payloads. Keep
    // the connection deadline active through the entire initial read.
    internal const int MaxHandshake = 16 * 1024;

    internal async Task<JsonObject> ReceiveHandshakeAsync(CancellationToken cancellationToken)
    {
        await stream.ReadExactlyAsync(_header.AsMemory(), cancellationToken);
        int len = BinaryPrimitives.ReadInt32LittleEndian(_header);
        if (_header[4] != (byte)SeatMsg.Json || len <= 0 || len > MaxHandshake)
            throw new InvalidDataException("Invalid seat handshake message.");
        var data = new byte[len];
        await stream.ReadExactlyAsync(data.AsMemory(), cancellationToken);
        return ParseJson(data);
    }

    private bool ReadExactly(byte[] buf)
    {
        try
        {
            stream.ReadExactly(buf);
            return true;
        }
        catch (EndOfStreamException) { return false; }
        catch (IOException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }

    public static JsonObject ParseJson(byte[] data) =>
        JsonNode.Parse(data) as JsonObject ?? throw new InvalidDataException("JSON no es un objeto");

    public void Dispose() => stream.Dispose();
}

internal static class SeatPipes
{
    /// <summary>
    /// Tubería del servicio para un proceso de puesto: solo SYSTEM y el usuario indicado
    /// pueden abrirla. El nombre es aleatorio y se pasa por línea de comandos.
    /// </summary>
    public static NamedPipeServerStream CreateServer(string name, SecurityIdentifier client)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!identity.IsSystem) throw new UnauthorizedAccessException("Seat pipe server requires LocalSystem.");
        // Specific client rights exclude FILE_APPEND_DATA/FILE_CREATE_PIPE_INSTANCE.
        string sddl = $"O:SYD:P(A;;GA;;;SY)(A;;0x0012008b;;;{client.Value})";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out IntPtr sd, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        SafePipeHandle handle;
        try
        {
            var attributes = new SECURITY_ATTRIBUTES { Length = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), Descriptor = sd };
            // Duplex, overlapped, first instance; reject remote clients.
            handle = CreateNamedPipeW($@"\\.\pipe\{name}", 0x40080003, 0x8, 1, 1 << 20, 1 << 20, 0, ref attributes);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error, "Cannot create trusted seat pipe.");
            }
        }
        finally { LocalFree(sd); }
        try { return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle); }
        catch { handle.Dispose(); throw; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int Length;
        public IntPtr Descriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool Inherit;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out IntPtr descriptor, out uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name, uint openMode, uint pipeMode, uint maxInstances,
        uint outBuffer, uint inBuffer, uint timeout, ref SECURITY_ATTRIBUTES attributes);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(SafePipeHandle handle, uint type, uint information,
        out IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr descriptor);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);

    internal static bool ClientInSession(NamedPipeServerStream server, uint expected) =>
        GetNamedPipeClientSessionId(server.SafePipeHandle, out uint actual) && actual == expected;

    internal static NamedPipeClientStream CreateClient(string name) => new(".", name,
        PipeAccessRights.ReadData | PipeAccessRights.WriteData | PipeAccessRights.ReadAttributes |
        PipeAccessRights.ReadExtendedAttributes | PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize,
        PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);

    public static string NewName(string kind) => $"OpenStreamMS.Seat.{kind}.{Guid.NewGuid():N}";

    /// <summary>
    /// Espera a que se conecte el proceso esperado. El nombre de la tubería no es secreto
    /// (cualquier usuario puede listar \\.\pipe\), así que otro usuario del equipo podría
    /// adelantarse: se mira el PID del cliente y, si no es el esperado, se le desconecta y se
    /// sigue esperando hasta que venza <paramref name="ct"/>. Devuelve el PID aceptado.
    /// </summary>
    public static int AcceptFrom(NamedPipeServerStream server, Func<int, bool> isExpected, string what, CancellationToken ct)
    {
        while (true)
        {
            server.WaitForConnectionAsync(ct).GetAwaiter().GetResult();
            int pid = OpenStreamMS.Core.Helpers.LocalCaller.PipeClientPid(server);
            if (pid > 0 && isExpected(pid)) return pid;

            Logger.Warning($"[Seats] Tubería del {what}: rechazado el proceso {pid}, no es el esperado.");
            server.Disconnect();
        }
    }

    /// <summary>
    /// Lado del cliente (anfitrión o agente). Asíncrona (overlapped) a la fuerza: con un handle
    /// síncrono Windows serializa la E/S, y una lectura bloqueada esperando entrada impediría
    /// escribir fotogramas/audio desde otro hilo (la imagen se congela y ambos lados se bloquean).
    /// </summary>
    public static SeatChannel Connect(string name, int timeoutMs = 15000)
    {
        var client = CreateClient(name);
        try
        {
            client.Connect(timeoutMs);
            RequireServiceServer(client);
            return new SeatChannel(client);
        }
        catch { client.Dispose(); throw; }
    }

    /// <summary>
    /// El otro extremo debe ser el servicio (sesión 0, donde no hay usuarios). Si otro usuario
    /// hubiera creado antes una tubería con ese nombre, podría mandar órdenes falsas al
    /// presentador de la consola (p. ej. qué teclados capturar) o al agente.
    /// </summary>
    public static void RequireServiceServer(NamedPipeClientStream client)
    {
        // Session zero alone is not a trust boundary. Read ownership from the
        // connected kernel object, before sending any data or accepting commands.
        uint result = GetSecurityInfo(client.SafePipeHandle, 1 /* SE_FILE_OBJECT */, 1 /* OWNER_SECURITY_INFORMATION */,
            out IntPtr owner, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out IntPtr descriptor);
        try
        {
            if (result != 0 || owner == IntPtr.Zero ||
                !new SecurityIdentifier(owner).IsWellKnown(WellKnownSidType.LocalSystemSid) ||
                OpenStreamMS.Core.Helpers.LocalCaller.PipeServerSession(client) != 0)
                throw new UnauthorizedAccessException("Seat pipe is not owned by LocalSystem in session zero.");
        }
        finally { if (descriptor != IntPtr.Zero) LocalFree(descriptor); }
    }

    public static byte[] GuidBytes(Guid id) => id.ToByteArray();
}
