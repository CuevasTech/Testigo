using System.Runtime.InteropServices;

namespace Testigo.Sensors;

/// <summary>Uso y velocidad del procesador, con las mismas cuentas que el Administrador de tareas.</summary>
internal sealed unsafe partial class CpuCounters : IDisposable
{
    /// <summary>
    /// Desde esta compilación (Windows 11 24H2) el Administrador de tareas mide la CPU por tiempo
    /// ocupado; antes la ajustaba según la velocidad del procesador ("% Processor Utility").
    /// </summary>
    private const int TimeBasedBuild = 26100;

    // Conjunto "Processor Information" y los números de sus contadores.
    private static readonly Guid s_processorInformation = new("b4fc721a-0378-476f-89ba-a5a79f810b36");
    private const uint ProcessorTime = 0;
    private const uint Performance = 24;
    private const uint PerformanceBase = 25;
    private const uint Utility = 26;
    private const uint UtilityBase = 27;

    private readonly record struct Sample(long Time, ulong Idle, ulong Performance, uint PerformanceBase, ulong Utility, uint UtilityBase);

    private readonly bool _bySystemTimes;
    private readonly bool _byUtility;
    private readonly PerfCounterSet? _set;
    private (ulong Idle, ulong Total) _systemTimes;
    private Sample? _previous;

    public CpuCounters()
    {
        _set = PerfCounterSet.Open(s_processorInformation, PerfCounterSet.AllCounters, "_Total");
        _byUtility = _set is not null && Environment.OSVersion.Version.Build < TimeBasedBuild;

        // GetSystemTimes es lo más barato, pero con más de 64 procesadores solo cuenta un grupo.
        _bySystemTimes = !_byUtility && (_set is null || Environment.ProcessorCount <= 64);
        _systemTimes = SystemTimes();
    }

    /// <param name="withSpeed">La velocidad solo se enseña en el panel: sin él no se lee.</param>
    /// <returns>Uso en % y velocidad respecto a la nominal en % (con el turbo pasa de 100).</returns>
    public (double? Usage, double? Speed) Read(bool withSpeed)
    {
        double? usage = _bySystemTimes ? ReadSystemTimes() : null;
        if (_bySystemTimes && !withSpeed)
        {
            _previous = null; // una muestra vieja daría la media de los últimos minutos
            return (usage, null);
        }

        Sample? before = _previous;
        Sample? now = _previous = ReadSet();
        if (before is not { } a || now is not { } b || b.Time <= a.Time)
        {
            return (usage, null);
        }

        if (_byUtility)
        {
            usage = Average(b.Utility - a.Utility, b.UtilityBase - a.UtilityBase);
        }
        else if (!_bySystemTimes)
        {
            usage = b.Idle >= a.Idle ? 100 - (100.0 * (b.Idle - a.Idle) / (b.Time - a.Time)) : null;
        }

        return (usage is double u ? Math.Clamp(u, 0, 100) : null, withSpeed ? Average(b.Performance - a.Performance, b.PerformanceBase - a.PerformanceBase) : null);
    }

    /// <summary>Media ponderada (PERF_AVERAGE_BULK). La base es de 32 bits y da la vuelta: por eso se resta como uint.</summary>
    private static double? Average(ulong value, uint count) => count > 0 && value < long.MaxValue ? (double)value / count : null;

    private Sample? ReadSet()
    {
        if (_set is null)
        {
            return null;
        }

        Sample sample = default;
        bool ok = _set.Read((_, id, value) => sample = id switch
        {
            ProcessorTime => sample with { Idle = value },
            Performance => sample with { Performance = value },
            PerformanceBase => sample with { PerformanceBase = (uint)value },
            Utility => sample with { Utility = value },
            UtilityBase => sample with { UtilityBase = (uint)value },
            _ => sample,
        });
        return ok ? sample with { Time = _set.Time } : null;
    }

    private double? ReadSystemTimes()
    {
        (ulong idle, ulong total) before = _systemTimes;
        (ulong idle, ulong total) now = _systemTimes = SystemTimes();
        return now.total > before.total && now.idle >= before.idle
            ? Math.Clamp(100 - (100.0 * (now.idle - before.idle) / (now.total - before.total)), 0, 100)
            : null;
    }

    private static (ulong Idle, ulong Total) SystemTimes()
    {
        ulong idle;
        ulong kernel; // incluye el tiempo libre
        ulong user;
        return GetSystemTimes(&idle, &kernel, &user) ? (idle, kernel + user) : (0, 0);
    }

    public void Dispose() => _set?.Dispose();

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(ulong* idle, ulong* kernel, ulong* user);
}
