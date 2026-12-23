using System.Runtime.InteropServices;

namespace Testigo.Sensors;

/// <summary>
/// Nombre y temperatura de una tarjeta gráfica, con la misma función que usa el Administrador
/// de tareas (D3DKMTQueryAdapterInfo). No necesita permisos ni controladores propios.
/// </summary>
internal static unsafe partial class GpuAdapter
{
    private const uint KMTQAITYPE_ADAPTERREGISTRYINFO = 8;
    private const uint KMTQAITYPE_ADAPTERPERFDATA = 62;
    private const int NameChars = 260;

    public static (string? Name, double? Temperature) Query(uint luidHigh, uint luidLow, bool withName)
    {
        var open = new OpenAdapterFromLuid { LuidLow = luidLow, LuidHigh = (int)luidHigh };
        if (D3DKMTOpenAdapterFromLuid(&open) != 0)
        {
            return (null, null);
        }

        try
        {
            string? name = null;
            if (withName)
            {
                // Cuatro textos de 260 caracteres; el primero es el nombre de la tarjeta.
                char[] texts = new char[NameChars * 4];
                fixed (char* data = texts)
                {
                    var query = new QueryAdapterInfo { Adapter = open.Adapter, Type = KMTQAITYPE_ADAPTERREGISTRYINFO, Data = data, Size = (uint)(texts.Length * sizeof(char)) };
                    if (D3DKMTQueryAdapterInfo(&query) == 0)
                    {
                        int end = Array.IndexOf(texts, '\0', 0, NameChars);
                        name = new string(texts, 0, end < 0 ? NameChars : end);
                    }
                }
            }

            AdapterPerfData perf = default;
            var perfQuery = new QueryAdapterInfo { Adapter = open.Adapter, Type = KMTQAITYPE_ADAPTERPERFDATA, Data = &perf, Size = (uint)sizeof(AdapterPerfData) };
            double? temperature = D3DKMTQueryAdapterInfo(&perfQuery) == 0 && perf.Temperature is > 0 and < 1500
                ? perf.Temperature / 10.0
                : null;
            return (string.IsNullOrWhiteSpace(name) ? null : name, temperature);
        }
        finally
        {
            uint adapter = open.Adapter;
            D3DKMTCloseAdapter(&adapter);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenAdapterFromLuid
    {
        public uint LuidLow;
        public int LuidHigh;
        public uint Adapter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryAdapterInfo
    {
        public uint Adapter;
        public uint Type;
        public void* Data;
        public uint Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterPerfData
    {
        public uint PhysicalAdapterIndex;
        public ulong MemoryFrequency;
        public ulong MaxMemoryFrequency;
        public ulong MaxMemoryFrequencyOC;
        public ulong MemoryBandwidth;
        public ulong PcieBandwidth;
        public uint FanRpm;
        public uint Power;
        public uint Temperature;
        public byte PowerStateOverride;
    }

    [LibraryImport("gdi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int D3DKMTOpenAdapterFromLuid(OpenAdapterFromLuid* data);

    [LibraryImport("gdi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int D3DKMTQueryAdapterInfo(QueryAdapterInfo* data);

    [LibraryImport("gdi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int D3DKMTCloseAdapter(uint* adapter);
}
