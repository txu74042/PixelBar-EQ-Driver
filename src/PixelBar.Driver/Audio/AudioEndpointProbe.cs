using Microsoft.Win32;

namespace PixelBar.Driver.Audio;

/// <summary>A Windows audio endpoint as registered under MMDevices.</summary>
public sealed record AudioEndpointInfo
{
    public required string Id { get; init; }
    public required string FriendlyName { get; init; }
    public required string DeviceDescription { get; init; }
    /// <summary>1 = active, 2 = disabled, 4 = not present, 8 = unplugged.</summary>
    public required int DeviceState { get; init; }
    public string DevicePath { get; init; } = "";

    public bool IsActive => DeviceState == 1;

    public string StateName => DeviceState switch
    {
        1 => "active",
        2 => "disabled",
        4 => "not present",
        8 => "unplugged",
        _ => $"unknown ({DeviceState})"
    };
}

/// <summary>Reads the MMDevices audio endpoints straight from the registry (no COM needed).</summary>
public static class AudioEndpointProbe
{
    private const string RenderRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render";

    // PKEY_Device_FriendlyName / PKEY_Device_DeviceDesc / PKEY_Device_EnumeratorName etc.
    private const string FriendlyNameKey = "{b3f8fa53-0004-438e-9003-51a46e139bfc},6";
    private const string DeviceDescKey = "{a45c254e-df1c-4efd-8020-67d146a850e0},2";
    private const string DeviceIdKey = "{b3f8fa53-0004-438e-9003-51a46e139bfc},2";

    public static IReadOnlyList<AudioEndpointInfo> RenderEndpoints()
    {
        var result = new List<AudioEndpointInfo>();

        using var root = Registry.LocalMachine.OpenSubKey(RenderRoot);
        if (root is null) return result;

        foreach (var name in root.GetSubKeyNames())
        {
            using var endpoint = root.OpenSubKey(name);
            if (endpoint is null) continue;

            using var properties = endpoint.OpenSubKey("Properties");
            result.Add(new AudioEndpointInfo
            {
                Id = name,
                FriendlyName = properties?.GetValue(FriendlyNameKey) as string ?? "",
                DeviceDescription = properties?.GetValue(DeviceDescKey) as string ?? "",
                DevicePath = properties?.GetValue(DeviceIdKey) as string ?? "",
                DeviceState = endpoint.GetValue("DeviceState") is int state ? state : 0
            });
        }

        return result;
    }

    /// <summary>Endpoints whose container instance matches the given USB VID/PID.</summary>
    public static IReadOnlyList<AudioEndpointInfo> ForUsbIds(ushort vendorId, ushort productId)
    {
        string vid = $"VID_{vendorId:X4}";
        string pid = $"PID_{productId:X4}";
        return RenderEndpoints()
            .Where(e => e.DevicePath.Contains(vid, StringComparison.OrdinalIgnoreCase)
                     && e.DevicePath.Contains(pid, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }
}
