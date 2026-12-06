using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using SugusManager.Services;

namespace SugusManager;

/// <summary>Enrutador de comandos entre la interfaz web y los servicios nativos.</summary>
public sealed class Bridge : IDisposable
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals | JsonNumberHandling.AllowReadingFromString,
    };

    public const string Version = "2.0.0";

    public readonly SettingsStore Settings = new();
    public readonly HardwareService Hardware;
    public readonly KeyboardService Keyboard = new();
    public readonly MouseService Mouse = new();
    public readonly SugusManager.Services.Brands.BrandService Brands = new();
    public readonly AuraService Aura = new();
    public readonly GpuOcService GpuOc = new();
    public readonly ProcessService Processes = new();
    // Lo que viene de Teclazo: teclas y clics de todo Windows, packs de sonido y batería de los periféricos.
    public readonly InputService Input = new();
    public readonly SoundPackService Packs = new();
    public readonly BatteryService Battery;
    public readonly StressService Stress = new();
    readonly HardwareInfo _hwInfo;
    readonly Dictionary<string, Func<JsonElement, object?>> _cmds;

    /// <summary>Envía un JSON a la interfaz (lo conecta la ventana).</summary>
    public Action<string>? Post;
    public Action? RequestClose;
    /// <summary>Ejecuta algo en el hilo de la ventana (diálogos de archivo). Lo conecta la ventana.</summary>
    public Func<Func<object?>, object?>? RunOnUi;

    /* ───────── Sonidos: silencio y si hace falta escuchar las teclas ───────── */
    public bool Muted { get; private set; }
    public event Action<bool>? MuteChanged;
    bool _uiVisible = true;
    /// <summary>La ventana avisa de si está a la vista: silenciada y escondida no hace falta mandar teclas a la interfaz.</summary>
    public bool UiVisible { get => _uiVisible; set { _uiVisible = value; Input.Active = !Muted || value; } }
    void SetMute(bool m)
    {
        Muted = m; Input.Active = !m || _uiVisible;
        try { MuteChanged?.Invoke(m); } catch { }
    }
    /// <summary>Desde el menú de la bandeja: la interfaz es la que cambia el estado y lo confirma con tz.setMute.</summary>
    public void ToggleMute() => Emit("tz.toggleMute", new { });

    public void SetBattery(bool on)
    {
        Settings.Set("battery", on);
        Battery.SetEnabled(on);
    }

    public Bridge()
    {
        _hwInfo = SystemInfo.Read();
        Hardware = new HardwareService(Settings.GetFans(), _hwInfo.Board.StartsWith("ASUS", StringComparison.OrdinalIgnoreCase)) { SaveFans = Settings.SetFans };
        Hardware.Updated += s => Emit("sensors", s);
        Keyboard.StatusChanged += s => Emit("kbStatus", s);
        Aura.TempSource = () => (Hardware.Last?.Cpu.Temp, Hardware.Last?.Gpu.Temp);
        Battery = new BatteryService(Keyboard, Mouse);
        Battery.Changed += (enabled, devices) => Emit("tz.battery", new { enabled, devices });
        // Los códigos de tecla son ASCII simple: se monta el JSON a mano para no gastar nada por pulsación.
        Input.Key += (code, type) => Post?.Invoke("{\"event\":\"tz.key\",\"data\":{\"code\":\"" + code + "\",\"type\":\"" + type + "\"}}");
        Input.Mouse += (code, type) => Post?.Invoke("{\"event\":\"tz.mouse\",\"data\":{\"code\":\"" + code + "\",\"type\":\"" + type + "\"}}");
        Stress.CpuTemp = () => Hardware.Last?.Cpu.Temp;
        Stress.Progress += s => Emit("oc.stress", s);

        _cmds = new()
        {
            ["app.init"] = _ => new
            {
                version = Version,
                isAdmin = SystemInfo.IsAdmin(),
                pawnIo = SystemInfo.PawnIoInstalled(),
                hardware = _hwInfo,
                settings = Settings.Snapshot(),
            },
            ["app.relaunchAdmin"] = _ => { RelaunchAsAdmin(); return true; },
            ["settings.set"] = a => Settings.Patch(a.TryGetProperty("patch", out var p) ? p : a),

            ["fans.get"] = _ => Hardware.GetFanConfig(),
            ["fans.set"] = a => { Hardware.SetFan(a.Deserialize<FanConfig>(Json) ?? throw new ArgumentException("Datos no válidos.")); return true; },

            ["proc.list"] = _ => new { items = Processes.List() },
            ["proc.kill"] = a =>
            {
                var pids = a.GetProperty("pids").EnumerateArray().Select(x => x.GetInt32()).ToList();
                var (killed, failed) = Processes.Kill(pids);
                return new { killed, failed };
            },
            ["boost.trimRam"] = _ => new { freedMb = Processes.TrimRam() },

            ["aura.status"] = _ => Aura.Status(),
            ["aura.apply"] = a => { Aura.Apply(a.Deserialize<AuraRequest>(Json) ?? new AuraRequest()); return true; },
            ["aura.release"] = _ => { Aura.Release(); return true; },

            ["periph.list"] = _ => new { items = PeripheralService.List() },
            ["audio.list"] = _ => AudioService.List(),
            ["audio.setVolume"] = a => AudioService.SetVolume(a.GetProperty("id").GetString() ?? "", Num(a, "volume") is double v ? (int)v : null, a.TryGetProperty("mute", out var m) && m.ValueKind is JsonValueKind.True or JsonValueKind.False ? m.GetBoolean() : null),
            ["audio.setDefault"] = a => AudioService.SetDefault(a.GetProperty("id").GetString() ?? ""),
            ["brand.info"] = a => Brands.Info(a),
            ["brand.apply"] = a => Brands.Apply(a),
            ["mouse.status"] = _ => Mouse.Status(),
            ["mouse.read"] = _ => Mouse.Read(),
            ["mouse.apply"] = a => Mouse.Apply(a),

            ["kb.status"] = _ => Keyboard.Refresh(),
            ["kb.read"] = a => Keyboard.Read(a.ValueKind == JsonValueKind.Object && a.TryGetProperty("force", out var f) && f.ValueKind == JsonValueKind.True),
            ["kb.setLed"] = a => { Keyboard.SetLed(a); return true; },
            ["kb.apply"] = a => Keyboard.Apply(a),

            ["oc.get"] = _ => OcGet(),
            ["oc.gpuApply"] = a => GpuOc.Apply(Num(a, "coreOffset"), Num(a, "memOffset"), Num(a, "powerLimit"), Num(a, "tempLimit"), Num(a, "voltBoost")),
            ["oc.gpuReset"] = _ => GpuOc.Reset(),
            ["oc.gpuVolt"] = _ => new { mv = GpuOc.Voltage() },
            ["oc.cpuSet"] = a => CpuPowerService.Set(Settings, Int(a, "boost"), Int(a, "minState"), Int(a, "maxState"), Int(a, "parking")),
            ["oc.cpuRestore"] = _ => CpuPowerService.Restore(Settings),
            ["oc.stressStart"] = a => Stress.Start(Int(a, "seconds") ?? 60, Int(a, "threads") ?? 0, Num(a, "tempLimit") ?? 95),
            ["oc.stressStop"] = _ => { Stress.Stop(); return true; },
            ["oc.stressState"] = _ => Stress.State,

            ["tz.packs"] = _ => new { items = Packs.List() },
            ["tz.packRead"] = a => new { b64 = Packs.ReadFile(Str(a, "dir"), Str(a, "file")) },
            ["tz.packImport"] = _ =>
            {
                var files = RunOnUi?.Invoke(() =>
                {
                    using var d = new OpenFileDialog { Title = "Importar packs de sonido (.zip)", Filter = "Packs de sonido (*.zip)|*.zip", Multiselect = true };
                    return d.ShowDialog() == DialogResult.OK ? d.FileNames : Array.Empty<string>();
                }) as string[] ?? Array.Empty<string>();
                return Packs.Import(files);
            },
            ["tz.packOpen"] = _ => { Packs.OpenFolder(); return true; },
            ["tz.setMute"] = a => { SetMute(Bool(a, "mute")); return true; },
            ["tz.battery"] = _ => new { enabled = Battery.Enabled, devices = Battery.Devices() },
            ["tz.setBattery"] = a => { SetBattery(Bool(a, "on")); return Battery.Enabled; },
            ["tz.batteryRefresh"] = _ => Battery.Poll(),
            // Diagnóstico (--call tz.inputTest): escucha unos segundos y devuelve lo que ha llegado del teclado y el ratón.
            ["tz.inputTest"] = _ =>
            {
                var seen = new List<string>();
                void K(string code, string type) { lock (seen) if (seen.Count < 40) seen.Add(type + ":" + code); }
                Input.Key += K; Input.Mouse += K;
                Input.Active = true; Input.Start();
                Thread.Sleep(4000);
                Input.Key -= K; Input.Mouse -= K;
                lock (seen) return new { events = seen.ToArray() };
            },
            ["oc.setPlan"] = a => { PowerService.SetPlan(a.GetProperty("guid").GetString() ?? ""); return true; },
            ["oc.addUltimatePlan"] = _ => { PowerService.AddUltimate(); return true; },
            ["oc.rebootBios"] = _ => { PowerService.RebootToBios(); return true; },

            ["win.list"] = _ => WindowsTweaks.List(),
            ["win.set"] = a => WindowsTweaks.Set(Str(a, "id"), Bool(a, "on")),
            ["win.restore"] = _ => WindowsTweaks.Restore(),
            ["win.info"] = _ => WindowsTweaks.Info(),
            ["win.tool"] = a => { WindowsTweaks.OpenTool(Str(a, "id")); return true; },
            ["win.repair"] = _ => { WindowsTweaks.Repair(); return true; },
            ["win.restartExplorer"] = _ => { WindowsTweaks.RestartExplorer(); return true; },
            ["win.restorePoint"] = _ => { WindowsTweaks.CreateRestorePoint(); return true; },
            ["win.reboot"] = _ => { PowerService.Run("shutdown.exe", "/r /t 5"); return true; },

            ["startup.list"] = _ => new { items = StartupService.List(), isAdmin = SystemInfo.IsAdmin() },
            ["startup.set"] = a => { StartupService.SetEnabled(Str(a, "id"), Bool(a, "enabled")); return true; },
            ["startup.reveal"] = a => { StartupService.Reveal(Str(a, "id")); return true; },

            ["clean.scan"] = _ => CleanupService.Scan(),
            ["clean.run"] = a => CleanupService.Clean(a.GetProperty("ids").EnumerateArray().Select(x => x.GetString() ?? "").ToList()),

            ["net.info"] = _ => NetworkService.Info(),
            ["net.ping"] = a => NetworkService.Ping(a.ValueKind == JsonValueKind.Object && a.TryGetProperty("host", out var h) ? h.GetString() : null).GetAwaiter().GetResult(),
            ["net.speed"] = _ => NetworkService.SpeedTest().GetAwaiter().GetResult(),
            ["net.publicIp"] = _ => new { ip = NetworkService.PublicIp().GetAwaiter().GetResult() },
            ["net.setDns"] = a => { NetworkService.SetDns(Str(a, "adapter"), Str(a, "preset")); return true; },
            ["net.flushDns"] = _ => { NetworkService.FlushDns(); return true; },
            ["net.renew"] = _ => { NetworkService.Renew(); return true; },
            ["net.reset"] = _ => { NetworkService.ResetStack(); return true; },

            ["app.autostart"] = _ => new { enabled = AppService.AutostartEnabled() },
            ["app.setAutostart"] = a => { AppService.SetAutostart(Bool(a, "on")); return new { enabled = AppService.AutostartEnabled() }; },
            ["app.checkUpdate"] = _ => AppService.CheckUpdate(Version).GetAwaiter().GetResult(),
            ["app.openData"] = _ => { AppService.OpenDataDir(); return true; },
            ["app.testAlert"] = _ => { Notify?.Invoke(AppService.Texts(Lang).HotTitle, "CPU 95 °C"); return true; },
        };
        Hardware.Updated += CheckAlerts;
    }

    static string Str(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : throw new ArgumentException("Falta el dato: " + name);
    static bool Bool(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    /* ───────── Avisos de temperatura (globo de la bandeja) ───────── */
    /// <summary>Lo conecta la ventana para mostrar avisos de Windows: (título, texto).</summary>
    public event Action<string, string>? Notify;
    public string? Lang => Settings.Get("lang")?.GetValue<string>();
    readonly Dictionary<string, DateTime> _lastAlert = new();
    readonly Dictionary<string, int> _hotCount = new();

    void CheckAlerts(Snapshot s)
    {
        try
        {
            if (Settings.Get("alerts") is not System.Text.Json.Nodes.JsonObject al || al["on"]?.GetValue<bool>() != true) return;
            double cpuMax = al["cpu"]?.GetValue<double>() ?? 90, gpuMax = al["gpu"]?.GetValue<double>() ?? 85;
            Check("CPU", s.Cpu.Temp, cpuMax);
            Check("GPU", s.Gpu.Temp, gpuMax);
        }
        catch { }

        void Check(string what, double? t, double max)
        {
            // Hacen falta 5 lecturas seguidas por encima del límite (evita avisos por picos) y como mucho un aviso cada 10 min.
            int n = t is double v && v >= max ? _hotCount.GetValueOrDefault(what) + 1 : 0;
            _hotCount[what] = n;
            if (n < 5) return;
            if (_lastAlert.TryGetValue(what, out var last) && DateTime.UtcNow - last < TimeSpan.FromMinutes(10)) return;
            _lastAlert[what] = DateTime.UtcNow;
            Notify?.Invoke(AppService.Texts(Lang).HotTitle, $"{what}: {Math.Round(t!.Value)} °C");
        }
    }

    public void Start()
    {
        Hardware.Start();
        Task.Run(AppService.FixAutostartPath);
        // Lectura previa del teclado en segundo plano: así la página de Periféricos abre al instante.
        Task.Run(async () =>
        {
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(i == 0 ? 4000 : 30000);
                try { Keyboard.Read(); return; } catch { }
            }
        });
        // Diagnóstico: a los pocos segundos de arrancar se guarda una lectura completa junto a los ajustes.
        Task.Run(async () =>
        {
            await Task.Delay(8000);
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SugusManager");
                var diag = new { fecha = DateTime.Now, isAdmin = SystemInfo.IsAdmin(), pawnIo = SystemInfo.PawnIoInstalled(), error = Hardware.OpenError, snapshot = Hardware.Last };
                File.WriteAllText(Path.Combine(dir, "diagnostico.json"), JsonSerializer.Serialize(diag, new JsonSerializerOptions(Json) { WriteIndented = true }));
            }
            catch { }
        });
    }

    static double? Num(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    static int? Int(JsonElement a, string name) => Num(a, name) is double d ? (int)Math.Round(d) : null;

    object OcGet() => new
    {
        gpu = GpuOc.Get(),
        power = new { plans = PowerService.Plans() },
        cpu = new { name = _hwInfo.Cpu, threads = Environment.ProcessorCount, tuning = CpuPowerService.Get(Settings) },
        ram = new { speed = _hwInfo.RamSpeed, modules = _hwInfo.RamModules.Count },
        stress = Stress.State,
        autoNote = _ocAutoNote,
    };

    /* ───────── Extras de la app con ventana: sonidos, batería y overclock al arrancar ───────── */
    string? _ocAutoNote;
    volatile bool _extras;

    /// <summary>Solo lo llama la ventana principal (no los modos de diagnóstico por línea de comandos).</summary>
    public void StartExtras()
    {
        if (_extras) return;
        _extras = true;
        Input.Start();
        if (Settings.Flag("battery")) Task.Run(async () => { await Task.Delay(1500); Battery.SetEnabled(true); });
        Task.Run(AutoOc);
    }

    /// <summary>
    /// Vuelve a aplicar el overclock de GPU guardado. Si la vez anterior el PC no aguantó ni un minuto
    /// después de aplicarlo (cuelgue o reinicio), se desactiva solo para no entrar en un bucle.
    /// </summary>
    async Task AutoOc()
    {
        try
        {
            if (Settings.Get("ocAuto") is not System.Text.Json.Nodes.JsonObject a || a["on"]?.GetValue<bool>() != true) return;
            if (Settings.Flag("ocAutoPending"))
            {
                a["on"] = false;
                Settings.Set("ocAuto", a); Settings.Set("ocAutoPending", false);
                _ocAutoNote = "El overclock automático se ha desactivado: la última vez el PC se apagó o se colgó justo después de aplicarlo.";
                await Task.Delay(9000);
                Notify?.Invoke("SugusManager", _ocAutoNote);
                return;
            }
            double? N(string k) { try { return a[k]?.GetValue<double>(); } catch { return null; } }
            await Task.Delay(7000);
            if (!SystemInfo.IsAdmin()) return;
            Settings.Set("ocAutoPending", true);
            GpuOc.Apply(N("core"), N("mem"), N("pow"), N("tmp"), N("volt"));
            Emit("oc.auto", new { applied = true });
            await Task.Delay(60000);
            Settings.Set("ocAutoPending", false);
        }
        catch (Exception ex)
        {
            try { Settings.Set("ocAutoPending", false); } catch { }
            _ocAutoNote = "No se ha podido aplicar el overclock automático: " + ex.Message;
        }
    }

    void RelaunchAsAdmin()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("No se pudo localizar el ejecutable.");
        try
        {
            Process.Start(new ProcessStartInfo(exe, "--wait-previous") { UseShellExecute = true, Verb = "runas" });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException("Has cancelado el permiso de administrador.");
        }
        RequestClose?.Invoke();
    }

    public void Emit(string evt, object data)
    {
        try { Post?.Invoke(JsonSerializer.Serialize(new { @event = evt, data }, Json)); } catch { }
    }

    /// <summary>Procesa un mensaje de la interfaz en un hilo de trabajo y responde con el mismo id.</summary>
    public void Handle(string json)
    {
        Task.Run(() =>
        {
            long id = 0;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                id = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64() : 0;
                string cmd = root.GetProperty("cmd").GetString() ?? "";
                var args = root.TryGetProperty("args", out var a) && a.ValueKind != JsonValueKind.Null ? a.Clone() : default;
                if (!_cmds.TryGetValue(cmd, out var fn)) throw new InvalidOperationException("Comando desconocido: " + cmd);
                var result = fn(args);
                Post?.Invoke(JsonSerializer.Serialize(new { id, ok = true, result }, Json));
            }
            catch (Exception ex)
            {
                var e = ex is AggregateException ag && ag.InnerException != null ? ag.InnerException : ex;
                Post?.Invoke(JsonSerializer.Serialize(new { id, ok = false, error = e.Message }, Json));
            }
        });
    }

    /// <summary>Ejecuta un comando de forma directa (modos de diagnóstico).</summary>
    public object? Invoke(string cmd, string argsJson = "{}")
    {
        using var doc = JsonDocument.Parse(argsJson);
        return _cmds[cmd](doc.RootElement.Clone());
    }

    public void Dispose()
    {
        // Cierre limpio: el overclock automático no tuvo la culpa de nada.
        try { if (_extras && Settings.Flag("ocAutoPending")) Settings.Set("ocAutoPending", false); } catch { }
        try { Stress.Dispose(); } catch { }
        try { Input.Dispose(); } catch { }
        try { Battery.Dispose(); } catch { }
        try { Aura.Dispose(); } catch { }
        try { Keyboard.Dispose(); } catch { }
        try { Hardware.Dispose(); } catch { }
    }
}
