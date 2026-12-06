using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SugusManager.Services;

public sealed record CpuPowerDto(bool Available, string? Scheme, int? Boost, int? MinState, int? MaxState, int? Parking, bool HasBackup);

/// <summary>
/// Ajustes del procesador dentro del plan de energía activo de Windows (los mismos que cambia «powercfg»):
/// modo turbo (boost), estado mínimo y máximo del procesador y aparcado de núcleos.
/// No tocan la BIOS ni voltajes; la primera vez que se cambia algo se guardan los valores originales del plan.
/// </summary>
public static class CpuPowerService
{
    const string Sub = "54533251-82be-4824-96c1-47b60b740d00";
    const string BoostId = "be337238-0d82-4146-a960-4f3749d470c7";     // PERFBOOSTMODE
    const string MinId = "893dee8e-2bef-41e0-89c6-b55d0929964c";       // PROCTHROTTLEMIN
    const string MaxId = "bc5038f7-23e0-4960-96da-33abaf5935ec";       // PROCTHROTTLEMAX
    const string ParkId = "0cc5b647-c1df-4637-891a-dec35c318583";      // CPMINCORES

    static string? ActiveScheme()
    {
        try
        {
            var m = Regex.Match(PowerService.Run("powercfg.exe", "/getactivescheme"), @"[0-9a-fA-F]{8}-[0-9a-fA-F-]{27}");
            return m.Success ? m.Value.ToLowerInvariant() : null;
        }
        catch { return null; }
    }

    /// <summary>Valor actual (con corriente) de un ajuste; null si este equipo no lo tiene.</summary>
    static int? Query(string scheme, string setting, bool battery = false)
    {
        try
        {
            // «/qh» en vez de «/query»: el turbo y el aparcado de núcleos son ajustes ocultos en muchos equipos.
            var ms = Regex.Matches(PowerService.Run("powercfg.exe", $"/qh {scheme} {Sub} {setting}"), "0x([0-9a-fA-F]{8})");
            return ms.Count >= 2 ? Convert.ToInt32(ms[battery ? ^1 : ^2].Groups[1].Value, 16) : null;      // los dos últimos son CA y batería
        }
        catch { return null; }
    }

    static void Write(string scheme, string setting, int value, int? batteryValue = null)
    {
        PowerService.Run("powercfg.exe", $"/setacvalueindex {scheme} {Sub} {setting} {value}");
        PowerService.Run("powercfg.exe", $"/setdcvalueindex {scheme} {Sub} {setting} {batteryValue ?? value}");
    }

    public static CpuPowerDto Get(SettingsStore settings)
    {
        var scheme = ActiveScheme();
        if (scheme == null) return new CpuPowerDto(false, null, null, null, null, null, false);
        int? boost = Query(scheme, BoostId), min = Query(scheme, MinId), max = Query(scheme, MaxId), park = Query(scheme, ParkId);
        bool backup = settings.Get("cpuPowerBackup") is JsonObject b && b[scheme] is JsonObject;
        return new CpuPowerDto(boost != null || min != null || max != null || park != null, scheme, boost, min, max, park, backup);
    }

    public static CpuPowerDto Set(SettingsStore settings, int? boost, int? minState, int? maxState, int? parking)
    {
        var scheme = ActiveScheme() ?? throw new InvalidOperationException("No se ha podido leer el plan de energía activo.");
        var cur = Get(settings);
        // Copia de los valores originales de este plan (solo la primera vez).
        var all = settings.Get("cpuPowerBackup") as JsonObject ?? new JsonObject();
        if (all[scheme] is not JsonObject)
        {
            all[scheme] = new JsonObject
            {
                ["boost"] = cur.Boost, ["min"] = cur.MinState, ["max"] = cur.MaxState, ["park"] = cur.Parking,
                ["boostDc"] = Query(scheme, BoostId, true), ["minDc"] = Query(scheme, MinId, true),
                ["maxDc"] = Query(scheme, MaxId, true), ["parkDc"] = Query(scheme, ParkId, true),
            };
            settings.Set("cpuPowerBackup", all);
        }
        if (minState is int mn && maxState is int mx && mn > mx) minState = mx;
        if (boost is int bo && cur.Boost != null) Write(scheme, BoostId, Math.Clamp(bo, 0, 6));
        if (maxState is int ma && cur.MaxState != null) Write(scheme, MaxId, Math.Clamp(ma, 5, 100));
        if (minState is int mi && cur.MinState != null) Write(scheme, MinId, Math.Clamp(mi, 0, 100));
        if (parking is int pk && cur.Parking != null) Write(scheme, ParkId, Math.Clamp(pk, 0, 100));
        PowerService.Run("powercfg.exe", "/setactive " + scheme);
        return Get(settings);
    }

    /// <summary>Devuelve el plan activo a los valores que tenía antes de tocarlo desde la app.</summary>
    public static CpuPowerDto Restore(SettingsStore settings)
    {
        var scheme = ActiveScheme() ?? throw new InvalidOperationException("No se ha podido leer el plan de energía activo.");
        var all = settings.Get("cpuPowerBackup") as JsonObject;
        if (all?[scheme] is not JsonObject b) throw new InvalidOperationException("Este plan de energía no se ha modificado desde la app.");
        int? V(string k) { try { return b[k]?.GetValue<int>(); } catch { return null; } }
        if (V("boost") is int bo) Write(scheme, BoostId, bo, V("boostDc"));
        if (V("max") is int ma) Write(scheme, MaxId, ma, V("maxDc"));
        if (V("min") is int mi) Write(scheme, MinId, mi, V("minDc"));
        if (V("park") is int pk) Write(scheme, ParkId, pk, V("parkDc"));
        PowerService.Run("powercfg.exe", "/setactive " + scheme);
        all.Remove(scheme);
        settings.Set("cpuPowerBackup", all);
        return Get(settings);
    }
}

public sealed record StressState(bool Running, int Elapsed, int Total, int Threads, long Errors, long Loops, double? MaxTemp, string? Reason);

/// <summary>
/// Prueba de estabilidad del procesador: carga todos los hilos con cálculos de resultado conocido y comprueba
/// que cada vuelta dé exactamente lo mismo. Un resultado distinto significa que el overclock no es estable.
/// Se detiene sola al acabar el tiempo o si la temperatura supera el límite.
/// </summary>
public sealed class StressService : IDisposable
{
    public event Action<StressState>? Progress;
    public Func<double?>? CpuTemp;

    readonly object _lock = new();
    CancellationTokenSource? _cts;
    StressState _state = new(false, 0, 0, 0, 0, 0, null, null);
    long _errors, _loops;

    public StressState State => _state;

    static ulong Work(int seed)
    {
        double x = 1.0 + seed * 1e-3;
        ulong h = 1469598103934665603UL;
        for (int i = 1; i <= 150_000; i++)
        {
            x = Math.Sqrt(x * 1.0000001 + i) * 1.61803398875 % 1000.0 + Math.Sin(i * 0.001) + seed;
            h = (h ^ (ulong)BitConverter.DoubleToInt64Bits(x)) * 1099511628211UL;
            h ^= h >> 29;
        }
        return h;
    }

    public StressState Start(int seconds, int threads, double tempLimit)
    {
        lock (_lock)
        {
            if (_state.Running) throw new InvalidOperationException("Ya hay una prueba en marcha.");
            seconds = Math.Clamp(seconds, 10, 3600);
            threads = Math.Clamp(threads <= 0 ? Environment.ProcessorCount : threads, 1, Environment.ProcessorCount);
            tempLimit = Math.Clamp(tempLimit, 60, 105);
            const int Seeds = 8;
            var expected = new ulong[Seeds];
            for (int s = 0; s < Seeds; s++) expected[s] = Work(s);          // referencia calculada en frío
            _errors = 0; _loops = 0;
            var cts = _cts = new CancellationTokenSource();
            var token = cts.Token;
            _state = new StressState(true, 0, seconds, threads, 0, 0, CpuTemp?.Invoke(), null);

            for (int t = 0; t < threads; t++)
            {
                int id = t;
                new Thread(() =>
                {
                    int s = id % Seeds;
                    while (!token.IsCancellationRequested)
                    {
                        if (Work(s) != expected[s]) Interlocked.Increment(ref _errors);
                        Interlocked.Increment(ref _loops);
                        s = (s + 1) % Seeds;
                    }
                })
                { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "estres-" + id }.Start();
            }

            Task.Run(async () =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                double? maxTemp = _state.MaxTemp; string? reason = null;
                while (true)
                {
                    try { await Task.Delay(1000, token); } catch { reason = "Detenida"; break; }
                    var temp = CpuTemp?.Invoke();
                    if (temp is double tv && (maxTemp == null || tv > maxTemp)) maxTemp = tv;
                    int el = (int)sw.Elapsed.TotalSeconds;
                    if (temp is double hot && hot >= tempLimit) { reason = $"Detenida: la CPU ha llegado a {Math.Round(hot)} °C"; break; }
                    if (el >= seconds) { reason = "Completada"; break; }
                    Publish(new StressState(true, el, seconds, threads, Interlocked.Read(ref _errors), Interlocked.Read(ref _loops), maxTemp, null));
                }
                cts.Cancel();
                Publish(new StressState(false, Math.Min(seconds, (int)sw.Elapsed.TotalSeconds), seconds, threads, Interlocked.Read(ref _errors), Interlocked.Read(ref _loops), maxTemp, reason));
            });
            return _state;
        }
    }

    void Publish(StressState s) { _state = s; try { Progress?.Invoke(s); } catch { } }

    public void Stop() { try { _cts?.Cancel(); } catch { } }
    public void Dispose() => Stop();
}
