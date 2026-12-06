using System.Runtime.InteropServices;
using SugusManager.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace SugusManager;

public sealed class MainForm : Form
{
    readonly WebView2 _web = new();
    readonly Bridge _bridge;
    readonly string? _screenshotPath;
    readonly string? _screenshotPage;
    readonly NotifyIcon _tray = new();
    readonly bool _startHidden;
    bool _ready, _exiting, _hintShown;

    // Menú de la bandeja: sonidos y batería (lo que antes estaba en el icono de Teclazo)
    ToolStripMenuItem? _miMute, _miBattery;
    readonly Dictionary<string, (NotifyIcon Icon, string Key)> _batIcons = new();
    bool _promoted;

    /// <summary>Mensaje que manda una segunda copia de la app para que esta ventana vuelva a mostrarse.</summary>
    public static readonly uint ShowMsg = RegisterWindowMessage("SugusManager.Mostrar");

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint msg, uint action, IntPtr info);

    public MainForm(Bridge bridge, string? screenshotPath = null, string? screenshotPage = null, bool minimized = false)
    {
        _bridge = bridge;
        _screenshotPath = screenshotPath;
        _screenshotPage = screenshotPage;

        Text = "SugusManager";
        BackColor = Color.FromArgb(11, 10, 18);
        MinimumSize = new Size(1100, 680);
        ClientSize = new Size(1320, 840);
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }

        _web.Dock = DockStyle.Fill;
        _web.DefaultBackgroundColor = BackColor;
        Controls.Add(_web);

        // Icono en la bandeja: abrir / silenciar / batería / salir, y avisos de temperatura.
        var tx = AppService.Texts(_bridge.Lang);
        var tt = AppService.TrayTexts(_bridge.Lang);
        _tray.Icon = Icon ?? SystemIcons.Application;
        _tray.Text = "SugusManager";
        var menu = _tray.ContextMenuStrip = new ContextMenuStrip();
        menu.Items.Add(tx.Open, null, (_, _) => ShowFromTray());
        menu.Items.Add(new ToolStripSeparator());
        _miMute = new ToolStripMenuItem(tt.Mute) { Checked = _bridge.Muted };
        _miMute.Click += (_, _) => _bridge.ToggleMute();
        _miBattery = new ToolStripMenuItem(tt.Battery) { Checked = _bridge.Settings.Flag("battery") };
        _miBattery.Click += (_, _) => { bool on = !_miBattery.Checked; _miBattery.Checked = on; Task.Run(() => _bridge.SetBattery(on)); };
        menu.Items.Add(_miMute);
        menu.Items.Add(_miBattery);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(tx.Exit, null, (_, _) => { _exiting = true; Close(); });
        _tray.DoubleClick += (_, _) => ShowFromTray();
        _tray.BalloonTipClicked += (_, _) => ShowFromTray();
        _tray.Visible = screenshotPath == null;
        _bridge.Notify += (title, text) =>
        {
            try { BeginInvoke(() => _tray.ShowBalloonTip(8000, title, text, ToolTipIcon.Warning)); } catch { }
        };
        _bridge.MuteChanged += m => Ui(() =>
        {
            if (_miMute != null) _miMute.Checked = m;
            _tray.Text = m ? $"SugusManager ({tt.Muted})" : "SugusManager";
        });
        _bridge.Battery.Changed += (enabled, devices) => Ui(() => SyncBatteryIcons(enabled, devices));

        // Arranque con Windows: empieza minimizada (en la bandeja si está activado «cerrar a la bandeja»).
        if (minimized)
        {
            _startHidden = CloseToTray;
            WindowState = FormWindowState.Minimized;
            if (_startHidden) ShowInTaskbar = false;
        }
        Shown += (_, _) => { if (_startHidden) Hide(); };
        VisibleChanged += (_, _) => _bridge.UiVisible = Visible;

        _bridge.Post = json =>
        {
            if (!_ready || IsDisposed) return;
            try { BeginInvoke(() => { try { _web.CoreWebView2?.PostWebMessageAsJson(json); } catch { } }); } catch { }
        };
        _bridge.RequestClose = () => { try { BeginInvoke(() => { _exiting = true; Close(); }); } catch { } };
        _bridge.RunOnUi = fn => { try { return IsDisposed ? null : Invoke(fn); } catch { return null; } };

        Load += async (_, _) => await InitAsync();
        FormClosing += OnClosing;
        FormClosed += (_, _) =>
        {
            foreach (var b in _batIcons.Values) { b.Icon.Visible = false; b.Icon.Dispose(); }
            _batIcons.Clear();
            _tray.Visible = false; _tray.Dispose(); _bridge.Dispose();
        };
    }

    void Ui(Action a) { try { if (!IsDisposed && IsHandleCreated) BeginInvoke(a); } catch { } }

    bool CloseToTray { get { try { return _bridge.Settings.Get("closeToTray")?.GetValue<bool>() == true; } catch { return false; } } }

    void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (_exiting || e.CloseReason is CloseReason.WindowsShutDown or CloseReason.TaskManagerClosing || !CloseToTray || _screenshotPath != null) return;
        e.Cancel = true;
        Hide();
        if (!_hintShown)
        {
            _hintShown = true;
            _tray.ShowBalloonTip(4000, "SugusManager", AppService.Texts(_bridge.Lang).Hidden, ToolTipIcon.Info);
        }
    }

    void ShowFromTray()
    {
        ShowInTaskbar = true;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    /* ───────── Batería de los periféricos: un icono por dispositivo junto al reloj ───────── */

    static readonly Dictionary<string, string> TypeLabel = new() { ["keyboard"] = "Teclado", ["mouse"] = "Ratón", ["headset"] = "Cascos", ["other"] = "Dispositivo" };

    void SyncBatteryIcons(bool enabled, List<BatteryDevice> devices)
    {
        if (_miBattery != null) _miBattery.Checked = enabled;
        if (_screenshotPath != null) return;
        bool light = BatteryService.LightTaskbar();
        int size = SystemInformation.SmallIconSize.Width;
        var live = new HashSet<string>();
        foreach (var d in enabled ? devices : new List<BatteryDevice>())
        {
            live.Add(d.Id);
            string key = $"{d.Type}|{d.Level}|{light}|{size}";
            string tip = $"{TypeLabel.GetValueOrDefault(d.Type, "Dispositivo")}: {d.Level}%{(d.Charging ? " (cargando)" : "")}{(d.Stale ? " · dormido" : "")}\n{d.Name}";
            if (tip.Length > 120) tip = tip[..120];
            if (_batIcons.TryGetValue(d.Id, out var cur))
            {
                if (cur.Key != key)
                {
                    var old = cur.Icon.Icon;
                    try { cur.Icon.Icon = BatteryService.RenderIcon(d.Type, d.Level, light, size); old?.Dispose(); } catch { }
                    _batIcons[d.Id] = (cur.Icon, key);
                }
                cur.Icon.Text = tip;
            }
            else
            {
                try
                {
                    var ni = new NotifyIcon { Icon = BatteryService.RenderIcon(d.Type, d.Level, light, size), Text = tip, Visible = true };
                    ni.Click += (_, _) => ShowFromTray();
                    _batIcons[d.Id] = (ni, key);
                    _promoted = false;
                }
                catch { }
            }
        }
        foreach (var id in _batIcons.Keys.Where(k => !live.Contains(k)).ToList())
        {
            var b = _batIcons[id];
            b.Icon.Visible = false; b.Icon.Icon?.Dispose(); b.Icon.Dispose();
            _batIcons.Remove(id);
        }
        if (!_promoted && _batIcons.Count > 0) { _promoted = true; Task.Run(async () => { await Task.Delay(3000); PromoteIcons(); }); }
    }

    /// <summary>
    /// Windows 11 esconde los iconos nuevos en la flechita «^». Los de esta app se marcan como visibles
    /// una sola vez (si después se esconden a mano, se respeta).
    /// </summary>
    static void PromoteIcons()
    {
        try
        {
            string exe = Environment.ProcessPath ?? "";
            using var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings", true);
            if (root == null || exe.Length == 0) return;
            foreach (var name in root.GetSubKeyNames())
            {
                using var k = root.OpenSubKey(name, true);
                if (k?.GetValue("ExecutablePath") is string p && p.Equals(exe, StringComparison.OrdinalIgnoreCase) && k.GetValue("IsPromoted") == null)
                    k.SetValue("IsPromoted", 1, Microsoft.Win32.RegistryValueKind.DWord);
            }
        }
        catch { }
    }

    protected override void WndProc(ref Message m)
    {
        if (ShowMsg != 0 && m.Msg == (int)ShowMsg) { ShowFromTray(); return; }
        base.WndProc(ref m);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            int on = 1;
            DwmSetWindowAttribute(Handle, 20, ref on, sizeof(int));            // barra de título oscura
            int caption = 0x00120A0B;                                           // 0x00BBGGRR = #0b0a12
            DwmSetWindowAttribute(Handle, 35, ref caption, sizeof(int));
        }
        catch { }
        // Una copia sin permisos de administrador también puede pedir que esta ventana se muestre.
        try { if (ShowMsg != 0) ChangeWindowMessageFilterEx(Handle, ShowMsg, 1, IntPtr.Zero); } catch { }
    }

    async Task InitAsync()
    {
        try
        {
            var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SugusManager", "WebView2");
            // Los sonidos de las teclas salen de la interfaz: tiene que poder sonar sin un clic previo y seguir
            // despierta con la ventana escondida o tapada por un juego.
            var opts = new CoreWebView2EnvironmentOptions(
                "--autoplay-policy=no-user-gesture-required --disable-renderer-backgrounding --disable-background-timer-throttling " +
                "--disable-backgrounding-occluded-windows --disable-features=CalculateNativeWinOcclusion,HardwareMediaKeyHandling");
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir, opts);
            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            var root = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            core.SetVirtualHostNameToFolderMapping("app.local", root, CoreWebView2HostResourceAccessKind.Allow);
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.WebMessageReceived += (_, e) =>
            {
                // Si la página ya nos habla, ya puede recibir respuestas: no esperar a NavigationCompleted
                // (una respuesta rápida a «app.init» se perdía y la interfaz se quedaba en «Iniciando…»).
                _ready = true;
                try { _bridge.Handle(e.WebMessageAsJson); } catch { }
            };
            // Los enlaces externos se abren en el navegador del sistema, no dentro de la app.
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                try
                {
                    if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps)
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });
                }
                catch { }
            };
            core.NavigationCompleted += async (_, _) =>
            {
                _ready = true;
                if (_screenshotPath != null) await ScreenshotAndExit();
            };
            _bridge.Start();
            if (_screenshotPath == null) _bridge.StartExtras();
            core.Navigate("https://app.local/index.html");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "No se pudo iniciar la interfaz (WebView2):\n\n" + ex.Message, "SugusManager", MessageBoxButtons.OK, MessageBoxIcon.Error);
            _exiting = true;
            Close();
        }
    }

    async Task ScreenshotAndExit()
    {
        try
        {
            await Task.Delay(2500);
            if (!string.IsNullOrEmpty(_screenshotPage))
            {
                await _web.CoreWebView2.ExecuteScriptAsync($"document.querySelector('[data-page=\"{_screenshotPage}\"]')?.click();");
                await Task.Delay(4500);
            }
            else await Task.Delay(2500);
            // Diagnóstico: script opcional antes de la captura (p. ej. para bajar hasta el final de la página).
            if (Environment.GetEnvironmentVariable("SUGUS_SHOT_JS") is { Length: > 0 } js)
            {
                await _web.CoreWebView2.ExecuteScriptAsync(js);
                await Task.Delay(1200);
            }
            using var fs = File.Create(_screenshotPath!);
            await _web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(_screenshotPath + ".error.txt", ex.ToString()); } catch { }
        }
        _exiting = true;
        Close();
    }
}
