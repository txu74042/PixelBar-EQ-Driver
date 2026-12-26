using System.Diagnostics;
using System.Runtime.InteropServices;
using PixelBar.Driver.Hid;
using PixelBar.Driver.Interop;

namespace PixelBar.Driver.Protocol;

public sealed record ChannelProbeResult(string Usage, string Method, bool Ok, int ErrorCode, long ElapsedMs);

/// <summary>
/// Finds out how this firmware actually wants reports delivered.
/// Some Jieli speakers only accept the vendor frame as a control-pipe SET_REPORT, so a plain
/// WriteFile (interrupt OUT) blocks forever instead of failing — every attempt here runs on a
/// throwaway background thread with a timeout so a stalled pipe cannot wedge the caller.
/// </summary>
public static class PixelBarChannelProbe
{
    public static IReadOnlyList<ChannelProbeResult> Run(int timeoutMs = 2500)
    {
        var frame = PixelBarFrame.Build((byte)PixelBarCommand.QueryVolume, ReadOnlySpan<byte>.Empty);
        var results = new List<ChannelProbeResult>();

        foreach (var collection in HidEnumerator.Enumerate()
                     .Where(d => d.UsagePage is 0xFF13 or 0xFF14)
                     .OrderBy(d => d.UsagePage))
        {
            foreach (var method in new[] { "write", "set-output", "set-feature" })
                results.Add(Attempt(collection, method, frame, timeoutMs));
        }

        return results;
    }

    private static ChannelProbeResult Attempt(HidDeviceInfo collection, string method, byte[] frame, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        int error = 0;
        bool ok = false;
        using var done = new ManualResetEventSlim(false);

        var handle = HidNative.CreateFile(collection.DevicePath,
            HidNative.GENERIC_READ | HidNative.GENERIC_WRITE,
            HidNative.FILE_SHARE_READ | HidNative.FILE_SHARE_WRITE,
            IntPtr.Zero, HidNative.OPEN_EXISTING, 0, IntPtr.Zero);

        if (handle.IsInvalid)
            return new ChannelProbeResult($"0x{collection.UsagePage:X4}", method, false, Marshal.GetLastWin32Error(), 0);

        var thread = new Thread(() =>
        {
            try
            {
                ok = method switch
                {
                    "write" => HidNative.WriteFile(handle, frame, (uint)frame.Length, out _, IntPtr.Zero),
                    "set-output" => HidNative.HidD_SetOutputReport(handle, frame, (uint)frame.Length),
                    _ => HidNative.HidD_SetFeature(handle, frame, (uint)frame.Length),
                };
                if (!ok) error = Marshal.GetLastWin32Error();
            }
            catch (Exception ex)
            {
                error = ex.HResult;
            }
            finally
            {
                done.Set();
            }
        })
        { IsBackground = true, Name = $"probe-{method}" };

        thread.Start();
        bool finished = done.Wait(timeoutMs);
        watch.Stop();

        // On timeout the thread stays blocked in the kernel: leave the handle for process teardown
        // instead of closing it (closing can wait for the same stalled IRP).
        if (!finished) return new ChannelProbeResult($"0x{collection.UsagePage:X4}", method, false, -1, watch.ElapsedMilliseconds);

        handle.Dispose();
        return new ChannelProbeResult($"0x{collection.UsagePage:X4}", method, ok, error, watch.ElapsedMilliseconds);
    }
}
