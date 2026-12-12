using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

internal sealed record FileSnapshot(string Path, ulong Size, DateTime LastWriteUtc, string Hash)
{
    public static FileSnapshot Read(string path)
    {
        using var handle = Native.CreateFileW(path, 0x80000000, 1, IntPtr.Zero, 3, 0x08000000, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        var before = Native.Info(handle);
        using var stream = new FileStream(handle, FileAccess.Read);
        var hash = Convert.ToHexString(SHA256.HashData(stream));
        var after = Native.Info(handle);
        if (before.Size != after.Size || before.WriteTime != after.WriteTime)
            throw new IOException("Файл изменился во время чтения.");
        return new(path, after.Size, DateTime.FromFileTimeUtc(after.WriteTime), hash);
    }
}
