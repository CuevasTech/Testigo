using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Testigo.Sensors;

/// <summary>
/// Actividad de los discos, preguntando a cada unidad (IOCTL_DISK_PERFORMANCE). Se abren sin
/// pedir acceso a su contenido, así que no hacen falta permisos, y se cierran al momento para no
/// impedir que se expulse un disco externo. No despierta a los discos parados.
/// </summary>
internal sealed unsafe partial class DiskCounters
{
    private const int MaxDisks = 32;
    private const uint IOCTL_DISK_PERFORMANCE = 0x70020;
    private const uint IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x2D1080;
    private const uint FILE_SHARE_READ_WRITE = 3;
    private const uint OPEN_EXISTING = 3;
    private static readonly TimeSpan s_relist = TimeSpan.FromSeconds(30);

    private readonly Dictionary<int, DiskPerformance> _previous = [];
    private readonly Dictionary<int, string> _letters = [];
    private readonly List<int> _disks = [];
    private long _listedAt;

    /// <summary>El disco más ocupado (en %), sus letras y los bytes por segundo de todos.</summary>
    public (double? Percent, string? Name, double Read, double Write) Read()
    {
        bool list = _disks.Count == 0 || Stopwatch.GetElapsedTime(_listedAt) >= s_relist;
        if (list)
        {
            _listedAt = Stopwatch.GetTimestamp();
            _disks.Clear();
            _disks.AddRange(Enumerable.Range(0, MaxDisks));
            ReadLetters();
        }

        double? busiest = null;
        int busiestDisk = -1;
        double read = 0;
        double write = 0;
        for (int i = _disks.Count - 1; i >= 0; i--)
        {
            int disk = _disks[i];
            if (Query(disk) is not { } now)
            {
                _disks.RemoveAt(i); // no existe o se ha quitado
                _previous.Remove(disk);
                continue;
            }

            if (_previous.TryGetValue(disk, out DiskPerformance before) && now.QueryTime > before.QueryTime
                && now.IdleTime >= before.IdleTime && now.BytesRead >= before.BytesRead && now.BytesWritten >= before.BytesWritten)
            {
                double elapsed = now.QueryTime - before.QueryTime; // en unidades de 100 ns
                double active = Math.Clamp(100 - (100 * (now.IdleTime - before.IdleTime) / elapsed), 0, 100);
                read += (now.BytesRead - before.BytesRead) * TimeSpan.TicksPerSecond / elapsed;
                write += (now.BytesWritten - before.BytesWritten) * TimeSpan.TicksPerSecond / elapsed;
                if (busiest is null || active >= busiest) // a igualdad, el de número más bajo (se recorren al revés)
                {
                    busiest = active;
                    busiestDisk = disk;
                }
            }

            _previous[disk] = now;
        }

        return (busiest, _letters.GetValueOrDefault(busiestDisk), read, write);
    }

    /// <summary>Qué letras tiene cada disco: "C: D:".</summary>
    private void ReadLetters()
    {
        _letters.Clear();
        uint mask = GetLogicalDrives();
        for (int i = 0; i < 26; i++)
        {
            string letter = $"{(char)('A' + i)}:";
            if ((mask & (1u << i)) == 0 || GetDriveTypeW(letter + "\\") is not (2 or 3)) // extraíble o fijo; ni red ni CD
            {
                continue;
            }

            using SafeFileHandle volume = Open(@"\\.\" + letter);
            StorageDeviceNumber number;
            uint returned;
            if (!volume.IsInvalid && DeviceIoControl(volume, IOCTL_STORAGE_GET_DEVICE_NUMBER, null, 0, &number, (uint)sizeof(StorageDeviceNumber), &returned, 0))
            {
                _letters[number.Number] = _letters.TryGetValue(number.Number, out string? others) ? $"{others} {letter}" : letter;
            }
        }
    }

    private static DiskPerformance? Query(int disk)
    {
        using SafeFileHandle handle = Open($@"\\.\PhysicalDrive{disk}");
        DiskPerformance result;
        uint returned;
        return !handle.IsInvalid && DeviceIoControl(handle, IOCTL_DISK_PERFORMANCE, null, 0, &result, (uint)sizeof(DiskPerformance), &returned, 0)
            ? result
            : null;
    }

    private static SafeFileHandle Open(string path) => CreateFileW(path, 0, FILE_SHARE_READ_WRITE, 0, OPEN_EXISTING, 0, 0);

    [StructLayout(LayoutKind.Sequential)]
    private struct DiskPerformance
    {
        public long BytesRead;
        public long BytesWritten;
        public long ReadTime;
        public long WriteTime;
        public long IdleTime;
        public uint ReadCount;
        public uint WriteCount;
        public uint QueueDepth;
        public uint SplitCount;
        public long QueryTime;
        public uint StorageDeviceNumber;
        public fixed char StorageManagerName[8];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StorageDeviceNumber
    {
        public uint Type;
        public int Number;
        public uint Partition;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint code, void* input, uint inputSize, void* output, uint outputSize, uint* returned, nint overlapped);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetLogicalDrives();

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetDriveTypeW(string root);
}
