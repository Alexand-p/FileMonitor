using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal record Notice(string? Path, string? NewPath = null, string? Error = null);

internal static class DirectoryWatcher
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Overlapped
    {
        public IntPtr Internal, InternalHigh;
        public uint Offset, OffsetHigh;
        public IntPtr Event;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadDirectoryChangesW(SafeFileHandle directory, IntPtr buffer, uint length,
        [MarshalAs(UnmanagedType.Bool)] bool subtree, uint filter, IntPtr bytes, IntPtr overlapped, IntPtr completion);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOverlappedResult(SafeFileHandle file, IntPtr overlapped, out uint bytes,
        [MarshalAs(UnmanagedType.Bool)] bool wait);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelIoEx(SafeFileHandle file, IntPtr overlapped);

    public static void Run(string directory, Action<Notice> publish, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try { Listen(directory, publish, token); }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                publish(new(null, Error: $"{directory}: {ex.Message}. Повтор подключения; контрольная проверка продолжается."));
                if (token.WaitHandle.WaitOne(5000)) return;
            }
            catch (Exception) when (token.IsCancellationRequested) { return; }
        }
    }

    private static void Listen(string directory, Action<Notice> publish, CancellationToken token)
    {
        using var handle = Native.CreateFileW(directory, 1, 7, IntPtr.Zero, 3, 0x42000000, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset);
        var buffer = Marshal.AllocHGlobal(65536);
        var ov = Marshal.AllocHGlobal(Marshal.SizeOf<Overlapped>());
        string? oldName = null;
        bool pending = false;
        try
        {
            while (!token.IsCancellationRequested)
            {
                ready.Reset();
                Marshal.StructureToPtr(new Overlapped { Event = ready.SafeWaitHandle.DangerousGetHandle() }, ov, false);
                if (!ReadDirectoryChangesW(handle, buffer, 65536, false, 0x19, IntPtr.Zero, ov, IntPtr.Zero))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error != 997) throw new Win32Exception(error);
                }
                pending = true;
                if (WaitHandle.WaitAny(new[] { ready, token.WaitHandle }) == 1) return;
                bool ok = GetOverlappedResult(handle, ov, out uint bytes, false);
                int resultError = ok ? 0 : Marshal.GetLastWin32Error();
                pending = false;
                if (!ok)
                {
                    if (resultError != 1022) throw new Win32Exception(resultError);
                    bytes = 0;
                }
                if (bytes == 0)
                {
                    oldName = null;
                    publish(new(null, Error: $"{directory}: потеря уведомлений; контрольная проверка."));
                    continue;
                }
                int offset = 0;
                while (offset + 12 <= bytes)
                {
                    int next = Marshal.ReadInt32(buffer, offset);
                    int action = Marshal.ReadInt32(buffer, offset + 4);
                    int length = Marshal.ReadInt32(buffer, offset + 8);
                    if (length < 0 || length % 2 != 0 || offset + 12L + length > bytes) break;
                    string name = Marshal.PtrToStringUni(IntPtr.Add(buffer, offset + 12), length / 2)!;
                    string path = Path.Combine(directory, name);
                    if (action == 4)
                    {
                        if (oldName != null) publish(new(oldName));
                        oldName = path;
                        publish(new(path));
                    }
                    else if (action == 5 && oldName != null)
                    {
                        publish(new(oldName, path));
                        oldName = null;
                    }
                    else
                    {
                        if (oldName != null) { publish(new(oldName)); oldName = null; }
                        publish(new(path));
                    }
                    if (next == 0 || next < 12 || offset + (long)next >= bytes) break;
                    offset += next;
                }
            }
        }
        finally
        {
            if (pending)
            {
                CancelIoEx(handle, ov);
                GetOverlappedResult(handle, ov, out _, true);
            }
            Marshal.FreeHGlobal(ov);
            Marshal.FreeHGlobal(buffer);
        }
    }
}
