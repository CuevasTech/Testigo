using System.Globalization;

namespace Testigo.Sensors;

/// <summary>
/// Reparte los contadores "GPU Engine" (uno por proceso y motor) como el Administrador de
/// tareas: en cada motor se suman los procesos, y el uso de la tarjeta es el de su motor más
/// ocupado. Sumar los motores daría más del 100 %.
/// </summary>
internal sealed class GpuUsage
{
    private Dictionary<(int Pid, ulong Luid, int Engine), ulong> _before = [];
    private Dictionary<(int Pid, ulong Luid, int Engine), ulong> _now = [];
    private long _time;
    private double _elapsed;
    private readonly Dictionary<(ulong Luid, int Engine), double> _engines = [];
    private readonly Dictionary<(int Pid, ulong Luid, int Engine), double> _processes = [];

    public void Clear()
    {
        _engines.Clear();
        _processes.Clear();
    }

    /// <summary>Empieza una lectura nueva; los porcentajes salen de compararla con la anterior.</summary>
    /// <param name="time">Momento de la lectura, en unidades de 100 ns.</param>
    /// <returns>False si es la primera: aún no hay con qué comparar.</returns>
    public bool Begin(long time)
    {
        Clear();
        (_before, _now) = (_now, _before);
        _now.Clear();
        _elapsed = time - _time;
        bool comparable = _time != 0 && _elapsed > 0;
        _time = time;
        return comparable;
    }

    /// <summary>Tiempo que un proceso lleva usado un motor, en unidades de 100 ns desde que empezó.</summary>
    public void AddRunningTime(ReadOnlySpan<char> instance, ulong runningTime)
    {
        if (!TryParse(instance, out int pid, out ulong luid, out int engine))
        {
            return;
        }

        (int, ulong, int) key = (pid, luid, engine);
        _now[key] = runningTime;
        Add(key, _elapsed > 0 && _before.TryGetValue(key, out ulong before) && runningTime > before ? 100 * (runningTime - before) / _elapsed : 0);
    }

    /// <summary>Añade una instancia: "pid_21016_luid_0x00000000_0x0000d368_phys_0_eng_0_engtype_3d".</summary>
    public void Add(ReadOnlySpan<char> instance, double value)
    {
        if (!TryParse(instance, out int pid, out ulong luid, out int engine))
        {
            return;
        }

        Add((pid, luid, engine), value);
    }

    private void Add((int Pid, ulong Luid, int Engine) key, double value)
    {
        _engines[(key.Luid, key.Engine)] = _engines.GetValueOrDefault((key.Luid, key.Engine)) + Math.Max(0, value);
        if (value > 0)
        {
            _processes[key] = _processes.GetValueOrDefault(key) + value;
        }
    }

    /// <summary>La tarjeta más ocupada y su uso. Null si no hay ninguna.</summary>
    public (ulong Luid, double Percent)? Busiest()
    {
        if (_engines.Count == 0)
        {
            return null;
        }

        KeyValuePair<(ulong Luid, int Engine), double> top = _engines.MaxBy(e => e.Value);
        return (top.Key.Luid, Math.Min(100, top.Value));
    }

    /// <summary>Uso de cada proceso: el de su motor más ocupado.</summary>
    public Dictionary<int, double> ByProcess()
    {
        var result = new Dictionary<int, double>();
        foreach (((int pid, _, _), double value) in _processes)
        {
            result[pid] = Math.Max(result.GetValueOrDefault(pid), Math.Min(100, value));
        }

        return result;
    }

    internal static bool TryParse(ReadOnlySpan<char> instance, out int pid, out ulong luid, out int engine)
    {
        pid = 0;
        luid = 0;
        engine = 0;
        return Take(ref instance, "pid_", out ReadOnlySpan<char> pidText) && int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out pid)
            && Take(ref instance, "luid_0x", out ReadOnlySpan<char> high) && uint.TryParse(high, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint highPart)
            && Take(ref instance, "0x", out ReadOnlySpan<char> low) && uint.TryParse(low, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint lowPart)
            && Take(ref instance, "phys_", out _)
            && Take(ref instance, "eng_", out ReadOnlySpan<char> engineText) && int.TryParse(engineText, NumberStyles.None, CultureInfo.InvariantCulture, out engine)
            && (luid = ((ulong)highPart << 32) | lowPart) >= 0;
    }

    /// <summary>Lee un campo con su prefijo y avanza hasta después del siguiente "_".</summary>
    private static bool Take(ref ReadOnlySpan<char> text, string prefix, out ReadOnlySpan<char> value)
    {
        value = default;
        if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        text = text[prefix.Length..];
        int end = text.IndexOf('_');
        value = end < 0 ? text : text[..end];
        text = end < 0 ? default : text[(end + 1)..];
        return value.Length > 0;
    }
}
