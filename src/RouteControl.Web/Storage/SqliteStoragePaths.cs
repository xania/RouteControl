namespace RouteControl.Storage;

internal static class SqliteStoragePaths
{
    public static void RequireSeparate(string profilePath, string marketplacePath)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (DatabaseFiles(profilePath).Intersect(DatabaseFiles(marketplacePath), comparer).Any())
        {
            throw new InvalidOperationException(
                "Profile and marketplace storage must use separate SQLite database and sidecar paths.");
        }
    }

    public static void RejectLinks(string path)
    {
        for (var directory = new FileInfo(path).Directory; directory is not null; directory = directory.Parent)
        {
            RejectLink(directory.FullName);
        }

        foreach (var file in DatabaseFiles(path))
        {
            RejectLink(file);
        }
    }

    private static string[] DatabaseFiles(string path) =>
        [path, path + "-journal", path + "-wal", path + "-shm"];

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
