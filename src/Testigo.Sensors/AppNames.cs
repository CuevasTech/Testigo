using System.Runtime.InteropServices;
using Testigo.Core;

namespace Testigo.Sensors;

/// <summary>
/// Pasa de un ejecutable a un nombre que se entienda ("Google Chrome"), con la descripción que
/// lleva el propio archivo. Se mira una vez por ejecutable y solo para las apps que se van a enseñar.
/// - Se identifica por su ruta completa: dos "chrome.exe" en carpetas distintas son dos apps.
/// - El archivo solo se abre si está en un disco de este equipo y el proceso es de esta sesión o de
///   Windows. Abrir una ruta de red elegida por otro usuario le enviaría las credenciales de este.
/// </summary>
internal sealed unsafe class AppNames
{
    private const int MaxEntries = 2000;

    /// <summary>
    /// Procesos de Windows cuya descripción no dice nada a casi nadie ("Host Process for Windows
    /// Services"). Clave: ejecutable; valor: nombre que se enseña. Solo valen si el ejecutable está
    /// donde lo pone Windows: cualquiera puede llamar "svchost.exe" a su programa.
    /// </summary>
    private readonly IReadOnlyDictionary<string, string> _known;

    /// <summary>Esos nombres son de Windows: si otro programa dice llamarse así, sale con su archivo a la vista.</summary>
    private readonly HashSet<string> _reserved;
    private readonly Dictionary<string, AppName> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly uint _session = CurrentSession();

    /// <summary>
    /// Carpetas en las que solo escribe Windows o un administrador. En estas vale lo que está justo
    /// dentro: C:\Windows y System32 tienen subcarpetas (Temp, Tasks, spool...) donde escribe cualquiera.
    /// </summary>
    private static readonly string[] s_systemFolders =
    [
        Folder(Environment.SpecialFolder.System, ""),
        Folder(Environment.SpecialFolder.SystemX86, ""),
        Folder(Environment.SpecialFolder.Windows, "servicing"),
    ];

    /// <summary>Y en estas, a cualquier profundidad: la carpeta lleva el número de versión.</summary>
    private static readonly string[] s_systemTrees =
    [
        Folder(Environment.SpecialFolder.Windows, "WinSxS"),
        Folder(Environment.SpecialFolder.Windows, "UUS"),
        Folder(Environment.SpecialFolder.ProgramFiles, "Windows Defender"),
        Folder(Environment.SpecialFolder.CommonApplicationData, @"Microsoft\Windows Defender\Platform"),
    ];

    public AppNames(IReadOnlyDictionary<string, string>? known = null)
    {
        _known = known ?? new Dictionary<string, string>();
        _reserved = new HashSet<string>(_known.Values, StringComparer.OrdinalIgnoreCase);
    }

    public AppName Resolve(ProcessImage app)
    {
        if (_names.TryGetValue(app.Key, out AppName? name))
        {
            return name;
        }

        if (_names.Count >= MaxEntries)
        {
            _names.Clear();
        }

        name = Find(app);
        _names[app.Key] = name; // también si no se pudo leer: no se reintenta en cada vuelta
        return name;
    }

    private AppName Find(ProcessImage app)
    {
        string? path = app.DevicePath is null ? null : DevicePaths.ToLocal(app.DevicePath);
        if (_known.TryGetValue(app.Image, out string? friendly) && IsFromWindows(app, path))
        {
            return new AppName(friendly, null);
        }

        string fallback = DisplayText.CleanName(Path.GetFileNameWithoutExtension(app.Image), "?");
        bool readable = path is not null && (app.Session == 0 || app.Session == _session);
        string text = readable ? DisplayText.CleanName(FileDescription.Read(path!), fallback) : fallback;
        return new AppName(_reserved.Contains(text) ? $"{text} ({DisplayText.CleanName(app.Image, "?")})" : text, app.Image);
    }

    /// <summary>
    /// "System" o "Registry" no tienen archivo, y eso lo dice Windows. Un proceso con ese nombre y
    /// con archivo, o cuya ruta no se ha podido saber, es otra cosa.
    /// </summary>
    internal static bool IsFromWindows(ProcessImage app, string? localPath)
    {
        if (app.IsInternal)
        {
            return true;
        }

        return localPath is not null
            && (s_systemFolders.Any(f => localPath.Equals(f + app.Image, StringComparison.OrdinalIgnoreCase))
                || (s_systemTrees.Any(f => localPath.StartsWith(f, StringComparison.OrdinalIgnoreCase))
                    && localPath.EndsWith("\\" + app.Image, StringComparison.OrdinalIgnoreCase)));
    }

    private static string Folder(Environment.SpecialFolder folder, string inside) =>
        Path.Combine(Environment.GetFolderPath(folder), inside).TrimEnd('\\') + "\\";

    private static uint CurrentSession()
    {
        uint session;
        return NativeProcess.ProcessIdToSessionId((uint)Environment.ProcessId, &session) ? session : uint.MaxValue;
    }
}

/// <param name="Text">Lo que se enseña.</param>
/// <param name="Image">Su ejecutable; null si es un nombre propio de Testigo para algo de Windows ya comprobado.</param>
internal sealed record AppName(string Text, string? Image);

/// <summary>El ejecutable de un proceso.</summary>
/// <param name="Image">Solo el nombre: "chrome.exe".</param>
/// <param name="DevicePath">Ruta como la guarda Windows ("\Device\HarddiskVolume3\..."); null si no tiene archivo o no se pudo saber.</param>
/// <param name="Session">Sesión de Windows; la 0 es la de los servicios.</param>
/// <param name="IsInternal">Windows ha confirmado que no tiene archivo: es una pieza suya, no un programa.</param>
internal sealed record ProcessImage(string Image, string? DevicePath, uint Session, bool IsInternal = false)
{
    /// <summary>Lo que distingue a una app de otra. Sin ruta conocida no se mezcla con una pieza de Windows que se llame igual.</summary>
    public string Key => DevicePath ?? (IsInternal ? Image : Image + "?");
}

/// <summary>Traduce "\Device\HarddiskVolume3\x.exe" a "C:\x.exe". Las rutas de red no tienen traducción, a propósito.</summary>
internal static unsafe class DevicePaths
{
    private const string LocalDisk = @"\Device\HarddiskVolume";
    private static readonly Lock s_gate = new();
    private static Dictionary<string, string> s_drives = [];
    private static long s_readAt;

    public static string? ToLocal(string devicePath)
    {
        if (!devicePath.StartsWith(LocalDisk, StringComparison.OrdinalIgnoreCase))
        {
            return null; // \Device\Mup es la red
        }

        int end = devicePath.IndexOf('\\', LocalDisk.Length);
        if (end < 0)
        {
            return null;
        }

        string device = devicePath[..end];
        lock (s_gate)
        {
            // Se vuelve a mirar si aparece un disco nuevo, pero no más de una vez cada diez segundos.
            if (!s_drives.TryGetValue(device, out string? drive) && (s_readAt == 0 || Environment.TickCount64 - s_readAt > 10_000))
            {
                s_drives = Drives();
                s_readAt = Environment.TickCount64;
                s_drives.TryGetValue(device, out drive);
            }

            return drive is null ? null : drive + devicePath[end..];
        }
    }

    private static Dictionary<string, string> Drives()
    {
        const int Capacity = 512;
        var drives = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        char* target = stackalloc char[Capacity];
        for (char letter = 'A'; letter <= 'Z'; letter++)
        {
            string drive = $"{letter}:";
            uint length = NativeProcess.QueryDosDeviceW(drive, target, Capacity);
            if (length > 0)
            {
                drives.TryAdd(new string(target), drive); // el resultado acaba en nulo; puede llevar varios
            }
        }

        return drives;
    }
}

/// <summary>
/// La descripción que lleva dentro un .exe. No se usa FileVersionInfo de .NET porque lee cada texto
/// hasta encontrar un nulo: aquí el archivo puede ser de cualquiera, así que se respeta el tamaño.
/// </summary>
internal static unsafe class FileDescription
{
    private const uint FILE_VER_GET_LOCALISED = 0x01;
    private const uint MaxBytes = 1024 * 1024;

    public static string? Read(string path)
    {
        uint ignored;
        uint size = NativeProcess.GetFileVersionInfoSizeExW(FILE_VER_GET_LOCALISED, path, &ignored);
        if (size is 0 or > MaxBytes)
        {
            return null;
        }

        byte[] data = new byte[size];
        fixed (byte* block = data)
        {
            if (!NativeProcess.GetFileVersionInfoExW(FILE_VER_GET_LOCALISED, path, 0, size, block))
            {
                return null;
            }

            if (Query(block, size, @"\VarFileInfo\Translation", 1) is { Length: >= 4 } translation)
            {
                uint language = MemoryMarshal.Read<ushort>(translation);
                uint codePage = MemoryMarshal.Read<ushort>(translation[2..]);
                if (Text(block, size, $"{language:X4}{codePage:X4}") is string text)
                {
                    return text;
                }
            }

            return Text(block, size, "040904B0") ?? Text(block, size, "040904E4") ?? Text(block, size, "04090000");
        }
    }

    private static string? Text(byte* block, uint size, string table)
    {
        ReadOnlySpan<char> text = MemoryMarshal.Cast<byte, char>(Query(block, size, $@"\StringFileInfo\{table}\FileDescription", sizeof(char)));
        int end = text.IndexOf('\0');
        text = end >= 0 ? text[..end] : text;
        return text.IsWhiteSpace() ? null : new string(text);
    }

    /// <summary>El valor pedido, recortado a lo que cabe de verdad en el bloque leído.</summary>
    private static ReadOnlySpan<byte> Query(byte* block, uint size, string name, int unit)
    {
        void* value;
        uint length;
        if (!NativeProcess.VerQueryValueW(block, name, &value, &length) || length == 0)
        {
            return default;
        }

        long offset = (byte*)value - block;
        return offset < 0 || offset >= size
            ? default
            : new ReadOnlySpan<byte>(value, (int)Math.Min((long)length * unit, size - offset));
    }
}

internal static unsafe partial class NativeProcess
{
    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ProcessIdToSessionId(uint pid, uint* session);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial uint QueryDosDeviceW(string device, char* target, uint capacity);

    [LibraryImport("version.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial uint GetFileVersionInfoSizeExW(uint flags, string path, uint* handle);

    [LibraryImport("version.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetFileVersionInfoExW(uint flags, string path, uint handle, uint length, void* data);

    [LibraryImport("version.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool VerQueryValueW(void* block, string name, void** value, uint* length);
}
