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

            if (info.Length < Marshal.SizeOf<MacFileInfo>())
            {
                throw new IOException("The filesystem did not report a SQLite storage file hard link count.");
            }

            return RequireExistingLinkCount(info.NumberOfLinks, path);
        }

        throw new PlatformNotSupportedException("SQLite storage hard link validation is unavailable on this platform.");
    }

    // Directory identity plus relative suffix detects mount/volume aliases
    // even when textual paths differ and a file has only one hard link.
    public static string ReadDirectoryIdentity(string path) => ReadIdentity(path, directory: true);

    public static string ReadIdentity(string path, bool directory)
    {
        if (OperatingSystem.IsWindows())
        {
            const uint readAttributes = 0x80;
            const uint shareAll = 7;
            const uint openExisting = 3;
            const uint directoryAndNoFollow = 0x02200000;
            using var handle = CreateFile(path, readAttributes, shareAll, IntPtr.Zero,
                openExisting, directoryAndNoFollow, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                throw MetadataError(path);
            }

            const int fileIdInfo = 18;
            if (!GetDirectoryFileId(handle, fileIdInfo, out var identity,
                    Marshal.SizeOf<WindowsDirectoryInfo>()))
            {
                throw MetadataError(path);
            }

            return $"{identity.Volume:x16}:{identity.FileLow:x16}:{identity.FileHigh:x16}";
        }

        if (OperatingSystem.IsLinux())
        {
            const int currentDirectory = -100;
            const int noFollow = 0x100;
            const uint inode = 0x100;
            const uint type = 0x1;
            if (Statx(currentDirectory, path, noFollow, inode | type, out var info) != 0)
            {
                throw MetadataError(path);
            }

            if ((info.ReturnedMask & (inode | type)) != (inode | type)
                || (info.Mode & 0xf000) != (directory ? 0x4000 : 0x8000))
            {
                throw new IOException("The filesystem did not report the required storage object identity.");
            }

            return $"{info.DeviceMajor:x8}:{info.DeviceMinor:x8}:{info.Inode:x16}";
        }

        if (OperatingSystem.IsMacOS())
        {
            const uint filesystemId = 0x4;
            const uint fileId = 0x02000000;
            const uint returnedAttributes = 0x80000000;
            const uint noFollowAndRealDevice = 0x201;
            var attributes = new MacAttributeList
            {
                BitmapCount = 5,
                CommonAttributes = filesystemId | fileId | returnedAttributes
            };
            if (GetDirectoryAttrList(path, in attributes, out var info,
                    (nuint)Marshal.SizeOf<MacDirectoryInfo>(), noFollowAndRealDevice) != 0)
            {
                throw MetadataError(path);
            }

            if ((info.ReturnedCommon & (filesystemId | fileId)) != (filesystemId | fileId)
                || info.Length < Marshal.SizeOf<MacDirectoryInfo>())
            {
                throw new IOException("The filesystem did not report the required storage object identity.");
            }

            return $"{info.FileSystemLow:x8}:{info.FileSystemHigh:x8}:{info.FileId:x16}";
        }

        throw new PlatformNotSupportedException("SQLite directory identity validation is unavailable on this platform.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsDirectoryInfo
    {
        public ulong Volume;
        public ulong FileLow;
        public ulong FileHigh;
    }

    // getattrlist returns attributes aligned to four bytes, including file ID.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct MacDirectoryInfo
    {
        [FieldOffset(0)] public uint Length;
        [FieldOffset(4)] public uint ReturnedCommon;
        [FieldOffset(24)] public uint FileSystemLow;
        [FieldOffset(28)] public uint FileSystemHigh;
        [FieldOffset(32)] public ulong FileId;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDirectoryFileId(SafeFileHandle handle, int infoClass, out WindowsDirectoryInfo info, int size);

    [DllImport("libSystem.B.dylib", EntryPoint = "getattrlist", SetLastError = true)]
    private static extern int GetDirectoryAttrList([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        in MacAttributeList attributes, out MacDirectoryInfo info, nuint size, uint options);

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
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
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
