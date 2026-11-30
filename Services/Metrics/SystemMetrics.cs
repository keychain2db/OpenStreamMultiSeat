using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using OpenStreamMS.Core.Api;

namespace OpenStreamMS.Services.Metrics;

/// <summary>Uso del equipo y de cada sesión en marcha, para el panel.</summary>
/// <param name="Cpu">CPU total en %.</param>
/// <param name="Gpu">Motor 3D más cargado de la GPU en % (como el Administrador de tareas).</param>
/// <param name="GpuEncode">Codificador de vídeo de la GPU en %.</param>
public sealed record MetricsDto(double? Cpu, double? Gpu, double? GpuEncode, double MemUsedGb, double MemTotalGb,
                                Dictionary<Guid, SessionMetricsDto> Sessions);

/// <param name="Cpu">CPU de todos los procesos de la sesión de Windows, en % del equipo.</param>
/// <param name="Gpu">GPU 3D de la sesión (el juego) en %.</param>
/// <param name="GpuEncode">Codificador de vídeo usado por la sesión (Sunshine) en %.</param>
/// <param name="Encoder">Encoder de Sunshine (h264_nvenc, hevc_amf, libx264…); null si aún no se sabe.</param>
/// <param name="EncoderFamily">nvenc, quicksync, amdvce, software…</param>
/// <param name="Software">Codifica por CPU: el stream irá a tirones con resoluciones altas.</param>
/// <param name="EncoderActive">El encoder es el del stream en curso (no solo el detectado al arrancar).</param>
public sealed record SessionMetricsDto(double? Cpu, double? Gpu, double? GpuEncode,
                                       string? Encoder, string? EncoderFamily, bool Software, bool EncoderActive);

/// <summary>
/// Muestrea CPU, GPU y memoria con una pausa de 2 s entre muestras, solo mientras alguien consulta <c>/api/metrics</c>
/// (panel abierto y visible): tras 20 s sin consultas se para en el siguiente turno. El panel se abre en el mismo PC
/// que codifica el vídeo, así que no se gasta nada si nadie mira.
/// </summary>
public sealed class SystemMetrics : IDisposable
{
    private readonly StreamSessionService sessions;
    private readonly MetricsSamplingLoop _sampling;
    private readonly object _lock = new();
    private MetricsDto _last = new(null, null, null, 0, 0, []);

    private readonly Pdh _pdh = new();
    private readonly Dictionary<int, (DateTime Start, TimeSpan Cpu)> _procCpu = [];
    private long? _lastSample;
    private readonly Dictionary<Guid, (long Size, DateTime Write, EncoderInfo Info)> _encoders = [];

    public SystemMetrics(StreamSessionService sessions)
    {
        this.sessions = sessions;
        _sampling = new MetricsSamplingLoop(Sample, ResetSampling);
    }

    /// <summary>Últimos valores; arranca el muestreo si estaba parado.</summary>
    public MetricsDto Get()
    {
        if (_sampling.Request())
            Logger.Log("[Metrics] Muestreo de uso iniciado (panel abierto).");
        lock (_lock) return _last;
    }

    private void ResetSampling()
    {
        _procCpu.Clear();
        _encoders.Clear();
        _lastSample = null;
        Logger.Log("[Metrics] Muestreo de uso parado (nadie mira el panel).");
    }

    private void Sample()
    {
        try
        {
            var now = Stopwatch.GetTimestamp();
            double elapsed = _lastSample is { } previous ? Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds : 0;
            _lastSample = now;

            // Procesos: CPU (diferencia de tiempo de CPU) y sesión de Windows de cada uno.
            var pidSession = new Dictionary<int, int>();
            var cpuBySession = new Dictionary<int, double>();
            var seen = new HashSet<int>();
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    try
                    {
                        pidSession[p.Id] = p.SessionId;
                        var start = p.StartTime;
                        var cpu = p.TotalProcessorTime;
                        seen.Add(p.Id);
                        if (_procCpu.TryGetValue(p.Id, out var prev) && prev.Start == start && elapsed > 0)
                        {
                            var pct = (cpu - prev.Cpu).TotalMilliseconds / elapsed / Environment.ProcessorCount * 100;
                            cpuBySession[p.SessionId] = cpuBySession.GetValueOrDefault(p.SessionId) + Math.Max(0, pct);
                        }
                        _procCpu[p.Id] = (start, cpu);
                    }
                    catch { /* proceso protegido o que acaba de salir */ }
                }
            }
            foreach (var pid in _procCpu.Keys.Where(k => !seen.Contains(k)).ToList()) _procCpu.Remove(pid);

            // GPU: motores por proceso (pid_N_..._eng_M_engtype_X).
            // One PDH collection per sample, even when only one counter exists.
            bool collected = _pdh.Collect();
            var engines = collected ? _pdh.GpuEngines() : null;
            double? Engine(Func<string, bool> type, Func<int, bool> pidFilter)
            {
                if (engines is null) return null;
                var matching = engines.Where(e => type(e.Type) && pidFilter(e.Pid));
                // Do not report an invalid reading as zero or let it cancel a valid reading.
                if (matching.Any(e => !double.IsFinite(e.Value) || e.Value < 0)) return null;
                var perEngine = matching.GroupBy(e => e.Engine).Select(g => g.Sum(e => e.Value));
                return perEngine.DefaultIfEmpty(0).Max();
            }

            var result = new Dictionary<Guid, SessionMetricsDto>();
            foreach (var s in sessions.GetAll().Where(s => s.State == SessionState.Running))
            {
                int winSession = s.RdpSessionId > 0 ? (int)s.RdpSessionId
                               : s.SunshinePid > 0 && pidSession.TryGetValue(s.SunshinePid, out var ws) ? ws : -1;
                if (winSession < 0) continue;
                bool InSession(int pid) => pidSession.TryGetValue(pid, out var sid) && sid == winSession;
                var enc = Encoder(s.Id);
                result[s.Id] = new SessionMetricsDto(
                    elapsed > 0 ? NormalizeUtilization(cpuBySession.GetValueOrDefault(winSession)) : null,
                    NormalizeUtilization(Engine(Is3D, InSession)),
                    NormalizeUtilization(Engine(IsEncode, InSession)),
                    enc.Name, enc.Family, enc.Software, enc.Active);
            }

            // Only retain encoder metadata for sessions represented in this sample.
            foreach (var id in _encoders.Keys.Where(id => !result.ContainsKey(id)).ToList())
                _encoders.Remove(id);

            var mem = Memory();
            var dto = new MetricsDto(collected ? NormalizeUtilization(_pdh.CpuTotal()) : null, NormalizeUtilization(Engine(Is3D, _ => true)),
                                     NormalizeUtilization(Engine(IsEncode, _ => true)), mem.Used, mem.Total, result);
            lock (_lock) _last = dto;
        }
        catch (Exception ex)
        {
            Logger.Warning($"[Metrics] No se pudo medir el uso: {ex.Message}");
        }
    }

    private static bool Is3D(string type) => type == "3D";
    /// <summary>NVIDIA e Intel: "VideoEncode"; AMD: "Video Codec 0" (codifica y descodifica).</summary>
    private static bool IsEncode(string type) =>
        type.Contains("Encode", StringComparison.OrdinalIgnoreCase) ||
        type.StartsWith("Video Codec", StringComparison.OrdinalIgnoreCase);

    // Keep the DTO within the dashboard's utilization contract. Finite over-range
    // readings retain the existing 100% cap; negative and non-finite readings are unavailable.
    internal static double? NormalizeUtilization(double? value) =>
        value is { } v && double.IsFinite(v) && v >= 0 ? Math.Round(Math.Min(100, v), 1) : null;

    // ── Encoder de Sunshine (de su log) ───────────────────────────────────────

    private sealed record EncoderInfo(string? Name, string? Family, bool Software, bool Active);
    internal const int EncoderLogTailBytes = 256 * 1024;

    private static readonly Regex FoundRx  = new(@"Found (?:H\.264|HEVC|AV1) encoder: (\S+) \[(\w+)\]", RegexOptions.Compiled);
    private static readonly Regex CreateRx = new(@"Creating encoder \[(\S+)\]", RegexOptions.Compiled);

    /// <summary>
    /// Al arrancar, Sunshine prueba encoders ("Creating encoder") y anota los que valen ("Found
    /// … encoder"). Un "Creating encoder" posterior a esas líneas es el del stream en curso.
    /// </summary>
    private EncoderInfo Encoder(Guid sessionId)
    {
        var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sessions", sessionId.ToString(),
                                "Apollo", "config", "sunshine.log");
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists)
            {
                _encoders.Remove(sessionId);
                return new(null, null, false, false);
            }
            if (_encoders.TryGetValue(sessionId, out var c) && c.Size == fi.Length && c.Write == fi.LastWriteTimeUtc)
                return c.Info;

            string text;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                text = ReadEncoderLogTail(fs);
            }

            string? name = null, family = null;
            bool active = false;
            int lastFound = -1;
            foreach (Match m in FoundRx.Matches(text)) { name = m.Groups[1].Value; family = m.Groups[2].Value; lastFound = m.Index; }
            foreach (Match m in CreateRx.Matches(text))
                if (m.Index > lastFound && lastFound >= 0) { name = m.Groups[1].Value; active = true; }
            if (name is not null && family is null) family = FamilyOf(name);
            if (active) family = FamilyOf(name!) ?? family;
            bool software = family == "software" || name is not null && name.StartsWith("lib", StringComparison.OrdinalIgnoreCase);

            var info = new EncoderInfo(name, family, software, active);
            _encoders[sessionId] = (fi.Length, fi.LastWriteTimeUtc, info);
            return info;
        }
        catch
        {
            _encoders.Remove(sessionId);
            return new(null, null, false, false);
        }
    }

    // Capture the length once: appends during sampling belong to a later sample.
    // Bound both the input buffer and decoding, even if the file keeps growing.
    internal static string ReadEncoderLogTail(Stream stream)
    {
        long length = stream.Length;
        int count = (int)Math.Min(length, EncoderLogTailBytes);
        if (count == 0) return "";
        stream.Seek(length - count, SeekOrigin.Begin);
        var bytes = new byte[count];
        int read = stream.ReadAtLeast(bytes, count, throwOnEndOfStream: false);
        // Keep the previous StreamReader encoding/BOM behavior on the bounded snapshot.
        using var reader = new StreamReader(new MemoryStream(bytes, 0, read, writable: false));
        return reader.ReadToEnd();
    }

    private static string? FamilyOf(string name) =>
        name.Contains("nvenc", StringComparison.OrdinalIgnoreCase) ? "nvenc" :
        name.Contains("qsv", StringComparison.OrdinalIgnoreCase) ? "quicksync" :
        name.Contains("amf", StringComparison.OrdinalIgnoreCase) ? "amdvce" :
        name.Contains("mf", StringComparison.OrdinalIgnoreCase) ? "mediafoundation" :
        name.StartsWith("lib", StringComparison.OrdinalIgnoreCase) ? "software" : null;

    // ── Memoria ───────────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

    private static (double Used, double Total) Memory()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref m)) return (0, 0);
        return NormalizeMemory(m.ullTotalPhys, m.ullAvailPhys);
    }

    internal static (double Used, double Total) NormalizeMemory(ulong total, ulong available)
    {
        if (available > total) return (0, 0);
        const double gb = 1024d * 1024 * 1024;
        return (Math.Round((total - available) / gb, 1), Math.Round(total / gb, 1));
    }

    public void Dispose()
    {
        _sampling.Dispose();
        lock (_lock) _pdh.Dispose();
    }

    // ── Contadores de rendimiento (PDH) ───────────────────────────────────────

    // A diagnostic sample must not require an unbounded native allocation.
    internal const uint MaxGpuCounterBufferBytes = 16 * 1024 * 1024;

    internal static bool IsGpuCounterBufferSizeValid(uint size, int itemSize) =>
        itemSize > 0 && size >= (uint)itemSize && size <= MaxGpuCounterBufferBytes;

    internal static bool IsGpuCounterArrayValid(uint allocated, uint used, uint count, int itemSize) =>
        IsGpuCounterBufferSizeValid(allocated, itemSize) && used <= allocated &&
        count <= used / (uint)itemSize;

    private sealed record GpuEngineSample(int Pid, string Engine, string Type, double Value);

    /// <summary>Consulta PDH con nombres en inglés (vale en Windows de cualquier idioma).</summary>
    private sealed class Pdh : IDisposable
    {
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhOpenQueryW(string? src, IntPtr user, out IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
        [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll")] static extern uint PdhCloseQuery(IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size, out uint count, IntPtr buffer);
        [DllImport("pdh.dll")]
        static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out FmtValue value);

        [StructLayout(LayoutKind.Sequential)]
        private struct FmtValue { public uint CStatus; public double Value; }
        [StructLayout(LayoutKind.Sequential)]
        private struct FmtItem { public IntPtr Name; public FmtValue Value; }

        const uint PDH_FMT_DOUBLE = 0x200, PDH_FMT_NOCAP100 = 0x8000, PDH_MORE_DATA = 0x800007D2;
        const uint PDH_CSTATUS_VALID_DATA = 0, PDH_CSTATUS_NEW_DATA = 1;

        private static readonly Regex EngineRx = new(@"^pid_(\d+)_luid_(\w+)_(\w+)_phys_(\d+)_eng_(\d+)_engtype_(.+)$", RegexOptions.Compiled);

        private IntPtr _query, _cpu, _gpu;
        private bool _ok;

        public Pdh()
        {
            try
            {
                _ok = PdhOpenQueryW(null, IntPtr.Zero, out _query) == 0;
                if (!_ok) return;
                if (PdhAddEnglishCounterW(_query, @"\Processor Information(_Total)\% Processor Utility", IntPtr.Zero, out _cpu) != 0 &&
                    PdhAddEnglishCounterW(_query, @"\Processor(_Total)\% Processor Time", IntPtr.Zero, out _cpu) != 0)
                    _cpu = IntPtr.Zero;
                // Sin el contador (Windows sin WDDM 2.x o GPU sin driver) no hay datos de GPU.
                if (PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _gpu) != 0)
                    _gpu = IntPtr.Zero;
            }
            catch (Exception ex)
            {
                _ok = false;
                Logger.Warning($"[Metrics] Contadores de rendimiento no disponibles: {ex.Message}");
            }
        }

        // Read both counters from this collection only; a failed collection
        // must not expose previously formatted data as a fresh sample.
        public bool Collect() => _ok && (_cpu != IntPtr.Zero || _gpu != IntPtr.Zero) &&
                                 PdhCollectQueryData(_query) == 0;

        public double? CpuTotal()
        {
            if (!_ok || _cpu == IntPtr.Zero) return null;
            if (PdhGetFormattedCounterValue(_cpu, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, out _, out var v) != 0) return null;
            return v.CStatus is PDH_CSTATUS_VALID_DATA or PDH_CSTATUS_NEW_DATA ? v.Value : null;
        }

        public List<GpuEngineSample>? GpuEngines()
        {
            if (!_ok || _gpu == IntPtr.Zero) return null;
            uint size = 0;
            uint rc = PdhGetFormattedCounterArrayW(_gpu, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out _, IntPtr.Zero);
            if (rc == 0 && size == 0) return [];
            int itemSize = Marshal.SizeOf<FmtItem>();
            if (rc != PDH_MORE_DATA || !IsGpuCounterBufferSizeValid(size, itemSize)) return null;
            uint allocated = size;
            var buf = Marshal.AllocHGlobal((int)allocated);
            try
            {
                // A failed second call is retried by the next sampling cycle, not
                // by reallocating from an unreliable returned size.
                if (PdhGetFormattedCounterArrayW(_gpu, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out var count, buf) != 0 ||
                    !IsGpuCounterArrayValid(allocated, size, count, itemSize)) return null;
                var list = new List<GpuEngineSample>((int)count);
                for (int i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<FmtItem>(buf + i * itemSize);
                    if (item.Value.CStatus is not (PDH_CSTATUS_VALID_DATA or PDH_CSTATUS_NEW_DATA)) continue;
                    var name = Marshal.PtrToStringUni(item.Name);
                    if (name is null || EngineRx.Match(name) is not { Success: true } m) continue;
                    list.Add(new GpuEngineSample(int.Parse(m.Groups[1].Value),
                        $"{m.Groups[2].Value}_{m.Groups[3].Value}_{m.Groups[4].Value}_{m.Groups[5].Value}",
                        m.Groups[6].Value, item.Value.Value));
                }
                return list;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        public void Dispose()
        {
            if (_query != IntPtr.Zero) PdhCloseQuery(_query);
            _query = IntPtr.Zero;
        }
    }
}
