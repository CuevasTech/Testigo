using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Testigo.Core;

/// <summary>Las últimas 24 horas en disco: un valor por minuto desde <see cref="StartMinute"/>, null si no hay dato.</summary>
internal sealed record DayFile(long StartMinute, Dictionary<MetricKind, double?[]> Metrics);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    IgnoreReadOnlyProperties = true,
    MaxDepth = 8)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(List<WitnessEvent>))]
[JsonSerializable(typeof(DayFile))]
internal sealed partial class StoreJsonContext : JsonSerializerContext;

/// <summary>
/// Lectura y escritura de JSON en disco.
/// - Serialización generada en compilación (sin reflexión ni tipos polimórficos), así el
///   archivo no puede pedir instanciar tipos arbitrarios.
/// - Tamaño máximo de lectura para no cargar archivos enormes.
/// - Escritura atómica (archivo temporal + reemplazo) para no dejar un archivo a medias.
/// - Si el archivo está dañado se aparta como .bak y se usan valores por defecto.
/// - Si no se pudo leer porque otro programa lo tenía cogido, no se pierde: antes de escribir encima
///   se guarda una copia, y si tampoco se puede, no se escribe.
/// </summary>
public static class JsonStore
{
    public const long MaxFileBytes = 1024 * 1024;
    private const int MinutesPerDay = 1440;
    private const int ReadAttempts = 4;
    private static readonly TimeSpan s_retryDelay = TimeSpan.FromMilliseconds(80);
    private static readonly HashSet<string> s_unread = new(StringComparer.OrdinalIgnoreCase);

    public static AppSettings LoadSettings(string path)
    {
        AppSettings settings = Load(path, StoreJsonContext.Default.AppSettings) ?? new AppSettings();
        settings.Normalize();
        return settings;
    }

    public static bool SaveSettings(string path, AppSettings settings) =>
        Save(path, settings, StoreJsonContext.Default.AppSettings);

    public static List<WitnessEvent> LoadEvents(string path) =>
        [.. (Load(path, StoreJsonContext.Default.ListWitnessEvent) ?? [])
            .Where(IsValid)
            .Take(Witness.MaxEvents)
            .Select(e => e with { Culprit = e.Culprit is null ? null : DisplayText.CleanName(e.Culprit, "?") })];

    public static bool SaveEvents(string path, IReadOnlyList<WitnessEvent> events) =>
        Save(path, [.. events], StoreJsonContext.Default.ListWitnessEvent);

    public static void LoadDay(string path, SystemHistory history, DateTimeOffset now)
    {
        if (Load(path, StoreJsonContext.Default.DayFile) is not { Metrics: not null } file
            || file.StartMinute < 0 || file.StartMinute > now.ToUnixTimeSeconds() / 60)
        {
            return;
        }

        foreach ((MetricKind metric, double?[]? values) in file.Metrics)
        {
            if (Enum.IsDefined(metric) && values is not null)
            {
                history.ImportDay(
                    metric,
                    values.Take(MinutesPerDay + 1)
                        .Select((v, i) => (Value: v, Minute: file.StartMinute + i))
                        .Where(p => p.Value is double v && double.IsFinite(v))
                        .Select(p => new HistoryPoint(DateTimeOffset.FromUnixTimeSeconds(p.Minute * 60), p.Value!.Value)),
                    now);
            }
        }
    }

    public static bool SaveDay(string path, SystemHistory history, DateTimeOffset now)
    {
        long start = (now.ToUnixTimeSeconds() / 60) - MinutesPerDay;
        var metrics = new Dictionary<MetricKind, double?[]>();
        foreach ((MetricKind metric, List<HistoryPoint> points) in history.ExportDay(now))
        {
            if (points.Count == 0)
            {
                continue;
            }

            var values = new double?[MinutesPerDay + 1];
            foreach (HistoryPoint point in points)
            {
                long index = (point.Time.ToUnixTimeSeconds() / 60) - start;
                if (index >= 0 && index < values.Length)
                {
                    values[index] = Math.Round(point.Value, metric == MetricKind.Network ? 0 : 1);
                }
            }

            metrics[metric] = values;
        }

        return Save(path, new DayFile(start, metrics), StoreJsonContext.Default.DayFile);
    }

    private static bool IsValid(WitnessEvent? e) =>
        e is not null && Enum.IsDefined(e.Metric) && e.Duration > TimeSpan.Zero && e.Duration <= TimeSpan.FromDays(30)
        && e.Start.Year is > 2000 and < 9000 && e.Peak is >= 0 and <= 100 && double.IsFinite(e.CulpritValue) && e.CulpritValue >= 0;

    /// <summary>Borra las copias apartadas hace más tiempo del que dura el registro.</summary>
    public static void DeleteOldBackups(string directory, DateTimeOffset now)
    {
        try
        {
            foreach (string file in Directory.Exists(directory) ? Directory.GetFiles(directory, "*.json.bak") : [])
            {
                if (now.UtcDateTime - File.GetLastWriteTimeUtc(file) > Witness.Retention)
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"No se pudieron borrar copias antiguas: {ex.GetType().Name}");
        }
    }

    private static T? Load<T>(string path, JsonTypeInfo<T> typeInfo)
        where T : class
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return LoadOnce(path, typeInfo);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < ReadAttempts)
                {
                    Thread.Sleep(s_retryDelay); // un antivirus o una copia de seguridad lo sueltan enseguida
                    continue;
                }

                AppLog.Error($"No se pudo leer {Path.GetFileName(path)}; se usan valores por defecto", ex);
                lock (s_unread)
                {
                    s_unread.Add(path);
                }

                return null;
            }
        }
    }

    private static T? LoadOnce<T>(string path, JsonTypeInfo<T> typeInfo)
        where T : class
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return null;
            }

            if (info.Length > MaxFileBytes)
            {
                AppLog.Warn($"Archivo demasiado grande, se ignora: {info.Name} ({info.Length} bytes)");
                SetAside(path);
                return null;
            }

            using FileStream stream = File.OpenRead(path);
            return JsonSerializer.Deserialize(stream, typeInfo);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            AppLog.Error($"{Path.GetFileName(path)} está dañado; se aparta y se usan valores por defecto", ex);
            SetAside(path);
            return null;
        }
    }

    private static bool Save<T>(string path, T value, JsonTypeInfo<T> typeInfo)
    {
        string temp = path + ".tmp";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            lock (s_unread)
            {
                if (s_unread.Contains(path))
                {
                    if (File.Exists(path))
                    {
                        File.Copy(path, path + ".bak", overwrite: true); // si falla, no se escribe encima
                    }

                    s_unread.Remove(path);
                }
            }

            using (FileStream stream = new(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, typeInfo);
                stream.Flush(flushToDisk: true); // antes de sustituir al bueno: un corte de luz no debe dejarlo a ceros
            }

            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Error($"No se pudo guardar {Path.GetFileName(path)}", ex);
            Discard(temp);
            return false;
        }
    }

    private static void Discard(string temp)
    {
        try
        {
            File.Delete(temp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"Queda un archivo a medias, {Path.GetFileName(temp)}: {ex.GetType().Name}");
        }
    }

    private static void SetAside(string path)
    {
        try
        {
            File.Move(path, path + ".bak", overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"Sin copia de {Path.GetFileName(path)}: {ex.GetType().Name}");
        }
    }
}
