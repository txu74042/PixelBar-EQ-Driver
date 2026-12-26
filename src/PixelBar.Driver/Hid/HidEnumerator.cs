using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PixelBar.Driver.Interop;

namespace PixelBar.Driver.Hid;

/// <summary>Everything we can learn about one HID top-level collection without vendor docs.</summary>
public sealed record HidDeviceInfo
{
    public required string DevicePath { get; init; }
    public required string InstanceId { get; init; }
    public ushort VendorId { get; init; }
    public ushort ProductId { get; init; }
    public ushort VersionNumber { get; init; }
    public string Manufacturer { get; init; } = "";
    public string Product { get; init; } = "";
    public string SerialNumber { get; init; } = "";
    public ushort UsagePage { get; init; }
    public ushort Usage { get; init; }
    public int InputReportByteLength { get; init; }
    public int OutputReportByteLength { get; init; }
    public int FeatureReportByteLength { get; init; }
    public int LinkCollectionCount { get; init; }
    public byte[] ReportDescriptor { get; init; } = Array.Empty<byte>();
    public HidReportDescriptor? Descriptor { get; init; }

    public bool IsPixelBar => VendorId == PixelBarIds.VendorId && ProductId == PixelBarIds.ProductId;
}

public static class PixelBarIds
{
    public const ushort VendorId = 0x2D99;
    public const ushort ProductId = 0xA160;
    public const string VendorIdHex = "VID_2D99";
    public const string ProductIdHex = "PID_A160";
}

/// <summary>enumerates and opens HID collections (top-level only).</summary>
public static class HidEnumerator
{
    /// <summary>Win32 error from the last report-descriptor read attempt (0 = success).</summary>
    public static int LastDescriptorError { get; private set; }
    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DETAIL_DATA
    {
        public uint cbSize;
        public char DevicePath;
    }

    public static IReadOnlyList<HidDeviceInfo> Enumerate(bool includeAll = false)
    {
        var result = new List<HidDeviceInfo>();
        HidNative.HidD_GetHidGuid(out var hidGuid);

        var set = HidNative.SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero,
            HidNative.DIGCF_PRESENT | HidNative.DIGCF_DEVICEINTERFACE);
        if (set == IntPtr.Zero || set == new IntPtr(-1))
            throw new InvalidOperationException($"SetupDiGetClassDevs failed: {Marshal.GetLastWin32Error()}");

        try
        {
            var iface = new HidNative.SP_DEVICE_INTERFACE_DATA
            {
                cbSize = (uint)Marshal.SizeOf<HidNative.SP_DEVICE_INTERFACE_DATA>()
            };

            for (uint index = 0; ; index++)
            {
                if (!HidNative.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, index, ref iface))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == 259 /* ERROR_NO_MORE_ITEMS */) break;
                    throw new InvalidOperationException($"SetupDiEnumDeviceInterfaces failed: {err}");
                }

                string path = GetDevicePath(set, ref iface);
                string instanceId = GetInstanceId(set, ref iface);

                HidDeviceInfo? info = TryDescribe(path, instanceId);
                if (info is null) continue;
                if (!includeAll && !info.IsPixelBar) continue;
                result.Add(info);
            }
        }
        finally
        {
            HidNative.SetupDiDestroyDeviceInfoList(set);
        }

        return result;
    }

    private static string GetDevicePath(IntPtr set, ref HidNative.SP_DEVICE_INTERFACE_DATA iface)
    {
        HidNative.SetupDiGetDeviceInterfaceDetail(set, ref iface, IntPtr.Zero, 0, out uint required, IntPtr.Zero);
        var buffer = Marshal.AllocHGlobal((int)required);
        try
        {
            // cbSize is 4 on x86 and 8 on x64 (struct is DWORD + WCHAR[1] aligned to pointer size).
            Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
            if (!HidNative.SetupDiGetDeviceInterfaceDetail(set, ref iface, buffer, required, out _, IntPtr.Zero))
                throw new InvalidOperationException($"SetupDiGetDeviceInterfaceDetail failed: {Marshal.GetLastWin32Error()}");

            return Marshal.PtrToStringUni(buffer + 4) ?? "";
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string GetInstanceId(IntPtr set, ref HidNative.SP_DEVICE_INTERFACE_DATA iface)
    {
        var buffer = new char[1024];
        if (!HidNative.SetupDiGetDeviceInstanceId(set, ref iface, buffer, (uint)buffer.Length, out uint required) || required == 0)
            return "";
        return new string(buffer, 0, (int)(required - 1));
    }

    private static HidDeviceInfo? TryDescribe(string path, string instanceId)
    {
        using var handle = HidNative.CreateFile(path,
            HidNative.GENERIC_READ | HidNative.GENERIC_WRITE,
            HidNative.FILE_SHARE_READ | HidNative.FILE_SHARE_WRITE,
            IntPtr.Zero, HidNative.OPEN_EXISTING, 0, IntPtr.Zero);

        if (handle.IsInvalid) return null;

        var attrs = new HidNative.HIDD_ATTRIBUTES
        {
            Size = (uint)Marshal.SizeOf<HidNative.HIDD_ATTRIBUTES>()
        };
        if (!HidNative.HidD_GetAttributes(handle, ref attrs)) return null;

        var caps = ReadCaps(handle);
        byte[] reportDescriptor = ReadReportDescriptor(handle);

        return new HidDeviceInfo
        {
            DevicePath = path,
            InstanceId = instanceId,
            VendorId = attrs.VendorID,
            ProductId = attrs.ProductID,
            VersionNumber = attrs.VersionNumber,
            Manufacturer = ReadString(HidNative.HidD_GetManufacturerString, handle),
            Product = ReadString(HidNative.HidD_GetProductString, handle),
            SerialNumber = ReadString(HidNative.HidD_GetSerialNumberString, handle),
            UsagePage = caps.UsagePage,
            Usage = caps.Usage,
            InputReportByteLength = caps.InputReportByteLength,
            OutputReportByteLength = caps.OutputReportByteLength,
            FeatureReportByteLength = caps.FeatureReportByteLength,
            LinkCollectionCount = caps.NumberLinkCollectionNodes,
            ReportDescriptor = reportDescriptor,
            Descriptor = reportDescriptor.Length > 0 ? new HidReportDescriptor(reportDescriptor) : null
        };
    }

    private static HidNative.HIDP_CAPS ReadCaps(SafeFileHandle handle)
    {
        var caps = new HidNative.HIDP_CAPS { Reserved = new ushort[17] };
        if (!HidNative.HidD_GetPreparsedData(handle, out IntPtr preparsed)) return caps;
        try
        {
            HidNative.HidP_GetCaps(preparsed, ref caps);
        }
        finally
        {
            HidNative.HidD_FreePreparsedData(preparsed);
        }
        return caps;
    }

    private static byte[] ReadReportDescriptor(SafeFileHandle handle)
    {
        const int MaxDescriptor = 4096;

        // Preferred path: IOCTL_HID_GET_REPORT_DESCRIPTOR reports the exact length.
        var buffer = new byte[MaxDescriptor];
        if (HidNative.DeviceIoControl(handle, HidNative.IOCTL_HID_GET_REPORT_DESCRIPTOR,
                IntPtr.Zero, 0, buffer, (uint)buffer.Length, out uint returned, IntPtr.Zero)
            && returned > 0 && returned <= buffer.Length)
        {
            return buffer[..(int)returned];
        }

        // Fallback: hidsdi!HidD_GetReportDescriptor, then trim by walking item boundaries.
        LastDescriptorError = Marshal.GetLastWin32Error();
        var raw = new byte[MaxDescriptor];
        bool ok = false;
        if (NativeLibrary.TryLoad("hid.dll", out IntPtr hidLib)
            && NativeLibrary.TryGetExport(hidLib, "HidD_GetReportDescriptor", out _))
        {
            ok = HidNative.HidD_GetReportDescriptor(handle, raw, (uint)raw.Length);
        }
        return ok ? TrimToItems(raw) : Array.Empty<byte>();
    }

    private static byte[] TrimToItems(byte[] raw)
    {
        int i = 0;
        while (i < raw.Length)
        {
            byte prefix = raw[i];
            int dataLen = prefix == 0xFE
                ? 2 + raw[i + 1]
                : ((prefix & 0x03) == 3 ? 4 : prefix & 0x03);
            if (i + 1 + dataLen > raw.Length) break;
            i += 1 + dataLen;
        }
        return raw[..i];
    }

    private delegate bool StringGetter(SafeFileHandle device, char[] buffer, int bufferLength);

    private static string ReadString(StringGetter getter, SafeFileHandle handle)
    {
        var buffer = new char[256];
        if (!getter(handle, buffer, buffer.Length * sizeof(char))) return "";
        int end = Array.IndexOf(buffer, '\0');
        return end <= 0 ? "" : new string(buffer, 0, end);
    }
}

