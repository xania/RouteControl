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
                return info.NumberOfLinks;
            }

            throw MetadataError();
        }

        if (OperatingSystem.IsLinux())
        {
            const int currentDirectory = -100;
            const int noFollow = 0x100;
            const uint linkCount = 0x4;
            if (Statx(currentDirectory, path, noFollow, linkCount, out var info) != 0)
            {
                throw MetadataError();
            }

            if ((info.ReturnedMask & linkCount) == 0)
            {
                throw new IOException("The filesystem did not report a SQLite storage file's hard link count.");
            }

            return info.NumberOfLinks;
        }

        if (OperatingSystem.IsMacOS())
        {
            const uint fileLinkCount = 1;
            const uint noFollow = 1;
            var attributes = new MacAttributeList { BitmapCount = 5, FileAttributes = fileLinkCount };
            if (GetAttrList(path, in attributes, out var info, (nuint)Marshal.SizeOf<MacFileInfo>(), noFollow) != 0)
            {
                throw MetadataError();
            }

            return info.NumberOfLinks;
        }

        throw new PlatformNotSupportedException("SQLite storage hard link validation is unavailable on this platform.");
    }

    private static IOException MetadataError() =>
        new("Could not read SQLite storage file hard link metadata.", new Win32Exception(Marshal.GetLastPInvokeError()));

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
