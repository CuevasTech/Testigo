using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Testigo.Sensors;

/// <summary>
/// Bytes que han entrado y salido por las tarjetas de red reales. Las virtuales (VPN, máquinas
/// virtuales, filtros) se dejan fuera: su tráfico ya pasa por una real y se contaría dos veces.
/// </summary>
internal sealed unsafe partial class NetworkCounters
{
    private const int RowSize = 1352; // MIB_IF_ROW2
    private const int OffsetDescription = 542;
    private const int DescriptionChars = 257;
    private const int OffsetFlags = 1152;
    private const int OffsetOperStatus = 1156;
    private const int OffsetInOctets = 1208;
    private const int OffsetOutOctets = 1280;
    private const byte HardwareInterface = 0x1;
    private const byte FilterInterface = 0x2;
    private const int IfOperStatusUp = 1;

    private static readonly TimeSpan s_relist = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan s_relistWhenEmpty = TimeSpan.FromSeconds(3);

    private readonly Dictionary<ulong, string> _cards = [];
    private long _listedAt;
    private bool _stale = true;

    /// <summary>
    /// Contadores por tarjeta (clave: su identificador). Null si Windows no responde.
    /// Un equipo con máquinas virtuales tiene decenas de tarjetas y leerlas todas cuesta diez veces
    /// más que preguntar por la real, así que la lista solo se rehace de vez en cuando.
    /// </summary>
    public Dictionary<ulong, (ulong In, ulong Out, string Name)>? Read()
    {
        if (_stale || Stopwatch.GetElapsedTime(_listedAt) >= (_cards.Count == 0 ? s_relistWhenEmpty : s_relist))
        {
            return List();
        }

        var result = new Dictionary<ulong, (ulong, ulong, string)>(_cards.Count);
        byte* buffer = stackalloc byte[RowSize];
        var row = new Span<byte>(buffer, RowSize);
        foreach ((ulong id, string name) in _cards)
        {
            row.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(row, id);
            if (GetIfEntry2(buffer) == 0 && IsRealAndUp(row))
            {
                result[id] = (BinaryPrimitives.ReadUInt64LittleEndian(row[OffsetInOctets..]), BinaryPrimitives.ReadUInt64LittleEndian(row[OffsetOutOctets..]), name);
            }
            else
            {
                _stale = true; // desconectada: la próxima vez se mira qué hay
            }
        }

        return result;
    }

    private Dictionary<ulong, (ulong In, ulong Out, string Name)>? List()
    {
        byte* table = null;
        if (GetIfTable2(&table) != 0 || table == null)
        {
            return null;
        }

        try
        {
            _cards.Clear();
            _listedAt = Stopwatch.GetTimestamp();
            _stale = false;
            var result = new Dictionary<ulong, (ulong, ulong, string)>();
            uint count = Math.Min(*(uint*)table, 4096);
            for (uint i = 0; i < count; i++)
            {
                var row = new ReadOnlySpan<byte>(table + 8 + (i * RowSize), RowSize);
                if (!IsRealAndUp(row))
                {
                    continue;
                }

                ReadOnlySpan<char> chars = MemoryMarshal.Cast<byte, char>(row.Slice(OffsetDescription, DescriptionChars * 2));
                int end = chars.IndexOf('\0');
                string name = new(end >= 0 ? chars[..end] : chars);
                ulong id = BinaryPrimitives.ReadUInt64LittleEndian(row);
                _cards[id] = name;
                result[id] = (BinaryPrimitives.ReadUInt64LittleEndian(row[OffsetInOctets..]), BinaryPrimitives.ReadUInt64LittleEndian(row[OffsetOutOctets..]), name);
            }

            return result;
        }
        finally
        {
            FreeMibTable(table);
        }
    }

    private static bool IsRealAndUp(ReadOnlySpan<byte> row) =>
        (row[OffsetFlags] & HardwareInterface) != 0 && (row[OffsetFlags] & FilterInterface) == 0
        && BinaryPrimitives.ReadInt32LittleEndian(row[OffsetOperStatus..]) == IfOperStatusUp;

    [LibraryImport("iphlpapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetIfEntry2(byte* row);

    [LibraryImport("iphlpapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetIfTable2(byte** table);

    [LibraryImport("iphlpapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void FreeMibTable(void* memory);
}
