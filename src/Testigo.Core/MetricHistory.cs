namespace Testigo.Core;

public readonly record struct HistoryPoint(DateTimeOffset Time, double Value);

/// <summary>
/// Historial de una medida en tramos fijos de tiempo, con la media de cada tramo.
/// Cada tramo ocupa el hueco (número de tramo % capacidad) y recuerda su número: así los
/// periodos sin datos (equipo suspendido) y los cambios de hora no necesitan nada especial;
/// un hueco con otro número es, sencillamente, un tramo sin datos.
/// </summary>
public sealed class MetricHistory
{
    private struct Slot
    {
        public long Index;
        public double Sum;
        public int Count;
    }

    private readonly Slot[] _slots;

    public MetricHistory(TimeSpan bucket, int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bucket, TimeSpan.FromSeconds(1));
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        Bucket = bucket;
        _slots = new Slot[capacity];
        Clear();
    }

    public TimeSpan Bucket { get; }

    public int Capacity => _slots.Length;

    public void Clear() => Array.Fill(_slots, new Slot { Index = -1 });

    public void Add(DateTimeOffset time, double value)
    {
        long index = IndexOf(time);
        if (index < 0 || !double.IsFinite(value))
        {
            return;
        }

        ref Slot slot = ref _slots[index % _slots.Length];
        if (slot.Index != index)
        {
            slot = new Slot { Index = index };
        }

        slot.Sum += value;
        slot.Count++;
    }

    /// <summary>Tramos con datos hasta <paramref name="now"/> (incluido el que se está llenando), del más antiguo al más reciente.</summary>
    public List<HistoryPoint> Points(DateTimeOffset now, TimeSpan span)
    {
        long last = IndexOf(now);
        long count = Math.Clamp((long)Math.Ceiling(span / Bucket), 1, _slots.Length);
        var points = new List<HistoryPoint>((int)count);
        for (long i = Math.Max(0, last - count + 1); i <= last; i++)
        {
            ref readonly Slot slot = ref _slots[i % _slots.Length];
            if (slot.Index == i && slot.Count > 0)
            {
                points.Add(new HistoryPoint(DateTimeOffset.UnixEpoch + Bucket * i, slot.Sum / slot.Count));
            }
        }

        return points;
    }

    private long IndexOf(DateTimeOffset time) => (long)Math.Floor((time - DateTimeOffset.UnixEpoch) / Bucket);
}

/// <summary>Intervalos que enseña el gráfico.</summary>
public enum HistoryRange
{
    Minute,
    Hour,
    Day,
}

/// <summary>Historial de todas las medidas: el último minuto, la última hora y las últimas 24 horas.</summary>
public sealed class SystemHistory
{
    private readonly Dictionary<(MetricKind, HistoryRange), MetricHistory> _series = [];
    private readonly Lock _gate = new();

    public SystemHistory()
    {
        foreach (MetricKind metric in Enum.GetValues<MetricKind>())
        {
            _series[(metric, HistoryRange.Minute)] = new MetricHistory(TimeSpan.FromSeconds(1), 62);
            _series[(metric, HistoryRange.Hour)] = new MetricHistory(TimeSpan.FromSeconds(10), 362);
            _series[(metric, HistoryRange.Day)] = new MetricHistory(TimeSpan.FromMinutes(1), 1442);
        }
    }

    public static TimeSpan Span(HistoryRange range) => range switch
    {
        HistoryRange.Minute => TimeSpan.FromMinutes(1),
        HistoryRange.Hour => TimeSpan.FromHours(1),
        _ => TimeSpan.FromHours(24),
    };

    /// <summary>Separación a partir de la cual dos puntos no se unen: el equipo estuvo suspendido o la app cerrada.</summary>
    public static TimeSpan GapLimit(HistoryRange range) => range switch
    {
        HistoryRange.Minute => TimeSpan.FromSeconds(12),
        HistoryRange.Hour => TimeSpan.FromSeconds(40),
        _ => TimeSpan.FromMinutes(4),
    };

    public void Add(SystemReading reading)
    {
        lock (_gate)
        {
            foreach (((MetricKind metric, _), MetricHistory history) in _series)
            {
                if (reading.Value(metric) is double value)
                {
                    history.Add(reading.Time, value);
                }
            }
        }
    }

    public List<HistoryPoint> Points(MetricKind metric, HistoryRange range, DateTimeOffset now)
    {
        lock (_gate)
        {
            return _series[(metric, range)].Points(now, Span(range));
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            foreach (MetricHistory history in _series.Values)
            {
                history.Clear();
            }
        }
    }

    /// <summary>Las últimas 24 horas, para guardarlas en disco.</summary>
    public Dictionary<MetricKind, List<HistoryPoint>> ExportDay(DateTimeOffset now) =>
        Enum.GetValues<MetricKind>().ToDictionary(m => m, m => Points(m, HistoryRange.Day, now));

    /// <summary>Recupera lo guardado; se ignora lo que ya no entra en las 24 horas o viene del futuro.</summary>
    public void ImportDay(MetricKind metric, IEnumerable<HistoryPoint> points, DateTimeOffset now)
    {
        lock (_gate)
        {
            MetricHistory day = _series[(metric, HistoryRange.Day)];
            foreach (HistoryPoint point in points)
            {
                if (point.Time <= now && now - point.Time < Span(HistoryRange.Day) && point.Value >= 0)
                {
                    day.Add(point.Time, point.Value);
                }
            }
        }
    }
}
