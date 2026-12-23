namespace Testigo.Core;

/// <summary>Dónde se enseña.</summary>
public enum Placement
{
    /// <summary>Dentro de la barra de tareas, junto al reloj.</summary>
    Taskbar,

    /// <summary>Un icono en el área de notificación.</summary>
    Tray,
}

/// <summary>Aspecto de cada medida en la barra.</summary>
public enum BarStyle
{
    ColumnsAndNumbers,
    Numbers,
    Columns,
}

/// <summary>Ajustes del usuario. <see cref="Normalize"/> deja siempre valores válidos, venga lo que venga en el archivo.</summary>
public sealed class AppSettings
{
    public const int MinThreshold = 50;
    public const int MaxThreshold = 100;

    /// <summary>"auto", "es" o "en".</summary>
    public string Language { get; set; } = "auto";

    public Placement Placement { get; set; } = Placement.Taskbar;

    public BarStyle BarStyle { get; set; } = BarStyle.ColumnsAndNumbers;

    /// <summary>Qué medidas salen en la barra. Se enseñan siempre en el mismo orden.</summary>
    public List<MetricKind> BarMetrics { get; set; } = [MetricKind.Cpu, MetricKind.Memory, MetricKind.Disk, MetricKind.Network];

    public int RefreshSeconds { get; set; } = 1;

    /// <summary>Red en Mbps (como el Administrador de tareas) o en MB/s.</summary>
    public bool NetworkInBits { get; set; } = true;

    /// <summary>
    /// Umbral en % que enciende el piloto. Lo que no está no avisa: la GPU viene apagada porque
    /// al jugar es normal que esté al 100 %, y la red no tiene un máximo conocido.
    /// </summary>
    public Dictionary<MetricKind, int> Thresholds { get; set; } = DefaultThresholds();

    public bool WelcomeDismissed { get; set; }

    public static int DefaultThreshold(MetricKind metric) => metric switch
    {
        MetricKind.Cpu => 85,
        MetricKind.Memory => 90,
        _ => 95,
    };

    public void Normalize()
    {
        if (Language is not ("auto" or "es" or "en"))
        {
            Language = "auto";
        }

        if (!Enum.IsDefined(Placement))
        {
            Placement = Placement.Taskbar;
        }

        if (!Enum.IsDefined(BarStyle))
        {
            BarStyle = BarStyle.ColumnsAndNumbers;
        }

        BarMetrics = [.. (BarMetrics ?? []).Where(Enum.IsDefined).Distinct().Order()];
        if (BarMetrics.Count == 0)
        {
            BarMetrics.Add(MetricKind.Cpu); // una barra vacía no se podría pulsar para volver aquí
        }

        RefreshSeconds = RefreshSeconds is 1 or 2 or 5 ? RefreshSeconds : 1;
        Thresholds = (Thresholds ?? DefaultThresholds())
            .Where(t => Enum.IsDefined(t.Key) && t.Key != MetricKind.Network)
            .ToDictionary(t => t.Key, t => Math.Clamp(t.Value, MinThreshold, MaxThreshold));
    }

    private static Dictionary<MetricKind, int> DefaultThresholds() =>
        new[] { MetricKind.Cpu, MetricKind.Memory, MetricKind.Disk }.ToDictionary(m => m, DefaultThreshold);
}
