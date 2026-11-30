using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenStreamMS.Core.Helpers
{
    public class StreamUserConfig
    {
        public string Username { get; set; } = "";
        public string Domain   { get; set; } = ".";
        [JsonConverter(typeof(ProtectedSecretConverter))]
        public string Password { get; set; } = "";
    }

    public class ServiceConfig
    {
        public StreamUserConfig StreamUser   { get; set; } = new();
        public string SunshineExePath        { get; set; } = "";
        /// <summary>true → mstsc se lanza minimizado/oculto.</summary>
        public bool RdpBackground            { get; set; } = true;
        /// <summary>true → parchea apps.json de Sunshine con virtual-display.</summary>
        public bool VddEnabled               { get; set; } = false;
        /// <summary>
        /// Cliente RDP para crear la sesion: "freerdp" (recomendado) o "mstsc".
        /// mstsc NO funciona lanzado desde el servicio (Session 0 es no-interactiva
        /// desde Vista: mstsc es GUI, se queda colgado sin window station y agota el
        /// timeout de 30 s antes de caer a FreeRDP). wfreerdp es consola y corre
        /// headless en Session 0. Requiere un wfreerdp con H264/AVC444 (build con
        /// WITH_MEDIA_FOUNDATION=ON) para decodificar por GPU; el binario antiguo sin
        /// H264 forzaba RemoteFX progressive por CPU y a 4K oscilaba 60→8 fps.
        /// </summary>
        public string RdpClient              { get; set; } = "freerdp";
        /// <summary>Puerto en que escucha la API REST (defecto: 5000).</summary>
        public int ApiPort                   { get; set; } = 5000;
        /// <summary>Exact host addresses on which product-owned streaming rules allow ingress.</summary>
        public string[] StreamingLocalAddresses { get; set; } = [];
        /// <summary>Exact authorized client addresses. Empty lists create no remote allow rules.</summary>
        public string[] StreamingRemoteAddresses { get; set; } = [];
        /// <summary>Explicit public HTTPS authority for a local reverse proxy, empty by default.</summary>
        public string ManagementHttpsAuthority { get; set; } = "";

        // Qualification builds only. Ordinary builds never admit RemoteIdd.
        // The admitted render LUID selects the GPU; this explicit adapter name is an additional qualification check.
        public string RemoteIddLabAdapterName { get; set; } = "";
        public int RemoteIddLabMonitorCount { get; set; } = 1;


        /// <summary>
        /// Nivel mínimo de log para todo OpenStreamMS y sus Sunshine: "Info", "Warning",
        /// "Error" u "Off" (nada). Se cambia desde el panel (Más → Ajustes).
        /// </summary>
        public string LogLevel               { get; set; } = "Error";

        /// <summary>Nivel de log efectivo (Error, el de por defecto, si el valor guardado no es válido).</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public OpenStreamMS.Services.LogThreshold LogThreshold =>
            OpenStreamMS.Services.Logger.ParseThreshold(LogLevel) ?? OpenStreamMS.Services.LogThreshold.Error;

        // ── Autenticación ────────────────────────────────────────────────────
        /// <summary>
        /// Nombre de usuario del administrador de la web/API.
        /// Vacío = primera ejecución, se solicitará configuración inicial.
        /// </summary>
        public string AdminUsername          { get; set; } = "";
        /// <summary>Hash SHA-256 de "username:password" (minúsculas).</summary>
        public string AdminPasswordHash      { get; set; } = "";
        /// <summary>Clave secreta HMAC para firmar los tokens de sesión.</summary>
        [JsonConverter(typeof(ProtectedSecretConverter))]
        public string AuthSecret             { get; set; } = "";
        /// <summary>
        /// Versión de las novedades del panel (WHATS_NEW_VERSION de whatsnew.js) que el administrador
        /// pidió no volver a mostrar. Vale para cualquier navegador; con una versión nueva vuelven a salir.
        /// </summary>
        public string WhatsNewDismissed      { get; set; } = "";
        /// <summary>
        /// Último tema elegido en el panel (theme.js). El panel lo guarda en cada navegador; aquí se
        /// copia para que el HUD de las sesiones, que tiene su propio navegador, use el mismo.
        /// </summary>
        public string PanelTheme             { get; set; } = "system";
        /// <summary>
        /// Si el panel mira en GitHub, como mucho cada 6 h, si hay una versión nueva de OpenStreamMS.
        /// Se cambia desde Acerca de. "Buscar ahora" funciona aunque esté desactivado.
        /// </summary>
        public bool CheckForUpdates          { get; set; } = true;
        /// <summary>Versión nueva que el administrador pidió no volver a anunciar en la barra ("" = ninguna).</summary>
        public string UpdateDismissed        { get; set; } = "";


        private static readonly JsonSerializerOptions JsonOpts =
            new() { WriteIndented = true };

        private static readonly string ConfigFile =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "service.config.json");

        public static ServiceConfig Load() => Load(ConfigFile);

        internal static ServiceConfig Load(string path)
        {
            if (!File.Exists(path))
            {
                var def = new ServiceConfig
                {
                    StreamUser = new StreamUserConfig
                    {
                        Username = "streamuser",
                        Domain   = ".",
                        Password = ""
                    },
                    SunshineExePath = Path.Combine(
                        AppDomain.CurrentDomain.BaseDirectory, "Apollo", ApolloPayload.ExecutableName),
                    RdpBackground = true,
                    VddEnabled    = false,
                };
                SecureFile.WriteAllText(path, JsonSerializer.Serialize(def, JsonOpts));
                Console.WriteLine($"[Config] Creado config por defecto en: {path}");
                return def;
            }

            var json = File.ReadAllText(path);
            var cfg = JsonSerializer.Deserialize<ServiceConfig>(json)
                      ?? throw new InvalidOperationException("Config inválida");
            using var doc = JsonDocument.Parse(json);
            // Solo el proceso que carga la configuración para ejecutar el servicio migra los secretos.
            // Si DPAPI o la escritura falla, no arrancar con una configuración incompleta.
            if (ProtectedSecretConverter.IsLegacy(doc.RootElement, nameof(AuthSecret)) ||
                (doc.RootElement.TryGetProperty(nameof(StreamUser), out var user) &&
                 ProtectedSecretConverter.IsLegacy(user, nameof(StreamUserConfig.Password))))
                SecureFile.WriteAllText(path, JsonSerializer.Serialize(cfg, JsonOpts));

            // Never honor a previously saved alternate backend executable path.
            cfg.SunshineExePath = ApolloPayload.ExecutablePath;

            return cfg;
        }

        /// <summary>Persiste la configuración actual en service.config.json.</summary>
        public void Save()
        {
            // Serialize while holding the lock so initialization cannot be overwritten by stale state.
            lock (SaveLock)
            {
                SecureFile.WriteAllText(ConfigFile, JsonSerializer.Serialize(this, JsonOpts));
            }
        }

        // Publicar el nombre (que habilita la autenticación) solo después de guardar.
        internal bool TryInitializeAdmin(string username, string hash, string secret, string? path = null)
        {
            lock (SaveLock)
            {
                if (!string.IsNullOrEmpty(AdminUsername)) return false;
                var next = (ServiceConfig)MemberwiseClone();
                next.AdminUsername = username;
                next.AdminPasswordHash = hash;
                next.AuthSecret = secret;
                SecureFile.WriteAllText(path ?? ConfigFile, JsonSerializer.Serialize(next, JsonOpts));
                AdminPasswordHash = hash;
                AuthSecret = secret;
                AdminUsername = username;
                return true;
            }
        }
        private static readonly object SaveLock = new();

        public static string FilePath => ConfigFile;

        private const string RegistryKey = @"SOFTWARE\OpenStreamMS";

        /// <summary>
        /// El puerto de la API para el icono de bandeja, que corre como usuario normal y ya no
        /// puede leer service.config.json (lleva secretos). El servicio lo publica en el registro.
        /// </summary>
        public static void PublishApiPort(int port)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(RegistryKey);
                key.SetValue("ApiPort", port, Microsoft.Win32.RegistryValueKind.DWord);
            }
            catch { /* el icono usará el puerto por defecto */ }
        }

        // Los procesos de consola no deben descifrar ni migrar secretos de SYSTEM.
        internal static string? ReadAdminUsername()
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ConfigFile));
            return doc.RootElement.TryGetProperty(nameof(AdminUsername), out var name) ? name.GetString() : null;
        }

        public static int ReadApiPort()
        {
            try
            {
                if (File.Exists(ConfigFile))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(ConfigFile));
                    if (doc.RootElement.TryGetProperty(nameof(ApiPort), out var value) && value.TryGetInt32(out var configuredPort) && configuredPort > 0)
                        return configuredPort;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RegistryKey);
                if (key?.GetValue("ApiPort") is int port and > 0) return port;
            }
            catch { }
            return new ServiceConfig().ApiPort;
        }
    }
}
