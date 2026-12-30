using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RouteControl.Storage;

internal static class StorageFileLinkCount
{
    public static uint Read(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            const int fileStandardInfo = 1;
            if (GetFileInformationByHandleEx(handle, fileStandardInfo, out var info,
                    Marshal.SizeOf<WindowsFileInfo>()))
            {
                return RequireExistingLinkCount(info.NumberOfLinks, path);
            }

            throw MetadataError(path);
        }

        if (OperatingSystem.IsLinux())
        {
            const int currentDirectory = -100;
            const int noFollow = 0x100;
            const uint linkCount = 0x4;
            if (Statx(currentDirectory, path, noFollow, linkCount, out var info) != 0)
            {
                throw MetadataError(path);
            }

            if ((info.ReturnedMask & linkCount) == 0)
            {
                throw new IOException("The filesystem did not report a SQLite storage file's hard link count.");
            }

            return RequireExistingLinkCount(info.NumberOfLinks, path);
        }

        if (OperatingSystem.IsMacOS())
        {
            const uint fileLinkCount = 1;
            const uint noFollow = 1;
            var attributes = new MacAttributeList { BitmapCount = 5, FileAttributes = fileLinkCount };
            if (GetAttrList(path, in attributes, out var info, (nuint)Marshal.SizeOf<MacFileInfo>(), noFollow) != 0)
            {
                throw MetadataError(path);
            }

            return RequireExistingLinkCount(info.NumberOfLinks, path);
        }

        throw new PlatformNotSupportedException("SQLite storage hard link validation is unavailable on this platform.");
    }

    private static uint RequireExistingLinkCount(uint count, string path) => count == 0
        ? throw new FileNotFoundException("SQLite storage file disappeared before metadata was read.", path)
        : count;

    private static IOException MetadataError(string path)
    {
        var error = Marshal.GetLastPInvokeError();
        // Windows ERROR_FILE_NOT_FOUND and native ENOENT both use code 2.
        // A journal can disappear between the attribute lookup and metadata read.
        return error == 2
            ? new FileNotFoundException("SQLite storage file disappeared before metadata was read.", path)
            : new IOException("Could not read SQLite storage file hard link metadata.", new Win32Exception(error));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsFileInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    // Linux statx has a fixed 256-byte ABI. Only the returned mask and link count are needed.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxFileInfo
    {
        [FieldOffset(0)] public uint ReturnedMask;
        [FieldOffset(16)] public uint NumberOfLinks;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MacAttributeList
    {
        public ushort BitmapCount;
        public ushort Reserved;
        public uint CommonAttributes;
        public uint VolumeAttributes;
        public uint DirectoryAttributes;
        public uint FileAttributes;
        public uint ForkAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MacFileInfo
    {
        public uint Length;
        public uint NumberOfLinks;
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle file, int infoClass, out WindowsFileInfo info, int size);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out LinuxFileInfo info);

    [DllImport("libSystem.B.dylib", EntryPoint = "getattrlist", SetLastError = true)]
    private static extern int GetAttrList([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        in MacAttributeList attributes, out MacFileInfo info, nuint size, nuint options);
}
