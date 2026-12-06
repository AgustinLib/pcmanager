using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SugusManager.Services;

/// <summary>
/// Packs de sonido grabados de Teclazo (formato MechVibes v2: config.json + audio).
/// Los que vienen con la app están en la carpeta «Sonidos» junto al ejecutable (Sonidos\Teclado, Sonidos\Mouse);
/// los que importa el usuario se guardan en %APPDATA%\SugusManager\Sonidos. También se leen los que
/// hubiera importado con el Teclazo original (%APPDATA%\Teclazo).
/// </summary>
public sealed class SoundPackService
{
    public sealed record Pack(
        string Dir, string Name, string Author, string Kind, string Method,
        [property: JsonPropertyName("audio_file")] string? AudioFile,
        List<string> Profiles, double Volume, JsonElement Definitions,
        [property: JsonIgnore] string Fp);

    public sealed record ImportResult(List<string> Added, List<string> Failed, List<string> Skipped);

    static readonly string Bundled = Path.Combine(AppContext.BaseDirectory, "Sonidos");
    static readonly string UserDir = Path.Combine(AppService.DataDir, "Sonidos");
    static readonly string AppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    static readonly string[] Legacy = { Path.Combine(AppData, "Teclazo", "Sonidos"), Path.Combine(AppData, "Teclazo", "packs") };

    readonly object _lock = new();
    readonly Dictionary<string, string> _index = new(StringComparer.OrdinalIgnoreCase);   // carpeta → ruta completa

    static Pack? ReadPack(string full)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(full, "config.json"), Encoding.UTF8));
        var c = doc.RootElement;
        if (!c.TryGetProperty("definitions", out var defs) || defs.ValueKind != JsonValueKind.Object) return null;
        var keys = defs.EnumerateObject().Select(p => p.Name).ToList();
        if (keys.Count == 0) return null;
        string dir = Path.GetFileName(full);
        string S(string name) => c.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        string name = S("name"); if (name.Length == 0) name = dir;
        var profiles = c.TryGetProperty("sound_profiles", out var sp) && sp.ValueKind == JsonValueKind.Array
            ? sp.EnumerateArray().Select(x => x.ToString()).ToList() : new List<string>();
        double volume = 1;
        if (c.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Object && o.TryGetProperty("recommended_volume", out var rv) && rv.ValueKind == JsonValueKind.Number)
        { volume = rv.GetDouble(); if (!(volume > 0)) volume = 1; }
        string audio = S("audio_file");
        var sizes = new DirectoryInfo(full).GetFiles().Where(f => !f.Name.Equals("config.json", StringComparison.OrdinalIgnoreCase)).Select(f => f.Length).OrderBy(x => x);
        return new Pack(dir, name, S("author"),
            keys.All(k => k.StartsWith("Mouse", StringComparison.Ordinal)) ? "mouse" : "keyboard",
            S("definition_method") == "multi" ? "multi" : "single",
            audio.Length > 0 ? Path.GetFileName(audio) : null,
            profiles, volume, defs.Clone(),
            S("name") + "|" + string.Join(",", sizes));           // «huella» para detectar el mismo pack dos veces
    }

    public List<Pack> List()
    {
        lock (_lock)
        {
            _index.Clear();
            var list = new List<Pack>();
            var seen = new HashSet<string>();
            bool Consider(string full)
            {
                if (!File.Exists(Path.Combine(full, "config.json"))) return false;
                try
                {
                    var p = ReadPack(full);
                    if (p != null && !_index.ContainsKey(p.Dir) && seen.Add(p.Fp)) { _index[p.Dir] = full; list.Add(p); }
                }
                catch { }
                return true;
            }
            foreach (var root in new[] { Bundled, UserDir }.Concat(Legacy))
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (var d in Directory.GetDirectories(root))
                    {
                        if (Path.GetFileName(d).StartsWith('_') || Consider(d)) continue;
                        // un nivel más: Sonidos\Teclado\…, Sonidos\Mouse\…
                        foreach (var s in Directory.GetDirectories(d))
                            if (!Path.GetFileName(s).StartsWith('_')) Consider(s);
                    }
                }
                catch { }
            }
            return list;
        }
    }

    /// <summary>Contenido de un archivo de audio de un pack, en base64.</summary>
    public string ReadFile(string dir, string file)
    {
        string? root;
        lock (_lock)
        {
            if (_index.Count == 0) List();
            _index.TryGetValue(dir, out root);
        }
        if (root == null || string.IsNullOrEmpty(file) || file != Path.GetFileName(file) || file is "." or "..")
            throw new ArgumentException("Ruta no válida.");
        var full = Path.Combine(root, file);
        if (new FileInfo(full).Length > 40 * 1024 * 1024) throw new InvalidOperationException("Archivo de audio demasiado grande.");
        return Convert.ToBase64String(File.ReadAllBytes(full));
    }

    static string Slug(string name)
    {
        var norm = name.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var ch in norm)
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.NonSpacingMark) sb.Append(ch);
        var s = Regex.Replace(sb.ToString(), "[^a-z0-9]+", "-").Trim('-');
        if (s.Length > 40) s = s[..40].Trim('-');
        return s.Length > 0 ? s : "pack";
    }

    /// <summary>Importa packs (.zip con config.json en la raíz o dentro de una única carpeta).</summary>
    public ImportResult Import(IEnumerable<string> zips)
    {
        var added = new List<string>(); var failed = new List<string>(); var skipped = new List<string>();
        var known = new HashSet<string>(List().Select(p => p.Fp));
        Directory.CreateDirectory(UserDir);
        foreach (var zip in zips)
        {
            var tmp = Path.Combine(UserDir, "_import_" + Guid.NewGuid().ToString("N")[..10]);
            try
            {
                Directory.CreateDirectory(tmp);
                ZipFile.ExtractToDirectory(zip, tmp, true);
                string src = tmp;
                if (!File.Exists(Path.Combine(src, "config.json")))
                {
                    var subs = Directory.GetDirectories(tmp);
                    if (subs.Length == 1 && File.Exists(Path.Combine(subs[0], "config.json"))) src = subs[0];
                    else throw new InvalidOperationException("no tiene config.json");
                }
                var p = ReadPack(src) ?? throw new InvalidOperationException("no tiene sonidos");
                if (!known.Add(p.Fp)) { skipped.Add(p.Name); continue; }       // ya estaba: no se duplica
                string parent = Path.Combine(UserDir, p.Kind == "mouse" ? "Mouse" : "Teclado");
                Directory.CreateDirectory(parent);
                string slug = Slug(p.Name), dest = Path.Combine(parent, slug);
                bool Taken(string d) { lock (_lock) return Directory.Exists(d) || _index.ContainsKey(Path.GetFileName(d)); }
                for (int n = 2; Taken(dest); n++) dest = Path.Combine(parent, $"{slug}-{n}");
                Directory.Move(src, dest);
                added.Add(p.Name);
            }
            catch (Exception ex) { failed.Add(Path.GetFileName(zip) + ": " + ex.Message); }
            finally { try { Directory.Delete(tmp, true); } catch { } }
        }
        return new ImportResult(added, failed, skipped);
    }

    public void OpenFolder()
    {
        Directory.CreateDirectory(Path.Combine(UserDir, "Teclado"));
        Directory.CreateDirectory(Path.Combine(UserDir, "Mouse"));
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{UserDir}\"") { UseShellExecute = true });
    }
}
