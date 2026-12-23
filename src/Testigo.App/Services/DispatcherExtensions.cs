using Microsoft.UI.Dispatching;
using Testigo.Core;

namespace Testigo.Services;

/// <summary>
/// Una excepción dentro de un aviso encolado o de un temporizador cierra la app sin pasar por
/// Application.UnhandledException. Todo lo que se encola pasa por aquí: se apunta y se sigue.
/// </summary>
internal static class DispatcherExtensions
{
    public static void Post(this DispatcherQueue queue, Action action, DispatcherQueuePriority priority = DispatcherQueuePriority.Normal) =>
        queue.TryEnqueue(priority, () => Guard(action));

    /// <summary>Temporizador cuyo aviso no puede cerrar la app.</summary>
    public static DispatcherQueueTimer Timer(this DispatcherQueue queue, TimeSpan interval, bool repeating, Action action)
    {
        DispatcherQueueTimer timer = queue.CreateTimer();
        timer.Interval = interval;
        timer.IsRepeating = repeating;
        timer.Tick += (_, _) => Guard(action);
        return timer;
    }

    private static void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            AppLog.Error("Error en un aviso de la interfaz", ex);
        }
    }
}
