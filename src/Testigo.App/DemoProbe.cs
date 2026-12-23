using Testigo.Core;

namespace Testigo;

/// <summary>
/// Datos de ejemplo para las capturas de la tienda y del README (TESTIGO_SCREENSHOTS=1): así no
/// salen los programas ni la actividad del equipo donde se hacen, ni marcas de otros como culpables
/// de nada. No lee ni guarda nada.
/// </summary>
internal sealed partial class DemoProbe : ISystemProbe
{
    private const ulong Total = 34_160_000_000;
    private static readonly bool s_spanish = Services.Loc.Culture.TwoLetterISOLanguageName == "es";
    private static readonly string s_video = s_spanish ? "Editor de vídeo" : "Video editor";
    private static readonly string s_browser = s_spanish ? "Navegador" : "Web browser";
    private static readonly string s_music = s_spanish ? "Música" : "Music";
    private static readonly string s_backup = s_spanish ? "Copia de seguridad" : "Backup";
    private static readonly AppUsage[] s_calm = [new(s_browser, 9), new(s_video, 5), new(s_music, 3)];
    private static readonly AppUsage[] s_busy = [new(s_video, 61), new(s_browser, 18), new(s_music, 3)];
    private static readonly AppUsage[] s_memory = [new(s_browser, 5_476_083_302), new(s_video, 2_260_000_000), new(s_music, 420_000_000)];
    private static readonly AppUsage[] s_disk = [new(s_backup, 21_400_000), new(s_browser, 3_100_000), new(s_music, 940_000)];
    private readonly bool _calmOnly = Environment.GetEnvironmentVariable("TESTIGO_SCREENSHOTS") == "calm";
    private int _second;

    public SystemReading Read(bool includeApps, bool includeGpu) => At(DateTimeOffset.UtcNow, _second++);

    /// <summary>Un día verosímil: jornada con picos, el último minuto con uno acabado y otro en marcha.</summary>
    public static void FillPast(SystemMonitor monitor, DateTimeOffset now)
    {
        var random = new Random(7);
        for (int minute = 1439; minute > 60; minute--)
        {
            DateTimeOffset time = now.AddMinutes(-minute);
            int hour = time.ToLocalTime().Hour;
            if (hour is >= 1 and < 8)
            {
                continue; // de noche, apagado
            }

            double busy = hour is >= 9 and < 19 ? 26 : 9;
            monitor.History.Add(Reading(time, busy + (random.NextDouble() * 16), 52 + (9 * Math.Sin(minute / 90.0)), random.NextDouble() * 9, random.NextDouble() * 400_000, random.NextDouble() * 8));
        }

        using var probe = new DemoProbe();
        for (int second = 3600; second > 0; second--)
        {
            monitor.History.Add(probe.At(now.AddSeconds(-second), -second));
        }

        WitnessEvent Event(MetricKind metric, double minutesAgo, double seconds, double peak, string app, double value) => new()
        {
            Metric = metric, Start = now.AddMinutes(-minutesAgo), Duration = TimeSpan.FromSeconds(seconds), Peak = peak, Culprit = app, CulpritValue = value,
        };
        monitor.Witness.Load(new[]
        {
            Event(MetricKind.Cpu, 14, 121, 96, s_video, 61),
            Event(MetricKind.Memory, 48, 840, 93, s_browser, 5_476_083_302),
            Event(MetricKind.Disk, 162, 41, 100, s_backup, 188_000_000),
        });
    }

    private SystemReading At(DateTimeOffset time, int second)
    {
        double Wave(double period, double phase) => Math.Sin((second / period) + phase);
        double noise = (Wave(1.7, 0) * 2.4) + (Wave(0.73, 1) * 1.8) + (Wave(4.1, 2) * 2.6);
        bool past = second < 0;
        // Pico breve hace un rato, el de hace 14 minutos y el que está en marcha al abrir el panel.
        double cpu = 21 + noise + (past && second is > -44 and < -36 ? 66 : 0) + (second is > -840 and < -719 ? 66 : 0);
        bool busy = !_calmOnly && second >= -9;
        if (busy)
        {
            cpu = Math.Min(97, 88 + (noise / 1.6));
        }

        double memory = second is > -2880 and < -2040 ? 91.5 + (noise / 6) : 64 + (noise / 5);
        SystemReading r = Reading(time, cpu, memory, 9 + noise, 3_900_000 + (noise * 160_000), 7 + (noise / 3));
        return r with
        {
            Apps = new Dictionary<MetricKind, IReadOnlyList<AppUsage>>
            {
                [MetricKind.Cpu] = busy ? s_busy : s_calm,
                [MetricKind.Memory] = s_memory,
                [MetricKind.Disk] = s_disk,
                [MetricKind.Gpu] = new AppUsage[] { new(s_browser, 5), new(Services.Loc.Get("ProcDesktop"), 2) },
            },
        };
    }

    private static SystemReading Reading(DateTimeOffset time, double cpu, double memory, double disk, double network, double gpu) => new()
    {
        Time = time,
        CpuPercent = Math.Clamp(cpu, 1, 100),
        CpuMhz = 3900,
        CpuName = "Intel Core i7-9750H",
        ProcessCount = 243,
        MemoryUsed = (ulong)(Total * Math.Clamp(memory, 0, 100) / 100),
        MemoryTotal = Total,
        DiskPercent = Math.Clamp(disk, 0, 100),
        DiskName = "C:",
        DiskRead = 14_200_000,
        DiskWrite = 11_300_000,
        NetworkDown = Math.Max(0, network),
        NetworkUp = Math.Max(0, network / 12),
        NetworkName = "Wi-Fi 6E 160MHz",
        GpuPercent = Math.Clamp(gpu, 0, 100),
        GpuTemperature = 48,
        GpuName = "NVIDIA GeForce GTX 1650",
    };

    public void Dispose()
    {
    }
}
