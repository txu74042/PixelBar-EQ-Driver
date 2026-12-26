using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PixelBar.Driver.Interop;

/// <summary>
/// One HID collection, opened for overlapped (async) I/O.
///
/// Overlapped is not a style choice here: the PixelBar firmware services one HID transaction at a
/// time, so a read left pending on the interrupt-IN pipe makes the next interrupt-OUT write block
/// forever. Every transfer below either completes or is cancelled (CancelIoEx) before returning.
/// </summary>
internal sealed class HidChannel : IDisposable
{
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const int ERROR_IO_PENDING = 997;
    private const uint WAIT_OBJECT_0 = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct OVERLAPPED
    {
        public IntPtr Internal;
        public IntPtr InternalHigh;
        public uint Offset;
        public uint OffsetHigh;
        public IntPtr hEvent;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle handle, IntPtr buffer, uint count, out uint written, ref OVERLAPPED overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle handle, IntPtr buffer, uint count, out uint read, ref OVERLAPPED overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(SafeFileHandle handle, ref OVERLAPPED overlapped, out uint transferred, bool wait);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle handle, ref OVERLAPPED overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateEvent(IntPtr attributes, bool manualReset, bool initialState, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    private readonly SafeFileHandle _handle;
    private readonly int _inputReportLength;

    public string Path { get; }
    public int InputReportLength => _inputReportLength;

    private HidChannel(string path, SafeFileHandle handle, int inputReportLength)
    {
        Path = path;
        _handle = handle;
        _inputReportLength = Math.Max(1, inputReportLength);
    }

    public static HidChannel Open(string path, int inputReportLength)
    {
        var handle = CreateFile(path,
            HidNative.GENERIC_READ | HidNative.GENERIC_WRITE,
            HidNative.FILE_SHARE_READ | HidNative.FILE_SHARE_WRITE,
            IntPtr.Zero, HidNative.OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);

        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"cannot open {path} (Win32 {error})");
        }

        return new HidChannel(path, handle, inputReportLength);
    }

    public bool Write(byte[] report, int timeoutMs, out int win32Error)
    {
        win32Error = 0;
        var pin = GCHandle.Alloc(report, GCHandleType.Pinned);
        IntPtr ev = CreateEvent(IntPtr.Zero, true, false, null);
        try
        {
            var overlapped = new OVERLAPPED { hEvent = ev };
            if (!WriteFile(_handle, pin.AddrOfPinnedObject(), (uint)report.Length, out uint written, ref overlapped))
            {
                win32Error = Marshal.GetLastWin32Error();
                if (win32Error != ERROR_IO_PENDING) return false;
                if (!AwaitCompletion(ref overlapped, ev, timeoutMs, out uint transferred, out win32Error)) return false;
                return transferred == report.Length;
            }

            if (win32Error == 0) win32Error = 0;
            return written == report.Length;
        }
        finally
        {
            pin.Free();
            CloseHandle(ev);
        }
    }

    /// <summary>Reads one input report; returns null on timeout (the pending IRP is cancelled first).</summary>
    public byte[]? Read(int timeoutMs, out int win32Error)
    {
        win32Error = 0;
        var buffer = new byte[_inputReportLength];
        var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        IntPtr ev = CreateEvent(IntPtr.Zero, true, false, null);
        try
        {
            var overlapped = new OVERLAPPED { hEvent = ev };
            if (!ReadFile(_handle, pin.AddrOfPinnedObject(), (uint)buffer.Length, out uint read, ref overlapped))
            {
                win32Error = Marshal.GetLastWin32Error();
                if (win32Error != ERROR_IO_PENDING) return null;
                if (!AwaitCompletion(ref overlapped, ev, timeoutMs, out uint transferred, out win32Error)) return null;
                return transferred == 0 ? null : buffer[..(int)transferred];
            }

            return read == 0 ? null : buffer[..(int)read];
        }
        finally
        {
            pin.Free();
            CloseHandle(ev);
        }
    }

    private bool AwaitCompletion(ref OVERLAPPED overlapped, IntPtr ev, int timeoutMs, out uint transferred, out int win32Error)
    {
        transferred = 0;
        win32Error = 0;

        if (WaitForSingleObject(ev, (uint)Math.Max(0, timeoutMs)) != WAIT_OBJECT_0)
        {
            // Timed out: cancel and settle the IRP so the pipe is free for the next transfer.
            if (!CancelIoEx(_handle, ref overlapped))
                win32Error = Marshal.GetLastWin32Error();
            GetOverlappedResult(_handle, ref overlapped, out _, true);
            return false;
        }

        if (!GetOverlappedResult(_handle, ref overlapped, out transferred, false))
        {
            win32Error = Marshal.GetLastWin32Error();
            return false;
        }

        return true;
    }

    public void Dispose() => _handle.Dispose();
}
