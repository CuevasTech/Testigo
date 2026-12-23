using Testigo.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Testigo;

public partial class App : Application
{
    /// <summary>
    /// TESTIGO_SCREENSHOTS=1 (o "calm") es solo para hacer las capturas del README y de la tienda:
    /// enseña datos de ejemplo y no lee ni guarda nada del equipo donde se hacen. No está en la
    /// versión publicada: si no, otro programa podría dejar el testigo enseñando siempre calma.
    /// </summary>
#if DEMO
    internal static bool ScreenshotMode { get; } = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TESTIGO_SCREENSHOTS"));

    /// <summary>TESTIGO_KEEP_OPEN=1 deja el panel abierto aunque pierda el foco (para hacerle capturas).</summary>
    internal static bool KeepPanelOpen { get; } = Environment.GetEnvironmentVariable("TESTIGO_KEEP_OPEN") == "1";

    /// <summary>TESTIGO_THEME=light, solo junto con los datos de ejemplo: capturas en claro sin tocar el tema de Windows.</summary>
    internal static bool ForceLight { get; } = ScreenshotMode && Environment.GetEnvironmentVariable("TESTIGO_THEME") == "light";

    /// <summary>TESTIGO_ZOOM=3, solo con los datos de ejemplo: el panel ampliado, para capturas nítidas.</summary>
    internal static double Zoom { get; } = ScreenshotMode && Environment.GetEnvironmentVariable("TESTIGO_ZOOM") is "2" or "3" ? double.Parse(Environment.GetEnvironmentVariable("TESTIGO_ZOOM")!, System.Globalization.CultureInfo.InvariantCulture) : 1;

    /// <summary>TESTIGO_IDLE=2: segundos hasta soltar la memoria (para probarlo sin esperar un minuto).</summary>
    internal static int? IdleSeconds { get; } = int.TryParse(Environment.GetEnvironmentVariable("TESTIGO_IDLE"), out int seconds) ? seconds : null;
#else
    internal static bool ScreenshotMode => false;

    internal static bool KeepPanelOpen => false;

    internal static bool ForceLight => false;

    internal static double Zoom => 1;

    internal static int? IdleSeconds => null;
#endif

    public App()
    {
        if (ForceLight)
        {
            RequestedTheme = ApplicationTheme.Light;
        }

        InitializeComponent();

        // Es una app de bandeja: no debe cerrarse al ocultar o cerrar sus ventanas.
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;

        // Un fallo inesperado se registra y la app sigue viva (si se cerrara, el
        // usuario se quedaría sin indicador sin saber por qué).
        UnhandledException += (_, e) =>
        {
            AppLog.Error("Excepción no controlada", e.Exception);
            e.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLog.Error("Tarea con excepción no observada", e.Exception);
            e.SetObserved();
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            var controller = new AppController(DispatcherQueue.GetForCurrentThread());
            await controller.StartAsync();
        }
        catch (Exception ex)
        {
            // Sin barra ni icono no habría forma de cerrarla, y al ser copia única tampoco de volver a abrirla.
            AppLog.Error("Fallo al iniciar", ex);
            bool spanish = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "es";
            Interop.NativeMethods.ShowError(spanish ? "Testigo no ha podido arrancar. Prueba a abrirlo otra vez." : "Testigo could not start. Try opening it again.");
            Exit();
        }
    }
}
