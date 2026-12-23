using System.Reflection;
using Testigo.Interop;

namespace Testigo.Services;

/// <summary>Datos básicos de la app: rutas, versión y si va empaquetada (Store) o suelta (desarrollo).</summary>
internal static unsafe class AppInfo
{
    public const string RepositoryUrl = "https://github.com/CuevasTech/Testigo";
    private const int APPMODEL_ERROR_NO_PACKAGE = 15700;

    private static readonly Lazy<bool> s_isPackaged = new(() =>
    {
        uint length = 0;
        return NativeMethods.GetCurrentPackageFullName(ref length, null) != APPMODEL_ERROR_NO_PACKAGE;
    });

    public static bool IsPackaged => s_isPackaged.Value;

    /// <summary>
    /// Carpeta de datos (ajustes, historial y registros).
    /// - Versión de la Store: la carpeta local del paquete. Windows la borra al desinstalar la app.
    /// - Sin paquete (desarrollo): %LOCALAPPDATA%\Testigo.
    /// </summary>
    public static string DataDirectory { get; } = ResolveDataDirectory();

    public static string SettingsPath => Path.Combine(DataDirectory, "settings.json");

    public static string EventsPath => Path.Combine(DataDirectory, "events.json");

    public static string DayPath => Path.Combine(DataDirectory, "day.json");

    public static string LogDirectory => Path.Combine(DataDirectory, "logs");

    public static string Version { get; } =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";

    public static string IconPath => Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");

    private static string ResolveDataDirectory()
    {
        if (IsPackaged)
        {
            try
            {
                return global::Windows.Storage.ApplicationData.Current.LocalFolder.Path;
            }
            catch (Exception)
            {
                // Si no estuviera disponible, se usa la ruta de siempre.
            }
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Testigo");
    }
}
