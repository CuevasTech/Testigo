using System.Globalization;
using System.Text;

namespace Testigo.Core;

/// <summary>Cómo se escriben los números y los nombres. Todo con el formato del idioma elegido.</summary>
public static class DisplayText
{
    private const int MaxNameLength = 60;

    /// <summary>"91 %" en español, "91%" en inglés. Nunca pasa de 100 ni baja de 0.</summary>
    public static string Percent(double value, CultureInfo culture)
    {
        int rounded = (int)Math.Round(Math.Clamp(double.IsFinite(value) ? value : 0, 0, 100), MidpointRounding.AwayFromZero);
        // El espacio de no separación evita que "91" y "%" acaben en líneas distintas.
        return culture.TwoLetterISOLanguageName == "es" ? $"{rounded}\u00A0%" : $"{rounded}%";
    }

    /// <summary>Bytes en base 1024, como el Administrador de tareas: "512 MB", "10,9 GB".</summary>
    public static string Bytes(double bytes, CultureInfo culture) => Scale(bytes, 1024, ["B", "KB", "MB", "GB", "TB"], culture);

    /// <summary>Velocidad: en bits ("34 Mbps", como el Administrador de tareas) o en bytes ("4,2 MB/s").</summary>
    public static string Rate(double bytesPerSecond, bool inBits, CultureInfo culture) => inBits
        ? Scale(bytesPerSecond * 8, 1000, ["bps", "kbps", "Mbps", "Gbps"], culture)
        : Scale(bytesPerSecond, 1024, ["B/s", "KB/s", "MB/s", "GB/s"], culture);

    /// <summary>"40 s", "2 min", "1 h 5 min".</summary>
    public static string Duration(TimeSpan duration)
    {
        long seconds = Math.Max(0, (long)Math.Round(duration.TotalSeconds));
        if (seconds < 60)
        {
            return $"{seconds}\u00A0s";
        }

        long minutes = (long)Math.Round(seconds / 60.0, MidpointRounding.AwayFromZero);
        if (minutes < 60)
        {
            return $"{minutes}\u00A0min";
        }

        return minutes % 60 == 0 ? $"{minutes / 60}\u00A0h" : $"{minutes / 60}\u00A0h {minutes % 60}\u00A0min";
    }

    /// <summary>
    /// Limpia un nombre que viene de fuera (la descripción de un .exe la escribe quien lo hizo):
    /// fuera caracteres de control, marcas que cambian el sentido del texto y letras que se ven en
    /// blanco, y longitud limitada.
    /// </summary>
    public static string CleanName(string? name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return fallback;
        }

        var sb = new StringBuilder(Math.Min(name.Length, MaxNameLength));
        int marks = 0;
        foreach (Rune rune in name.EnumerateRunes())
        {
            UnicodeCategory category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator || rune == Rune.ReplacementChar
                || rune.Value is 0x115F or 0x1160 or 0x2800 or 0x3164 or 0xFFA0)
            {
                continue;
            }

            // Un par de acentos por letra; más solo sirven para pintar encima de los renglones vecinos.
            marks = category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark ? marks + 1 : 0;
            if (marks > 2)
            {
                continue;
            }

            if (sb.Length + rune.Utf16SequenceLength > MaxNameLength)
            {
                sb.Append('…');
                break;
            }

            sb.Append(rune);
        }

        string clean = sb.ToString().Trim();
        return clean.Length == 0 ? fallback : clean;
    }

    /// <summary>Un nombre en árabe o hebreo no debe darle la vuelta a la cifra que lleva al lado.</summary>
    public static string Isolate(string name) =>
        name.Any(c => c is (>= '\u0590' and <= '\u08FF') or (>= '\uFB1D' and <= '\uFEFC')) ? $"\u2068{name}\u2069" : name;

    private static string Scale(double value, double step, string[] units, CultureInfo culture)
    {
        value = double.IsFinite(value) && value > 0 ? value : 0;
        int unit = 0;
        while (unit < units.Length - 1 && value >= step)
        {
            value /= step;
            unit++;
        }

        // 999,6 redondea a 1000: se pasa a la unidad siguiente para no enseñar "1.000 KB".
        if (unit < units.Length - 1 && Math.Round(value) >= Math.Min(step, 1000))
        {
            value /= step;
            unit++;
        }

        // Un decimal en los GB (como el Administrador de tareas) y en los MB pequeños.
        string format = (unit >= 2 && value < 10) || (unit >= 3 && value < 100) ? "0.0" : "0";
        return $"{value.ToString(format, culture)}\u00A0{units[unit]}";
    }
}
