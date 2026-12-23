using System.Diagnostics;
using System.Drawing;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Testigo.Core;
using Testigo.Sensors;
using Testigo.Services;
using Testigo.Tray;
using Testigo.Views;
using Windows.Graphics;

namespace Testigo;

/// <summary>
/// Coordina todo: lecturas del equipo → barra (o icono), panel, registro y ajustes.
/// Todos los métodos públicos se usan desde el hilo de la interfaz.
/// </summary>
internal sealed class AppController
{
    /// <summary>Argumento para abrir directamente los ajustes.</summary>
    public const string SettingsArgument = "--settings";

    private const string TrayKey = "main";
    private const int MaxTooltip = 127;
    private static readonly TimeSpan s_saveInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan s_idleAfter = TimeSpan.FromMinutes(1);

    private enum MenuCommand
    {
        Open = 1,
        TaskManager,
        Settings,
        Startup,
        Exit,
    }

    private readonly DispatcherQueue _dispatcher;
    private readonly StartupService _startup = new();
    private readonly Lock _saveGate = new();
    private TrayIconHost? _host;
    private TaskbarBarHost? _bar;
    private PanelWindow? _panel;
    private SettingsWindow? _settingsWindow;
    private DispatcherQueueTimer? _saveTimer;
    private DispatcherQueueTimer? _idleTimer;
    private string _trayState = "";
    private bool? _lightTaskbar;
    private int _refreshQueued;
    private bool _startupEnabled;
    private bool _exiting;

    public AppController(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        Current = this;
        Monitor = new SystemMonitor(CreateProbe);
    }

    public static AppController? Current { get; private set; }

    public AppSettings Settings { get; private set; } = new();

    public SystemMonitor Monitor { get; }

    /// <summary>La barra se puso o se quitó de la barra de tareas.</summary>
    public event Action? BarChanged;

    public bool BarActive => _bar?.IsAvailable == true;

    public async Task StartAsync()
    {
        var log = new FileLog(AppInfo.LogDirectory);
        AppLog.SetSink(log.Write);
        AppLog.Info($"Inicio Testigo {AppInfo.Version} ({(AppInfo.IsPackaged ? "Store" : "sin paquete")}) en Windows {Environment.OSVersion.Version}");

        Settings = App.ScreenshotMode
            ? new AppSettings { Language = Environment.GetEnvironmentVariable("TESTIGO_LANG") ?? "auto" }
            : JsonStore.LoadSettings(AppInfo.SettingsPath);
        Settings.Normalize();
        Loc.Initialize(Settings.Language);

#if DEMO
        if (App.ScreenshotMode)
        {
            DemoProbe.FillPast(Monitor, DateTimeOffset.UtcNow);
        }
        else
#endif
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            JsonStore.DeleteOldBackups(AppInfo.DataDirectory, now);
            Monitor.Witness.Load(JsonStore.LoadEvents(AppInfo.EventsPath));
            JsonStore.LoadDay(AppInfo.DayPath, Monitor.History, now);
        }

        _host = new TrayIconHost();
        _host.Activated += (_, x, y, keyboard) => TogglePanel(null, x, y, keyboard);
        _host.ContextMenuRequested += (_, x, y) => ShowMenu(x, y);
        _host.EnvironmentChanged += OnEnvironmentChanged;
        _host.CloseRequested += () => _dispatcher.Post(Exit);
        _host.SessionEnding += () =>
        {
            Monitor.Witness.Flush();
            Save();
        };

        ApplySettings();
        UpdateIndicators();

        Monitor.Sampled += _ => QueueRefresh();
        Monitor.Recorded += SaveEvents;
        Monitor.Start();

        _saveTimer = _dispatcher.Timer(s_saveInterval, repeating: true, () => _ = Task.Run(Save));
        _saveTimer.Start();

        // Al minuto de arrancar o de cerrar el panel se devuelve la memoria que ya no hace falta.
        _idleTimer = _dispatcher.Timer(App.IdleSeconds is int s ? TimeSpan.FromSeconds(s) : s_idleAfter, repeating: false, ReleaseMemory);
        _idleTimer.Start();

        _startupEnabled = await _startup.GetStateAsync() == StartupState.Enabled;

        if (HasArgument(Environment.GetCommandLineArgs(), SettingsArgument))
        {
            _dispatcher.Post(OpenSettings, DispatcherQueuePriority.Low);
        }
        else if (!LaunchedAtStartup())
        {
            // Al abrirla a mano se enseña el panel: así se ve que ha arrancado.
            _dispatcher.Post(ShowPanelDefault, DispatcherQueuePriority.Low);
        }
    }

    private static ISystemProbe CreateProbe()
    {
#if DEMO
        if (App.ScreenshotMode)
        {
            return new DemoProbe();
        }
#endif
        return new SystemProbe(Loc.KnownProcesses());
    }

    private static bool HasArgument(IEnumerable<string> args, string name) =>
        args.Any(a => string.Equals(a.Trim().Trim('"'), name, StringComparison.OrdinalIgnoreCase));

    private static bool LaunchedAtStartup()
    {
        if (HasArgument(Environment.GetCommandLineArgs(), StartupService.StartupArgument))
        {
            return true;
        }

        try
        {
            return AppInstance.GetCurrent().GetActivatedEventArgs().Kind == ExtendedActivationKind.StartupTask;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ------------------------------------------------------------ barra e icono

    private void QueueRefresh()
    {
        // Llega desde el hilo de lectura. Si la interfaz va con retraso no se acumulan avisos.
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 0)
        {
            _dispatcher.Post(() =>
            {
                Interlocked.Exchange(ref _refreshQueued, 0);
                if (_exiting)
                {
                    return;
                }

                UpdateIndicators();
                if (_panel?.IsOpen == true)
                {
                    _panel.Refresh();
                }
            });
        }
    }

    private void UpdateIndicators()
    {
        bool light = _lightTaskbar ??= ThemeHelper.TaskbarUsesLightTheme();
        if (_bar is { } bar)
        {
            bar.Update(new TaskbarBarState(Settings.BarMetrics.Select(BarItemFor).ToArray(), Settings.BarStyle, light));
            if (bar.IsAvailable)
            {
                _host?.Remove(TrayKey); // con la barra puesta no hace falta el icono
                _trayState = "";
                return;
            }
        }

        UpdateTrayIcon(light);
    }

    private BarItem BarItemFor(MetricKind metric)
    {
        SystemReading? reading = Monitor.Latest;
        double? value = reading?.Value(metric);
        string text = Loc.Value(metric, value, Settings.NetworkInBits);
        Lamp lamp = Monitor.Witness.LampFor(metric);

        string tooltip = $"{Loc.Metric(metric)}: {text}";
        if (metric == MetricKind.Network && reading is not null)
        {
            tooltip += $"\n{Loc.Get("NetworkDown")}: {DisplayText.Rate(reading.NetworkDown ?? 0, Settings.NetworkInBits, Loc.Culture)}"
                + $"\n{Loc.Get("NetworkUp")}: {DisplayText.Rate(reading.NetworkUp ?? 0, Settings.NetworkInBits, Loc.Culture)}";
        }
        else if (metric == MetricKind.Memory && reading is not null)
        {
            tooltip += $"\n{Loc.Format("DetailMemory", DisplayText.Bytes(reading.MemoryUsed, Loc.Culture), DisplayText.Bytes(reading.MemoryTotal, Loc.Culture))}";
        }

        if (lamp != Lamp.Off && Monitor.Witness.Explain(metric) is ({ } what, bool ongoing))
        {
            tooltip += $"\n{(ongoing ? "" : Loc.When(what.Start) + "  ")}{Loc.Event(what, ongoing)}\n{Loc.Culprit(what)}";
        }

        return new BarItem(
            metric,
            metric == MetricKind.Memory ? Loc.Get("ShortMemory") : Loc.Metric(metric),
            text,
            Fraction(metric, value),
            lamp,
            tooltip,
            metric == MetricKind.Network
                ? Loc.Value(metric, Settings.NetworkInBits ? 111e6 : 999 * 1024 * 1024.0, Settings.NetworkInBits)
                : DisplayText.Percent(100, Loc.Culture));
    }

    /// <summary>
    /// Altura de la columna. La red no tiene un máximo, así que va por órdenes de magnitud:
    /// de 10 kbps (vacía) a 1 Gbps (llena).
    /// </summary>
    internal static double Fraction(MetricKind metric, double? value) => value is not double v || !double.IsFinite(v)
        ? 0
        : metric == MetricKind.Network ? Math.Clamp(Math.Log10(Math.Max(1, v * 8 / 10_000)) / 5, 0, 1) : Math.Clamp(v / 100, 0, 1);

    private void UpdateTrayIcon(bool light)
    {
        if (_host is null)
        {
            return;
        }

        SystemReading? r = Monitor.Latest;
        Lamp lamp = Enum.GetValues<MetricKind>().Max(Monitor.Witness.LampFor);
        int size = TrayIconHost.IconSize;
        string tooltip = string.Join('\n', Settings.BarMetrics.Select(m => $"{Loc.Metric(m)}: {Loc.Value(m, r?.Value(m), Settings.NetworkInBits)}"));
        tooltip = tooltip.Length > MaxTooltip ? tooltip[..MaxTooltip] : tooltip;

        // Solo se vuelve a dibujar si cambia algo que se vea (un icono de 16 px no distingue un 1 %).
        int Step(MetricKind m) => (int)Math.Round((r?.Value(m) ?? 0) / 100 * size);
        string state = $"{Step(MetricKind.Cpu)}|{Step(MetricKind.Memory)}|{Step(MetricKind.Disk)}|{lamp}|{light}|{size}|{tooltip}";
        if (state == _trayState)
        {
            return;
        }

        using Bitmap bitmap = BarRenderer.RenderTrayIcon(size, (r?.CpuPercent ?? 0) / 100, (r?.MemoryPercent ?? 0) / 100, (r?.DiskPercent ?? 0) / 100, lamp, light);
        nint icon = bitmap.GetHicon();
        if (icon != 0)
        {
            _host.SetIcon(TrayKey, icon, tooltip);
            _trayState = state;
        }
    }

    private void ApplySettings()
    {
        Monitor.Interval = TimeSpan.FromSeconds(Settings.RefreshSeconds);
        Monitor.GpuVisible = Settings.BarMetrics.Contains(MetricKind.Gpu) || Settings.Thresholds.ContainsKey(MetricKind.Gpu);
        Monitor.Witness.SetThresholds(Settings.Thresholds);

        bool wanted = Settings.Placement == Placement.Taskbar;
        if (wanted && _bar is null)
        {
            try
            {
                var bar = new TaskbarBarHost(_dispatcher);
                bar.Clicked += (metric, x, y) => TogglePanel(metric, x, y, keyboard: false);
                bar.ContextMenuRequested += ShowMenu;
                bar.AvailabilityChanged += OnBarAvailabilityChanged;
                _bar = bar;
            }
            catch (Exception ex)
            {
                AppLog.Error("No se pudo crear la barra en la barra de tareas", ex);
            }
        }
        else if (!wanted && _bar is not null)
        {
            _bar.Dispose();
            _bar = null;
        }
    }

    private void OnBarAvailabilityChanged()
    {
        if (!_exiting)
        {
            UpdateIndicators(); // se pasa de la barra al icono o al revés
            BarChanged?.Invoke();
        }
    }

    private void OnEnvironmentChanged()
    {
        // Tema, pantalla o Explorador reiniciado: se vuelve a dibujar todo.
        _trayState = "";
        _lightTaskbar = null;
        _bar?.Reattach();
        UpdateIndicators();
    }

    // ------------------------------------------------------------ ajustes y datos

    public void UpdateSettings(Action<AppSettings> change)
    {
        change(Settings);
        Settings.Normalize();
        SettingsNotSaved = !App.ScreenshotMode && !JsonStore.SaveSettings(AppInfo.SettingsPath, Settings);

        ApplySettings();
        UpdateIndicators();
        BarChanged?.Invoke();
        if (_panel?.IsOpen == true)
        {
            _panel.Refresh();
        }
    }

    /// <summary>El último cambio de ajustes no se pudo escribir en disco: se perderá al cerrar.</summary>
    public bool SettingsNotSaved { get; private set; }

    public Task<StartupState> GetStartupStateAsync() => _startup.GetStateAsync();

    public async Task<StartupState> SetStartupAsync(bool enabled)
    {
        StartupState state = await _startup.SetEnabledAsync(enabled);
        _startupEnabled = state == StartupState.Enabled;
        return state;
    }

    /// <summary>Activa el inicio con Windows. Si Windows no deja, abre los ajustes, que explican por qué.</summary>
    public async Task EnableStartupOrExplainAsync(bool enabled)
    {
        try
        {
            if (await SetStartupAsync(enabled) != StartupState.Enabled && enabled)
            {
                OpenSettings();
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("No se pudo cambiar el inicio con Windows", ex);
        }
    }

    /// <summary>Borra el registro y el historial, en memoria y en disco. False si en el disco queda algo.</summary>
    public bool ClearData()
    {
        Monitor.Witness.Clear();
        Monitor.History.Clear();
        bool cleared = Save();
        foreach (string path in new[] { AppInfo.EventsPath + ".bak", AppInfo.DayPath + ".bak" })
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn($"No se pudo borrar {Path.GetFileName(path)}: {ex.GetType().Name}");
                cleared = false;
            }
        }

        UpdateIndicators();
        return cleared;
    }

    private void SaveEvents()
    {
        if (App.ScreenshotMode)
        {
            return;
        }

        lock (_saveGate)
        {
            JsonStore.SaveEvents(AppInfo.EventsPath, Monitor.Witness.Events);
        }
    }

    private bool Save()
    {
        if (App.ScreenshotMode)
        {
            return true;
        }

        lock (_saveGate)
        {
            // Las dos siempre, aunque falle la primera.
            return JsonStore.SaveEvents(AppInfo.EventsPath, Monitor.Witness.Events)
                & JsonStore.SaveDay(AppInfo.DayPath, Monitor.History, DateTimeOffset.UtcNow);
        }
    }

    // ------------------------------------------------------------ ventanas y menú

    private void OnPanelOpenChanged(bool open)
    {
        Monitor.Watching = open;
        _idleTimer?.Stop();
        if (!open)
        {
            _idleTimer?.Start();
        }

        // También al cerrar: lo que pasó con el panel delante ya está visto.
        Monitor.Witness.MarkAllSeen();
        _ = Task.Run(SaveEvents);
        UpdateIndicators();
    }

    /// <summary>
    /// El panel se crea la primera vez que se abre: hasta entonces no hace falta cargar casi nada
    /// de WinUI, que es lo que más memoria ocupa. Después se reutiliza siempre el mismo.
    /// </summary>
    private PanelWindow Panel()
    {
        if (_panel is null)
        {
            long started = Stopwatch.GetTimestamp();
            _panel = new PanelWindow(this);
            _panel.OpenChanged += OnPanelOpenChanged;
            AppLog.Info($"Panel creado en {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms");
        }

        return _panel;
    }

    private void ReleaseMemory()
    {
        if (_exiting || _panel?.IsOpen == true || _settingsWindow?.IsOpen == true)
        {
            return;
        }

        // Las ventanas se quedan, ocultas: WinUI no libera del todo una ventana cerrada (de 1 a 5 MB y
        // decenas de objetos gráficos cada vez) y crear otra en cada apertura acabaría agotándolos.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        Interop.NativeMethods.TrimWorkingSet();
    }

    private void TogglePanel(MetricKind? metric, int x, int y, bool keyboard)
    {
        if (_panel?.IsOpen == true)
        {
            _panel.Hide();
        }
        else if (_panel?.RecentlyHidden != true)
        {
            Panel().ShowAt(x, y, metric, keyboard);
        }
    }

    public void ShowPanelDefault()
    {
        // Esquina de la pantalla principal junto al reloj.
        if (DisplayArea.Primary is not { } primary)
        {
            return; // sesión sin pantalla
        }

        RectInt32 work = primary.WorkArea;
        Panel().ShowAt(work.X + work.Width - 1, work.Y + work.Height - 1);
    }

    private void ShowMenu(int x, int y)
    {
        if (_host is null)
        {
            return;
        }

        _panel?.Hide();
        TrayMenuItem[] items =
        [
            new((int)MenuCommand.Open, Loc.Get("MenuOpen"), IsDefault: true),
            new((int)MenuCommand.TaskManager, Loc.Get("MenuTaskManager")),
            TrayMenuItem.Separator,
            new((int)MenuCommand.Settings, Loc.Get("MenuSettings")),
            new((int)MenuCommand.Startup, Loc.Get("MenuStartup"), IsChecked: _startupEnabled),
            TrayMenuItem.Separator,
            new((int)MenuCommand.Exit, Loc.Get("MenuExit")),
        ];

        switch ((MenuCommand)_host.ShowMenu(items, x, y, ThemeHelper.TaskbarUsesLightTheme()))
        {
            case MenuCommand.Open:
                Panel().ShowAt(x, y);
                break;
            case MenuCommand.TaskManager:
                OpenTaskManager();
                break;
            case MenuCommand.Settings:
                OpenSettings();
                break;
            case MenuCommand.Startup:
                _ = EnableStartupOrExplainAsync(!_startupEnabled);
                break;
            case MenuCommand.Exit:
                Exit();
                break;
        }
    }

    public static void OpenTaskManager()
    {
        try
        {
            // Ruta completa: así no se puede colar otro "taskmgr.exe" que esté antes en el PATH.
            string path = Path.Combine(Environment.SystemDirectory, "taskmgr.exe");
            using Process? process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            AppLog.Warn($"No se pudo abrir el Administrador de tareas: {ex.Message}");
        }
    }

    /// <summary>Otra copia de la app intentó arrancar: se enseña el panel de esta.</summary>
    public void OnSecondInstance(AppActivationArguments activation)
    {
        // Solo se mira si pide los ajustes; cualquier otro argumento se ignora.
        string arguments = activation.Data is global::Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch
            ? launch.Arguments ?? ""
            : "";
        bool settings = HasArgument(arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries), SettingsArgument);
        _dispatcher.Post(settings ? OpenSettings : ShowPanelDefault);
    }

    public void OpenSettings()
    {
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(this);
            _settingsWindow.Hidden += () => _idleTimer?.Start();
        }

        _idleTimer?.Stop();
        _settingsWindow.Open();
        Interop.NativeMethods.SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(_settingsWindow));
    }

    // ------------------------------------------------------------ salir

    public void Restart()
    {
        Cleanup();
        if (AppInfo.IsPackaged)
        {
            // Si sale bien no vuelve. Si vuelve, todo está ya cerrado: solo queda salir.
            AppLog.Error($"Windows no reinició la app: {AppInstance.Restart("")}");
            Application.Current.Exit();
            return;
        }

        try
        {
            // Se libera la "instancia única" antes de lanzar la nueva copia.
            AppInstance.GetCurrent().UnregisterKey();
            if (Environment.ProcessPath is string exe && File.Exists(exe))
            {
                using Process? process = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false });
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("No se pudo reiniciar", ex);
        }

        Application.Current.Exit();
    }

    public void Exit()
    {
        Cleanup();
        Application.Current.Exit();
    }

    private void Cleanup()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        AppLog.Info("Cerrando");
        _saveTimer?.Stop();
        _idleTimer?.Stop();
        Monitor.Dispose();
        Monitor.Witness.Flush();
        Save();
        _bar?.Dispose();
        _bar = null;
        _host?.Dispose();
    }
}
