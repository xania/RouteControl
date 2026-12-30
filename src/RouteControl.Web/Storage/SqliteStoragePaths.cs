namespace RouteControl.Storage;

internal static class SqliteStoragePaths
{
    public static void RequireSeparate(string profilePath, string marketplacePath)
    {
        var profileFiles = DatabaseFiles(profilePath).Select(path => path.Normalize());
        var marketplaceFiles = DatabaseFiles(marketplacePath).Select(path => path.Normalize());
        var comparer = StringComparer.OrdinalIgnoreCase;
        if (profileFiles.Intersect(marketplaceFiles, comparer).Any()
            || profileFiles.Intersect(RequiredDirectories(marketplacePath).Select(path => path.Normalize()), comparer).Any()
            || marketplaceFiles.Intersect(RequiredDirectories(profilePath).Select(path => path.Normalize()), comparer).Any())
        {
            throw new InvalidOperationException(
                "Profile and marketplace storage must use separate SQLite database and sidecar paths that do not overlap required directories.");
        }
    }

    public static void RejectLinks(string path)
    {
        foreach (var directory in RequiredDirectories(path))
        {
            RejectLink(directory);
        }

        foreach (var file in DatabaseFiles(path))
        {
            RejectLink(file, checkHardLinks: true);
        }
    }

    private static string[] DatabaseFiles(string path) =>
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

            if (checkHardLinks && (attributes & FileAttributes.Directory) == 0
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
