namespace RouteControl.Storage;

internal static class LinuxMountPaths
{
    internal static bool Overlap(string first, string second, IEnumerable<string> mountInfo)
    {
        var mounts = mountInfo.Select(Parse).ToArray();
        var firstLocations = Locations(first, mounts);
        var secondLocations = Locations(second, mounts);
        return firstLocations.Any(left => secondLocations.Any(right => left.Device == right.Device &&
            (SqliteStoragePaths.IsWithin(left.Path, right.Path) ||
             SqliteStoragePaths.IsWithin(right.Path, left.Path))));
    }

    // Mount roots locate paths within a filesystem, including a bind mount
    // whose source is below a protected directory but hides its ancestors.
    private static Location[] Locations(string path, Mount[] mounts)
    {
        var containing = mounts.Where(mount => SqliteStoragePaths.IsWithin(mount.Target, path)).ToArray();
        if (containing.Length == 0)
        {
            throw new IOException("Could not locate a path in Linux mount information.");
        }
        var deepest = containing.Max(mount => mount.Target.Length);
        return containing.Where(mount => mount.Target.Length == deepest)
            .Select(mount => new Location(mount.Device,
                Path.GetFullPath(Path.GetRelativePath(mount.Target, path), mount.Root)))
            .Concat(mounts.Where(mount => SqliteStoragePaths.IsWithin(path, mount.Target))
                .Select(mount => new Location(mount.Device, mount.Root)))
            .ToArray();
    }

    private static Mount Parse(string line)
    {
        var fields = line.Split(' ', 6);
        if (fields.Length != 6)
        {
            throw new IOException("Invalid Linux mount information.");
        }

        return new(fields[2], Decode(fields[3]), Decode(fields[4]));
    }

    private static string Decode(string path) => path.Replace(@"\040", " ", StringComparison.Ordinal)
        .Replace(@"\011", "\t", StringComparison.Ordinal)
        .Replace(@"\012", "\n", StringComparison.Ordinal)
        .Replace(@"\134", "\\", StringComparison.Ordinal);

    private sealed record Mount(string Device, string Root, string Target);
    private sealed record Location(string Device, string Path);
}
