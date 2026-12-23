using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using Testigo.Core;

namespace Testigo.Tray;

/// <summary>Una medida en la barra.</summary>
/// <param name="Fraction">Altura de la columna, de 0 a 1.</param>
/// <param name="Widest">El texto más ancho que puede tocarle: reserva el sitio para que la barra no baile.</param>
internal sealed record BarItem(MetricKind Metric, string Label, string Value, double Fraction, Lamp Lamp, string Tooltip, string Widest);

/// <summary>Medidas de la barra: tamaño total y recuadro de cada elemento (en píxeles).</summary>
internal sealed record BarLayout(Size Size, IReadOnlyList<Rectangle> Items, double Scale, BarStyle Style)
{
    /// <summary>Índice del elemento bajo el punto, o -1.</summary>
    public int HitTest(Point point)
    {
        for (int i = 0; i < Items.Count; i++)
        {
            if (Items[i].Contains(point))
            {
                return i;
            }
        }

        return -1;
    }

    public bool SameAs(BarLayout? other) =>
        other is not null && Size == other.Size && Scale.Equals(other.Scale) && Style == other.Style && Items.SequenceEqual(other.Items);
}

/// <summary>
/// Dibuja la barra. En calma todo va en el color del texto de Windows; el único color es el del
/// piloto que corona cada columna: ámbar si está pasando algo, rojo si dura más de cinco minutos
/// y un aro ámbar si pasó y aún no se ha visto. Medidas a 100 %; se multiplican por la escala.
/// </summary>
internal static class BarRenderer
{
    private const float Padding = 7f;
    private const float ColumnWidth = 4f;
    private const float ColumnHeight = 22f;
    private const float LampSize = 6f;
    private const float LampGap = 3f;
    private const float TextGap = 7f;
    private const float NumbersGap = 5f; // del punto al número, sin columna
    private const float ValueSize = 12f; // como el reloj
    private const float LabelSize = 11f;
    private const float ItemHeight = 40f; // como los botones de la barra de tareas
    private const float ItemGap = 2f;
    private const float Edge = 2f;
    private const float CornerRadius = 4f;

    private static readonly Lazy<FontFamily> s_regular = new(() => Family("Segoe UI"));
    private static readonly Lazy<FontFamily> s_strong = new(() => Family("Segoe UI Semibold", "Segoe UI"));

    public static Color Foreground(bool light) => light ? Color.FromArgb(0xE4, 0, 0, 0) : Color.White;

    /// <summary>Ámbar: más oscuro sobre la barra clara para que se distinga (3:1 como mínimo).</summary>
    public static Color Amber(bool light) => light ? Color.FromArgb(0xB8, 0x6A, 0x00) : Color.FromArgb(0xFF, 0xB0, 0x00);

    public static Color Red(bool light) => light ? Color.FromArgb(0xC4, 0x2B, 0x1C) : Color.FromArgb(0xFF, 0x6A, 0x55);

    public static BarLayout Measure(IReadOnlyList<BarItem> items, int barHeight, double scale, BarStyle style)
    {
        scale = Math.Clamp(scale, 0.5, 5.0);
        barHeight = Math.Max(16, barHeight);
        int itemHeight = Math.Min(Px(ItemHeight, scale), barHeight - (2 * Px(2, scale)));
        int itemY = (barHeight - itemHeight) / 2;

        using var bmp = new Bitmap(1, 1);
        using Graphics g = Graphics.FromImage(bmp);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var valueFont = new Font(s_strong.Value, ValueSize * (float)scale, FontStyle.Regular, GraphicsUnit.Pixel);
        using var labelFont = new Font(s_regular.Value, LabelSize * (float)scale, FontStyle.Regular, GraphicsUnit.Pixel);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();

        var rects = new List<Rectangle>(items.Count);
        int x = Px(Edge, scale);
        foreach (BarItem item in items)
        {
            int width = 2 * Px(Padding, scale);
            if (style != BarStyle.Numbers)
            {
                width += Px(LampSize, scale);
            }

            if (style != BarStyle.Columns)
            {
                float text = Math.Max(
                    Math.Max(g.MeasureString(item.Widest, valueFont, PointF.Empty, format).Width, g.MeasureString(item.Value, valueFont, PointF.Empty, format).Width),
                    g.MeasureString(item.Label, labelFont, PointF.Empty, format).Width);
                width += (int)Math.Ceiling(text) + (style == BarStyle.Numbers ? Px(LampSize, scale) + Px(NumbersGap, scale) : Px(TextGap, scale));
            }

            rects.Add(new Rectangle(x, itemY, width, itemHeight));
            x += width + Px(ItemGap, scale);
        }

        int total = items.Count == 0 ? 2 * Px(Edge, scale) : x - Px(ItemGap, scale) + Px(Edge, scale);
        return new BarLayout(new Size(total, barHeight), rects, scale, style);
    }

    /// <summary>True si las dos se verían igual: no hay que volver a dibujar.</summary>
    public static bool LooksTheSame(IReadOnlyList<BarItem> a, IReadOnlyList<BarItem> b, double scale)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        int height = Px(ColumnHeight, scale);
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Value != b[i].Value || a[i].Lamp != b[i].Lamp || a[i].Label != b[i].Label || a[i].Widest != b[i].Widest
                || FillHeight(a[i].Fraction, height, scale) != FillHeight(b[i].Fraction, height, scale))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Siempre se ve al menos un pellizco: una columna vacía parecería estropeada.</summary>
    private static int FillHeight(double fraction, int height, double scale) =>
        Math.Clamp((int)Math.Round(height * Math.Clamp(double.IsFinite(fraction) ? fraction : 0, 0, 1)), Px(2, scale), height);

    /// <summary>
    /// Dibuja la barra. El fondo queda casi transparente (alfa 1) para que los clics en los
    /// huecos lleguen a la barra y no a la barra de tareas.
    /// </summary>
    public static void Draw(Graphics g, BarLayout layout, IReadOnlyList<BarItem> items, bool light, int hoverIndex = -1, bool pressed = false)
    {
        double scale = layout.Scale;
        g.CompositingMode = CompositingMode.SourceCopy;
        using (var background = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
        {
            g.FillRectangle(background, 0, 0, layout.Size.Width, layout.Size.Height);
        }

        g.CompositingMode = CompositingMode.SourceOver;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        // Calidad normal a propósito: la "alta" mezcla con corrección gamma y deja el fondo
        // (alfa 1) a 0 alrededor del texto, y por esos huecos los clics pasarían a la barra de tareas.
        g.CompositingQuality = CompositingQuality.Default;
        // Sin ClearType: sobre un fondo transparente solo funciona el suavizado en gris.
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        using var valueFont = new Font(s_strong.Value, ValueSize * (float)scale, FontStyle.Regular, GraphicsUnit.Pixel);
        using var labelFont = new Font(s_regular.Value, LabelSize * (float)scale, FontStyle.Regular, GraphicsUnit.Pixel);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        format.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.NoClip;
        Color foreground = Foreground(light);
        using var textBrush = new SolidBrush(foreground);
        using var labelBrush = new SolidBrush(Color.FromArgb(light ? 0xB4 : 0xD2, foreground));

        int lamp = Px(LampSize, scale);
        int columnWidth = Px(ColumnWidth, scale);
        int columnHeight = Px(ColumnHeight, scale);
        int blockHeight = lamp + Px(LampGap, scale) + columnHeight;

        for (int i = 0; i < items.Count && i < layout.Items.Count; i++)
        {
            BarItem item = items[i];
            Rectangle r = layout.Items[i];
            if (i == hoverIndex)
            {
                // Mismo efecto que los botones de la barra de tareas de Windows 11.
                int alpha = light ? (pressed ? 0x0A : 0x12) : (pressed ? 0x0E : 0x18);
                using var hover = new SolidBrush(Color.FromArgb(alpha, light ? Color.Black : Color.White));
                using GraphicsPath path = Rounded(r, Px(CornerRadius, scale));
                g.FillPath(hover, path);
            }

            int x = r.X + Px(Padding, scale);
            int top = (layout.Size.Height - blockHeight) / 2;
            if (layout.Style != BarStyle.Numbers)
            {
                DrawLamp(g, new RectangleF(x, top, lamp, lamp), item.Lamp, light, scale);
                int columnX = x + ((lamp - columnWidth) / 2);
                int columnY = top + lamp + Px(LampGap, scale);
                DrawColumn(g, new Rectangle(columnX, columnY, columnWidth, columnHeight), item.Fraction, foreground, light, scale);
                x += lamp + Px(TextGap, scale);
            }

            if (layout.Style != BarStyle.Columns)
            {
                float line = Px(15, scale);
                float textTop = (layout.Size.Height - (2 * line)) / 2f;
                if (layout.Style == BarStyle.Numbers)
                {
                    DrawLamp(g, new RectangleF(x, textTop + ((line - lamp) / 2f) + Px(1, scale), lamp, lamp), item.Lamp, light, scale);
                    x += lamp + Px(NumbersGap, scale);
                }

                g.DrawString(item.Value, valueFont, textBrush, new PointF(x, textTop - Px(1, scale)), format);
                g.DrawString(item.Label, labelFont, labelBrush, new PointF(x, textTop + line - Px(1, scale)), format);
            }
        }
    }

    public static void DrawLamp(Graphics g, RectangleF box, Lamp lamp, bool light, double scale)
    {
        switch (lamp)
        {
            case Lamp.Lit:
            case Lamp.Critical:
                using (var on = new SolidBrush(lamp == Lamp.Critical ? Red(light) : Amber(light)))
                {
                    g.FillEllipse(on, box);
                }

                break;
            case Lamp.Unseen:
                float stroke = Math.Max(1f, 1.5f * (float)scale);
                using (var ring = new Pen(Amber(light), stroke))
                {
                    box.Inflate(-stroke / 2, -stroke / 2);
                    g.DrawEllipse(ring, box);
                }

                break;
            default:
                using (var off = new SolidBrush(Color.FromArgb(light ? 0x30 : 0x3A, light ? Color.Black : Color.White)))
                {
                    g.FillEllipse(off, box);
                }

                break;
        }
    }

    private static void DrawColumn(Graphics g, Rectangle box, double fraction, Color foreground, bool light, double scale)
    {
        float radius = 1.5f * (float)scale;
        using GraphicsPath track = Rounded(box, radius);
        using var trackBrush = new SolidBrush(Color.FromArgb(light ? 0x30 : 0x3A, light ? Color.Black : Color.White));
        g.FillPath(trackBrush, track);

        int height = FillHeight(fraction, box.Height, scale);
        using var fill = new SolidBrush(foreground);
        using GraphicsPath column = Rounded(new Rectangle(box.X, box.Bottom - height, box.Width, height), radius);
        g.FillPath(fill, column);
    }

    /// <summary>
    /// El icono de la bandeja es el logotipo, pero vivo: las tres columnas son la CPU, la memoria
    /// y el disco, y el punto se enciende con el piloto más grave.
    /// </summary>
    public static Bitmap RenderTrayIcon(int size, double cpu, double memory, double disk, Lamp lamp, bool light)
    {
        var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        double scale = size / 16.0;
        int column = Px(4, scale);
        int gap = Math.Max(1, (size - (3 * column)) / 2);
        int left = (size - (3 * column) - (2 * gap)) / 2;
        int dot = Px(5, scale);
        int height = size - dot - Px(1, scale);
        double[] values = [cpu, memory, disk];
        for (int i = 0; i < values.Length; i++)
        {
            DrawColumn(g, new Rectangle(left + (i * (column + gap)), size - height, column, height), values[i], Foreground(light), light, scale);
        }

        DrawLamp(g, new RectangleF((size - dot) / 2f, 0, dot, dot), lamp, light, scale);
        return bmp;
    }

    private static int Px(float value, double scale) => (int)Math.Round(value * scale, MidpointRounding.AwayFromZero);

    private static GraphicsPath Rounded(Rectangle r, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0.5f)
        {
            path.AddRectangle(r);
            return path;
        }

        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static FontFamily Family(params string[] names)
    {
        foreach (string name in names)
        {
            try
            {
                return new FontFamily(name);
            }
            catch (ArgumentException)
            {
                // No está instalada: se prueba la siguiente.
            }
        }

        return FontFamily.GenericSansSerif;
    }
}
