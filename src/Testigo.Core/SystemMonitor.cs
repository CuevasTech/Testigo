namespace Testigo.Core;

/// <summary>
/// Toma una lectura cada pocos segundos en un hilo propio, la guarda en el historial y se la
/// enseña al testigo. Gasta lo mínimo: el reparto por apps solo se pide con el panel abierto o
/// cuando algo pasa de su umbral, y la GPU (cientos de contadores) se lee menos si nadie la mira.
/// </summary>
public sealed class SystemMonitor : IDisposable
{
    private static readonly TimeSpan s_idleGpuInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_minPause = TimeSpan.FromMilliseconds(250);

    private readonly Func<ISystemProbe> _createProbe;
    private readonly TimeProvider _time;
    private readonly ManualResetEventSlim _wake = new(false);
    private Thread? _thread;
    private DateTimeOffset _lastGpu = DateTimeOffset.MinValue;
    private string? _lastError;
    private volatile bool _stopping;
    private volatile bool _watching;
    private volatile bool _gpuVisible;
    private volatile int _intervalMs = 1000;

    public SystemMonitor(Func<ISystemProbe> createProbe, TimeProvider? time = null)
    {
        _createProbe = createProbe;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Hay una lectura nueva. Llega en el hilo de lectura.</summary>
    public event Action<SystemReading>? Sampled;

    /// <summary>El registro de sucesos ha cambiado (hay que guardarlo). Llega en el hilo de lectura.</summary>
    public event Action? Recorded;

    public SystemHistory History { get; } = new();

    public Witness Witness { get; } = new();

    public SystemReading? Latest { get; private set; }

    public TimeSpan Interval
    {
        get => TimeSpan.FromMilliseconds(_intervalMs);
        set => _intervalMs = (int)Math.Clamp(value.TotalMilliseconds, 250, 60_000);
    }

    /// <summary>True con el panel abierto: se lee todo, y a cada segundo.</summary>
    public bool Watching
    {
        get => _watching;
        set
        {
            _watching = value;
            if (value)
            {
                _wake.Set(); // que el panel no espere a la siguiente vuelta
            }
        }
    }

    /// <summary>True si la GPU sale en la barra.</summary>
    public bool GpuVisible
    {
        get => _gpuVisible;
        set => _gpuVisible = value;
    }

    public void Start()
    {
        if (_thread is not null)
        {
            return;
        }

        // Un poco por encima de lo normal: con la CPU al 100 % es cuando más falta hace que siga leyendo.
        _thread = new Thread(Run) { IsBackground = true, Name = "Testigo.Monitor", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    private void Run()
    {
        ISystemProbe? probe = null;
        try
        {
            while (!_stopping)
            {
                long started = _time.GetTimestamp();
                try
                {
                    probe ??= _createProbe();
                    Sample(probe);
                    _lastError = null;
                }
                catch (Exception ex)
                {
                    // Un fallo de lectura no puede parar la app; se apunta una vez, no cada segundo.
                    if (_lastError != ex.Message)
                    {
                        _lastError = ex.Message;
                        AppLog.Error("No se pudo leer el estado del equipo", ex);
                    }

                    ForgetLatest();
                }

                TimeSpan interval = _watching ? TimeSpan.FromSeconds(1) : Interval;
                // Si leer va lento (miles de procesos), se descansa al menos lo que se tardó: nunca más de medio núcleo.
                TimeSpan took = _time.GetElapsedTime(started);
                TimeSpan rest = took > s_minPause ? took : s_minPause;
                TimeSpan wait = interval - took;
                if (_wake.Wait(wait > rest ? wait : rest))
                {
                    _wake.Reset();
                }
            }
        }
        finally
        {
            probe?.Dispose();
        }
    }

    /// <summary>Sin lectura no se deja la anterior a la vista como si fuera la de ahora.</summary>
    private void ForgetLatest()
    {
        try
        {
            Latest = new SystemReading { Time = _time.GetUtcNow() };
            Sampled?.Invoke(Latest);
        }
        catch (Exception ex)
        {
            AppLog.Error("Error al avisar de una lectura fallida", ex);
        }
    }

    /// <summary>Una vuelta: leer, guardar, avisar.</summary>
    internal void Sample(ISystemProbe probe)
    {
        DateTimeOffset now = _time.GetUtcNow();
        bool watching = _watching;
        bool includeGpu = watching || _gpuVisible || now - _lastGpu >= s_idleGpuInterval || now < _lastGpu;
        if (includeGpu)
        {
            _lastGpu = now;
        }

        SystemReading reading = probe.Read(watching || Witness.NeedsApps, includeGpu);
        Latest = reading;
        History.Add(reading);
        bool recorded = Witness.Observe(reading);
        Sampled?.Invoke(reading);
        if (recorded)
        {
            Recorded?.Invoke();
        }
    }

    public void Dispose()
    {
        if (_stopping)
        {
            return;
        }

        _stopping = true;
        _wake.Set();
        if (_thread is { } thread && !thread.Join(TimeSpan.FromSeconds(3)))
        {
            AppLog.Warn("La lectura del equipo no se cerró a tiempo");
            return; // el hilo aún puede usar _wake
        }

        _wake.Dispose();
    }
}
