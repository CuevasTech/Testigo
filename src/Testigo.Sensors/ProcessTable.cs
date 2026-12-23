using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Testigo.Sensors;

/// <summary>Lo que Windows cuenta de un proceso desde que arrancó.</summary>
internal readonly record struct ProcessCounters(int Pid, long CreateTime, ProcessImage App, long CpuTime, ulong PrivateWorkingSet, ulong IoBytes);

/// <summary>
/// Todos los procesos en una sola llamada (la misma que usa .NET por dentro). No abre ningún
/// proceso ni necesita permisos de administrador, y tarda uno o dos milisegundos.
/// </summary>
internal sealed unsafe partial class ProcessTable
{
    private const int SystemProcessInformation = 5;
    private const int SystemProcessIdInformation = 88;
    private const uint STATUS_INFO_LENGTH_MISMATCH = 0xC0000004;
    private const int MaxBufferBytes = 64 * 1024 * 1024;

    // Posición de cada campo en SYSTEM_PROCESS_INFORMATION (igual en x64 y ARM64).
    private const int OffsetPrivateWorkingSet = 8;
    private const int OffsetCreateTime = 32;
    private const int OffsetUserTime = 40;
    private const int OffsetKernelTime = 48;
    private const int OffsetNameLength = 56;
    private const int OffsetNamePointer = 64;
    private const int OffsetPid = 80;
    private const int OffsetSession = 100;
    private const int OffsetReadBytes = 232;
    private const int OffsetWriteBytes = 240;
    private const int RecordSize = 256;

    private readonly Dictionary<int, (long CreateTime, ProcessImage App)> _names = [];
    private byte[] _buffer = new byte[512 * 1024];

    public List<ProcessCounters> Read()
    {
        int length = Query();
        var result = new List<ProcessCounters>(256);
        fixed (byte* start = _buffer)
        {
            ReadOnlySpan<byte> data = _buffer.AsSpan(0, length);
            int position = 0;
            while (position >= 0 && position + RecordSize <= length)
            {
                ReadOnlySpan<byte> record = data.Slice(position, RecordSize);
                int pid = (int)BinaryPrimitives.ReadInt64LittleEndian(record[OffsetPid..]);
                if (pid != 0) // el 0 es el tiempo sin usar, no un proceso
                {
                    long created = BinaryPrimitives.ReadInt64LittleEndian(record[OffsetCreateTime..]);
                    result.Add(new ProcessCounters(
                        pid,
                        created,
                        App(pid, created, record, start, length),
                        BinaryPrimitives.ReadInt64LittleEndian(record[OffsetUserTime..]) + BinaryPrimitives.ReadInt64LittleEndian(record[OffsetKernelTime..]),
                        BinaryPrimitives.ReadUInt64LittleEndian(record[OffsetPrivateWorkingSet..]),
                        unchecked(BinaryPrimitives.ReadUInt64LittleEndian(record[OffsetReadBytes..]) + BinaryPrimitives.ReadUInt64LittleEndian(record[OffsetWriteBytes..]))));
                }

                uint next = BinaryPrimitives.ReadUInt32LittleEndian(record);
                if (next == 0 || next > (uint)(length - position))
                {
                    break;
                }

                position += (int)next;
            }
        }

        if (_names.Count > result.Count * 2)
        {
            var alive = result.Select(p => p.Pid).ToHashSet();
            foreach (int pid in _names.Keys.Where(k => !alive.Contains(k)).ToList())
            {
                _names.Remove(pid);
            }
        }

        return result;
    }

    /// <summary>El nombre y la ruta solo se miran la primera vez que se ve el proceso.</summary>
    private ProcessImage App(int pid, long created, ReadOnlySpan<byte> record, byte* start, int length)
    {
        if (_names.TryGetValue(pid, out (long CreateTime, ProcessImage App) known) && known.CreateTime == created)
        {
            return known.App;
        }

        string image = "";
        int bytes = BinaryPrimitives.ReadUInt16LittleEndian(record[OffsetNameLength..]);
        long pointer = BinaryPrimitives.ReadInt64LittleEndian(record[OffsetNamePointer..]);
        long relative = pointer - (long)start;
        if (bytes > 0 && relative >= 0 && relative + bytes <= length)
        {
            image = new string((char*)(start + relative), 0, bytes / 2);
        }

        if (image.Length == 0)
        {
            image = pid == 4 ? "System" : "?";
        }

        (string? path, bool isInternal) = FindPath(pid);
        var app = new ProcessImage(image, path, BinaryPrimitives.ReadUInt32LittleEndian(record[OffsetSession..]), isInternal);
        _names[pid] = (created, app);
        return app;
    }

    /// <summary>
    /// Ruta del ejecutable, sin abrir el proceso ni el archivo. Vale también para los protegidos.
    /// Las piezas de Windows sin archivo ("System", "Registry", la memoria comprimida) contestan bien,
    /// pero sin ruta: vacío o un nombre suelto. Un fallo no es lo mismo, y no da por buena ninguna.
    /// </summary>
    private static (string? Path, bool IsInternal) FindPath(int pid)
    {
        const int Usual = 1024;
        const int Longest = ushort.MaxValue / sizeof(char);
        char* small = stackalloc char[Usual];
        uint status = QueryPath(pid, small, Usual, out string path);
        if (status == STATUS_INFO_LENGTH_MISMATCH)
        {
            fixed (char* large = new char[Longest])
            {
                status = QueryPath(pid, large, Longest, out path);
            }
        }

        if (status != 0)
        {
            return (null, false);
        }

        return path.Contains('\\') ? (path, false) : (null, true);
    }

    private static uint QueryPath(int pid, char* buffer, int capacity, out string path)
    {
        var query = new SYSTEM_PROCESS_ID_INFORMATION { ProcessId = pid, MaximumLength = (ushort)(capacity * sizeof(char)), Buffer = buffer };
        uint status = NtQuerySystemInformation(SystemProcessIdInformation, &query, (uint)sizeof(SYSTEM_PROCESS_ID_INFORMATION), null);
        path = status == 0 ? new string(buffer, 0, Math.Min(query.Length / sizeof(char), capacity)) : "";
        return status;
    }

    private int Query()
    {
        while (true)
        {
            uint needed;
            uint status;
            fixed (byte* buffer = _buffer)
            {
                status = NtQuerySystemInformation(SystemProcessInformation, buffer, (uint)_buffer.Length, &needed);
            }

            if (status == 0)
            {
                return (int)Math.Min(needed, (uint)_buffer.Length);
            }

            if (status != STATUS_INFO_LENGTH_MISMATCH || _buffer.Length >= MaxBufferBytes)
            {
                throw new InvalidOperationException($"No se pudo leer la lista de procesos (0x{status:X8}).");
            }

            // Margen de sobra: entre una llamada y la siguiente pueden arrancar procesos.
            _buffer = new byte[Math.Min(MaxBufferBytes, Math.Max((int)needed + (128 * 1024), _buffer.Length * 2))];
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_PROCESS_ID_INFORMATION
    {
        public nint ProcessId;
        public ushort Length;
        public ushort MaximumLength;
        public char* Buffer;
    }

    [LibraryImport("ntdll.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint NtQuerySystemInformation(int infoClass, void* info, uint length, uint* returnLength);
}
