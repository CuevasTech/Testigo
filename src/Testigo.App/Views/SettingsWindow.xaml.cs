using System.Diagnostics;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Testigo.Core;
using Testigo.Interop;
using Testigo.Services;
using Windows.Graphics;

namespace Testigo.Views;

/// <summary>Ventana de ajustes con el aspecto de la app Configuración de Windows 11.</summary>
public sealed partial class SettingsWindow : Window
{
    private readonly AppController _controller;
    private readonly Dictionary<MetricKind, ToggleButton> _metricButtons = [];
    private readonly Dictionary<ComboBox, object[]> _values = [];
    private bool _loading = true;

    internal SettingsWindow(AppController controller)
    {
        _controller = controller;
        InitializeComponent();
        Title = $"{Loc.Get("AppDisplayName")}: {Loc.Get("SettingsTitle")}";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(AppInfo.IconPath);
        SizeAndCenter();

        ApplyTexts();
        BuildMetrics();
        BuildAlerts();
        _controller.BarChanged += UpdateAvailability;
        AppWindow.Closing += (_, e) =>
        {
            e.Cancel = true; // se oculta y se reutiliza
            AppWindow.Hide();
            Hidden?.Invoke();
        };
    }

    public bool IsOpen => AppWindow.IsVisible;

    internal event Action? Hidden;

    /// <summary>La enseña con lo que haya ahora: el menú o la barra pueden haber cambiado algo desde la última vez.</summary>
    internal void Open()
    {
        if (!IsOpen)
        {
            _loading = true;
            LoadValues();
            ShowCleared(null);
            _loading = false;
            _ = LoadStartupAsync();
        }

        Activate();
    }

    private void SizeAndCenter()
    {
        double scale = Math.Max(1.0, NativeMethods.GetDpiForSystem() / 96.0);
        RectInt32 work = DisplayArea.Primary.WorkArea;
        int w = Math.Min((int)(800 * scale), work.Width);
        int h = Math.Min((int)(820 * scale), work.Height);
        AppWindow.MoveAndResize(new RectInt32(work.X + ((work.Width - w) / 2), work.Y + ((work.Height - h) / 2), w, h));
    }

    private void ApplyTexts()
    {
        TitleBarText.Text = Loc.Get("AppDisplayName");
        PageTitle.Text = Loc.Get("SettingsTitle");
        BarHeader.Text = Loc.Get("SectionBar");
        PlacementCard.Header = Loc.Get("PlacementHeader");
        UnavailableBar.Message = Loc.Get("PlacementUnavailable");
        NotSavedBar.Message = Loc.Get("NotSaved");
        MetricsCard.Header = Loc.Get("MetricsHeader");
        StyleCard.Header = Loc.Get("StyleHeader");
        RefreshCard.Header = Loc.Get("RefreshHeader");
        UnitsCard.Header = Loc.Get("UnitsHeader");
        AlertsHeader.Text = Loc.Get("SectionAlerts");
        AlertsDesc.Text = Loc.Get("AlertsDesc");
        ClearCard.Header = Loc.Get("ClearHeader");
        ClearConfirm.Content = Loc.Get("ClearConfirm");
        GeneralHeader.Text = Loc.Get("SectionGeneral");
        StartupCard.Header = Loc.Get("StartupHeader");
        LanguageCard.Header = Loc.Get("LanguageHeader");
        RestartBar.Title = Loc.Get("RestartTitle");
        RestartButton.Content = Loc.Get("RestartNow");
        AboutHeader.Text = Loc.Get("SectionAbout");
        AboutCard.Header = $"{Loc.Get("AppDisplayName")} {AppInfo.Version}";
        AboutCard.Description = Loc.Get("AboutDesc");
        SourceLink.Content = Loc.Get("AboutSource");
        SourceLink.NavigateUri = new Uri(AppInfo.RepositoryUrl);
        LogsCard.Header = Loc.Get("LogsHeader");
        LogsButton.Content = Loc.Get("LogsButton");
        StartupToggle.OnContent = Loc.Get("On");
        StartupToggle.OffContent = Loc.Get("Off");

        Fill(PlacementCombo, (Loc.Get("PlacementTaskbar"), Placement.Taskbar), (Loc.Get("PlacementTray"), Placement.Tray));
        Fill(StyleCombo, [.. Enum.GetValues<BarStyle>().Select(s => (Loc.Get("Style" + s), (object)s))]);
        Fill(RefreshCombo, [.. new[] { 1, 2, 5 }.Select(s => (Loc.Format("RefreshSeconds", s), (object)s))]);
        Fill(UnitsCombo, (Loc.Get("UnitsBits"), true), (Loc.Get("UnitsBytes"), false));
        Fill(LanguageCombo, (Loc.Get("LanguageAuto"), "auto"), ("Español", "es"), ("English", "en"));
        foreach ((SettingsCard card, FrameworkElement control) in new (SettingsCard, FrameworkElement)[]
        {
            (PlacementCard, PlacementCombo), (StyleCard, StyleCombo), (RefreshCard, RefreshCombo),
            (UnitsCard, UnitsCombo), (LanguageCard, LanguageCombo), (StartupCard, StartupToggle),
        })
        {
            AutomationProperties.SetName(control, (string)card.Header);
        }
    }

    private void BuildMetrics()
    {
        foreach (MetricKind metric in Enum.GetValues<MetricKind>())
        {
            var button = new ToggleButton { Content = metric == MetricKind.Memory ? Loc.Get("ShortMemory") : Loc.Metric(metric), IsChecked = _controller.Settings.BarMetrics.Contains(metric) };
            button.Click += (_, _) => ChangeMetrics();
            _metricButtons[metric] = button;
            MetricsPanel.Children.Add(button);
        }

        KeepOne();
    }

    private void ChangeMetrics()
    {
        _controller.UpdateSettings(s => s.BarMetrics = [.. _metricButtons.Where(b => b.Value.IsChecked == true).Select(b => b.Key)]);
        KeepOne();
    }

    /// <summary>La última que queda no se puede quitar: sin nada en la barra no habría dónde pulsar.</summary>
    private void KeepOne()
    {
        int on = _metricButtons.Values.Count(b => b.IsChecked == true);
        foreach (ToggleButton button in _metricButtons.Values)
        {
            button.IsEnabled = on > 1 || button.IsChecked != true;
        }
    }

    private void BuildAlerts()
    {
        foreach (MetricKind metric in new[] { MetricKind.Cpu, MetricKind.Memory, MetricKind.Disk, MetricKind.Gpu })
        {
            bool on = _controller.Settings.Thresholds.TryGetValue(metric, out int threshold);
            int current = on ? threshold : AppSettings.DefaultThreshold(metric);
            var value = new TextBlock { MinWidth = 44, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right, Text = DisplayText.Percent(current, Loc.Culture) };
            var slider = new Slider { Width = 160, Minimum = AppSettings.MinThreshold, Maximum = AppSettings.MaxThreshold, StepFrequency = 5, Value = current, IsEnabled = on, VerticalAlignment = VerticalAlignment.Center };
            var toggle = new ToggleSwitch { IsOn = on, OnContent = "", OffContent = "", MinWidth = 0 };
            AutomationProperties.SetName(slider, Loc.Format("ThresholdName", Loc.Metric(metric)));
            AutomationProperties.SetName(toggle, Loc.Metric(metric));

            void Apply()
            {
                if (_loading)
                {
                    return;
                }

                slider.IsEnabled = toggle.IsOn;
                value.Text = DisplayText.Percent(slider.Value, Loc.Culture);
                _controller.UpdateSettings(s =>
                {
                    if (toggle.IsOn)
                    {
                        s.Thresholds[metric] = (int)slider.Value;
                    }
                    else
                    {
                        s.Thresholds.Remove(metric);
                    }
                });
            }

            slider.ValueChanged += (_, _) => Apply();
            toggle.Toggled += (_, _) => Apply();
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            row.Children.Add(value);
            row.Children.Add(slider);
            row.Children.Add(toggle);
            AlertsPanel.Children.Add(new SettingsCard { Header = Loc.Metric(metric), Content = row });
        }
    }

    private void LoadValues()
    {
        AppSettings s = _controller.Settings;
        Pick(PlacementCombo, s.Placement);
        Pick(StyleCombo, s.BarStyle);
        Pick(RefreshCombo, s.RefreshSeconds);
        Pick(UnitsCombo, s.NetworkInBits);
        Pick(LanguageCombo, s.Language);
        UpdateAvailability();
    }

    private void UpdateAvailability()
    {
        bool taskbar = _controller.Settings.Placement == Placement.Taskbar;
        UnavailableBar.Visibility = taskbar && !_controller.BarActive ? Visibility.Visible : Visibility.Collapsed;
        StyleCard.IsEnabled = taskbar;
        NotSavedBar.IsOpen = _controller.SettingsNotSaved;
        NotSavedBar.Visibility = _controller.SettingsNotSaved ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task LoadStartupAsync() => ShowStartup(await _controller.GetStartupStateAsync());

    private void ShowStartup(StartupState state)
    {
        bool loading = _loading;
        _loading = true;
        StartupToggle.IsOn = state == StartupState.Enabled;
        StartupToggle.IsEnabled = state is StartupState.Enabled or StartupState.Disabled;
        StartupCard.Description = state switch
        {
            StartupState.DisabledByUser => Loc.Get("StartupBlockedUser"),
            StartupState.ControlledByPolicy => Loc.Get("StartupBlockedPolicy"),
            _ => "",
        };
        _loading = loading;
    }

    private void Fill(ComboBox combo, params (string Text, object Value)[] items)
    {
        foreach ((string text, _) in items)
        {
            combo.Items.Add(text);
        }

        _values[combo] = [.. items.Select(i => i.Value)];
    }

    private void Pick(ComboBox combo, object value) => combo.SelectedIndex = Math.Max(0, Array.IndexOf(_values[combo], value));

    private void Changed<T>(ComboBox combo, Action<AppSettings, T> apply)
    {
        if (!_loading && combo.SelectedIndex >= 0 && _values[combo][combo.SelectedIndex] is T value)
        {
            _controller.UpdateSettings(s => apply(s, value));
        }
    }

    private void PlacementCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => Changed<Placement>(PlacementCombo, (s, v) => s.Placement = v);

    private void StyleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => Changed<BarStyle>(StyleCombo, (s, v) => s.BarStyle = v);

    private void RefreshCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => Changed<int>(RefreshCombo, (s, v) => s.RefreshSeconds = v);

    private void UnitsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => Changed<bool>(UnitsCombo, (s, v) => s.NetworkInBits = v);

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        Changed<string>(LanguageCombo, (s, v) => s.Language = v);
        RestartBar.Visibility = _loading ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void StartupToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_loading)
        {
            ShowStartup(await _controller.SetStartupAsync(StartupToggle.IsOn));
        }
    }

    private void ClearConfirm_Click(object sender, RoutedEventArgs e)
    {
        ClearFlyout.Hide();
        ShowCleared(_controller.ClearData());
    }

    /// <summary>Null: aún no se ha pedido borrar nada.</summary>
    private void ShowCleared(bool? cleared)
    {
        ClearButton.Content = Loc.Get(cleared == true ? "ClearDone" : "ClearButton");
        ClearButton.IsEnabled = cleared != true;
        ClearCard.Description = Loc.Get(cleared == false ? "ClearFailed" : "ClearDesc");
    }

    private void RestartButton_Click(object sender, RoutedEventArgs e) => _controller.Restart();

    private void LogsButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppInfo.LogDirectory);
            using Process? process = Process.Start(new ProcessStartInfo(AppInfo.LogDirectory + Path.DirectorySeparatorChar) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"No se pudo abrir la carpeta de registros: {ex.Message}");
        }
    }
}
