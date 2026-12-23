using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Testigo.Core;

namespace Testigo.Sensors;

/// <summary>
/// Lee el estado del equipo con las mismas fuentes que el Administrador de tareas, sin permisos
/// de administrador ni controladores. Cada medida es independiente: si una falla o el equipo
/// no la tiene, las demás siguen.
/// </summary>
public sealed unsafe partial class SystemProbe : ISystemProbe
{
    private const int TopApps = 8;

    // Conjunto "GPU Engine" y su contador "Running Time".
    private static readonly Guid s_gpuEngine = new("978c167d-4764-4d9c-9824-14747351dc81");
    private const uint GpuRunningTime = 1;

    private readonly CpuCounters _cpu = new();
    private readonly DiskCounters _disk = new();
    private readonly NetworkCounters _network = new();
    private readonly PerfCounterSet? _gpuEngines;
    private readonly ProcessTable _processes = new();
    private readonly GpuUsage _gpu = new();
    private readonly AppNames _names;
    private readonly string? _cpuName;
    private readonly double _cpuBaseMhz;

    private Dictionary<(int Pid, long Created), ProcessCounters>? _previousProcesses;
    private long _previousProcessesAt;
    private Dictionary<ulong, (ulong In, ulong Out, string Name)>? _previousNetwork;
    private long _previousNetworkAt;
    private readonly Dictionary<ulong, string?> _gpuNames = [];
    private readonly HashSet<string> _failed = [];

    /// <param name="knownNames">Nombres para procesos de Windows, ya traducidos (clave: ejecutable).</param>
    public SystemProbe(IReadOnlyDictionary<string, string>? knownNames = null)
    {
        _names = new AppNames(knownNames);
        _gpuEngines = PerfCounterSet.Open(s_gpuEngine, GpuRunningTime, "*");
        if (_gpuEngines is null)
        {
            AppLog.Warn("Este equipo no tiene contadores de GPU");
        }

        (_cpuName, _cpuBaseMhz) = CpuInfo();
        _disk.Read(); // hace falta una primera lectura con la que comparar
    }

    public SystemReading Read(bool includeApps, bool includeGpu)
    {
        (double? cpu, double? speed) = Try("CPU", () => _cpu.Read(withSpeed: includeApps));
        (double? disk, string? diskName, double diskRead, double diskWrite) = Try("disco", _disk.Read);
        (double? down, double? up, string? networkName) = Try("red", ReadNetwork);
        (ulong used, ulong total) = ReadMemory();
        (double? gpu, double? temperature, string? gpuName) = includeGpu ? Try("GPU", ReadGpu) : (null, null, null);
        (int? count, Dictionary<MetricKind, IReadOnlyList<AppUsage>>? apps) = includeApps ? Try("apps", () => ReadApps(includeGpu)) : ForgetApps();

        return new SystemReading
        {
            Time = DateTimeOffset.UtcNow,
            CpuPercent = cpu,
            CpuMhz = _cpuBaseMhz > 0 && speed is > 0 ? _cpuBaseMhz * speed / 100 : null,
            CpuName = _cpuName,
            ProcessCount = count,
            MemoryUsed = used,
            MemoryTotal = total,
            DiskPercent = disk,
            DiskName = diskName,
            DiskRead = diskRead,
            DiskWrite = diskWrite,
            NetworkDown = down,
            NetworkUp = up,
            NetworkName = networkName,
            GpuPercent = gpu,
            GpuTemperature = temperature,
            GpuName = gpuName,
            Apps = apps,
        };
    }

    /// <summary>Si una medida falla, esa se queda sin dato y las demás siguen. Se apunta una vez, no cada segundo.</summary>
    private T? Try<T>(string what, Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            if (_failed.Add(what))
            {
                AppLog.Error($"No se pudo leer: {what}", ex);
            }

            return default;
        }
    }

    private static (ulong Used, ulong Total) ReadMemory()
    {
        var status = new MEMORYSTATUSEX { Length = (uint)sizeof(MEMORYSTATUSEX) };
        return GlobalMemoryStatusEx(&status) && status.TotalPhys >= status.AvailPhys
            ? (status.TotalPhys - status.AvailPhys, status.TotalPhys)
            : (0, 0);
    }

    private (double? Down, double? Up, string? Name) ReadNetwork()
    {
        Dictionary<ulong, (ulong In, ulong Out, string Name)>? now = _network.Read();
        long at = Stopwatch.GetTimestamp();
        Dictionary<ulong, (ulong In, ulong Out, string Name)>? before = _previousNetwork;
        double seconds = Stopwatch.GetElapsedTime(_previousNetworkAt, at).TotalSeconds;
        _previousNetwork = now;
        _previousNetworkAt = at;
        if (now is null || before is null || now.Count == 0 || seconds < 0.1)
        {
            return (null, null, null);
        }

        double down = 0;
        double up = 0;
        double most = -1;
        string? name = null;
        foreach ((ulong id, (ulong In, ulong Out, string Name) current) in now)
        {
            // Una tarjeta recién conectada o reiniciada empieza a contar desde aquí.
            if (!before.TryGetValue(id, out (ulong In, ulong Out, string Name) old) || current.In < old.In || current.Out < old.Out)
            {
                continue;
            }

            double received = (current.In - old.In) / seconds;
            double sent = (current.Out - old.Out) / seconds;
            down += received;
            up += sent;
            if (received + sent > most)
            {
                most = received + sent;
                name = current.Name;
            }
        }

        return (down, up, name is null ? null : DisplayText.CleanName(name, ""));
    }

    private (double? Percent, double? Temperature, string? Name) ReadGpu()
    {
        bool comparable = false;
        bool first = true;
        if (_gpuEngines is null || !_gpuEngines.Read((instance, _, runningTime) =>
        {
            if (first)
            {
                comparable = _gpu.Begin(_gpuEngines.Time);
                first = false;
            }

            _gpu.AddRunningTime(instance, runningTime);
        }) || !comparable)
        {
            return (null, null, null);
        }

        if (_gpu.Busiest() is not (ulong luid, double percent))
        {
            return (null, null, null);
        }

        bool known = _gpuNames.TryGetValue(luid, out string? name);
        (string? queried, double? temperature) = GpuAdapter.Query((uint)(luid >> 32), (uint)luid, withName: !known);
        if (!known)
        {
            name = queried is null ? null : DisplayText.CleanName(queried, "");
            _gpuNames[luid] = name;
        }

        return (percent, temperature, name);
    }

    private (int?, Dictionary<MetricKind, IReadOnlyList<AppUsage>>?) ForgetApps()
    {
        _previousProcesses = null; // una muestra vieja daría una media de minutos, no lo de ahora
        return (null, null);
    }

    private (int?, Dictionary<MetricKind, IReadOnlyList<AppUsage>>?) ReadApps(bool includeGpu)
    {
        List<ProcessCounters> now = _processes.Read();
        long at = Stopwatch.GetTimestamp();
        Dictionary<(int Pid, long Created), ProcessCounters>? before = _previousProcesses;
        double seconds = Stopwatch.GetElapsedTime(_previousProcessesAt, at).TotalSeconds;
        _previousProcesses = now.ToDictionary(p => (p.Pid, p.CreateTime));
        _previousProcessesAt = at;

        var cpu = new Dictionary<string, (double Value, ProcessImage App)>(StringComparer.OrdinalIgnoreCase);
        var memory = new Dictionary<string, (double Value, ProcessImage App)>(StringComparer.OrdinalIgnoreCase);
        var disk = new Dictionary<string, (double Value, ProcessImage App)>(StringComparer.OrdinalIgnoreCase);
        var gpu = new Dictionary<string, (double Value, ProcessImage App)>(StringComparer.OrdinalIgnoreCase);
        Dictionary<int, double> gpuByProcess = includeGpu ? _gpu.ByProcess() : [];
        double cpuCapacity = seconds * TimeSpan.TicksPerSecond * Environment.ProcessorCount;

        foreach (ProcessCounters process in now)
        {
            Add(memory, process, process.PrivateWorkingSet);
            if (gpuByProcess.TryGetValue(process.Pid, out double gpuPercent))
            {
                Add(gpu, process, gpuPercent);
            }

            if (before is not null && seconds >= 0.1 && before.TryGetValue((process.Pid, process.CreateTime), out ProcessCounters old))
            {
                Add(cpu, process, Math.Clamp(100.0 * (process.CpuTime - old.CpuTime) / cpuCapacity, 0, 100));
                Add(disk, process, process.IoBytes >= old.IoBytes ? (process.IoBytes - old.IoBytes) / seconds : 0);
            }
        }

        return (now.Count, new Dictionary<MetricKind, IReadOnlyList<AppUsage>>
        {
            [MetricKind.Cpu] = Top(cpu),
            [MetricKind.Memory] = Top(memory),
            [MetricKind.Disk] = Top(disk),
            [MetricKind.Gpu] = Top(gpu),
        });
    }

    private static void Add(Dictionary<string, (double Value, ProcessImage App)> usage, ProcessCounters process, double value)
    {
        if (value > 0)
        {
            usage[process.App.Key] = (usage.GetValueOrDefault(process.App.Key).Value + value, process.App);
        }
    }

    private List<AppUsage> Top(Dictionary<string, (double Value, ProcessImage App)> usage) =>
        Merge(usage.Values
            .OrderByDescending(u => u.Value)
            .Take(TopApps)
            .Select(u => (_names.Resolve(u.App), u.Value)));

    /// <summary>
    /// Junta las copias de una misma app (mismo nombre y mismo ejecutable en otra carpeta, como dos
    /// versiones a la vez). Si ejecutables distintos dicen llamarse igual, cada uno sale con su archivo
    /// a la vista: la descripción la escribe quien hizo el programa y puede ser mentira.
    /// </summary>
    internal static List<AppUsage> Merge(IEnumerable<(AppName Name, double Value)> apps)
    {
        var result = new List<AppUsage>();
        foreach (IGrouping<string, (AppName Name, double Value)> same in apps.GroupBy(a => a.Name.Text, StringComparer.Ordinal))
        {
            List<IGrouping<string, (AppName Name, double Value)>> images = [.. same.GroupBy(a => a.Name.Image ?? "", StringComparer.OrdinalIgnoreCase)];
            foreach (IGrouping<string, (AppName Name, double Value)> image in images)
            {
                bool plain = images.Count == 1 || image.Key.Length == 0;
                result.Add(new AppUsage(plain ? same.Key : $"{same.Key} ({DisplayText.CleanName(image.Key, "?")})", image.Sum(a => a.Value)));
            }
        }

        return [.. result.OrderByDescending(a => a.Value)];
    }

    private static (string? Name, double BaseMhz) CpuInfo()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string? name = key?.GetValue("ProcessorNameString") as string;
            double mhz = key?.GetValue("~MHz") is int value && value > 0 ? value : 0;
            return (name is null ? null : ShortCpuName(DisplayText.CleanName(name, "")), mhz);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return (null, 0);
        }
    }

    /// <summary>"Intel(R) Core(TM) i7-9750H CPU @ 2.60GHz" pasa a "Intel Core i7-9750H".</summary>
    internal static string ShortCpuName(string name)
    {
        int at = name.IndexOf('@');
        string shorter = (at > 0 ? name[..at] : name)
            .Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" CPU", "", StringComparison.Ordinal)
            .Replace(" Processor", "", StringComparison.Ordinal);
        return string.Join(' ', shorter.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    public void Dispose()
    {
        _cpu.Dispose();
        _gpuEngines?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(MEMORYSTATUSEX* status);
}
