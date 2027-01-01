namespace RouteControl.Storage;

internal static class SqliteStoragePaths
{
    internal static bool IsWithin(string directory, string path)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    public static void RequireSeparate(string profilePath, string marketplacePath)
    {
        RejectDevicePath(profilePath);
        RejectDevicePath(marketplacePath);
        var profileFiles = DatabaseFiles(profilePath).Select(path => path.Normalize());
        var marketplaceFiles = DatabaseFiles(marketplacePath).Select(path => path.Normalize());
        var comparer = StringComparer.OrdinalIgnoreCase;
        if (profileFiles.Intersect(marketplaceFiles, comparer).Any()
            || profileFiles.Intersect(RequiredDirectories(marketplacePath).Select(path => path.Normalize()), comparer).Any()
            || marketplaceFiles.Intersect(RequiredDirectories(profilePath).Select(path => path.Normalize()), comparer).Any()
            || HasPhysicalCollision(profilePath, marketplacePath, ExistingDirectoryIdentity))
        {
            throw new InvalidOperationException(
                "Profile and marketplace storage must use separate SQLite database and sidecar paths that do not overlap required directories.");
        }

        RejectLinks(profilePath);
        RejectLinks(marketplacePath);
        RequireDistinctExistingFiles(profilePath, marketplacePath);
    }

    internal static bool HasPhysicalFileCollision(string profilePath, string marketplacePath, Func<string, string?> identity)
    {
        var profileFiles = DatabaseFiles(profilePath).Select(identity).OfType<string>();
        var marketplaceFiles = DatabaseFiles(marketplacePath).Select(identity).OfType<string>();
        return profileFiles.Intersect(marketplaceFiles, StringComparer.Ordinal).Any();
    }

    public static void RequireDistinctExistingFiles(string profilePath, string marketplacePath) =>
        RequireDistinctExistingFiles(profilePath, marketplacePath, ExistingFileIdentity);

    internal static void RequireDistinctExistingFiles(string profilePath, string marketplacePath, Func<string, string?> identity)
    {
        if (HasPhysicalFileCollision(profilePath, marketplacePath, identity))
        {
            throw new InvalidOperationException("Profile and marketplace storage must use separate physical SQLite files and sidecars.");
        }
    }

    private static string? ExistingFileIdentity(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("Links are forbidden in SQLite storage paths.");
            }
            return (attributes & FileAttributes.Directory) == 0
                ? StorageFileLinkCount.ReadIdentity(path, directory: false) : null;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public static void RejectLinks(string path)
    {
        RejectLinkedFile(path);
        foreach (var sidecar in DatabaseFiles(path).Skip(1))
        {
            RejectLink(sidecar, checkHardLinks: true);
        }
    }

    public static void RejectLinkedFile(string path)
    {
        RejectDevicePath(path);
        RejectLinkedDirectory(new FileInfo(path).DirectoryName!);
        RejectLink(path, checkHardLinks: true);
    }

    public static void RejectLinkedDirectory(string path)
    {
        RejectDevicePath(path);
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
        {
            RejectLink(directory.FullName);
        }
    }

    private static string? ExistingDirectoryIdentity(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("Links are forbidden in SQLite storage paths.");
            }

            return (attributes & FileAttributes.Directory) != 0
                ? StorageFileLinkCount.ReadDirectoryIdentity(path) : null;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static IEnumerable<string> PhysicalPathKeys(string path, Func<string, string?> identity)
    {
        for (var ancestor = new DirectoryInfo(path); ancestor is not null; ancestor = ancestor.Parent)
        {
            var directoryId = identity(ancestor.FullName);
            if (directoryId is not null)
            {
                yield return $"{directoryId}|{Path.GetRelativePath(ancestor.FullName, path).Normalize()}";
            }
        }
    }

    internal static void RejectDescendantMounts(string directory)
    {
        if (OperatingSystem.IsLinux())
        {
            LinuxMountPaths.RejectDescendantMounts(directory, File.ReadLines("/proc/self/mountinfo"));
        }
    }

    internal static bool OverlapsDirectory(string directory, string otherPath) =>
        OverlapsDirectory(directory, otherPath, ExistingDirectoryIdentity) ||
        (OperatingSystem.IsLinux() && LinuxMountPaths.Overlap(directory, otherPath,
            File.ReadLines("/proc/self/mountinfo")));

    internal static bool OverlapsDirectory(string directory, string otherPath, Func<string, string?> identity) =>
        IsWithin(directory, otherPath) || IsWithin(otherPath, directory) ||
        ContainsPhysicalPath(directory, otherPath, identity) ||
        ContainsPhysicalPath(otherPath, directory, identity);

    private static bool ContainsPhysicalPath(string directory, string path, Func<string, string?> identity) =>
        PhysicalPathKeys(directory, identity).Intersect(
            PathAndAncestors(path).SelectMany(ancestor => PhysicalPathKeys(ancestor, identity)),
            StringComparer.OrdinalIgnoreCase).Any();

    private static IEnumerable<string> PathAndAncestors(string path)
    {
        for (var ancestor = new DirectoryInfo(path); ancestor is not null; ancestor = ancestor.Parent)
        {
            yield return ancestor.FullName;
        }
    }

    internal static bool HasPhysicalCollision(string profilePath, string marketplacePath, Func<string, string?> identity)
    {
        var profileFiles = DatabaseFiles(profilePath).SelectMany(path => PhysicalPathKeys(path, identity));
        var marketplaceFiles = DatabaseFiles(marketplacePath).SelectMany(path => PhysicalPathKeys(path, identity));
        var profileDirectories = RequiredDirectories(profilePath).SelectMany(path => PhysicalPathKeys(path, identity));
        var marketplaceDirectories = RequiredDirectories(marketplacePath).SelectMany(path => PhysicalPathKeys(path, identity));
        var comparer = StringComparer.OrdinalIgnoreCase;
        return profileFiles.Intersect(marketplaceFiles, comparer).Any()
            || profileFiles.Intersect(marketplaceDirectories, comparer).Any()
            || marketplaceFiles.Intersect(profileDirectories, comparer).Any();
    }

    private static void RejectDevicePath(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var windowsPath = path.Replace('/', '\\');
        if (windowsPath.StartsWith(@"\\?\", StringComparison.Ordinal)
            || windowsPath.StartsWith(@"\\.\", StringComparison.Ordinal)
            || windowsPath.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            throw new IOException("Windows device paths are forbidden in SQLite storage paths.");
        }
    }

    internal static string[] DatabaseFiles(string path) =>
        [path, path + "-journal", path + "-wal", path + "-shm"];

    private static IEnumerable<string> RequiredDirectories(string path)
    {
        for (var directory = new FileInfo(path).Directory; directory is not null; directory = directory.Parent)
        {
            yield return directory.FullName;
        }
    }

    private static void RejectLink(string candidate, bool checkHardLinks = false)
    {
        try
        {
            var attributes = File.GetAttributes(candidate);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("Links are forbidden in SQLite storage paths.");
            }

            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            if (checkHardLinks == isDirectory)
            {
                throw new IOException(checkHardLinks
                    ? "SQLite storage file path must not be a directory."
                    : "SQLite storage ancestor must be a directory.");
            }

            if (checkHardLinks
                && StorageFileLinkCount.Read(candidate) != 1)
            {
                throw new IOException("SQLite storage files must have exactly one hard link.");
            }
        }
        catch (FileNotFoundException)
        {
            // A new database or its sidecars may not exist yet.
        }
        catch (DirectoryNotFoundException)
        {
            // A new storage directory may not exist yet.
        }
    }
}
