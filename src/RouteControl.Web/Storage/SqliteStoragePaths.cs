namespace RouteControl.Storage;

internal static class SqliteStoragePaths
{
    public static void RequireSeparate(string profilePath, string marketplacePath)
    {
        var profileFiles = DatabaseFiles(profilePath);
        var marketplaceFiles = DatabaseFiles(marketplacePath);
        var comparer = StringComparer.OrdinalIgnoreCase;
        if (profileFiles.Intersect(marketplaceFiles, comparer).Any()
            || profileFiles.Intersect(RequiredDirectories(marketplacePath), comparer).Any()
            || marketplaceFiles.Intersect(RequiredDirectories(profilePath), comparer).Any())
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
            RejectLink(file);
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

    private static void RejectLink(string candidate)
    {
        try
        {
            if ((File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("Links are forbidden in SQLite storage paths.");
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
