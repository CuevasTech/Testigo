namespace Testigo.Core;

/// <summary>Lo que se vigila, en el orden en que se enseña.</summary>
public enum MetricKind
{
    Cpu,
    Memory,
    Disk,
    Network,
    Gpu,
}

/// <summary>
/// Lo que usa una app (todos sus procesos juntos) de un recurso: % en CPU y GPU, bytes en
/// memoria y bytes por segundo en disco.
/// </summary>
public readonly record struct AppUsage(string Name, double Value);

/// <summary>
/// Una lectura del equipo. Los valores que el equipo no da (sin GPU, sin red...) son null:
/// nunca se inventa un cero.
/// </summary>
public sealed record SystemReading
{
    public required DateTimeOffset Time { get; init; }

    public double? CpuPercent { get; init; }

    public double? CpuMhz { get; init; }

    public string? CpuName { get; init; }

    public int? ProcessCount { get; init; }

    public ulong MemoryUsed { get; init; }

    public ulong MemoryTotal { get; init; }

    /// <summary>Tiempo activo del disco más ocupado, como en el Administrador de tareas.</summary>
    public double? DiskPercent { get; init; }

    public double DiskRead { get; init; }

    public double DiskWrite { get; init; }

    /// <summary>Unidades del disco más ocupado ("C:", "D: E:").</summary>
    public string? DiskName { get; init; }

    public double? NetworkDown { get; init; }

    public double? NetworkUp { get; init; }

    public string? NetworkName { get; init; }

    public double? GpuPercent { get; init; }

    public double? GpuTemperature { get; init; }

    public string? GpuName { get; init; }

    /// <summary>Reparto por apps, de mayor a menor. Null si no se pidió o aún no hay dos muestras que comparar.</summary>
    public IReadOnlyDictionary<MetricKind, IReadOnlyList<AppUsage>>? Apps { get; init; }

    public double? MemoryPercent => MemoryTotal > 0 ? 100.0 * MemoryUsed / MemoryTotal : null;

    /// <summary>Valor principal: porcentaje, o bytes por segundo (bajada más subida) en la red.</summary>
    public double? Value(MetricKind metric) => metric switch
    {
        MetricKind.Cpu => CpuPercent,
        MetricKind.Memory => MemoryPercent,
        MetricKind.Disk => DiskPercent,
        MetricKind.Network => NetworkDown is null && NetworkUp is null ? null : (NetworkDown ?? 0) + (NetworkUp ?? 0),
        MetricKind.Gpu => GpuPercent,
        _ => null,
    };

    public IReadOnlyList<AppUsage> AppsFor(MetricKind metric) =>
        Apps is not null && Apps.TryGetValue(metric, out IReadOnlyList<AppUsage>? list) ? list : [];
}

/// <summary>Quien lee los datos del equipo. Se usa siempre desde un mismo hilo.</summary>
public interface ISystemProbe : IDisposable
{
    /// <param name="includeApps">Repartir también por apps (cuesta más: solo cuando hace falta).</param>
    /// <param name="includeGpu">Leer la GPU (son cientos de contadores: se puede leer menos a menudo).</param>
    SystemReading Read(bool includeApps, bool includeGpu);
}
