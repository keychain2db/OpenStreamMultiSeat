using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace OpenStreamMS.Services.TrayApp;

internal sealed class TrayApp : ApplicationContext
{
    private readonly string _baseUrl;
    private readonly NotifyIcon _icon;
    private readonly IDisposable _seatHostClient;
    private AppWindow? _window;
    internal const string ShowWindowEvent = @"Local\OpenStreamMS_ShowWindow";
    private readonly EventWaitHandle _showEvent;
    private readonly RegisteredWaitHandle _showWait;
    private readonly Control _ui = new();

    internal TrayApp(string baseUrl, bool showWindow = false)
    {
        _ui.CreateControl();
        _baseUrl = baseUrl;
        _seatHostClient = OpenStreamMS.Services.Seats.SeatHostControl.StartClient();
        _icon = new NotifyIcon { Icon = CreateIcon(), Text = "OpenStreamMS", Visible = true };
        _icon.DoubleClick += (_, _) => OpenWeb();
        var menu = new ContextMenuStrip();
        var open = new ToolStripMenuItem(TrayText.Get("open"));
        open.Click += (_, _) => OpenWeb();
        menu.Items.Add(open);
        menu.Items.Add(new ToolStripSeparator());
        var exit = new ToolStripMenuItem(TrayText.Get("exit"));
        exit.Click += (_, _) => { OpenStreamMS.Services.Seats.SeatHost.CloseAll(); ExitThread(); };
        menu.Items.Add(exit);
        _icon.ContextMenuStrip = menu;
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEvent);
        _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent,
            (_, _) => _ui.BeginInvoke(new Action(() => OpenWeb())), null, Timeout.Infinite, executeOnlyOnce: false);
        if (showWindow) OpenWeb();
    }

    /// <summary>Muestra el panel en su ventana; sin WebView2, en el navegador.</summary>
    /// <param name="url">Página del panel a abrir; null = la principal.</param>
    private void OpenWeb(string? url = null)
    {
        if (!AppWindow.RuntimeAvailable())
        {
            Process.Start(new ProcessStartInfo(url ?? _baseUrl) { UseShellExecute = true });
            return;
        }
        if (_window is null || _window.IsDisposed)
        {
            // Se crea al abrirla y se libera al cerrarla: WebView2 son varios procesos de Edge.
            _window = new AppWindow(_baseUrl);
            _window.FormClosed += (_, _) => { _window?.Dispose(); _window = null; };
        }
        _window.ShowAndActivate(url);
    }

    private static Icon CreateIcon() =>
        OpenStreamMS.Core.Helpers.AppIcon.CreateIcon(SystemInformation.SmallIconSize);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _showWait.Unregister(null);
            _showEvent.Dispose();
            _window?.Dispose();
            _ui.Dispose();
            _seatHostClient.Dispose();
            _icon.Visible = false;
            _icon.ContextMenuStrip?.Dispose();
            _icon.Icon?.Dispose();
            _icon.Dispose();
        }
        base.Dispose(disposing);
    }
}
