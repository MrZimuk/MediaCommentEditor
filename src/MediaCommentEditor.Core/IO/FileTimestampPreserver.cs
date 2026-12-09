using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MediaCommentEditor.Core.IO;

public readonly record struct FileTimestamps(
    long CreationFileTime,
    long LastAccessFileTime,
    long LastWriteFileTime)
{
    public DateTime CreationTimeUtc => DateTime.FromFileTimeUtc(CreationFileTime);
    public DateTime LastAccessTimeUtc => DateTime.FromFileTimeUtc(LastAccessFileTime);
    public DateTime LastWriteTimeUtc => DateTime.FromFileTimeUtc(LastWriteFileTime);
}

public static class FileTimestampPreserver
{
    private const uint FileReadAttributes = 0x0080;
    private const uint FileWriteAttributes = 0x0100;
    private const uint FileShareAll = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x00000080;

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32FileTime
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;

        public long ToInt64() => ((long)dwHighDateTime << 32) | dwLowDateTime;

        public static Win32FileTime FromInt64(long value) => new()
        {
            dwLowDateTime = (uint)(value & 0xFFFF_FFFFL),
            dwHighDateTime = (uint)((ulong)value >> 32)
        };
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileTime(
        SafeFileHandle hFile,
        out Win32FileTime lpCreationTime,
        out Win32FileTime lpLastAccessTime,
        out Win32FileTime lpLastWriteTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileTime(
        SafeFileHandle hFile,
        ref Win32FileTime lpCreationTime,
        ref Win32FileTime lpLastAccessTime,
        ref Win32FileTime lpLastWriteTime);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileWin32(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    public static void EnsureWritable(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Media file was not found.", path);
        }

        FileAttributes attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0)
        {
            throw new UnauthorizedAccessException("File is read-only.");
        }
    }

    public static FileTimestamps Capture(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("Media file was not found.", path);
        }

        if (OperatingSystem.IsWindows())
        {
            using SafeFileHandle handle = CreateFileWin32(
                path,
                FileReadAttributes,
                FileShareAll,
                IntPtr.Zero,
                OpenExisting,
                FileAttributeNormal,
                IntPtr.Zero);

            if (!handle.IsInvalid &&
                GetFileTime(handle, out Win32FileTime created, out Win32FileTime accessed, out Win32FileTime written))
            {
                return new FileTimestamps(created.ToInt64(), accessed.ToInt64(), written.ToInt64());
            }
        }

        return new FileTimestamps(
            File.GetCreationTimeUtc(path).ToFileTimeUtc(),
            File.GetLastAccessTimeUtc(path).ToFileTimeUtc(),
            File.GetLastWriteTimeUtc(path).ToFileTimeUtc());
    }

    public static void ApplyToHandle(SafeFileHandle handle, FileTimestamps timestamps)
    {
        if (OperatingSystem.IsWindows())
        {
            Win32FileTime creation = Win32FileTime.FromInt64(timestamps.CreationFileTime);
            Win32FileTime access = Win32FileTime.FromInt64(timestamps.LastAccessFileTime);
            Win32FileTime write = Win32FileTime.FromInt64(timestamps.LastWriteFileTime);
            if (!SetFileTime(handle, ref creation, ref access, ref write))
            {
                int err = Marshal.GetLastWin32Error();
                throw new IOException($"SetFileTime failed with Win32 error {err}.", Marshal.GetHRForLastWin32Error());
            }
        }
    }

    public static void ApplyToPath(string path, FileTimestamps timestamps)
    {
        if (OperatingSystem.IsWindows())
        {
            using SafeFileHandle handle = CreateFileWin32(
                path,
                FileWriteAttributes,
                FileShareAll,
                IntPtr.Zero,
                OpenExisting,
                FileAttributeNormal,
                IntPtr.Zero);

            if (!handle.IsInvalid)
            {
                ApplyToHandle(handle, timestamps);
                return;
            }
        }

        File.SetCreationTimeUtc(path, timestamps.CreationTimeUtc);
        File.SetLastAccessTimeUtc(path, timestamps.LastAccessTimeUtc);
        File.SetLastWriteTimeUtc(path, timestamps.LastWriteTimeUtc);
    }

    public static void WriteAtomicallyPreservingTimestamps(
        string path,
        byte[] content,
        FileTimestamps? capturedTimestamps = null)
    {
        EnsureWritable(path);
        FileTimestamps timestamps = capturedTimestamps ?? Capture(path);
        string directory = Path.GetDirectoryName(path) ?? ".";
        string fileName = Path.GetFileName(path);
        string tempPath = Path.Combine(directory, $".{fileName}.mce-tmp-{Guid.NewGuid():N}");

        try
        {
            using (FileStream fs = new(
                tempPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 65536,
                FileOptions.WriteThrough))
            {
                fs.Write(content, 0, content.Length);
                fs.Flush(flushToDisk: true);
                ApplyToHandle(fs.SafeFileHandle, timestamps);
            }

            try
            {
                File.Replace(tempPath, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Fallback for unusual filesystems / locks where Replace fails on rename
                using FileStream targetStream = new(
                    path,
                    FileMode.Open,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 65536,
                    FileOptions.WriteThrough);
                targetStream.SetLength(0);
                targetStream.Write(content, 0, content.Length);
                targetStream.Flush(flushToDisk: true);
                ApplyToHandle(targetStream.SafeFileHandle, timestamps);
            }

            ApplyToPath(path, timestamps);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort temp cleanup
            }
        }
    }
}
