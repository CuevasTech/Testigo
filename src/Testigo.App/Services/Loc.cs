using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Windows.ApplicationModel.Resources;
using Testigo.Core;

namespace Testigo.Services;

/// <summary>
/// Textos traducidos (Strings/&lt;idioma&gt;/Resources.resw).
/// El idioma se fija al arrancar: "auto" sigue al de Windows (español si Windows está
/// en español, inglés en cualquier otro caso).
/// </summary>
internal static class Loc
{
    private static ResourceManager? s_manager;
    private static ResourceMap? s_map;
    private static ResourceContext? s_context;
    private static readonly ConcurrentDictionary<string, string> s_texts = new();

    public static string LanguageTag { get; private set; } = "en-US";

    public static CultureInfo Culture { get; private set; } = CultureInfo.GetCultureInfo("en-US");

    public static void Initialize(string setting)
    {
        LanguageTag = setting switch
        {
            "es" => "es-ES",
            "en" => "en-US",
            _ => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "es" ? "es-ES" : "en-US",
        };
        Culture = CultureInfo.GetCultureInfo(LanguageTag);
        try
        {
            s_manager = new ResourceManager();
            s_context = s_manager.CreateResourceContext();
            s_context.QualifierValues["Language"] = LanguageTag;
            s_map = s_manager.MainResourceMap.GetSubtree("Resources");
        }
        catch (Exception ex)
        {
            AppLog.Error("No se pudieron cargar los textos", ex);
        }
    }

    /// <summary>
    /// Texto por clave; si falta, devuelve la clave (así se ve el fallo sin romper nada).
    /// Se guardan: el idioma no cambia con la app abierta y la barra los usa cada segundo.
    /// </summary>
    public static string Get(string key) => s_texts.GetOrAdd(key, Load);

    private static string Load(string key)
    {
        try
        {
            return s_map?.GetValue(key, s_context)?.ValueAsString ?? key;
        }
        catch (Exception)
        {
            return key;
        }
    }

    public static string Format(string key, params object?[] args) => string.Format(Culture, Get(key), args);

    // ------------------------------------------------------------ frases de la app

    public static string Metric(MetricKind metric) => Get("Metric" + metric);

    /// <summary>Valor principal: "91 %" o "34 Mbps"; "–" si el equipo no lo da.</summary>
    public static string Value(MetricKind metric, double? value, bool inBits) => value is not double v
        ? "–"
        : metric == MetricKind.Network ? DisplayText.Rate(v, inBits, Culture) : DisplayText.Percent(v, Culture);

    /// <summary>Lo que usa una app, en la unidad de cada recurso.</summary>
    public static string Usage(MetricKind metric, double value) => metric switch
    {
        MetricKind.Memory => DisplayText.Bytes(value, Culture),
        MetricKind.Disk => DisplayText.Rate(value, inBits: false, Culture),
        _ => DisplayText.Percent(value, Culture),
    };

    /// <summary>"CPU al 96 % durante 2 min" o, si sigue pasando, "CPU al 96 % desde hace 2 min".</summary>
    public static string Event(WitnessEvent e, bool ongoing) => Format(
        ongoing ? "EventOngoing" : "EventDone",
        Metric(e.Metric),
        DisplayText.Percent(e.Peak, Culture),
        DisplayText.Duration(e.Duration));

    /// <summary>"Google Chrome, 5,1 GB".</summary>
    public static string Culprit(WitnessEvent e) => e.Culprit is null
        ? Get("CulpritUnknown")
        : $"{DisplayText.Isolate(e.Culprit)}, {Usage(e.Metric, e.CulpritValue)}";

    /// <summary>La hora va con el formato de Windows (24 h o AM/PM), que no depende del idioma de la app.</summary>
    public static string Time(DateTimeOffset time, bool seconds = false) =>
        time.ToLocalTime().ToString(seconds ? "T" : "t", CultureInfo.CurrentCulture);

    public static bool TwelveHourClock => CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains('t', StringComparison.Ordinal);

    /// <summary>Hora si fue hoy ("12:31"); si no, el día ("22 dic").</summary>
    public static string When(DateTimeOffset time)
    {
        DateTime local = time.ToLocalTime().DateTime;
        return local.Date == DateTime.Today
            ? Time(time)
            : local.ToString(Culture.TwoLetterISOLanguageName == "es" ? "d MMM" : "MMM d", Culture).TrimEnd('.');
    }

    /// <summary>Nombres claros para procesos de Windows que nadie reconoce por su descripción.</summary>
    public static Dictionary<string, string> KnownProcesses()
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Add("ProcDefender", "MsMpEng.exe", "NisSrv.exe", "MpDefenderCoreService.exe");
        Add("ProcServices", "svchost.exe");
        Add("ProcSystem", "System", "Registry", "Secure System", "csrss.exe", "smss.exe", "wininit.exe", "services.exe", "lsass.exe", "winlogon.exe");
        Add("ProcCompression", "Memory Compression", "MemCompression");
        Add("ProcVirtualMachine", "vmmem", "vmmemWSL", "vmwp.exe");
        Add("ProcUpdate", "TiWorker.exe", "TrustedInstaller.exe", "MoUsoCoreWorker.exe");
        Add("ProcSearch", "SearchIndexer.exe", "SearchProtocolHost.exe", "SearchFilterHost.exe");
        Add("ProcDesktop", "dwm.exe");
        return names;

        void Add(string key, params string[] images)
        {
            foreach (string image in images)
            {
                names[image] = Get(key);
            }
        }
    }
}
