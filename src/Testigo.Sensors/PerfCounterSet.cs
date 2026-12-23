using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Testigo.Sensors;

/// <summary>
/// Un conjunto de contadores de rendimiento de Windows leído por su identificador (PerfLib V2).
/// La interfaz habitual (PDH) busca los contadores por nombre y para eso carga una tabla que
/// cuesta más de medio segundo de procesador al arrancar y 6 MB para siempre; por identificador
/// no hace falta, y además da igual el idioma de Windows. Las estructuras son las de perflib.h.
/// </summary>
internal sealed unsafe partial class PerfCounterSet : IDisposable
{
    public const uint AllCounters = 0xFFFFFFFF;

    private const int IdentifierSize = 40;
    private const int DataHeaderSize = 48;
    private const int CounterHeaderSize = 16;
    private const uint ERROR_NOT_ENOUGH_MEMORY = 8;
    private const uint MaxBytes = 16 * 1024 * 1024;

    private enum Block
    {
        SingleCounter = 1,
        MultipleCounters = 2,
        MultipleInstances = 4,
    }

    public delegate void ValueReader(ReadOnlySpan<char> instance, uint counterId, ulong value);

    private readonly uint _counterId;
    private nint _query;
    private byte[] _buffer = new byte[16 * 1024];

    private PerfCounterSet(nint query, uint counterId)
    {
        _query = query;
        _counterId = counterId;
    }

    /// <summary>Momento de la última lectura, en unidades de 100 ns.</summary>
    public long Time { get; private set; }

    /// <summary>Prepara la consulta. Null si este equipo no tiene esos contadores.</summary>
    /// <param name="instance">Una instancia ("_Total") o todas ("*").</param>
    public static PerfCounterSet? Open(Guid set, uint counterId, string instance)
    {
        if (PerfOpenQueryHandle(null, out nint query) != 0)
        {
            return null;
        }

        // Un PERF_COUNTER_IDENTIFIER seguido del nombre de la instancia, en múltiplos de 8 bytes.
        byte[] identifier = new byte[(IdentifierSize + ((instance.Length + 1) * sizeof(char)) + 7) & ~7];
        set.TryWriteBytes(identifier);
        BinaryPrimitives.WriteInt32LittleEndian(identifier.AsSpan(20), identifier.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(identifier.AsSpan(24), counterId);
        BinaryPrimitives.WriteUInt32LittleEndian(identifier.AsSpan(28), 0xFFFFFFFF);
        MemoryMarshal.AsBytes(instance.AsSpan()).CopyTo(identifier.AsSpan(IdentifierSize));
        fixed (byte* data = identifier)
        {
            if (PerfAddCounters(query, data, (uint)identifier.Length) == 0 && BinaryPrimitives.ReadUInt32LittleEndian(identifier.AsSpan(16)) == 0)
            {
                return new PerfCounterSet(query, counterId);
            }
        }

        _ = PerfCloseQueryHandle(query);
        return null;
    }

    /// <summary>Lee todo y se lo pasa a <paramref name="read"/>. False si no hay datos.</summary>
    public bool Read(ValueReader read)
    {
        // Entre preguntar el tamaño y pedir los datos pueden aparecer instancias nuevas.
        for (int attempt = 0; attempt < 4; attempt++)
        {
            uint size;
            uint status;
            fixed (byte* buffer = _buffer)
            {
                status = PerfQueryCounterData(_query, buffer, (uint)_buffer.Length, &size);
            }

            if (status == 0)
            {
                return Parse(_buffer.AsSpan(0, (int)Math.Min(size, (uint)_buffer.Length)), read);
            }

            if (status != ERROR_NOT_ENOUGH_MEMORY || size > MaxBytes)
            {
                return false;
            }

            _buffer = new byte[Math.Max(size + (size / 4), (uint)_buffer.Length * 2)];
        }

        return false;
    }

    /// <summary>
    /// Recorre la respuesta. Los tamaños vienen dentro de los propios datos, así que se cortan con
    /// Span: si alguno no cuadra salta una excepción en vez de leer memoria ajena.
    /// </summary>
    private bool Parse(ReadOnlySpan<byte> data, ValueReader read)
    {
        if (data.Length < DataHeaderSize)
        {
            return false;
        }

        uint blocks = U32(data, 4);
        Time = BinaryPrimitives.ReadInt64LittleEndian(data[16..]);
        data = data[DataHeaderSize..];
        bool any = false;
        for (uint i = 0; i < blocks && data.Length >= CounterHeaderSize; i++)
        {
            int size = Size(data, 8, CounterHeaderSize);
            ReadOnlySpan<byte> body = data[CounterHeaderSize..size];
            if (U32(data, 0) == 0)
            {
                switch ((Block)U32(data, 4))
                {
                    case Block.SingleCounter:
                        read("", _counterId, Value(ref body));
                        any = true;
                        break;
                    case Block.MultipleCounters:
                        int head = Size(body, 0, 8);
                        ReadOnlySpan<byte> ids = body[8..head];
                        int counters = (int)Math.Min(U32(body, 4), (uint)(ids.Length / 4));
                        body = body[head..];
                        for (int c = 0; c < counters; c++)
                        {
                            read("", U32(ids, c * 4), Value(ref body));
                            any = true;
                        }

                        break;
                    case Block.MultipleInstances:
                        uint instances = U32(body, 4);
                        body = body[8..];
                        for (uint n = 0; n < instances; n++)
                        {
                            int instanceSize = Size(body, 0, 8);
                            ReadOnlySpan<char> name = MemoryMarshal.Cast<byte, char>(body[8..instanceSize]);
                            int end = name.IndexOf('\0');
                            body = body[instanceSize..];
                            read(end >= 0 ? name[..end] : name, _counterId, Value(ref body));
                            any = true;
                        }

                        break;
                }
            }

            data = data[size..];
        }

        return any;
    }

    /// <summary>Lee un PERF_COUNTER_DATA (de 4 u 8 bytes) y avanza hasta el siguiente.</summary>
    private static ulong Value(ref ReadOnlySpan<byte> body)
    {
        uint bytes = U32(body, 0);
        int size = Size(body, 4, 8);
        ReadOnlySpan<byte> raw = body[8..size];
        body = body[size..];
        return bytes switch
        {
            8 => BinaryPrimitives.ReadUInt64LittleEndian(raw),
            4 => BinaryPrimitives.ReadUInt32LittleEndian(raw),
            _ => 0,
        };
    }

    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    /// <summary>Un tamaño que viene en los datos. Tiene que avanzar al menos la cabecera; si no, el recorrido no acabaría nunca.</summary>
    private static int Size(ReadOnlySpan<byte> data, int offset, int minimum)
    {
        uint size = U32(data, offset);
        return size >= minimum && size <= data.Length ? (int)size : throw new InvalidDataException("Respuesta de contadores no válida");
    }

    public void Dispose()
    {
        if (_query != 0)
        {
            _ = PerfCloseQueryHandle(_query);
            _query = 0;
        }
    }

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint PerfOpenQueryHandle(string? machine, out nint query);

    [LibraryImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint PerfAddCounters(nint query, byte* identifiers, uint bytes);

    [LibraryImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint PerfQueryCounterData(nint query, byte* data, uint bytes, uint* actual);

    [LibraryImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint PerfCloseQueryHandle(nint query);
}
