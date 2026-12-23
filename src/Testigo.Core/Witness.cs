namespace Testigo.Core;

/// <summary>El piloto de cada medida.</summary>
public enum Lamp
{
    /// <summary>Todo normal.</summary>
    Off,

    /// <summary>Pasó algo y aún no se ha abierto el panel para verlo.</summary>
    Unseen,

    /// <summary>Está pasando ahora.</summary>
    Lit,

    /// <summary>Está pasando desde hace más de cinco minutos.</summary>
    Critical,
}

/// <summary>Algo que pasó: qué medida, cuándo, cuánto duró, hasta dónde llegó y qué app fue.</summary>
public sealed record WitnessEvent
{
    public required MetricKind Metric { get; init; }

    public required DateTimeOffset Start { get; init; }

    public required TimeSpan Duration { get; init; }

    /// <summary>Valor más alto (en %).</summary>
    public required double Peak { get; init; }

    /// <summary>App que más usó el recurso mientras duró. Null si no se pudo saber.</summary>
    public string? Culprit { get; init; }

    /// <summary>Media de lo que usó esa app, en la unidad de <see cref="AppUsage"/>.</summary>
    public double CulpritValue { get; init; }

    public bool Seen { get; init; }

    public DateTimeOffset End => Start + Duration;

    public bool IsCritical => Duration >= Witness.CriticalAfter;
}

/// <summary>
/// El testigo: mira cada lectura y apunta cuándo un recurso pasa de su umbral, cuánto dura y
/// qué app lo está causando. Reglas:
/// - El piloto se enciende a los 3 segundos seguidos por encima (un pico suelto no cuenta).
/// - Se apunta en el registro si dura 10 segundos o más.
/// - Se da por terminado tras 5 segundos por debajo del umbral menos 5 puntos, para que un
///   valor que baila alrededor del umbral no genere una lista de avisos iguales. Quedarse en ese
///   margen sin volver a tocar el umbral también lo termina, a los 30 segundos.
/// - Dos episodios de la misma app con menos de un minuto entre ellos son el mismo.
/// </summary>
public sealed class Witness
{
    public const int MaxEvents = 200;
    private const double Hysteresis = 5;

    public static readonly TimeSpan LightAfter = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan RecordAfter = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan EndAfter = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan HoverFor = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan CriticalAfter = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MergeWithin = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    /// <summary>Sin lecturas durante más de esto, el equipo estuvo suspendido: lo que hubiera en curso se cierra.</summary>
    private static readonly TimeSpan s_maxGap = TimeSpan.FromSeconds(20);

    /// <summary>Lo que está en curso se guarda cada tanto: si el equipo se cuelga, es justo lo que hay que poder leer después.</summary>
    private static readonly TimeSpan s_saveOngoingEvery = TimeSpan.FromMinutes(1);

    /// <summary>Tras un salto de fecha no se borra nada hasta que lleve un rato así: puede ser un reloj mal puesto.</summary>
    private static readonly TimeSpan s_clockJump = TimeSpan.FromHours(12);
    private static readonly TimeSpan s_trustClockAfter = TimeSpan.FromMinutes(10);

    private readonly Dictionary<MetricKind, Tracker> _trackers = [];
    private readonly List<WitnessEvent> _events = [];
    private readonly Lock _gate = new();
    private Dictionary<MetricKind, int> _thresholds = [];
    private DateTimeOffset _lastReading;
    private DateTimeOffset _clockSteadySince;

    /// <summary>Umbral en % de cada medida. Las que no están no se vigilan.</summary>
    public void SetThresholds(IReadOnlyDictionary<MetricKind, int> thresholds)
    {
        lock (_gate)
        {
            _thresholds = new Dictionary<MetricKind, int>(thresholds);
            foreach (MetricKind metric in _trackers.Keys.Where(m => !_thresholds.ContainsKey(m)).ToList())
            {
                Finish(metric, _trackers[metric]);
                _trackers.Remove(metric);
            }
        }
    }

    /// <summary>True si hay algo por encima del umbral: hace falta saber qué app es.</summary>
    public bool NeedsApps
    {
        get
        {
            lock (_gate)
            {
                return _trackers.Values.Any(t => t.IsActive);
            }
        }
    }

    /// <summary>Del más reciente al más antiguo, con lo que está pasando ahora delante.</summary>
    public IReadOnlyList<WitnessEvent> Events
    {
        get
        {
            lock (_gate)
            {
                return
                [
                    .. _trackers.Where(t => t.Value.IsRecordable).Select(t => t.Value.ToEvent(t.Key)).OrderByDescending(e => e.Start),
                    .. _events,
                ];
            }
        }
    }

    /// <summary>Solo lo terminado, del más reciente al más antiguo.</summary>
    public IReadOnlyList<WitnessEvent> FinishedEvents
    {
        get
        {
            lock (_gate)
            {
                return [.. _events];
            }
        }
    }

    public bool IsOngoing(WitnessEvent item)
    {
        lock (_gate)
        {
            return _trackers.TryGetValue(item.Metric, out Tracker? t) && t.IsRecordable && t.Start == item.Start;
        }
    }

    /// <summary>Lo que explica el piloto: lo que está pasando o, si ya pasó, lo último sin ver. Null si aún no hay nada apuntado.</summary>
    public (WitnessEvent? Event, bool Ongoing) Explain(MetricKind metric)
    {
        lock (_gate)
        {
            return _trackers.TryGetValue(metric, out Tracker? tracker) && tracker.IsLit
                ? (tracker.IsRecordable ? tracker.ToEvent(metric) : null, true)
                : (_events.Find(e => e.Metric == metric && !e.Seen), false);
        }
    }

    public Lamp LampFor(MetricKind metric)
    {
        lock (_gate)
        {
            if (_trackers.TryGetValue(metric, out Tracker? tracker) && tracker.IsLit)
            {
                return tracker.Elapsed >= CriticalAfter ? Lamp.Critical : Lamp.Lit;
            }

            return _events.Any(e => e.Metric == metric && !e.Seen) ? Lamp.Unseen : Lamp.Off;
        }
    }

    /// <summary>Evalúa una lectura. Devuelve true si hay algo nuevo que guardar en el registro.</summary>
    public bool Observe(SystemReading reading)
    {
        lock (_gate)
        {
            bool recorded = false;
            foreach ((MetricKind metric, int threshold) in _thresholds)
            {
                if (reading.Value(metric) is not double exact)
                {
                    continue;
                }

                // Redondeado, como se enseña: si la barra dice 100 %, un límite del 100 % tiene que saltar.
                double value = Math.Round(exact, MidpointRounding.AwayFromZero);

                if (!_trackers.TryGetValue(metric, out Tracker? tracker))
                {
                    _trackers[metric] = tracker = new Tracker();
                }

                // Suspensión o reloj atrasado: no se puede decir que siguiera pasando.
                TimeSpan gap = reading.Time - tracker.LastTime;
                if (tracker.IsActive && (gap > s_maxGap || gap < TimeSpan.Zero))
                {
                    recorded |= Finish(metric, tracker);
                }

                tracker.LastTime = reading.Time;
                if (value >= threshold)
                {
                    tracker.Above(reading.Time, exact, reading.AppsFor(metric));
                    recorded |= tracker.ShouldSave(s_saveOngoingEvery);
                }
                else if (tracker.IsActive)
                {
                    if (!tracker.IsLit)
                    {
                        tracker.Reset(); // un pico suelto
                    }
                    else if (value >= threshold - Hysteresis ? tracker.Hover(reading.Time, reading.AppsFor(metric)) >= HoverFor : tracker.Below(reading.Time) >= EndAfter)
                    {
                        recorded |= Finish(metric, tracker);
                    }
                }
            }

            TimeSpan sinceLast = reading.Time - _lastReading;
            if (sinceLast > s_clockJump || sinceLast < TimeSpan.Zero)
            {
                _clockSteadySince = reading.Time;
            }

            _lastReading = reading.Time;
            if (reading.Time - _clockSteadySince >= s_trustClockAfter)
            {
                recorded |= _events.RemoveAll(e => reading.Time - e.End > Retention) > 0;
            }

            return recorded;
        }
    }

    public void MarkAllSeen()
    {
        lock (_gate)
        {
            for (int i = 0; i < _events.Count; i++)
            {
                if (!_events[i].Seen)
                {
                    _events[i] = _events[i] with { Seen = true };
                }
            }

            foreach (Tracker tracker in _trackers.Values.Where(t => t.IsActive))
            {
                tracker.Seen = true;
            }
        }
    }

    /// <summary>Recupera lo guardado. Lo caducado no se quita aquí, sino en <see cref="Observe"/>, cuando se sabe que el reloj va bien.</summary>
    public void Load(IEnumerable<WitnessEvent> events)
    {
        lock (_gate)
        {
            _events.Clear();
            _events.AddRange(events.OrderByDescending(e => e.Start).Take(MaxEvents));
        }
    }

    /// <summary>Borra el registro a petición del usuario.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _events.Clear();
            _trackers.Clear();
        }
    }

    /// <summary>Cierra lo que esté en curso (al salir de la app) para no perderlo.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            foreach ((MetricKind metric, Tracker tracker) in _trackers)
            {
                Finish(metric, tracker);
            }
        }
    }

    private bool Finish(MetricKind metric, Tracker tracker)
    {
        bool record = tracker.IsRecordable;
        if (record)
        {
            WitnessEvent item = tracker.ToEvent(metric);
            int previous = _events.FindIndex(e => e.Metric == metric);
            if (previous >= 0 && _events[previous] is { } last && last.Culprit == item.Culprit
                && item.Start >= last.End && item.Start - last.End <= MergeWithin)
            {
                _events.RemoveAt(previous);
                item = item with
                {
                    Start = last.Start,
                    Duration = item.End - last.Start,
                    Peak = Math.Max(last.Peak, item.Peak),
                    CulpritValue = Math.Max(last.CulpritValue, item.CulpritValue),
                    Seen = last.Seen && item.Seen,
                };
            }

            int position = _events.FindIndex(e => e.Start <= item.Start);
            _events.Insert(position < 0 ? _events.Count : position, item);
            if (_events.Count > MaxEvents)
            {
                _events.RemoveRange(MaxEvents, _events.Count - MaxEvents);
            }
        }

        tracker.Reset();
        return record;
    }

    private sealed class Tracker
    {
        private readonly Dictionary<string, double> _apps = new(StringComparer.Ordinal);
        private DateTimeOffset _lastAbove;
        private DateTimeOffset? _belowSince;
        private DateTimeOffset? _savedAt;
        private double _peak;
        private int _appSamples;

        public DateTimeOffset LastTime { get; set; }

        public DateTimeOffset? Start { get; private set; }

        public bool Seen { get; set; }

        public bool IsActive => Start is not null;

        public TimeSpan Elapsed => Start is DateTimeOffset start ? _lastAbove - start : TimeSpan.Zero;

        public bool IsLit => IsActive && Elapsed >= LightAfter;

        public bool IsRecordable => IsActive && Elapsed >= RecordAfter;

        public void Above(DateTimeOffset time, double value, IReadOnlyList<AppUsage> apps)
        {
            Start ??= time;
            _lastAbove = time;
            _belowSince = null;
            _peak = Math.Max(_peak, value);
            AddApps(apps);
        }

        /// <summary>Un poco por debajo del umbral: sigue siendo el mismo episodio. Devuelve cuánto hace que no lo toca.</summary>
        public TimeSpan Hover(DateTimeOffset time, IReadOnlyList<AppUsage> apps)
        {
            _belowSince = null;
            AddApps(apps);
            return time - _lastAbove;
        }

        /// <summary>True al entrar en el registro y, mientras dure, cada <paramref name="every"/>.</summary>
        public bool ShouldSave(TimeSpan every)
        {
            if (!IsRecordable || (_savedAt is DateTimeOffset saved && _lastAbove - saved < every))
            {
                return false;
            }

            _savedAt = _lastAbove;
            return true;
        }

        public TimeSpan Below(DateTimeOffset time)
        {
            _belowSince ??= time;
            return time - _belowSince.Value;
        }

        public void Reset()
        {
            Start = null;
            _belowSince = null;
            _savedAt = null;
            _peak = 0;
            _apps.Clear();
            _appSamples = 0;
            Seen = false;
        }

        public WitnessEvent ToEvent(MetricKind metric)
        {
            KeyValuePair<string, double> top = _apps.Count > 0 ? _apps.MaxBy(a => a.Value) : default;
            return new WitnessEvent
            {
                Metric = metric,
                Start = Start ?? _lastAbove,
                Duration = Elapsed,
                Peak = _peak,
                Culprit = top.Key,
                CulpritValue = _appSamples > 0 ? top.Value / _appSamples : 0,
                Seen = Seen,
            };
        }

        private void AddApps(IReadOnlyList<AppUsage> apps)
        {
            if (apps.Count == 0)
            {
                return;
            }

            _appSamples++;
            foreach (AppUsage app in apps)
            {
                if (app.Value > 0 && (_apps.Count < 256 || _apps.ContainsKey(app.Name)))
                {
                    _apps[app.Name] = _apps.GetValueOrDefault(app.Name) + app.Value;
                }
            }
        }
    }
}
