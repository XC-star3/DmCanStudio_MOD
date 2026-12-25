using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HighTorqueMotorPlugin.Transports;

public enum SerialAdapterKind
{
    Unknown,
    UsbFdcan,
    CommFdcan
}

public sealed record SerialPortDescriptor(
    string PortName,
    string VidPid,
    string Description,
    SerialAdapterKind Kind)
{
    public bool IsKnownHighTorque => Kind is SerialAdapterKind.UsbFdcan or SerialAdapterKind.CommFdcan;

    public string DisplayLabel => DisplayLabelEn;

    public string DisplayLabelEn => Kind switch
    {
        SerialAdapterKind.UsbFdcan => string.IsNullOrEmpty(VidPid) ? $"{PortName} - UsbFdcan" : $"{PortName} - UsbFdcan ({VidPid})",
        SerialAdapterKind.CommFdcan => string.IsNullOrEmpty(VidPid) ? $"{PortName} - CommFdcan" : $"{PortName} - CommFdcan ({VidPid})",
        _ => string.IsNullOrEmpty(VidPid) ? $"{PortName} - Generic COM (non-HighTorque)" : $"{PortName} - Generic COM ({VidPid})"
    };

    public string DisplayLabelZh => Kind switch
    {
        SerialAdapterKind.UsbFdcan => string.IsNullOrEmpty(VidPid) ? $"{PortName} - 高擎 UsbFdcan" : $"{PortName} - 高擎 UsbFdcan ({VidPid})",
        SerialAdapterKind.CommFdcan => string.IsNullOrEmpty(VidPid) ? $"{PortName} - 高擎 CommFdcan" : $"{PortName} - 高擎 CommFdcan ({VidPid})",
        _ => string.IsNullOrEmpty(VidPid) ? $"{PortName} - 普通串口（非高擎）" : $"{PortName} - 普通串口 ({VidPid})"
    };
}

/// <summary>
/// Zero-dependency async Win32 serial port wrapper and registry-based USB COM port discovery.
/// </summary>
public sealed class Win32SerialPort : IDisposable
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const uint PURGE_TXABORT = 0x0001;
    private const uint PURGE_RXABORT = 0x0002;
    private const uint PURGE_TXCLEAR = 0x0004;
    private const uint PURGE_RXCLEAR = 0x0008;

    private const int HKEY_LOCAL_MACHINE = unchecked((int)0x80000002);
    private const int KEY_READ = 0x20019;
    private const int ERROR_SUCCESS = 0;

    private readonly SafeFileHandle _handle;
    private readonly FileStream _stream;
    private bool _disposed;

    public string PortName { get; }
    public bool IsOpen => !_disposed && !_handle.IsInvalid && !_handle.IsClosed;

    private Win32SerialPort(string portName, SafeFileHandle handle)
    {
        PortName = portName;
        _handle = handle;
        _stream = new FileStream(handle, FileAccess.ReadWrite, bufferSize: 4096, isAsync: true);
    }

    public static Win32SerialPort Open(string portName, int baudRate = 4000000)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Direct Win32 serial transport is only supported on Windows.");

        var devicePath = portName.StartsWith(@"\\.", StringComparison.Ordinal)
            ? portName
            : @"\\.\" + portName;

        var handle = CreateFileW(
            devicePath,
            GENERIC_READ | GENERIC_WRITE,
            0,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            throw new IOException($"Failed to open {portName}: {new Win32Exception(err).Message} (Win32 error {err})", err);
        }

        try
        {
            SetupComm(handle, 65536, 65536);

            var dcb = new DCB { DCBlength = (uint)Marshal.SizeOf<DCB>() };
            if (!GetCommState(handle, ref dcb))
            {
                var err = Marshal.GetLastWin32Error();
                throw new IOException($"GetCommState failed on {portName}: {new Win32Exception(err).Message}", err);
            }

            var origBaud = dcb.BaudRate;
            dcb.BaudRate = (uint)baudRate;
            dcb.ByteSize = 8;
            dcb.Parity = 0;   // NOPARITY
            dcb.StopBits = 0; // ONESTOPBIT
            // fBinary=1 (bit 0), fDtrControl=ENABLE (bits 4-5 = 01), fRtsControl=ENABLE (bits 12-13 = 01)
            dcb.Flags = (dcb.Flags & ~0x3030u) | 0x0001u | (1u << 4) | (1u << 12);
            // Ensure software flow control bits (fOutX=bit 8, fInX=bit 9) and CTS/DSR flow (bits 2,3) are off
            dcb.Flags &= ~((1u << 2) | (1u << 3) | (1u << 8) | (1u << 9));

            if (!SetCommState(handle, ref dcb))
            {
                // Some VCP drivers reject non-standard baud rates; retry keeping driver's existing BaudRate
                dcb.BaudRate = origBaud;
                if (!SetCommState(handle, ref dcb))
                {
                    var err = Marshal.GetLastWin32Error();
                    throw new IOException($"SetCommState failed on {portName} (baud {baudRate}): {new Win32Exception(err).Message}", err);
                }
            }

            var timeouts = new COMMTIMEOUTS
            {
                ReadIntervalTimeout = uint.MaxValue,
                ReadTotalTimeoutMultiplier = uint.MaxValue,
                ReadTotalTimeoutConstant = 50,
                WriteTotalTimeoutMultiplier = 0,
                WriteTotalTimeoutConstant = 1000
            };
            SetCommTimeouts(handle, ref timeouts);
            PurgeComm(handle, PURGE_TXABORT | PURGE_RXABORT | PURGE_TXCLEAR | PURGE_RXCLEAR);

            return new Win32SerialPort(portName, handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _stream.ReadAsync(buffer, ct);
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _stream.WriteAsync(buffer, ct).ConfigureAwait(false);
        await _stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { PurgeComm(_handle, PURGE_TXABORT | PURGE_RXABORT | PURGE_TXCLEAR | PURGE_RXCLEAR); } catch { }
        try { _stream.Dispose(); } catch { }
        try { _handle.Dispose(); } catch { }
    }

    public static IReadOnlyList<SerialPortDescriptor> ListPorts()
    {
        if (!OperatingSystem.IsWindows())
            return [];

        var portNames = ReadActiveComPorts();
        if (portNames.Count == 0)
            return [];

        var usbMap = ReadUsbPortMetadata();
        var results = new List<SerialPortDescriptor>(portNames.Count);

        foreach (var port in portNames)
        {
            usbMap.TryGetValue(port, out var meta);
            var vidPid = meta.VidPid ?? string.Empty;
            var desc = meta.Description ?? string.Empty;
            var kind = Classify(vidPid, desc);
            results.Add(new SerialPortDescriptor(port, vidPid, desc, kind));
        }

        // Place recognized HighTorque adapters first, then sort by COM number.
        return results
            .OrderBy(p => p.Kind switch
            {
                SerialAdapterKind.UsbFdcan => 0,
                SerialAdapterKind.CommFdcan => 1,
                _ => 2
            })
            .ThenBy(p => ParseComNumber(p.PortName))
            .ThenBy(p => p.PortName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static SerialAdapterKind Classify(string vidPid, string desc)
    {
        if (vidPid.Equals("CAF1:FFFF", StringComparison.OrdinalIgnoreCase))
            return SerialAdapterKind.CommFdcan;
        if (vidPid.Equals("0483:5740", StringComparison.OrdinalIgnoreCase))
            return SerialAdapterKind.UsbFdcan;
        if (desc.Contains("STMicroelectronics Virtual COM", StringComparison.OrdinalIgnoreCase))
            return SerialAdapterKind.UsbFdcan;
        return SerialAdapterKind.Unknown;
    }

    private static int ParseComNumber(string name)
    {
        if (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(name[3..], out var n))
            return n;
        return int.MaxValue;
    }

    private static List<string> ReadActiveComPorts()
    {
        var list = new List<string>();
        if (RegOpenKeyExW(new IntPtr(HKEY_LOCAL_MACHINE), @"HARDWARE\DEVICEMAP\SERIALCOMM", 0, KEY_READ, out var hKey) != ERROR_SUCCESS)
            return list;

        try
        {
            uint index = 0;
            var nameBuf = new char[256];
            var dataBuf = new byte[512];
            while (true)
            {
                var nameLen = (uint)nameBuf.Length;
                var dataLen = (uint)dataBuf.Length;
                uint type = 0;
                var res = RegEnumValueW(hKey, index++, nameBuf, ref nameLen, IntPtr.Zero, ref type, dataBuf, ref dataLen);
                if (res != ERROR_SUCCESS)
                    break;
                if (type is 1 or 2 && dataLen >= 2) // REG_SZ / REG_EXPAND_SZ
                {
                    var val = Encoding.Unicode.GetString(dataBuf, 0, (int)dataLen).TrimEnd('\0').Trim();
                    if (!string.IsNullOrEmpty(val))
                        list.Add(val);
                }
            }
        }
        finally
        {
            RegCloseKey(hKey);
        }

        return list;
    }

    private static Dictionary<string, (string? VidPid, string? Description)> ReadUsbPortMetadata()
    {
        var map = new Dictionary<string, (string?, string?)>(StringComparer.OrdinalIgnoreCase);
        if (RegOpenKeyExW(new IntPtr(HKEY_LOCAL_MACHINE), @"SYSTEM\CurrentControlSet\Enum\USB", 0, KEY_READ, out var usbKey) != ERROR_SUCCESS)
            return map;

        try
        {
            foreach (var deviceKeyName in EnumSubKeys(usbKey))
            {
                var vidPid = ExtractVidPid(deviceKeyName);
                if (RegOpenKeyExW(usbKey, deviceKeyName, 0, KEY_READ, out var devKey) != ERROR_SUCCESS)
                    continue;
                try
                {
                    foreach (var instanceName in EnumSubKeys(devKey))
                    {
                        if (RegOpenKeyExW(devKey, instanceName, 0, KEY_READ, out var instKey) != ERROR_SUCCESS)
                            continue;
                        try
                        {
                            string? portName = null;
                            if (RegOpenKeyExW(instKey, "Device Parameters", 0, KEY_READ, out var paramKey) == ERROR_SUCCESS)
                            {
                                try { portName = QueryStringValue(paramKey, "PortName"); }
                                finally { RegCloseKey(paramKey); }
                            }
                            if (string.IsNullOrEmpty(portName))
                                continue;

                            var friendly = QueryStringValue(instKey, "FriendlyName")
                                           ?? QueryStringValue(instKey, "DeviceDesc");
                            map[portName] = (vidPid, friendly);
                        }
                        finally { RegCloseKey(instKey); }
                    }
                }
                finally { RegCloseKey(devKey); }
            }
        }
        finally
        {
            RegCloseKey(usbKey);
        }

        return map;
    }

    private static string? ExtractVidPid(string keyName)
    {
        var upper = keyName.ToUpperInvariant();
        var vIdx = upper.IndexOf("VID_", StringComparison.Ordinal);
        var pIdx = upper.IndexOf("PID_", StringComparison.Ordinal);
        if (vIdx < 0 || pIdx < 0 || vIdx + 8 > upper.Length || pIdx + 8 > upper.Length)
            return null;
        return $"{upper.Substring(vIdx + 4, 4)}:{upper.Substring(pIdx + 4, 4)}";
    }

    private static List<string> EnumSubKeys(IntPtr hKey)
    {
        var list = new List<string>();
        uint index = 0;
        var buf = new char[256];
        while (true)
        {
            var len = (uint)buf.Length;
            if (RegEnumKeyExW(hKey, index++, buf, ref len, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) != ERROR_SUCCESS)
                break;
            list.Add(new string(buf, 0, (int)len));
        }
        return list;
    }

    private static string? QueryStringValue(IntPtr hKey, string valueName)
    {
        uint type = 0;
        uint dataLen = 0;
        if (RegQueryValueExW(hKey, valueName, IntPtr.Zero, ref type, null, ref dataLen) != ERROR_SUCCESS || dataLen == 0)
            return null;
        var buf = new byte[dataLen];
        if (RegQueryValueExW(hKey, valueName, IntPtr.Zero, ref type, buf, ref dataLen) != ERROR_SUCCESS)
            return null;
        if (type is 1 or 2)
            return Encoding.Unicode.GetString(buf, 0, (int)dataLen).TrimEnd('\0');
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DCB
    {
        public uint DCBlength;
        public uint BaudRate;
        public uint Flags;
        public ushort wReserved;
        public ushort XonLim;
        public ushort XoffLim;
        public byte ByteSize;
        public byte Parity;
        public byte StopBits;
        public sbyte XonChar;
        public sbyte XoffChar;
        public sbyte ErrorChar;
        public sbyte EofChar;
        public sbyte EvtChar;
        public ushort wReserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct COMMTIMEOUTS
    {
        public uint ReadIntervalTimeout;
        public uint ReadTotalTimeoutMultiplier;
        public uint ReadTotalTimeoutConstant;
        public uint WriteTotalTimeoutMultiplier;
        public uint WriteTotalTimeoutConstant;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetupComm(SafeFileHandle hFile, uint dwInQueue, uint dwOutQueue);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetCommState(SafeFileHandle hFile, ref DCB lpDCB);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommState(SafeFileHandle hFile, ref DCB lpDCB);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommTimeouts(SafeFileHandle hFile, ref COMMTIMEOUTS lpCommTimeouts);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PurgeComm(SafeFileHandle hFile, uint dwFlags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(IntPtr hKey, string subKey, int ulOptions, int samDesired, out IntPtr hkResult);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegEnumValueW(
        IntPtr hKey, uint dwIndex, char[] lpValueName, ref uint lpcchValueName,
        IntPtr lpReserved, ref uint lpType, byte[] lpData, ref uint lpcbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegEnumKeyExW(
        IntPtr hKey, uint dwIndex, char[] lpName, ref uint lpcchName,
        IntPtr lpReserved, IntPtr lpClass, IntPtr lpcchClass, IntPtr lpftLastWriteTime);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(
        IntPtr hKey, string lpValueName, IntPtr lpReserved, ref uint lpType,
        byte[]? lpData, ref uint lpcbData);
}
