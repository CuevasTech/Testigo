using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Testigo.Core;
using Testigo.Services;
using Windows.Foundation;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace Testigo.Views;

/// <summary>Lo que hay que dibujar.</summary>
internal sealed record ChartData(
    MetricKind Metric,
    HistoryRange Range,
    IReadOnlyList<HistoryPoint> Points,
    DateTimeOffset Now,
    int? Threshold,
    bool InBits,
    IReadOnlyList<WitnessEvent> Events);

/// <summary>
/// El gráfico. La línea es neutra y se enciende en ámbar solo en el tramo que pasa del umbral:
/// es la misma línea dibujada dos veces, cada una recortada a su lado del umbral. Un punto marca
/// el pico de cada suceso del registro. Al pasar el ratón se lee la hora y el valor.
/// </summary>
internal sealed partial class HistoryChart : Grid
{
    private const double PlotTop = 10; // sitio para el punto del pico al 100 %
    private const double PlotHeight = 112;
    private const double DotSize = 9;

    private readonly Canvas _canvas = new() { Height = PlotTop + PlotHeight + 1 };
    private readonly Path _fill = new();
    private readonly Path _calm = new() { StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
    private readonly Path _lit = new() { StrokeThickness = 2.5, StrokeLineJoin = PenLineJoin.Round };
    private readonly Line _base = new() { StrokeThickness = 1 };
    private readonly Line _threshold = new() { StrokeThickness = 1, StrokeDashArray = [2, 4] };
    private readonly Line _cursor = new() { StrokeThickness = 1, Visibility = Visibility.Collapsed };
    private readonly Ellipse _cursorDot = new() { Width = DotSize, Height = DotSize, Visibility = Visibility.Collapsed };
    private readonly List<Ellipse> _dots = [];
    private readonly TextBlock _start = new() { FontSize = 11 };
    private readonly TextBlock _end = new() { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock _readout = new() { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _empty = new() { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private ChartData? _data;
    private double _max = 100;
    private double? _pointerX;

    /// <summary>Sin esto el lector de pantalla no ve el gráfico: un Grid no se anuncia aunque tenga nombre.</summary>
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed partial class Peer(HistoryChart owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;

        protected override string GetClassNameCore() => nameof(HistoryChart);
    }

    public HistoryChart()
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent); // para recibir el ratón en toda la zona
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        foreach (UIElement element in new UIElement[] { _base, _threshold, _fill, _calm, _lit, _cursor, _cursorDot })
        {
            _canvas.Children.Add(element);
        }

        var axis = new Grid { Margin = new Thickness(0, 3, 0, 0) };
        axis.Children.Add(_start);
        axis.Children.Add(_readout);
        axis.Children.Add(_end);
        SetRow(axis, 1);
        Children.Add(_canvas);
        Children.Add(_empty);
        Children.Add(axis);
        _end.Text = Loc.Get("ChartNow");
        _empty.Text = Loc.Get("ChartEmpty");

        ActualThemeChanged += (_, _) => ApplyColors();
        Loaded += (_, _) => ApplyColors();
        SizeChanged += (_, _) => Draw();
        PointerMoved += (_, e) =>
        {
            _pointerX = e.GetCurrentPoint(_canvas).Position.X;
            DrawCursor();
        };
        PointerExited += (_, _) => ClearPointer();
        PointerCanceled += (_, _) => ClearPointer();
    }

    public void Show(ChartData data)
    {
        _data = data;
        Draw();
    }

    private void ClearPointer()
    {
        _pointerX = null;
        DrawCursor();
    }

    private void ApplyColors()
    {
        _base.Stroke = Theme.Brush(this, "GridBrush");
        _threshold.Stroke = Theme.Brush(this, "ThresholdBrush");
        _fill.Fill = Theme.Brush(this, "TraceFillBrush");
        _calm.Stroke = Theme.Brush(this, "TraceBrush");
        _lit.Stroke = Theme.Brush(this, "LampBrush");
        _cursor.Stroke = Theme.Brush(this, "ThresholdBrush");
        _cursorDot.Fill = Theme.Brush(this, "TextBrush");
        foreach (TextBlock text in new[] { _start, _end, _empty })
        {
            text.Foreground = Theme.Brush(this, "SecondaryTextBrush");
        }

        _readout.Foreground = Theme.Brush(this, "TextBrush");
        Draw();
    }

    private double X(DateTimeOffset time) =>
        ActualWidth * (1 - ((_data!.Now - time) / SystemHistory.Span(_data.Range)));

    private double Y(double value) => PlotTop + (PlotHeight * (1 - Math.Clamp(value / _max, 0, 1)));

    private void Draw()
    {
        double width = ActualWidth;
        if (_data is not { } data || width <= 0)
        {
            return;
        }

        // La red no tiene máximo: la escala es su propio pico, con un mínimo de 1 Mbps para que
        // cuatro bytes sueltos no parezcan una descarga.
        _max = data.Metric == MetricKind.Network
            ? Math.Max(125_000, data.Points.Count > 0 ? data.Points.Max(p => p.Value) * 1.1 : 0)
            : 100;

        List<List<HistoryPoint>> segments = ChartShape.Segments(
            data.Points, SystemHistory.GapLimit(data.Range), SystemHistory.Span(data.Range), Math.Max(2, (int)(width / 1.5)));
        double thresholdY = data.Threshold is int t ? Y(t) : PlotTop - 20;

        (_base.X2, _base.Y1, _base.Y2) = (width, PlotTop + PlotHeight + 0.5, PlotTop + PlotHeight + 0.5);
        (_threshold.X2, _threshold.Y1, _threshold.Y2) = (width, thresholdY, thresholdY);
        _threshold.Visibility = data.Threshold is null ? Visibility.Collapsed : Visibility.Visible;

        _fill.Data = Build(segments, close: true);
        _calm.Data = Build(segments, close: false);
        _lit.Data = data.Threshold is null ? null : Build(segments, close: false);
        _calm.Clip = new RectangleGeometry { Rect = new Rect(0, Math.Max(0, thresholdY), width, PlotTop + PlotHeight + 2 - Math.Max(0, thresholdY)) };
        _lit.Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, Math.Max(0, thresholdY)) };

        _empty.Visibility = segments.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _start.Text = data.Range switch
        {
            HistoryRange.Minute => "-60\u00A0s",
            HistoryRange.Hour => Loc.Time(data.Now - TimeSpan.FromHours(1)),
            _ => DayAndTime(data.Now - TimeSpan.FromHours(24)),
        };

        DrawDots(data, segments);
        DrawCursor();

        string now = Loc.Value(data.Metric, data.Points.Count > 0 ? data.Points[^1].Value : null, data.InBits);
        string peak = Loc.Value(data.Metric, data.Points.Count > 0 ? data.Points.Max(p => p.Value) : null, data.InBits);
        AutomationProperties.SetName(this, Loc.Format("ChartName", Loc.Metric(data.Metric), Loc.Get($"Range{data.Range}Name"), now, peak));
    }

    private static string DayAndTime(DateTimeOffset time) => $"{time.ToLocalTime().ToString("ddd", Loc.Culture)} {Loc.Time(time)}";

    private void DrawDots(ChartData data, List<List<HistoryPoint>> segments)
    {
        // Cada punto del gráfico lleva la hora en que empieza su tramo, que puede ser anterior al suceso.
        TimeSpan bucket = data.Range switch
        {
            HistoryRange.Minute => TimeSpan.FromSeconds(1),
            HistoryRange.Hour => TimeSpan.FromSeconds(10),
            _ => TimeSpan.FromMinutes(1),
        };
        int used = 0;
        foreach (WitnessEvent e in data.Events)
        {
            // El punto va sobre la línea, en lo más alto que se ve de ese suceso.
            HistoryPoint? top = null;
            foreach (HistoryPoint p in segments.SelectMany(s => s))
            {
                if (p.Time >= e.Start - bucket && p.Time <= e.End && (top is null || p.Value > top.Value.Value))
                {
                    top = p;
                }
            }

            if (top is not { } peak || e.Metric != data.Metric || used >= 40)
            {
                continue;
            }

            if (used == _dots.Count)
            {
                var dot = new Ellipse { Width = DotSize, Height = DotSize };
                _dots.Add(dot);
                _canvas.Children.Add(dot);
            }

            Ellipse current = _dots[used++];
            current.Fill = Theme.Brush(this, e.IsCritical ? "LampCriticalBrush" : "LampBrush");
            current.Visibility = Visibility.Visible;
            Canvas.SetLeft(current, Math.Clamp(X(peak.Time) - (DotSize / 2), 0, ActualWidth - DotSize));
            Canvas.SetTop(current, Y(peak.Value) - (DotSize / 2));
        }

        for (int i = used; i < _dots.Count; i++)
        {
            _dots[i].Visibility = Visibility.Collapsed;
        }
    }

    private void DrawCursor()
    {
        HistoryPoint? nearest = null;
        if (_pointerX is double x && _data is { Points.Count: > 0 } data && ActualWidth > 0)
        {
            nearest = data.Points.MinBy(p => Math.Abs(X(p.Time) - x));
        }

        Visibility visible = nearest is null ? Visibility.Collapsed : Visibility.Visible;
        _cursor.Visibility = visible;
        _cursorDot.Visibility = visible;
        if (nearest is not { } point)
        {
            _readout.Text = "";
            return;
        }

        double left = Math.Clamp(X(point.Time), 0, ActualWidth);
        (_cursor.X1, _cursor.X2, _cursor.Y1, _cursor.Y2) = (left, left, PlotTop, PlotTop + PlotHeight);
        Canvas.SetLeft(_cursorDot, left - (DotSize / 2));
        Canvas.SetTop(_cursorDot, Y(point.Value) - (DotSize / 2));
        string time = Loc.Time(point.Time, seconds: _data!.Range != HistoryRange.Day);
        _readout.Text = $"{time}   {Loc.Value(_data.Metric, point.Value, _data.InBits)}";
    }

    private PathGeometry Build(List<List<HistoryPoint>> segments, bool close)
    {
        var geometry = new PathGeometry();
        foreach (List<HistoryPoint> points in segments)
        {
            // Con un solo punto se dibuja una rayita para que se vea.
            double first = X(points[0].Time);
            double last = Math.Max(X(points[^1].Time), first + 2);
            var line = new PolyLineSegment();
            for (int i = 1; i < points.Count - 1; i++)
            {
                line.Points.Add(new Point(X(points[i].Time), Y(points[i].Value)));
            }

            line.Points.Add(new Point(last, Y(points[^1].Value)));
            if (close)
            {
                line.Points.Add(new Point(last, PlotTop + PlotHeight));
                line.Points.Add(new Point(first, PlotTop + PlotHeight));
            }

            var figure = new PathFigure { StartPoint = new Point(first, Y(points[0].Value)), IsClosed = close, IsFilled = close };
            figure.Segments.Add(line);
            geometry.Figures.Add(figure);
        }

        return geometry;
    }
}
