namespace Testigo.Core;

/// <summary>
/// Registro mínimo. La app conecta un destino (archivo); por defecto no hace nada.
/// No registrar nunca datos personales: ni nombres de apps en uso, ni rutas, ni nombres de red.
/// </summary>
public static class AppLog
{
    private static readonly string s_profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static volatile Action<string, string>? s_sink;

    public static void SetSink(Action<string, string>? sink) => s_sink = sink;

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}");

    private static void Write(string level, string message)
    {
        try
        {
            // Los errores de Windows citan la ruta, y con ella el nombre de la cuenta.
            s_sink?.Invoke(level, s_profile.Length > 3 ? message.Replace(s_profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase) : message);
        }
        catch
        {
            // El registro nunca debe tumbar la app.
        }
    }
}
