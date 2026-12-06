using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text.Json;
using HidSharp;
using Microsoft.Win32;

namespace SugusManager.Services;

public sealed record BatteryDevice(string Id, string Name, string Type, int Level, bool Charging, string Via, bool Stale);

/// <summary>
/// Batería de teclado, ratón y cascos inalámbricos (lo que hacía Teclazo):
///   · Teclado AJAZZ / RongYuan: la da el servicio del driver; si no está, se pregunta al receptor 2,4 G.
///   · Ratón Compx (VXE / ATK): se pregunta al receptor.
///   · Bluetooth: Windows ya guarda el % de cualquier dispositivo conectado.
/// Cada dispositivo puede tener su propio icono junto al reloj (lo pinta la ventana con <see cref="RenderIcon"/>).
/// </summary>
public sealed class BatteryService : IDisposable
{
    readonly KeyboardService _kb;
    readonly MouseService _mouse;
    readonly object _lock = new();
    readonly Dictionary<string, (BatteryDevice Dev, DateTime Seen)> _devs = new();
    System.Threading.Timer? _timer;
    List<BatteryDevice> _bt = new();
    DateTime _lastBt = DateTime.MinValue;
    int _busy;

    public bool Enabled { get; private set; }
    /// <summary>(activado, dispositivos) cada vez que cambia algo.</summary>
    public event Action<bool, List<BatteryDevice>>? Changed;

    public BatteryService(KeyboardService kb, MouseService mouse) { _kb = kb; _mouse = mouse; }

    static readonly Dictionary<string, int> Order = new() { ["keyboard"] = 0, ["mouse"] = 1, ["headset"] = 2, ["other"] = 3 };

    public List<BatteryDevice> Devices()
    {
        lock (_lock)
            return _devs.Values.Select(v => v.Dev).OrderBy(d => Order.GetValueOrDefault(d.Type, 9)).ThenBy(d => d.Name).ToList();
    }

    public void SetEnabled(bool on)
    {
        Enabled = on;
        _timer?.Dispose(); _timer = null;
        if (on)
        {
            _lastBt = DateTime.MinValue;
            _timer = new System.Threading.Timer(_ => Poll(), null, 500, 60_000);
        }
        else { lock (_lock) _devs.Clear(); Raise(); }
    }

    void Raise() { try { Changed?.Invoke(Enabled, Enabled ? Devices() : new List<BatteryDevice>()); } catch { } }

    public List<BatteryDevice> Poll()
    {
        if (!Enabled || Interlocked.Exchange(ref _busy, 1) == 1) return Devices();
        try
        {
            var now = DateTime.UtcNow;
            bool needBt = now - _lastBt > TimeSpan.FromMinutes(5);       // Bluetooth abre PowerShell: solo cada 5 minutos
            if (needBt) { _bt = ReadBluetooth(); _lastBt = now; }
            var found = new List<(BatteryDevice Dev, bool Offline)>();
            try { if (ReadKeyboard() is { } k) found.Add(k); } catch { }
            try { if (ReadMouse() is { } m) found.Add(m); } catch { }
            foreach (var b in _bt) found.Add((b, false));
            if (!Enabled) return new List<BatteryDevice>();

            lock (_lock)
            {
                var live = new HashSet<string>();
                foreach (var (d, offline) in found)
                {
                    live.Add(d.Id);
                    if (offline)
                    {
                        // El receptor está pero el dispositivo duerme: se conserva la última lectura (hasta 6 horas).
                        if (_devs.TryGetValue(d.Id, out var old) && now - old.Seen < TimeSpan.FromHours(6)) _devs[d.Id] = (old.Dev with { Stale = true }, old.Seen);
                        else _devs.Remove(d.Id);
                    }
                    else _devs[d.Id] = (d, now);
                }
                // Los que han desaparecido (desconectados) se quitan a los 3 minutos.
                foreach (var id in _devs.Keys.ToList())
                {
                    if (live.Contains(id)) continue;
                    if (now - _devs[id].Seen > TimeSpan.FromMinutes(3) || (needBt && id.StartsWith("bt:"))) _devs.Remove(id);
                }
            }
        }
        catch { }
        finally { Interlocked.Exchange(ref _busy, 0); Raise(); }
        return Devices();
    }

    /* ───────── Teclado ───────── */

    (BatteryDevice, bool)? ReadKeyboard()
    {
        var st = _kb.Current;
        if (st.Found)
        {
            if (!st.Wireless || st.Battery is not int b || b <= 0 || b > 100) return null;
            return (new BatteryDevice("kb", string.IsNullOrWhiteSpace(st.Model) ? "Teclado inalámbrico" : st.Model, "keyboard", b, false, "Receptor 2.4G", false), !st.Online);
        }
        return ReadRongyuanDongle();
    }

    /// <summary>Receptor RongYuan sin el servicio del driver: informe «feature» de 65 bytes, comando 0xF7 (estado del receptor).</summary>
    static (BatteryDevice, bool)? ReadRongyuanDongle()
    {
        foreach (var d in DeviceList.Local.GetHidDevices(0x3151))
        {
            try
            {
                if (d.GetMaxFeatureReportLength() != 65) continue;
                bool vendor = false;
                foreach (var item in d.GetReportDescriptor().DeviceItems) foreach (var u in item.Usages.GetAllValues()) if (u == 0xFFFF0002) vendor = true;
                if (!vendor || !d.TryOpen(out var s)) continue;
                using (s)
                {
                    var req = new byte[65]; req[1] = 0xF7; req[8] = (byte)(255 - 0xF7);
                    s.SetFeature(req);
                    Thread.Sleep(40);
                    var r = new byte[65];
                    s.GetFeature(r);
                    int level = r[3];
                    if (level <= 0 || level > 100) continue;
                    string name = ""; try { name = (d.GetProductName() ?? "").Replace("\0", "").Trim(); } catch { }
                    if (name.Length == 0 || name.StartsWith('(')) name = "2.4G Wireless Keyboard";
                    return (new BatteryDevice($"usb:{d.VendorID}:{d.ProductID}", name, name.Contains("mouse", StringComparison.OrdinalIgnoreCase) ? "mouse" : "keyboard",
                        level, r[4] == 1, "Receptor 2.4G", false), false);
                }
            }
            catch { }
        }
        return null;
    }

    /* ───────── Ratón ───────── */

    (BatteryDevice, bool)? ReadMouse()
    {
        var m = _mouse.BatteryQuick();
        if (m is not { } q) return null;
        string name = string.IsNullOrWhiteSpace(q.Name) || q.Name.StartsWith('(') ? "Ratón inalámbrico" : q.Name;
        return (new BatteryDevice("mouse", name, "mouse", q.Level, q.Charging, "Receptor 2.4G", false), !q.Online);
    }

    /* ───────── Bluetooth (cualquier marca) ───────── */

    const string PsBt = """
        $ErrorActionPreference = 'SilentlyContinue'
        $KB = '{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2'
        $KC = '{83DA6326-97A6-4088-9453-A1923F573B29} 15'
        $KD = '{2BD67D8B-8BEB-48D5-87E0-6CDA3428040A} 10'
        $all = @(Get-PnpDevice -PresentOnly | Where-Object { $_.InstanceId -match '^(BTHENUM|BTHLE|BTHLEDEVICE|BTHHFENUM)\\' })
        $out = @()
        foreach ($d in $all) {
          if ($d.InstanceId -notmatch '^(BTHENUM|BTHLE)\\DEV_([0-9A-F]{12})') { continue }
          $mac = $Matches[2]
          $con = (Get-PnpDeviceProperty -InstanceId $d.InstanceId -KeyName $KC).Data
          if ($con -ne $true) { continue }
          $bat = $null
          foreach ($n in $all) {
            if ($n.InstanceId -notmatch $mac) { continue }
            $v = (Get-PnpDeviceProperty -InstanceId $n.InstanceId -KeyName $KB).Data
            if ($v -ne $null) { $bat = [int]$v; break }
          }
          if ($bat -eq $null) { continue }
          $cod = (Get-PnpDeviceProperty -InstanceId $d.InstanceId -KeyName $KD).Data
          $out += [pscustomobject]@{ mac = $mac; name = $d.FriendlyName; level = $bat; cod = [int64]$cod }
        }
        ConvertTo-Json -Compress -InputObject @($out)
        """;

    static string GuessType(string? name, long cod)
    {
        if (cod != 0)
        {
            long major = (cod >> 8) & 0x1f, minor = (cod >> 6) & 0x3;
            if (major == 4) return "headset";
            if (major == 5) return minor == 2 ? "mouse" : minor != 0 ? "keyboard" : GuessType(name, 0);
        }
        string n = (name ?? "").ToLowerInvariant();
        if (System.Text.RegularExpressions.Regex.IsMatch(n, @"mouse|rat[oó]n|\bmx\b|g\d{3}|viper|deathadder|pulsefire")) return "mouse";
        if (System.Text.RegularExpressions.Regex.IsMatch(n, @"key|teclado|\bkb\b|k\d{2,3}\b")) return "keyboard";
        if (System.Text.RegularExpressions.Regex.IsMatch(n, @"bud|head|auricular|casco|earphone|earbud|airpod|tws|pods|sound|audio|jbl|sony|wh-|wf-")) return "headset";
        return "other";
    }

    static List<BatteryDevice> ReadBluetooth()
    {
        var list = new List<BatteryDevice>();
        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", PsBt }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(60_000)) { try { p.Kill(true); } catch { } return list; }
            string json = stdout.Result.Trim();
            if (json.Length == 0) return list;
            using var doc = JsonDocument.Parse(json);
            var arr = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToList() : new List<JsonElement> { doc.RootElement };
            foreach (var x in arr)
            {
                if (x.ValueKind != JsonValueKind.Object || !x.TryGetProperty("mac", out var mac) || mac.ValueKind != JsonValueKind.String) continue;
                string name = x.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String ? nm.GetString() ?? "Bluetooth" : "Bluetooth";
                int level = x.TryGetProperty("level", out var lv) && lv.ValueKind == JsonValueKind.Number ? lv.GetInt32() : 0;
                long cod = x.TryGetProperty("cod", out var cd) && cd.ValueKind == JsonValueKind.Number ? cd.GetInt64() : 0;
                list.Add(new BatteryDevice("bt:" + mac.GetString(), name, GuessType(name, cod), Math.Clamp(level, 0, 100), false, "Bluetooth", false));
            }
        }
        catch { }
        return list;
    }

    public void Dispose() { try { _timer?.Dispose(); } catch { } }

    /* ───────── Icono para la barra de tareas ─────────
       Arriba el dispositivo (teclado / ratón / cascos) dibujado en macizo para que se vea de un vistazo, y debajo
       una pila horizontal gruesa rellena según el %, en verde, ámbar o rojo.
       Se dibuja sobre un lienzo de 16×16 unidades con antialias 4×4. */

    delegate bool Shape(double x, double y);

    static Shape RRect(double x0, double y0, double x1, double y1, double r) => (x, y) =>
    {
        if (x < x0 || x > x1 || y < y0 || y > y1) return false;
        double cx = Math.Min(Math.Max(x, x0 + r), x1 - r), cy = Math.Min(Math.Max(y, y0 + r), y1 - r);
        return (x - cx) * (x - cx) + (y - cy) * (y - cy) <= r * r;
    };
    static Shape Ellipse(double cx, double cy, double rx, double ry) => (x, y) => Math.Pow((x - cx) / rx, 2) + Math.Pow((y - cy) / ry, 2) <= 1;
    static Shape Minus(Shape a, Shape b) => (x, y) => a(x, y) && !b(x, y);
    static Shape Union(params Shape[] fs) => (x, y) => { foreach (var f in fs) if (f(x, y)) return true; return false; };
    static Shape Outline(double x0, double y0, double x1, double y1, double r, double t) =>
        Minus(RRect(x0, y0, x1, y1, r), RRect(x0 + t, y0 + t, x1 - t, y1 - t, Math.Max(0, r - t)));

    static Shape Glyph(string type)
    {
        switch (type)
        {
            case "keyboard":
            {
                // cuerpo macizo con las teclas «caladas»
                var holes = new List<Shape>();
                for (int i = 0; i < 4; i++) holes.Add(RRect(2.2 + i * 3.1, 2.9, 4.5 + i * 3.1, 4.7, 0.4));
                holes.Add(RRect(4.4, 5.9, 11.6, 7.5, 0.5));
                return Minus(RRect(0.3, 1.0, 15.7, 9.3, 1.7), Union(holes.ToArray()));
            }
            case "mouse":
                return Minus(Ellipse(8.0, 4.9, 4.3, 4.7), RRect(7.3, 1.6, 8.7, 4.4, 0.7));
            case "headset":
            {
                var arc = Minus(Ellipse(8.0, 5.6, 6.6, 5.4), Ellipse(8.0, 5.6, 4.7, 3.7));
                return Union((x, y) => y <= 5.8 && arc(x, y), RRect(1.2, 4.6, 4.9, 9.4, 1.3), RRect(11.1, 4.6, 14.8, 9.4, 1.3));
            }
            default:
                return Minus(Ellipse(8.0, 5.0, 4.4, 4.4), Ellipse(8.0, 5.0, 2.2, 2.2));
        }
    }

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

    /// <summary>¿La barra de tareas es clara? (para dibujar el icono en negro o en blanco)</summary>
    public static bool LightTaskbar()
    {
        try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) is int v && v == 1; }
        catch { return false; }
    }

    public static Icon RenderIcon(string type, int level, bool light, int size)
    {
        size = Math.Clamp(size, 16, 64);
        double s = size / 16.0, lv = Math.Clamp(level, 0, 100) / 100.0;
        const double left = 0.3, right = 14.5;      // la pila: una barra gruesa, sin contornos finos (a 16 px no se veían)
        var fg = light ? Color.FromArgb(16, 16, 16) : Color.White;
        var fill = level > 50 ? Color.FromArgb(48, 224, 104) : level > 20 ? Color.FromArgb(255, 178, 0) : Color.FromArgb(255, 66, 56);
        if (light) fill = level > 50 ? Color.FromArgb(22, 163, 74) : level > 20 ? Color.FromArgb(217, 119, 6) : Color.FromArgb(220, 38, 38);
        var layers = new (Shape Shape, Color Col)[]
        {
            (Glyph(type), fg),
            (RRect(left, 10.6, right, 15.8, 1.3), Color.FromArgb(light ? 70 : 95, fg)),                 // fondo de la pila, atenuado
            (lv > 0 ? RRect(left, 10.6, Math.Max(left + 3.0, left + (right - left) * lv), 15.8, 1.3) : (_, _) => false, fill),
        };
        const int N = 4;
        using var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        for (int py = 0; py < size; py++)
            for (int px = 0; px < size; px++)
            {
                double r = 0, g = 0, b = 0, a = 0;
                foreach (var (shape, col) in layers)
                {
                    int hit = 0;
                    for (int sy = 0; sy < N; sy++) for (int sx = 0; sx < N; sx++)
                        if (shape((px + (sx + 0.5) / N) / s, (py + (sy + 0.5) / N) / s)) hit++;
                    if (hit == 0) continue;
                    double ca = hit / (double)(N * N) * (col.A / 255.0);
                    r = col.R * ca + r * (1 - ca); g = col.G * ca + g * (1 - ca); b = col.B * ca + b * (1 - ca);
                    a = ca + a * (1 - ca);
                }
                bmp.SetPixel(px, py, a > 0
                    ? Color.FromArgb((int)Math.Round(a * 255), (int)Math.Round(r / a), (int)Math.Round(g / a), (int)Math.Round(b / a))
                    : Color.Transparent);
            }
        IntPtr h = bmp.GetHicon();
        try { using var tmp = Icon.FromHandle(h); return (Icon)tmp.Clone(); }
        finally { DestroyIcon(h); }
    }
}
