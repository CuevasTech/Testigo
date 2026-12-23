using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Testigo.Core;
using Testigo.Interop;
using Testigo.Services;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using WinRT.Interop;
using VirtualKey = Windows.System.VirtualKey;

namespace Testigo.Views;

/// <summary>
/// El panel que se abre al pulsar la barra: las cinco medidas, el gráfico de la elegida, qué
/// apps la están usando y el registro de lo que pasó. Al quitarlo solo se oculta, para volver a
/// abrirse al momento; si pasa un rato sin usarse, <see cref="AppController"/> lo cierra del todo.
/// </summary>
public sealed partial class PanelWindow : Window
{
    private const double WidthDip = 380;
    private const double MarginDip = 12;
    private const double LogHeightDip = 156;
    private const double MinLogHeightDip = 60;
    private const int UsageRows = 3;
    private const int MaxLogRows = 50;
    private static readonly TimeSpan s_reopenGuard = TimeSpan.FromMilliseconds(400);

    private readonly AppController _controller;
    private readonly nint _hwnd;
    private readonly HistoryChart _chart = new();
    private readonly Dictionary<MetricKind, Tab> _tabs = [];
    private readonly Dictionary<HistoryRange, (Button Button, TextBlock Text, Border Mark)> _ranges = [];
    private readonly List<UsageRow> _usage = [];
    private readonly List<LogRow> _log = [];
    private readonly UISettings _uiSettings = new();
    private MetricKind _metric = MetricKind.Cpu;
    private HistoryRange _range = HistoryRange.Minute;
    private PointInt32 _anchor;
    private DateTimeOffset _hiddenAt = DateTimeOffset.MinValue;
    private bool _taskbarAtTop;
    private bool _hadUnseen;
    private double _lastHeight;

    internal PanelWindow(AppController controller)
    {
        _controller = controller;
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);

        Title = Loc.Get("AppDisplayName");
        AppWindow.IsShownInSwitchers = false;
        AppWindow.SetIcon(AppInfo.IconPath);

        OverlappedPresenter presenter = OverlappedPresenter.Create();
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.IsAlwaysOnTop = true;
        presenter.SetBorderAndTitleBar(true, false);
        AppWindow.SetPresenter(presenter);
        SetRoundedCorners(_hwnd);

        Activated += OnActivated;
        AppWindow.Closing += OnClosing;
        Build();
        Root.ActualThemeChanged += OnThemeChanged;
    }

    private void OnActivated(object sender, WindowActivatedEventArgs e)
    {
        // Como los paneles de Windows: al hacer clic fuera, se oculta.
        if (e.WindowActivationState == WindowActivationState.Deactivated && !App.KeepPanelOpen)
        {
            Hide();
        }
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        e.Cancel = true; // se oculta y se reutiliza
        Hide();
    }

    private void OnThemeChanged(FrameworkElement sender, object args)
    {
        Theme.Reset();
        _log.ForEach(r => r.Forget());
        Refresh();
    }

    public bool IsOpen => AppWindow.IsVisible;

    /// <summary>True justo después de ocultarse (el clic en la barra que lo cerró no debe reabrirlo).</summary>
    public bool RecentlyHidden => DateTimeOffset.UtcNow - _hiddenAt < s_reopenGuard;

    /// <summary>El panel se abrió (true) o se ocultó (false).</summary>
    internal event Action<bool>? OpenChanged;

    // ------------------------------------------------------------ construcción

    private void Build()
    {
        foreach (MetricKind metric in Enum.GetValues<MetricKind>())
        {
            var tab = new Tab(metric);
            Grid.SetColumn(tab.Button, (int)metric);
            tab.Button.Click += (_, _) => Select(metric, _range);
            Tabs.Children.Add(tab.Button);
            _tabs[metric] = tab;
        }

        foreach (HistoryRange range in Enum.GetValues<HistoryRange>())
        {
            var text = new TextBlock { Text = Loc.Get("Range" + range), FontSize = 12 };
            var mark = new Border { Height = 2, CornerRadius = new CornerRadius(1), Margin = new Thickness(0, 1, 0, 0) };
            var stack = new StackPanel();
            stack.Children.Add(text);
            stack.Children.Add(mark);
            var button = new Button { Content = stack, Style = Flat, Padding = new Thickness(8, 5, 8, 5) };
            AutomationProperties.SetName(button, Loc.Get($"Range{range}Name"));
            button.Click += (_, _) => Select(_metric, range);
            Ranges.Children.Add(button);
            _ranges[range] = (button, text, mark);
        }

        for (int i = 0; i < UsageRows; i++)
        {
            var row = new UsageRow();
            _usage.Add(row);
            Usage.Children.Add(row.Root);
        }

        if (App.ScreenshotMode)
        {
            // En las capturas los botones se pulsan por automatización: sin recuadro de foco.
            _tabs.Values.Select(t => t.Button).Concat(_ranges.Values.Select(r => r.Button)).ToList().ForEach(b => b.UseSystemFocusVisuals = false);
        }

        ChartHost.Children.Add(_chart);
        LogEmpty.Text = Loc.Get("LogEmpty");
        TaskManagerButton.Content = Loc.Get("OpenTaskManager");
        ToolTipService.SetToolTip(SettingsButton, Loc.Get("SettingsTooltip"));
        AutomationProperties.SetName(SettingsButton, Loc.Get("SettingsTooltip"));
        WelcomeBar.Title = Loc.Get("WelcomeTitle");
        WelcomeBar.Message = Loc.Get("WelcomeBody");
        WelcomeButton.Content = Loc.Get("WelcomeEnable");
    }

    private static Style Flat { get; } = Theme.Style("FlatButtonStyle");

    private void Select(MetricKind metric, HistoryRange range)
    {
        _metric = metric;
        _range = range;
        Refresh();
    }

    // ------------------------------------------------------------ datos

    /// <summary>Vuelve a pintar con lo último que se sabe. Solo trabaja con el panel abierto.</summary>
    internal void Refresh()
    {
        SystemReading? reading = _controller.Monitor.Latest;
        Witness witness = _controller.Monitor.Witness;
        AppSettings settings = _controller.Settings;
        DateTimeOffset now = reading?.Time ?? DateTimeOffset.UtcNow;

        foreach ((MetricKind metric, Tab tab) in _tabs)
        {
            tab.Update(Loc.Value(metric, reading?.Value(metric), settings.NetworkInBits), witness.LampFor(metric), metric == _metric);
        }

        foreach ((HistoryRange range, (Button button, TextBlock text, Border mark)) in _ranges)
        {
            bool selected = range == _range;
            text.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            text.Foreground = Theme.Brush(Root, selected ? "TextBrush" : "SecondaryTextBrush");
            mark.Background = selected ? Theme.Brush(Root, "TextBrush") : null;
            AutomationProperties.SetItemStatus(button, selected ? Loc.Get("On") : "");
        }

        IReadOnlyList<WitnessEvent> events = witness.Events;
        DetailText.Text = reading is null ? "" : Detail(reading);
        ToolTipService.SetToolTip(DetailText, _metric == MetricKind.Cpu && reading?.ProcessCount is int count
            ? $"{DetailText.Text}, {Loc.Format("DetailProcesses", count)}"
            : DetailText.Text);
        _chart.Show(new ChartData(
            _metric,
            _range,
            _controller.Monitor.History.Points(_metric, _range, now),
            now,
            settings.Thresholds.TryGetValue(_metric, out int threshold) ? threshold : null,
            settings.NetworkInBits,
            events));
        ShowUsage(reading, settings, witness.LampFor(_metric));
        ShowLog(events, witness);
        WelcomeBar.IsOpen = !settings.WelcomeDismissed && !App.ScreenshotMode;

        if (IsOpen)
        {
            DispatcherQueue.Post(RepositionIfNeeded, DispatcherQueuePriority.Low);
        }
    }

    private string Detail(SystemReading r)
    {
        string Join(params string?[] parts) => string.Join(", ", parts.Where(p => !string.IsNullOrEmpty(p)));
        return _metric switch
        {
            MetricKind.Cpu => Join(
                r.CpuName,
                r.CpuMhz is double mhz ? $"{(mhz / 1000).ToString("0.0", Loc.Culture)}\u00A0GHz" : null),
            MetricKind.Memory => Loc.Format("DetailMemory", DisplayText.Bytes(r.MemoryUsed, Loc.Culture), DisplayText.Bytes(r.MemoryTotal, Loc.Culture)),
            MetricKind.Disk => Loc.Format("DetailDisk", r.DiskName ?? Loc.Metric(MetricKind.Disk), DisplayText.Rate(r.DiskRead, false, Loc.Culture), DisplayText.Rate(r.DiskWrite, false, Loc.Culture)),
            MetricKind.Network => r.NetworkName ?? Loc.Get("DetailNoNetwork"),
            _ => r.GpuPercent is null
                ? Loc.Get("DetailNoGpu")
                : Join(r.GpuName, r.GpuTemperature is double t ? $"{t.ToString("0", Loc.Culture)}\u00A0°C" : null),
        };
    }

    private void ShowUsage(SystemReading? reading, AppSettings settings, Lamp lamp)
    {
        if (_metric == MetricKind.Network)
        {
            // Windows no reparte la red por apps sin permisos de administrador: se enseña lo que sí se sabe.
            double down = reading?.NetworkDown ?? 0;
            double up = reading?.NetworkUp ?? 0;
            double top = Math.Max(125_000, Math.Max(down, up));
            _usage[0].Show(Loc.Get("NetworkDown"), DisplayText.Rate(down, settings.NetworkInBits, Loc.Culture), down / top, highlight: false);
            _usage[1].Show(Loc.Get("NetworkUp"), DisplayText.Rate(up, settings.NetworkInBits, Loc.Culture), up / top, highlight: false);
            _usage[2].Clear();
            return;
        }

        IReadOnlyList<AppUsage> apps = reading?.AppsFor(_metric) ?? [];
        double full = _metric switch
        {
            MetricKind.Memory => Math.Max(1, reading?.MemoryTotal ?? 1),
            MetricKind.Disk => Math.Max(1_000_000, apps.Count > 0 ? apps[0].Value : 0),
            _ => 100,
        };
        for (int i = 0; i < _usage.Count; i++)
        {
            if (i < apps.Count)
            {
                _usage[i].Show(apps[i].Name, Loc.Usage(_metric, apps[i].Value), apps[i].Value / full, highlight: i == 0 && lamp >= Lamp.Lit);
            }
            else if (i == 0)
            {
                bool measuring = reading?.Apps is null || (_metric != MetricKind.Gpu && reading.AppsFor(MetricKind.Cpu).Count == 0);
                _usage[i].Show(measuring ? Loc.Get("AppsMeasuring") : "–", "", 0, highlight: false);
            }
            else
            {
                _usage[i].Clear();
            }
        }
    }

    private void ShowLog(IReadOnlyList<WitnessEvent> all, Witness witness)
    {
        List<WitnessEvent> events = [.. all.Take(MaxLogRows)];
        LogTitle.Text = Loc.Get(_hadUnseen ? "LogUnseen" : "LogTitle");
        LogEmpty.Visibility = events.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LogScroll.Visibility = events.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        for (int i = 0; i < events.Count; i++)
        {
            if (i == _log.Count)
            {
                var row = new LogRow();
                row.Button.Click += (_, _) =>
                {
                    if (row.Event is { } e)
                    {
                        // Lleva al gráfico donde se ve ese suceso.
                        Select(e.Metric, DateTimeOffset.UtcNow - e.Start < TimeSpan.FromMinutes(55) ? HistoryRange.Hour : HistoryRange.Day);
                    }
                };
                _log.Add(row);
                Log.Children.Add(row.Button);
            }

            _log[i].Show(events[i], witness.IsOngoing(events[i]), Root);
        }

        for (int i = _log.Count - 1; i >= events.Count; i--)
        {
            Log.Children.RemoveAt(i);
            _log.RemoveAt(i);
        }
    }

    // ------------------------------------------------------------ mostrar y colocar

    internal void ShowAt(int x, int y, MetricKind? metric = null, bool fromKeyboard = false)
    {
        _anchor = new PointInt32(x, y);
        _metric = metric ?? _metric;
        _range = HistoryRange.Minute;
        Theme.Reset();
        _log.ForEach(r => r.Forget());
        _hadUnseen = _controller.Monitor.Witness.FinishedEvents.Any(e => !e.Seen);
        Refresh();
        LogScroll.ChangeView(null, 0, null, disableAnimation: true);
        Reposition();
        AppWindow.Show(true);
        Activate();
        NativeMethods.SetForegroundWindow(_hwnd);
        // El foco va dentro del panel (para que funcione Esc), pero el recuadro de foco solo se
        // dibuja si se abrió con el teclado, como en los paneles de Windows.
        _tabs[_metric].Button.Focus(fromKeyboard ? FocusState.Keyboard : FocusState.Pointer);
        PlayEntrance();
        OpenChanged?.Invoke(true);

        // Tras el primer pase de diseño se ajusta la altura exacta.
        DispatcherQueue.Post(Reposition, DispatcherQueuePriority.Low);
    }

    internal void Hide()
    {
        if (AppWindow.IsVisible)
        {
            AppWindow.Hide();
            _hiddenAt = DateTimeOffset.UtcNow;
            OpenChanged?.Invoke(false);
        }
    }

    private void RepositionIfNeeded()
    {
        // Cada segundo se vuelve a pintar; la ventana solo se mueve si ha cambiado de altura.
        if (IsOpen && Math.Abs(MeasureHeight(ContentPanel.ActualWidth > 0 ? ContentPanel.ActualWidth : WidthDip) - _lastHeight) > 0.5)
        {
            Reposition();
        }
    }

    private void Reposition()
    {
        DisplayArea area = DisplayArea.GetFromPoint(_anchor, DisplayAreaFallback.Nearest);
        RectInt32 work = area.WorkArea;
        RectInt32 outer = area.OuterBounds;
        double scale = ScaleAt(_anchor) * App.Zoom;

        // Lo que ocupa el marco de la ventana (diferencia entre tamaño total y área de cliente).
        int frameW = Math.Max(0, AppWindow.Size.Width - AppWindow.ClientSize.Width);
        int frameH = Math.Max(0, AppWindow.Size.Height - AppWindow.ClientSize.Height);

        int w = (int)Math.Round(WidthDip * scale);
        int m = (int)Math.Round(MarginDip * scale);
        double available = (work.Height - (2 * m) - frameH) / scale;
        LogScroll.MaxHeight = LogHeightDip;
        _lastHeight = MeasureHeight((w - frameW) / scale);
        if (_lastHeight > available)
        {
            // En pantallas bajas cede el registro, que ya se desplaza; lo demás tiene que verse entero.
            LogScroll.MaxHeight = Math.Max(MinLogHeightDip, LogHeightDip - (_lastHeight - available));
            _lastHeight = Math.Min(available, MeasureHeight((w - frameW) / scale));
        }

        int h = Math.Min((int)Math.Ceiling(_lastHeight * scale) + frameH, work.Height - (2 * m));

        // Centrado sobre lo que se ha pulsado, sin salirse de la pantalla y pegado a la barra.
        int x = Math.Clamp(_anchor.X - (w / 2), work.X + m, Math.Max(work.X + m, work.X + work.Width - w - m));
        int y = work.Y + work.Height - h - m;
        _taskbarAtTop = work.Y > outer.Y;
        if (_taskbarAtTop)
        {
            y = work.Y + m;
        }

        AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
        if (App.Zoom > 1)
        {
            (Root.Width, Root.Height) = ((w - frameW) / scale, (h - frameH) / scale);
            (Root.HorizontalAlignment, Root.VerticalAlignment) = (HorizontalAlignment.Left, VerticalAlignment.Top);
            Root.RenderTransform = new ScaleTransform { ScaleX = App.Zoom, ScaleY = App.Zoom };
        }
    }

    private double MeasureHeight(double widthDip)
    {
        if (ContentPanel.XamlRoot is null)
        {
            return 540; // aún sin diseñar: se corrige en cuanto se muestra
        }

        ContentPanel.Measure(new Size(widthDip, double.PositiveInfinity));
        return Math.Ceiling(ContentPanel.DesiredSize.Height);
    }

    private static double ScaleAt(PointInt32 point)
    {
        nint monitor = NativeMethods.MonitorFromPoint(new NativeMethods.POINT { X = point.X, Y = point.Y }, NativeMethods.MONITOR_DEFAULTTONEAREST);
        return monitor != 0 && NativeMethods.GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 && dpi > 0
            ? dpi / 96.0
            : NativeMethods.GetDpiForSystem() / 96.0;
    }

    private void PlayEntrance()
    {
        if (!_uiSettings.AnimationsEnabled)
        {
            return; // «Mostrar animaciones» desactivado en Windows
        }

        var slide = new DoubleAnimation
        {
            From = _taskbarAtTop ? -24 : 24,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(240),
            EasingFunction = new ExponentialEase { Exponent = 6, EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(slide, SlideTransform);
        Storyboard.SetTargetProperty(slide, "Y");
        var fade = new DoubleAnimation { From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(140) };
        Storyboard.SetTarget(fade, ContentPanel);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(slide);
        storyboard.Children.Add(fade);
        storyboard.Begin();
    }

    // ------------------------------------------------------------ botones

    private void Root_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Escape:
                Hide();
                e.Handled = true;
                break;
            case >= VirtualKey.Number1 and <= VirtualKey.Number5:
                Select((MetricKind)(e.Key - VirtualKey.Number1), _range);
                e.Handled = true;
                break;
        }
    }

    private void TaskManager_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        AppController.OpenTaskManager();
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        _controller.OpenSettings();
    }

    private async void WelcomeButton_Click(object sender, RoutedEventArgs e)
    {
        await _controller.EnableStartupOrExplainAsync(true);
        _controller.UpdateSettings(s => s.WelcomeDismissed = true);
    }

    private void WelcomeBar_CloseButtonClick(InfoBar sender, object args) =>
        _controller.UpdateSettings(s => s.WelcomeDismissed = true);

    private static unsafe void SetRoundedCorners(nint hwnd)
    {
        int preference = NativeMethods.DWMWCP_ROUND;
        NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, &preference, sizeof(int));
    }

    // ------------------------------------------------------------ piezas

    /// <summary>El punto que enseña el piloto, igual en las pestañas y en el registro.</summary>
    private static void PaintLamp(Ellipse dot, Lamp lamp, FrameworkElement theme)
    {
        dot.Fill = lamp == Lamp.Unseen ? null : Theme.Brush(theme, lamp switch
        {
            Lamp.Lit => "LampBrush",
            Lamp.Critical => "LampCriticalBrush",
            _ => "LampOffBrush",
        });
        dot.Stroke = lamp == Lamp.Unseen ? Theme.Brush(theme, "LampBrush") : null;
        dot.StrokeThickness = lamp == Lamp.Unseen ? 1.5 : 0;
    }

    private sealed class Tab
    {
        private readonly MetricKind _metric;
        private readonly Ellipse _lamp = new() { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _name = new() { FontSize = 12 };
        private readonly TextBlock _value = new() { FontSize = 18, FontFamily = Theme.GaugeFont, TextWrapping = TextWrapping.NoWrap };

        public Tab(MetricKind metric)
        {
            _metric = metric;
            _name.Text = Loc.Metric(metric);
            var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            top.Children.Add(_lamp);
            top.Children.Add(_name);
            var content = new StackPanel();
            content.Children.Add(top);
            content.Children.Add(_value);
            Button = new Button { Content = content, Style = Flat, Padding = new Thickness(7, 7, 2, 8) };
        }

        public Button Button { get; }

        public void Update(string value, Lamp lamp, bool selected)
        {
            _value.Text = value;
            _name.Foreground = Theme.Brush(Button, "SecondaryTextBrush");
            _value.Foreground = Theme.Brush(Button, "TextBrush");
            PaintLamp(_lamp, lamp, Button);
            Button.Background = selected ? Theme.Brush(Button, "SelectedTabBrush") : Theme.Transparent;
            AutomationProperties.SetName(Button, $"{Loc.Metric(_metric)}, {value}, {Loc.Get("Lamp" + lamp)}");
            AutomationProperties.SetItemStatus(Button, selected ? Loc.Get("On") : "");
        }
    }

    private sealed class UsageRow
    {
        private readonly TextBlock _name = new() { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock _value = new() { FontSize = 13, HorizontalAlignment = HorizontalAlignment.Right };
        private readonly Border _track = new() { Height = 4, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center };
        private readonly Border _bar = new() { Height = 4, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        private const double TrackWidth = 76;

        public UsageRow()
        {
            Root = new Grid { ColumnSpacing = 10, Height = 26 };
            Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(TrackWidth) });
            Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66) });
            _name.VerticalAlignment = VerticalAlignment.Center;
            _value.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(_track, 1);
            Grid.SetColumn(_bar, 1);
            Grid.SetColumn(_value, 2);
            foreach (UIElement element in new UIElement[] { _name, _track, _bar, _value })
            {
                Root.Children.Add(element);
            }
        }

        public Grid Root { get; }

        public void Show(string name, string value, double fraction, bool highlight)
        {
            Root.Opacity = 1;
            _name.Text = name;
            _value.Text = value;
            _name.Foreground = _value.Foreground = Theme.Brush(Root, "TextBrush");
            _track.Background = Theme.Brush(Root, "TrackBrush");
            _track.Opacity = value.Length > 0 ? 1 : 0;
            _bar.Background = Theme.Brush(Root, highlight ? "LampBrush" : "TraceBrush");
            _bar.Width = value.Length > 0 ? Math.Max(2, TrackWidth * Math.Clamp(double.IsFinite(fraction) ? fraction : 0, 0, 1)) : 0;
        }

        /// <summary>Vacía, pero ocupando su sitio: el panel no debe cambiar de altura al cambiar de medida.</summary>
        public void Clear()
        {
            Root.Opacity = 0;
            _name.Text = _value.Text = "";
        }
    }

    private sealed class LogRow
    {
        private readonly TextBlock _time = new() { FontSize = 13 };
        private readonly Ellipse _dot = new() { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 6, 0, 0) };
        private readonly TextBlock _what = new() { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock _who = new() { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };

        public LogRow()
        {
            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Loc.TwelveHourClock ? 62 : 42) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var texts = new StackPanel();
            texts.Children.Add(_what);
            texts.Children.Add(_who);
            Grid.SetColumn(_dot, 1);
            Grid.SetColumn(texts, 2);
            grid.Children.Add(_time);
            grid.Children.Add(_dot);
            grid.Children.Add(texts);
            Button = new Button { Content = grid, Style = Flat, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 5, 8, 6) };
        }

        public Button Button { get; }

        public WitnessEvent? Event { get; private set; }

        /// <summary>La próxima vez se vuelve a pintar aunque sea el mismo suceso (otro tema u otro día).</summary>
        public void Forget() => Event = null;

        public void Show(WitnessEvent e, bool ongoing, FrameworkElement theme)
        {
            if (!ongoing && ReferenceEquals(Event, e))
            {
                return; // lo terminado no cambia
            }

            Event = e;
            _time.Text = ongoing ? Loc.Get("LogNow") : Loc.When(e.Start);
            _what.Text = Loc.Event(e, ongoing);
            _who.Text = Loc.Culprit(e);
            _time.Foreground = _who.Foreground = Theme.Brush(theme, "SecondaryTextBrush");
            _what.Foreground = Theme.Brush(theme, "TextBrush");
            PaintLamp(_dot, e.IsCritical ? Lamp.Critical : Lamp.Lit, theme);
            AutomationProperties.SetName(Button, $"{_time.Text}, {_what.Text}, {_who.Text}");
        }
    }
}
