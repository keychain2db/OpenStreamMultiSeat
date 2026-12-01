using OpenStreamMS.Core.Helpers;
using OpenStreamMS.Services.Gamepad;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;


namespace OpenStreamMS.Services.Seats;

/// <summary>
/// Separación total de los ratones y teclados de un puesto, solo con drivers de Microsoft:
/// mientras el puesto está encendido, el dispositivo USB (o su interfaz, si es compuesto) pasa
/// del driver HID al genérico WinUSB (<c>winusb.inf</c>, incluido en Windows). Windows deja de
/// verlo como ratón/teclado, así que no mueve el cursor de la consola ni teclea en ella, y el
/// servicio lee sus informes USB directamente (<see cref="UsbHidReader"/>). Al apagar el puesto
/// vuelve a su driver (<c>input.inf</c>).
///
/// Cada cambio se anota en disco antes de hacerse, con la clase y el driver que tenía el
/// dispositivo: si el servicio se cae o se apaga el PC con un puesto encendido,
/// <see cref="RestoreAll"/> lo deshace en el siguiente arranque, y <see cref="WatchArrivals"/>
/// lo deshace en cuanto vuelva a conectarse uno que estaba desenchufado entonces.
/// </summary>
internal static class UsbCapture
{
    private static readonly string JournalPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenStreamMS", "usb-capture.json");
    private static readonly object _journalLock = new();

    /// <summary>Un nodo pasado a WinUSB y lo que tenía antes (null si no se pudo saber).</summary>
    internal sealed record CaptureRecord(string Id, string? ClassGuid = null, string? Inf = null,
        InterfaceRegistration? Registration = null);

    // A missing Registration denotes a pre-existing record whose original
    // registry value was never captured. A present record with null Original
    // instead means that the value was confirmed absent before capture.
    internal sealed record InterfaceRegistration(string[]? Original)
    {
        internal string[] Applied()
        {
            Validate(Original);
            var values = Original ?? [];
            return values.Any(v => Guid.Parse(v) == InterfaceGuid)
                ? values.ToArray() : [.. values, InterfaceGuid.ToString("B")];
        }

        internal static void Validate(string[]? values)
        {
            if (values is not null && (values.Length > 32 ||
                values.Any(v => v is null || v.Length > 38 || !Guid.TryParse(v, out var guid) || guid == Guid.Empty)))
                throw new InvalidDataException("Unsupported USB interface GUID registration.");
        }

        internal static bool Same(string[]? left, string[]? right) => left is null || right is null
            ? left == right : left.SequenceEqual(right, StringComparer.Ordinal);

        internal void RequireRecordedState(string[]? actual)
        {
            Validate(actual);
            if (!Same(actual, Original) && !Same(actual, Applied()))
                throw new InvalidOperationException("USB interface registration changed outside OpenStreamMS; retaining rollback evidence.");
        }
    }

    /// <summary>Nodos capturados por un puesto encendido en esta ejecución: no se restauran al llegar.</summary>
    private static readonly Dictionary<string, Guid> _active = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Copia en memoria de los ids anotados, para el aviso de llegada (tiene que ser rápido).</summary>
    private static HashSet<string> _journalIds = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> _restoring = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>GUID de interfaz propio que se le da a WinUSB para poder abrir el dispositivo.</summary>
    public static readonly Guid InterfaceGuid = new("6b1e3c4a-3f2b-4d77-9c41-0a1b2c3d4e5f");

    private const string MouseClass    = "{4d36e96f-e325-11ce-bfc1-08002be10318}";
    private const string KeyboardClass = "{4d36e96b-e325-11ce-bfc1-08002be10318}";
    private const string UsbDeviceClass = "{88BAE032-5A81-49f0-BC3D-A4FF138216D6}";

    /// <summary>
    /// Nodos USB a pasar a WinUSB para el dispositivo de ese puerto: el propio dispositivo, o
    /// las interfaces (<c>&amp;MI_xx</c>) de un compuesto que tienen un ratón o teclado debajo.
    /// Así una interfaz de un teclado gaming que no es de entrada (RGB, audio…) no se toca.
    /// </summary>
    public static List<string> FindTargets(string usbPort)
    {
        var device = GamepadSessionIsolation.Cm.DeviceIds("USB")
            .FirstOrDefault(id => !id.Contains("&MI_", StringComparison.OrdinalIgnoreCase)
                               && string.Equals(DeviceTopology.UsbPortOf(id), usbPort, StringComparison.OrdinalIgnoreCase));
        if (device is null) return [];

        var children = GamepadSessionIsolation.Cm.Children(device);
        var interfaces = children.Where(c => c.Contains("&MI_", StringComparison.OrdinalIgnoreCase)).ToList();
        var candidates = interfaces.Count > 0 ? interfaces : [device];
        return candidates.Where(HasInputCollection).ToList();
    }

    private static bool HasInputCollection(string node) =>
        GamepadSessionIsolation.Cm.Children(node).Any(c =>
            GamepadSessionIsolation.Cm.ClassGuidOf(c) is { } g &&
            (g.Equals(MouseClass, StringComparison.OrdinalIgnoreCase) || g.Equals(KeyboardClass, StringComparison.OrdinalIgnoreCase)));

    /// <summary>El nodo está en WinUSB por un puesto o un mando asignado en esta ejecución.</summary>
    public static bool IsCaptured(string instanceId)
    {
        lock (_journalLock) return _active.ContainsKey(instanceId);
    }

    /// <summary>Pasa el nodo a WinUSB. Devuelve false si no se pudo (el puesto sigue con Raw Input).</summary>
    public static bool Capture(string instanceId, Guid owner)
    {
        if (owner == Guid.Empty) throw new ArgumentException("Capture requires a lifecycle owner.", nameof(owner));
        lock (DeviceRollbackJournal.MutationGate)
        {
            // Only the original lifecycle may reuse its capture; never adopt a
            // device owned by another reader or reinstall beneath it.
            lock (_journalLock)
                if (_active.TryGetValue(instanceId, out var currentOwner)) return currentOwner == owner;
            return CaptureCore(instanceId, owner);
        }
    }

    private static bool CaptureCore(string instanceId, Guid owner)
    {
        // Lo que tenía antes, para devolvérselo al apagar. Si ya estaba anotado (quedó capturado
        // de una ejecución anterior) se conserva esa anotación: ahora mismo tendría WinUSB.
        string? cls;
        InterfaceRegistration registration;
        try
        {
            DeviceRollbackJournal.RequireNoLegacy(JournalPath);
            if (!DeviceRollbackJournal.ValidDeviceId(instanceId) || !instanceId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Only valid USB device instance IDs may be captured.");
            var existing = ReadJournal().FirstOrDefault(r => r.Id.Equals(instanceId, StringComparison.OrdinalIgnoreCase));
            var (actualClass, actualInf) = OriginalDriver(instanceId);
            var actualRegistration = ReadInterfaceGuids(instanceId);
            if (existing is null)
            {
                if (!Guid.TryParse(actualClass, out _) || !ValidInf(actualInf) || string.Equals(actualInf, "winusb.inf", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Cannot establish the original USB driver; refusing capture.");
                registration = new InterfaceRegistration(actualRegistration);
                InterfaceRegistration.Validate(registration.Applied());
                Journal(add: new CaptureRecord(instanceId, actualClass, actualInf, registration));
                cls = actualClass;
            }
            else
            {
                registration = existing.Registration ?? throw new InvalidOperationException(
                    "Original USB interface registration is unknown; review the earlier rollback record.");
                registration.RequireRecordedState(actualRegistration);
                if (!(string.Equals(actualInf, existing.Inf, StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(actualClass, existing.ClassGuid, StringComparison.OrdinalIgnoreCase)) &&
                    !(string.Equals(actualInf, "winusb.inf", StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(actualClass, UsbDeviceClass, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("USB driver changed outside OpenStreamMS.");
                cls = existing.ClassGuid;
            }
        }
        catch (Exception ex) { Logger.Warning($"[SeatUsb] Capture refused: {ex.Message}"); return false; }
        // Activo antes de instalar: el cambio de driver dispara el aviso de llegada, y
        // WatchArrivals no debe tomarlo por uno que quedó capturado y devolverlo.
        lock (_journalLock) _active.Add(instanceId, owner);
        try
        {
            // WinUSB lee DeviceInterfaceGUIDs al arrancar: sin él no expone interfaz que abrir.
            SetInterfaceGuids(instanceId, registration, restore: false);

            if (Setup.Install(instanceId, winUsb: true, rollbackClass: cls))
            {
                // Windows aplazó el cambio de driver: alguien tiene el nodo abierto (Steam con un
                // mando). Desconectar y reconectar el puerto lo aplica ya y cierra esos handles.
                bool cycled = GamepadSessionIsolation.UsbPort.Cycle(instanceId, out var detail);
                Logger.Log($"[SeatUsb] {instanceId}: el cambio a WinUSB quedó pendiente (lo tenía abierto otro proceso); " +
                           (cycled ? $"se ha reconectado su puerto USB ({detail})." : $"no se pudo reconectar el puerto ({detail})."));
                if (!cycled) throw new InvalidOperationException("WinUSB installation requires restart; retaining rollback evidence.");
            }
            var (installedClass, installedInf) = OriginalDriver(instanceId);
            if (!string.Equals(installedClass, UsbDeviceClass, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(installedInf, "winusb.inf", StringComparison.OrdinalIgnoreCase) ||
                !InterfaceRegistration.Same(ReadInterfaceGuids(instanceId), registration.Applied()))
                throw new InvalidOperationException("WinUSB driver or interface registration is not confirmed.");
            return true;
        }
        catch (Exception ex)
        {
            lock (_journalLock) _active.Remove(instanceId);
            Logger.Warning($"[SeatUsb] No se pudo pasar {instanceId} a WinUSB: {ex.Message}");
            // Retain the protected rollback record: a failed native operation may have changed the device.
            return false;
        }
    }

    /// <summary>
    /// Restores only the recorded driver. If the original is unavailable, retain the rollback record.
    /// </summary>
    public static bool Release(string instanceId, Guid owner)
    {
        lock (DeviceRollbackJournal.MutationGate)
        {
            lock (_journalLock)
                if (!_active.TryGetValue(instanceId, out var currentOwner) || currentOwner != owner) return false;
            return ReleaseCore(instanceId);
        }
    }

    private static bool ReleaseCore(string instanceId)
    {
        bool ok = false;
        try
        {
            var record = ReadJournal().FirstOrDefault(r => r.Id.Equals(instanceId, StringComparison.OrdinalIgnoreCase));
            if (record is null) return false;
            var registration = record.Registration ?? throw new InvalidOperationException(
                "Original USB interface registration is unknown; manual rollback review required.");
            registration.RequireRecordedState(ReadInterfaceGuids(instanceId));
            var (actualClass, actualInf) = OriginalDriver(instanceId);
            if (string.Equals(actualInf, "winusb.inf", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(actualClass, UsbDeviceClass, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Unexpected WinUSB device class; retaining rollback evidence.");
                if (Setup.Install(instanceId, winUsb: false, preferInf: record.Inf))
                    throw new InvalidOperationException("USB restoration requires reboot; retaining rollback evidence.");
                (actualClass, actualInf) = OriginalDriver(instanceId);
            }
            if (!string.Equals(actualInf, record.Inf, StringComparison.OrdinalIgnoreCase) ||
                     !string.Equals(actualClass, record.ClassGuid, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("USB driver no longer matches the recorded change; retaining rollback evidence.");
            SetInterfaceGuids(instanceId, registration, restore: true);
            Journal(remove: instanceId);
            ok = true;
        }
        catch (Exception ex) { Logger.Warning($"[SeatUsb] No se pudo restaurar el driver de {instanceId}: {ex.Message}"); }
        finally { lock (_journalLock) _active.Remove(instanceId); }
        // Si falla queda anotado y se reintenta al volver a conectarse o en el próximo arranque.
        return ok;
    }

    /// <summary>Restaura lo que quedara capturado de una ejecución anterior (caída, apagado brusco).</summary>
    public static void RestoreAll()
    {
        lock (DeviceRollbackJournal.MutationGate) RestoreInactive();
    }

    private static void RestoreInactive()
    {
        var pending = new List<string>();
        foreach (var r in ReadJournal())
        {
            if (IsCaptured(r.Id)) continue;
            if (!GamepadSessionIsolation.Cm.Exists(r.Id)) { pending.Add(r.Id); continue; }
            Logger.Log($"[SeatUsb] Restaurando el driver de {r.Id} (quedó capturado).");
            ReleaseCore(r.Id);
        }
        if (pending.Count > 0)
            Logger.Log($"[SeatUsb] {pending.Count} dispositivo(s) capturados están desconectados; se restaurarán al conectarse: {string.Join(", ", pending)}");
    }

    /// <summary>
    /// Vigila la llegada de dispositivos: uno que quedó en WinUSB de una ejecución anterior y
    /// estaba desenchufado al arrancar vuelve a su driver en cuanto se conecta. Sin esto, la
    /// consola se quedaba sin ese teclado o ratón hasta el siguiente arranque del servicio.
    /// </summary>
    public static IDisposable? WatchArrivals() =>
        GamepadSessionIsolation.Cm.WatchEnumeration((id, _) =>
        {
            // Aviso en un hilo del sistema: aquí solo se decide; el cambio de driver va aparte.
            lock (_journalLock)
            {
                if (!_journalIds.Contains(id) || _active.ContainsKey(id) || !_restoring.Add(id)) return;
            }
            Task.Run(() =>
            {
                try
                {
                    lock (DeviceRollbackJournal.MutationGate)
                    {
                        // The arrival may predate a new capture or a completed release.
                        lock (_journalLock)
                            if (!_journalIds.Contains(id) || _active.ContainsKey(id)) return;
                        Logger.Log($"[SeatUsb] {id} se ha conectado y quedó capturado de antes: se devuelve a su driver.");
                        ReleaseCore(id);
                    }
                }
                finally { lock (_journalLock) _restoring.Remove(id); }
            });
        });

    /// <summary>Clase y INF del driver actual del nodo (de su clave de driver), o null si no se sabe.</summary>
    private static (string? ClassGuid, string? Inf) OriginalDriver(string instanceId)
    {
        try
        {
            using var dev = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instanceId}");
            string? cls = dev?.GetValue("ClassGUID") as string;
            string? inf = null;
            if (dev?.GetValue("Driver") is string driverKey && driverKey.Split('\\') is { Length: 2 } parts &&
                Guid.TryParse(parts[0], out _) && parts[1].Length == 4 && parts[1].All(char.IsAsciiDigit))
            {
                using var drv = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{driverKey}");
                inf = drv?.GetValue("InfPath") as string;
            }
            return (cls, inf);
        }
        catch { return (null, null); }
    }

    private const string InterfaceValue = "DeviceInterfaceGUIDs";

    private static string[]? ReadInterfaceGuids(string instanceId)
    {
        if (!DeviceRollbackJournal.ValidDeviceId(instanceId) || !instanceId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Invalid USB interface registration target.");
        using var device = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instanceId}")
            ?? throw new InvalidOperationException("USB device registry key is unavailable.");
        using var parameters = device.OpenSubKey("Device Parameters");
        return ReadInterfaceValue(parameters);
    }

    private static string[]? ReadInterfaceValue(RegistryKey? parameters)
    {
        var value = parameters?.GetValue(InterfaceValue, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (value is null)
        {
            if (parameters?.GetValueNames().Contains(InterfaceValue, StringComparer.OrdinalIgnoreCase) == true)
                throw new InvalidDataException("USB interface registration exists but cannot be read.");
            return null;
        }
        if (value is not string[] entries || parameters!.GetValueKind(InterfaceValue) != RegistryValueKind.MultiString)
            throw new InvalidDataException("Unsupported USB interface registration type.");
        InterfaceRegistration.Validate(entries);
        return entries;
    }

    private static void SetInterfaceGuids(string instanceId, InterfaceRegistration record, bool restore)
    {
        // The existing device key is required; never create a missing devnode.
        using var device = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instanceId}", writable: true)
            ?? throw new InvalidOperationException("USB device registry key is unavailable.");
        var desired = restore ? record.Original : record.Applied();
        using (var existing = device.OpenSubKey("Device Parameters", writable: true))
        {
            var actual = ReadInterfaceValue(existing);
            record.RequireRecordedState(actual);
            if (InterfaceRegistration.Same(actual, desired)) return;
            if (existing is not null)
            {
                if (desired is null) existing.DeleteValue(InterfaceValue, throwOnMissingValue: true);
                else existing.SetValue(InterfaceValue, desired, RegistryValueKind.MultiString);
                existing.Flush();
            }
            else
            {
                using var created = device.CreateSubKey("Device Parameters", writable: true)
                    ?? throw new InvalidOperationException("Could not open USB device parameters.");
                record.RequireRecordedState(ReadInterfaceValue(created));
                created.SetValue(InterfaceValue, desired!, RegistryValueKind.MultiString);
                created.Flush();
            }
        }
        if (!InterfaceRegistration.Same(ReadInterfaceGuids(instanceId), desired))
            throw new InvalidOperationException("USB interface registration could not be verified.");
    }

    private static bool ValidInf(string? value) => value is { Length: > 4 and <= 128 } &&
        value.EndsWith(".inf", StringComparison.OrdinalIgnoreCase) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    private static List<CaptureRecord> ReadJournal()
    {
        lock (_journalLock)
        {
            var records = DeviceRollbackJournal.Read<CaptureRecord>(DeviceRollbackJournal.UsbKey, r => r.Id);
            if (records.Any(r => !r.Id.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParse(r.ClassGuid, out _) || !ValidInf(r.Inf) || string.Equals(r.Inf, "winusb.inf", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Invalid USB driver rollback record.");
            foreach (var record in records)
                if (record.Registration is { } registration)
                    InterfaceRegistration.Validate(registration.Applied());
            return records;
        }
    }

    /// <summary>Añade o quita una anotación. Devuelve true si <paramref name="add"/> no estaba ya.</summary>
    private static bool Journal(CaptureRecord? add = null, string? remove = null)
    {
        lock (_journalLock)
        {
            var list = ReadJournal();
            bool added = false;
            if (add is not null && !list.Any(r => r.Id.Equals(add.Id, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(add);
                added = true;
            }
            if (remove is not null) list.RemoveAll(r => r.Id.Equals(remove, StringComparison.OrdinalIgnoreCase));
            DeviceRollbackJournal.Write(DeviceRollbackJournal.UsbKey, list, r => r.Id);
            _journalIds = list.Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return added;
        }
    }

    /// <summary>Carga la copia en memoria de las anotaciones (para <see cref="WatchArrivals"/>).</summary>
    public static void LoadJournal()
    {
        lock (_journalLock) _journalIds = ReadJournal().Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // ── SetupAPI ─────────────────────────────────────────────────────────────

    private static unsafe class Setup
    {
        [StructLayout(LayoutKind.Sequential)] struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; public int DevInst; public IntPtr Reserved; }
        [DllImport("setupapi", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr SetupDiGetClassDevsW(IntPtr g, string? e, IntPtr h, int f);
        [DllImport("setupapi", SetLastError = true)] static extern bool SetupDiEnumDeviceInfo(IntPtr s, int i, ref SP_DEVINFO_DATA d);
        [DllImport("setupapi", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool SetupDiOpenDeviceInfoW(IntPtr s, string id, IntPtr hwnd, int flags, ref SP_DEVINFO_DATA d);
        [DllImport("setupapi", SetLastError = true)] static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr g, IntPtr hwnd);
        [DllImport("setupapi", SetLastError = true)] static extern bool SetupDiBuildDriverInfoList(IntPtr s, ref SP_DEVINFO_DATA d, int t);
        [DllImport("setupapi", SetLastError = true)] static extern bool SetupDiEnumDriverInfoW(IntPtr s, ref SP_DEVINFO_DATA d, int t, int i, byte* drv);
        [DllImport("setupapi", SetLastError = true)] static extern bool SetupDiGetDriverInfoDetailW(IntPtr s, ref SP_DEVINFO_DATA d, byte* drv, byte* det, int sz, out int req);
        [DllImport("setupapi", SetLastError = true)] static extern bool SetupDiGetDeviceInstallParamsW(IntPtr s, ref SP_DEVINFO_DATA d, byte* p);
        [DllImport("setupapi", SetLastError = true)] static extern bool SetupDiSetDeviceInstallParamsW(IntPtr s, ref SP_DEVINFO_DATA d, byte* p);
        [DllImport("setupapi", SetLastError = true)] static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr s, ref SP_DEVINFO_DATA d, int prop, byte* buf, int size);
        [DllImport("setupapi")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);
        [DllImport("newdev", SetLastError = true)] static extern bool DiInstallDevice(IntPtr hwnd, IntPtr s, ref SP_DEVINFO_DATA d, byte* drv, int flags, out bool reboot);

        const int SPDIT_CLASSDRIVER = 1, SPDIT_COMPATDRIVER = 2, SPDRP_CLASSGUID = 8;
        // Tamaños x64 de SP_DRVINFO_DATA_V2_W, SP_DRVINFO_DETAIL_DATA_W y SP_DEVINSTALL_PARAMS_W
        const int DRVINFO_SIZE = 1568, DETAIL_SIZE = 1584, DETAIL_INF_OFFSET = 544, DIP_SIZE = 584, DIP_PATH_OFFSET = 60;
        const int DI_ENUMSINGLEINF = 0x10000, DI_FLAGSEX_ALLOWEXCLUDEDDRVS = 0x800;

        /// <summary>
        /// winUsb: fuerza el modelo de <c>winusb.inf</c> (cambiando antes la clase a USBDevice, como
        /// hace el Administrador de dispositivos al elegir "Dispositivo WinUsb"); si falla después
        /// de cambiar la clase, la devuelve a <paramref name="rollbackClass"/> para no dejar el nodo
        /// sin driver. Otherwise restore only the recorded compatible INF.
        /// Lanza una excepción si no se pudo.
        /// </summary>
        public static bool Install(string instanceId, bool winUsb, string? rollbackClass = null, string? preferInf = null)
        {
            IntPtr set = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
            if (set == new IntPtr(-1)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            var dev = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
            bool classChanged = false;
            try
            {
                if (!SetupDiOpenDeviceInfoW(set, instanceId, IntPtr.Zero, 0, ref dev))
                    throw new InvalidOperationException($"dispositivo no encontrado ({Marshal.GetLastWin32Error()})");

                int listType = SPDIT_COMPATDRIVER;
                if (winUsb)
                {
                    SetClass(set, ref dev, UsbDeviceClass);
                    classChanged = true;

                    byte* dip = stackalloc byte[DIP_SIZE];
                    new Span<byte>(dip, DIP_SIZE).Clear();
                    *(int*)dip = DIP_SIZE;
                    if (!SetupDiGetDeviceInstallParamsW(set, ref dev, dip))
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                    *(int*)(dip + 4) |= DI_ENUMSINGLEINF;
                    *(int*)(dip + 8) |= DI_FLAGSEX_ALLOWEXCLUDEDDRVS;
                    string inf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", "winusb.inf") + "\0";
                    if (inf.Length > 260) throw new InvalidOperationException("Windows INF path exceeds SetupAPI capacity.");
                    fixed (char* c = inf) Buffer.MemoryCopy(c, dip + DIP_PATH_OFFSET, 520, inf.Length * 2);
                    if (!SetupDiSetDeviceInstallParamsW(set, ref dev, dip))
                        throw new InvalidOperationException($"SetupDiSetDeviceInstallParams ({Marshal.GetLastWin32Error()})");
                    listType = SPDIT_CLASSDRIVER;
                }

                if (!SetupDiBuildDriverInfoList(set, ref dev, listType))
                    throw new InvalidOperationException($"SetupDiBuildDriverInfoList ({Marshal.GetLastWin32Error()})");

                // Restore only the recorded driver. A missing original requires review.
                string[] wanted = winUsb ? ["winusb.inf"]
                    : ValidInf(preferInf) && !string.Equals(preferInf, "winusb.inf", StringComparison.OrdinalIgnoreCase)
                        ? [preferInf!] : throw new InvalidOperationException("Original USB INF is unavailable.");

                byte* drv = stackalloc byte[DRVINFO_SIZE];
                byte* det = stackalloc byte[8192];
                int best = -1, bestRank = int.MaxValue;
                for (int i = 0; ; i++)
                {
                    new Span<byte>(drv, DRVINFO_SIZE).Clear();
                    *(int*)drv = DRVINFO_SIZE;
                    if (!SetupDiEnumDriverInfoW(set, ref dev, listType, i, drv))
                    {
                        int error = Marshal.GetLastWin32Error();
                        if (error == 259) break; // ERROR_NO_MORE_ITEMS
                        throw new System.ComponentModel.Win32Exception(error);
                    }
                    new Span<byte>(det, 8192).Clear();
                    *(int*)det = DETAIL_SIZE;
                    if (!SetupDiGetDriverInfoDetailW(set, ref dev, drv, det, 8192, out _) && Marshal.GetLastWin32Error() != 122)
                        continue; // ERROR_INSUFFICIENT_BUFFER still provides fixed fields.
                    var infField = new ReadOnlySpan<char>((char*)(det + DETAIL_INF_OFFSET), 260);
                    int terminator = infField.IndexOf('\0');
                    if (terminator <= 0) continue;
                    string infName = Path.GetFileName(new string(infField[..terminator]));
                    int rank = Array.FindIndex(wanted, w => w.Equals(infName, StringComparison.OrdinalIgnoreCase));
                    if (rank >= 0 && rank < bestRank) { best = i; bestRank = rank; }
                }
                if (best < 0)
                    throw new InvalidOperationException($"no hay driver {string.Join(" ni ", wanted)} para este dispositivo");

                new Span<byte>(drv, DRVINFO_SIZE).Clear();
                *(int*)drv = DRVINFO_SIZE;
                if (!SetupDiEnumDriverInfoW(set, ref dev, listType, best, drv))
                    throw new InvalidOperationException($"SetupDiEnumDriverInfo ({Marshal.GetLastWin32Error()})");
                if (!DiInstallDevice(IntPtr.Zero, set, ref dev, drv, 0, out bool needReboot))
                    throw new InvalidOperationException($"DiInstallDevice ({Marshal.GetLastWin32Error():X})");
                classChanged = false;
                Logger.Log($"[SeatUsb] {instanceId} → {wanted[bestRank]}.");
                return needReboot;
            }
            catch when (classChanged && rollbackClass is not null)
            {
                // La clase cambió pero WinUSB no se instaló: el nodo quedaría como "USBDevice" sin
                // driver y nadie lo restauraría. Se devuelve su clase; el driver anterior sigue.
                try { SetClass(set, ref dev, rollbackClass); }
                catch (Exception ex) { Logger.Warning($"[SeatUsb] {instanceId}: no se pudo devolver su clase ({ex.Message})."); }
                throw;
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }

        private static void SetClass(IntPtr set, ref SP_DEVINFO_DATA dev, string classGuid)
        {
            string cls = classGuid + "\0";
            fixed (char* pc = cls)
                if (!SetupDiSetDeviceRegistryPropertyW(set, ref dev, SPDRP_CLASSGUID, (byte*)pc, cls.Length * 2))
                    throw new InvalidOperationException($"no se pudo cambiar la clase ({Marshal.GetLastWin32Error()})");
            dev.ClassGuid = new Guid(classGuid);
        }
    }
}

/// <summary>
/// Lee un ratón/teclado puesto en WinUSB y traduce sus informes HID a <see cref="SeatInputEvent"/>.
/// Si se desconecta, reintenta abrirlo cada segundo (vuelve con el mismo driver WinUSB).
/// </summary>
internal sealed unsafe class UsbHidReader : IDisposable
{
    private readonly string _instanceId;
    private readonly Action<SeatInputEvent> _emit;
    private readonly Thread _thread;
    private readonly UsbReaderLifetime _lifetime = new();
    internal Task Completion => _lifetime.Completion;
    private SafeFileHandle? _file;
    private IntPtr _winusb;
    private readonly object _handleLock = new();

    public UsbHidReader(string instanceId, Action<SeatInputEvent> emit)
    {
        _instanceId = instanceId;
        _emit = emit;
        // Prioridad alta: con el juego cargando la CPU, cada informe sale sin esperar turno.
        _thread = new Thread(() => _lifetime.RunWorker(Run)) { IsBackground = true, Name = $"SeatUsb {instanceId}", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private void Run()
    {
        string? lastError = null;
        while (!_lifetime.Stopping)
        {
            try
            {
                if (Open(out byte pipe, out int packet, out var layout) is { } error)
                {
                    if (error != lastError) Logger.Warning($"[SeatUsb] Esperando a {_instanceId}: {error}");
                    lastError = error;
                    Close();
                    _lifetime.RetryDelay();
                    continue;
                }
                if (_lifetime.Stopping) break;
                lastError = null;
                Logger.Log($"[SeatUsb] Leyendo {_instanceId} ({layout.Summary}).");
                var state = new HidTranslator(layout, _emit);
                var managed = new byte[packet];
                try
                {
                    using var request = _lifetime.CreateReadRequest();
                    int errorCode = 0;
                    fixed (byte* buf = managed)
                        while (request.Read(_file!, _winusb, pipe, buf, packet, out int read, out errorCode))
                        {
                            if (_lifetime.Stopping) break;
                            if (read <= 0 || read > managed.Length) continue;
                            state.OnReport(new ReadOnlySpan<byte>(buf, read));
                        }
                    if (!_lifetime.Stopping) Logger.Warning($"[SeatUsb] {_instanceId} desconectado ({errorCode}).");
                }
                finally { state.ReleaseAll(); }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[SeatUsb] {_instanceId}: {ex.Message}");
                _lifetime.RetryDelay();
            }
            finally { Close(); }
        }
    }

    /// <summary>Abre el dispositivo; devuelve null si está listo para leer o el motivo por el que no.</summary>
    private string? Open(out byte pipe, out int packet, out HidReportLayout layout)
    {
        pipe = 0; packet = 8; layout = HidReportLayout.Empty;
        var g = UsbCapture.InterfaceGuid;
        int cr = CM_Get_Device_Interface_List_SizeW(out int len, ref g, _instanceId, 0);
        if (cr != 0 || len is <= 1 or > 32768) return $"sin interfaz WinUSB (CM {cr})";
        var list = new char[len];
        if ((cr = CM_Get_Device_Interface_ListW(ref g, _instanceId, list, len, 0)) != 0) return $"sin interfaz WinUSB (CM {cr})";
        string path = new string(list).TrimEnd('\0').Split('\0')[0];
        if (path.Length == 0) return "sin interfaz WinUSB";

        var file = CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000 /*OVERLAPPED*/, IntPtr.Zero);
        if (file.IsInvalid) { int error = Marshal.GetLastWin32Error(); file.Dispose(); return $"CreateFile {error}"; }
        if (!WinUsb_Initialize(file, out var winusb)) { int e = Marshal.GetLastWin32Error(); file.Dispose(); return $"WinUsb_Initialize {e}"; }
        lock (_handleLock) { _file = file; _winusb = winusb; }

        byte* ifd = stackalloc byte[9];
        if (!WinUsb_QueryInterfaceSettings(winusb, 0, ifd)) return $"WinUsb_QueryInterfaceSettings {Marshal.GetLastWin32Error()}";
        byte iface = ifd[2], protocol = ifd[7];
        byte* pi = stackalloc byte[12];
        for (byte e = 0; e < ifd[4]; e++)
        {
            if (!WinUsb_QueryPipe(winusb, 0, e, pi)) continue;
            if (*(int*)pi == 3 /*interrupt*/ && (pi[4] & 0x80) != 0) { pipe = pi[4]; packet = *(ushort*)(pi + 6); break; }
        }
        if (pipe == 0 || packet is <= 0 or > 4096) return $"sin endpoint de interrupción ({ifd[4]} endpoints)";

        // Descriptor de informe HID: GET_DESCRIPTOR(0x22) dirigido a la interfaz, pidiendo justo la
        // longitud que anuncia su descriptor HID (algunos ratones no responden si se pide de más).
        int want = ReportDescriptorLength(winusb, iface);
        int err = 0;
        byte* rd = stackalloc byte[1024];
        for (int attempt = 0; !_lifetime.Stopping && attempt < 3 && layout.Fields.Count == 0 && layout.Arrays.Count == 0; attempt++)
        {
            int n = attempt == 2 ? 1024 : (want is > 0 and <= 1024 ? want : 1024);
            ulong setup = 0x81UL | (6UL << 8) | (0x2200UL << 16) | ((ulong)iface << 32) | ((ulong)n << 48);
            if (WinUsb_ControlTransfer(winusb, setup, rd, n, out int rdl, IntPtr.Zero) && rdl > 0 && rdl <= n)
                layout = HidReportLayout.Parse(new ReadOnlySpan<byte>(rd, rdl));
            else err = Marshal.GetLastWin32Error();
        }

        if (_lifetime.Stopping) return "reader stopped";
        if (layout.Fields.Count == 0 && layout.Arrays.Count == 0)
        {
            // Sin descriptor utilizable: protocolo "boot" (formato fijo) si es un ratón o teclado boot.
            if (HidReportLayout.Boot(protocol) is not { } boot)
                return $"descriptor HID no disponible (err {err}, longitud {want}) y no es un dispositivo boot (protocolo {protocol})";
            ulong setProtocol = 0x21UL | (0x0BUL << 8) | (0UL << 16) | ((ulong)iface << 32);   // SET_PROTOCOL(boot)
            bool protoOk = WinUsb_ControlTransfer(winusb, setProtocol, null, 0, out _, IntPtr.Zero);
            if (!protoOk) return "HID boot protocol rejected";
            layout = boot;
            Logger.Warning($"[SeatUsb] {_instanceId}: sin descriptor HID (err {err}, longitud {want}); protocolo boot {(protoOk ? "activado" : $"rechazado ({Marshal.GetLastWin32Error()})")}.");
        }
        return null;
    }

    /// <summary>wDescriptorLength del descriptor de informe, sacado del descriptor HID (0x21) de la interfaz.</summary>
    private static int ReportDescriptorLength(IntPtr winusb, byte iface)
    {
        byte* cfg = stackalloc byte[1024];
        if (!WinUsb_GetDescriptor(winusb, 2 /*configuración*/, 0, 0, cfg, 1024, out int len) || len is <= 0 or > 1024) return 0;
        return FindReportDescriptorLength(new ReadOnlySpan<byte>(cfg, len), iface);
    }

    internal static int FindReportDescriptorLength(ReadOnlySpan<byte> configuration, byte iface)
    {
        bool inIface = false;
        for (int i = 0; i < configuration.Length;)
        {
            int length = configuration[i];
            if (length < 2 || length > configuration.Length - i) return 0;
            var descriptor = configuration.Slice(i, length);
            if (descriptor[1] == 4)
                inIface = length >= 9 && descriptor[2] == iface && descriptor[3] == 0;
            else if (descriptor[1] == 0x21 && inIface && length >= 6)
            {
                int count = descriptor[5];
                if (count > (length - 6) / 3) return 0;
                for (int k = 0; k < count; k++)
                    if (descriptor[6 + k * 3] == 0x22)
                        return descriptor[7 + k * 3] | (descriptor[8 + k * 3] << 8);
            }
            i += length;
        }
        return 0;
    }

    private void Close()
    {
        lock (_handleLock)
        {
            if (_winusb != IntPtr.Zero)
            {
                if (!WinUsb_Free(_winusb)) throw new InvalidOperationException("WinUSB interface retirement failed.");
                _winusb = IntPtr.Zero;
            }
            _file?.Dispose();
            _file = null;
        }
    }

    // The seat must retain capture ownership until Completion is signaled.
    public void Dispose() => _lifetime.RequestStop();

    [DllImport("cfgmgr32", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_List_SizeW(out int len, ref Guid g, string inst, int f);
    [DllImport("cfgmgr32", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_ListW(ref Guid g, string inst, char[] buf, int len, int f);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern SafeFileHandle CreateFileW(string n, uint a, uint s, IntPtr sa, uint c, uint f, IntPtr t);
    [DllImport("winusb", SetLastError = true)] static extern bool WinUsb_Initialize(SafeFileHandle h, out IntPtr w);
    [DllImport("winusb", SetLastError = true)] static extern bool WinUsb_Free(IntPtr w);
    [DllImport("winusb", SetLastError = true)] static extern bool WinUsb_QueryInterfaceSettings(IntPtr w, byte alt, byte* desc);
    [DllImport("winusb", SetLastError = true)] static extern bool WinUsb_QueryPipe(IntPtr w, byte alt, byte idx, byte* info);
    [DllImport("winusb", SetLastError = true)] static extern bool WinUsb_GetDescriptor(IntPtr w, byte type, byte index, ushort lang, byte* buf, int len, out int read);
    [DllImport("winusb", SetLastError = true)] static extern bool WinUsb_ControlTransfer(IntPtr w, ulong setup, byte* buf, int len, out int read, IntPtr ov);
}
