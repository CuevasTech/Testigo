using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;
using WinRT;

namespace Testigo.Views;

/// <summary>
/// Recursos de App.xaml para lo que se crea por código. Los pinceles se guardan: el panel se
/// repinta cada segundo y buscarlos cada vez saldría más caro que dibujar.
/// En código nativo hay que declarar a qué tipo se convierte cada recurso
/// (<see cref="DynamicWindowsRuntimeCastAttribute"/>); si no, la conversión falla al ejecutarse.
/// </summary>
internal static class Theme
{
    private static readonly Dictionary<(string Theme, string Key), Brush> s_brushes = [];
    private static bool? s_highContrast;

    public static Brush Transparent { get; } = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    public static FontFamily GaugeFont { get; } = new("Bahnschrift");

    /// <summary>Olvida lo guardado: el tema o el contraste pueden haber cambiado.</summary>
    public static void Reset()
    {
        s_brushes.Clear();
        s_highContrast = null;
    }

    public static Brush Brush(FrameworkElement element, string key)
    {
        s_highContrast ??= new AccessibilitySettings().HighContrast;
        string theme = s_highContrast.Value ? "HighContrast" : element.ActualTheme == ElementTheme.Light ? "Light" : "Default";
        if (!s_brushes.TryGetValue((theme, key), out Brush? brush))
        {
            s_brushes[(theme, key)] = brush = Find(theme, key);
        }

        return brush;
    }

    [DynamicWindowsRuntimeCast(typeof(Style))]
    public static Style Style(string key) => (Style)Application.Current.Resources[key];

    [DynamicWindowsRuntimeCast(typeof(ResourceDictionary))]
    [DynamicWindowsRuntimeCast(typeof(SolidColorBrush))]
    private static SolidColorBrush Find(string theme, string key) =>
        Application.Current.Resources.ThemeDictionaries.TryGetValue(theme, out object? dictionary)
        && dictionary is ResourceDictionary resources
        && resources.TryGetValue(key, out object? brush) && brush is SolidColorBrush solid
            ? solid
            : new SolidColorBrush(Microsoft.UI.Colors.Gray);
}
