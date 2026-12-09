using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace AMS2SCRumble.Hid;

/// <summary>A HID interface found during enumeration.</summary>
public sealed record HidInterfaceInfo(
    string Path, ushort VendorId, ushort ProductId, int InterfaceNumber,
    ushort UsagePage, ushort Usage, int InputLength, int OutputLength, int FeatureLength);

internal static unsafe partial class HidNative
{
    public const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
    public const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;
    public const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    public const int ERROR_IO_PENDING = 997;
    public const uint WAIT_OBJECT_0 = 0;
    private const uint DIGCF_PRESENT = 0x02, DIGCF_DEVICEINTERFACE = 0x10;

    [GeneratedRegex(@"[&#]mi_([0-9a-f]{2})", RegexOptions.IgnoreCase)]
    private static partial Regex InterfaceRegex();

    public static SafeFileHandle Open(string path, bool overlapped) =>
        CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero,
            OPEN_EXISTING, overlapped ? FILE_FLAG_OVERLAPPED : 0, IntPtr.Zero);

    /// <summary>Lists HID interfaces of the given vendor (opening each briefly to read its capabilities).</summary>
    public static List<HidInterfaceInfo> Enumerate(ushort vendorId)
    {
        var result = new List<HidInterfaceInfo>();
        foreach (var path in EnumerateHidPaths())
        {
            // Cheap pre-filter on the path before opening anything.
            if (!path.Contains($"vid_{vendorId:x4}", StringComparison.OrdinalIgnoreCase)) continue;

            using var h = Open(path, overlapped: false);
            if (h.IsInvalid) continue; // keyboard/mouse collections are exclusively owned by Windows

            var attr = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
            if (!HidD_GetAttributes(h, ref attr) || attr.VendorID != vendorId) continue;
            if (!HidD_GetPreparsedData(h, out var pp)) continue;
            HidP_GetCaps(pp, out var caps);
            HidD_FreePreparsedData(pp);

            var m = InterfaceRegex().Match(path);
            int iface = m.Success ? Convert.ToInt32(m.Groups[1].Value, 16) : -1;
            result.Add(new HidInterfaceInfo(path, attr.VendorID, attr.ProductID, iface, caps.UsagePage, caps.Usage,
                caps.InputReportByteLength, caps.OutputReportByteLength, caps.FeatureReportByteLength));
        }
        return result;
    }

    /// <summary>Overlapped WriteFile with a timeout, so an unresponsive device can't stall the caller.</summary>
    public static bool WriteWithTimeout(SafeFileHandle h, byte[] buffer, ManualResetEvent evt, int timeoutMs)
    {
        var ov = new NativeOverlapped { EventHandle = evt.SafeWaitHandle.DangerousGetHandle() };
        evt.Reset();
        fixed (byte* p = buffer)
        {
            if (!WriteFile(h, p, buffer.Length, IntPtr.Zero, &ov))
            {
                if (Marshal.GetLastWin32Error() != ERROR_IO_PENDING) return false;
                if (!evt.WaitOne(timeoutMs))
                {
                    CancelIoEx(h, &ov);
                    GetOverlappedResult(h, &ov, out _, true); // wait for cancellation before unpinning
                    return false;
                }
            }
            return GetOverlappedResult(h, &ov, out _, false);
        }
    }

    /// <summary>Starts an overlapped read. Returns false on immediate failure.</summary>
    public static bool BeginRead(SafeFileHandle h, byte* buffer, int length, NativeOverlapped* ov)
    {
        if (ReadFile(h, buffer, length, IntPtr.Zero, ov)) return true;
        return Marshal.GetLastWin32Error() == ERROR_IO_PENDING;
    }

    public static bool EndRead(SafeFileHandle h, NativeOverlapped* ov, out int read) =>
        GetOverlappedResult(h, ov, out read, false);

    public static void Cancel(SafeFileHandle h, NativeOverlapped* ov)
    {
        CancelIoEx(h, ov);
        GetOverlappedResult(h, ov, out _, true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public int Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        public fixed ushort Reserved[17];
        public fixed ushort Counts[10];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out Guid hidGuid);
    [DllImport("hid.dll")] private static extern bool HidD_GetAttributes(SafeFileHandle h, ref HIDD_ATTRIBUTES attributes);
    [DllImport("hid.dll")] private static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr preparsedData);
    [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS caps);
    [DllImport("hid.dll", SetLastError = true)] public static extern bool HidD_SetFeature(SafeFileHandle h, byte[] buffer, int length);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string fileName, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle h, byte* buffer, int count, IntPtr written, NativeOverlapped* ov);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle h, byte* buffer, int count, IntPtr read, NativeOverlapped* ov);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(SafeFileHandle h, NativeOverlapped* ov, out int transferred, bool wait);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle h, NativeOverlapped* ov);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData,
        ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr detailData, int detailDataSize,
        out int requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    private static List<string> EnumerateHidPaths()
    {
        var paths = new List<string>();
        HidD_GetHidGuid(out var guid);
        IntPtr set = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return paths;
        try
        {
            var data = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (uint i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref data); i++)
            {
                SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out int size, IntPtr.Zero);
                if (size <= 0) continue;
                IntPtr detail = Marshal.AllocHGlobal(size);
                try
                {
                    // SP_DEVICE_INTERFACE_DETAIL_DATA_W.cbSize: 8 on x64 (alignment), 6 on x86.
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetail(set, ref data, detail, size, out _, IntPtr.Zero))
                    {
                        var path = Marshal.PtrToStringUni(detail + 4);
                        if (!string.IsNullOrEmpty(path)) paths.Add(path);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(detail);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
        return paths;
    }
}
