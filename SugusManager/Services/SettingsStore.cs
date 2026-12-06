using System.Text.Json;
using System.Text.Json.Nodes;

namespace SugusManager.Services;

/// <summary>Ajustes persistentes en %APPDATA%\SugusManager\settings.json (un objeto JSON libre).</summary>
public sealed class SettingsStore
{
    readonly string _file;
    readonly object _lock = new();
    JsonObject _data;

    public SettingsStore()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var dir = Path.Combine(appData, "SugusManager");
        Directory.CreateDirectory(dir);
        _file = Path.Combine(dir, "settings.json");
        ImportOldApps(appData, dir);
        _data = Load();
        Defaults(appData);
    }

    /// <summary>
    /// La primera vez se copian los ajustes de Centro de Mando (curvas de ventiladores, cuentas atrás, clima…)
    /// y su copia de seguridad de Windows, para no tener que configurarlo todo otra vez. Los originales no se tocan.
    /// </summary>
    void ImportOldApps(string appData, string dir)
    {
        try
        {
            if (File.Exists(_file)) return;
            var old = Path.Combine(appData, "CentroDeMando");
            foreach (var name in new[] { "settings.json", "windows-backup.json" })
            {
                var src = Path.Combine(old, name);
                if (File.Exists(src)) File.Copy(src, Path.Combine(dir, name), false);
            }
        }
        catch { }
    }

    JsonObject Load()
    {
        try
        {
            if (File.Exists(_file) && JsonNode.Parse(File.ReadAllText(_file)) is JsonObject o) return o;
        }
        catch { }
        return new JsonObject();
    }

    void Defaults(string appData)
    {
        // Cuentas atrás: lista libre { name, date }. Versiones anteriores guardaban solo "gtaDate".
        if (_data["countdowns"] is not JsonArray)
        {
            var date = _data["gtaDate"]?.GetValue<string>() ?? "2026-11-19T00:00:00";
            _data["countdowns"] = new JsonArray(new JsonObject { ["name"] = "GTA VI", ["date"] = date });
            _data["countdownIndex"] = 0;
        }
        _data.Remove("gtaDate");
        _data["countdownIndex"] ??= 0;
        // Sin ubicación por defecto: la interfaz pide al usuario que elija la suya.
        _data["cleanList"] ??= new JsonArray();
        _data["ocAccepted"] ??= false;
        _data["fans"] ??= new JsonArray();
        // Batería de los periféricos junto al reloj: se hereda lo que estuviera puesto en Teclazo.
        if (_data["battery"] is null)
        {
            bool on = true;
            try
            {
                var tz = Path.Combine(appData, "Teclazo", "teclazo-ajustes.json");
                if (File.Exists(tz) && JsonNode.Parse(File.ReadAllText(tz)) is JsonObject o && o["battery"] is JsonValue v) on = v.GetValue<bool>();
            }
            catch { }
            _data["battery"] = on;
        }
        // En esta app los sonidos tienen que seguir al cerrar la ventana.
        _data["closeToTray"] ??= true;
    }

    void Save()
    {
        try { File.WriteAllText(_file, _data.ToJsonString(new JsonSerializerOptions { WriteIndented = true })); } catch { }
    }

    /// <summary>Copia de un ajuste concreto (o null si no existe).</summary>
    public JsonNode? Get(string name)
    {
        lock (_lock) return _data[name] is JsonNode n ? JsonNode.Parse(n.ToJsonString()) : null;
    }

    /// <summary>Guarda un ajuste desde el código nativo.</summary>
    public void Set(string name, JsonNode? value)
    {
        lock (_lock)
        {
            _data[name] = value is null ? null : JsonNode.Parse(value.ToJsonString());
            Save();
        }
    }

    public bool Flag(string name)
    {
        lock (_lock) { try { return _data[name]?.GetValue<bool>() == true; } catch { return false; } }
    }

    public JsonNode Snapshot()
    {
        lock (_lock) return JsonNode.Parse(_data.ToJsonString())!;
    }

    public JsonNode Patch(JsonElement patch)
    {
        lock (_lock)
        {
            if (patch.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in patch.EnumerateObject())
                {
                    if (p.NameEquals("fans")) continue;                 // los ventiladores se guardan por su propio comando
                    _data[p.Name] = JsonNode.Parse(p.Value.GetRawText());
                }
                Save();
            }
            return JsonNode.Parse(_data.ToJsonString())!;
        }
    }

    public List<FanConfig> GetFans()
    {
        lock (_lock)
        {
            try { return _data["fans"].Deserialize<List<FanConfig>>(Bridge.Json) ?? new(); } catch { return new(); }
        }
    }

    public void SetFans(List<FanConfig> fans)
    {
        lock (_lock)
        {
            _data["fans"] = JsonSerializer.SerializeToNode(fans, Bridge.Json);
            Save();
        }
    }
}
