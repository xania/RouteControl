using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ServiceHub.Forms;
using ServiceHub.Storage;

namespace ServiceHub.Demo;

internal sealed record DemoGeneration(string DirectoryPath, string RootPath)
{
    public string Central => Path.Combine(DirectoryPath, "routecontrol.db");
    public string Marketplace => Path.Combine(DirectoryPath, "marketplace");
    public string Forms => FormsModule.DatabasePath(Path.Combine(DirectoryPath, "forms"));
    public string Workspaces => Path.Combine(DirectoryPath, "workspaces");
    public string Manifest => Path.Combine(DirectoryPath, "ready.json");

    public ImmutableArray<SeedWorkspace> ReadReady()
    {
        SqliteStoragePaths.RejectDescendantMounts(RootPath);
        SqliteStoragePaths.RejectLinks(Manifest);
        var bytes = File.ReadAllBytes(Manifest);
        var manifest = JsonSerializer.Deserialize<DemoManifest>(bytes, new JsonSerializerOptions
        {
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false
        }) ?? throw new InvalidDataException("Invalid demo generation manifest.");
        var seeds = manifest.Seeds;
        if (manifest.Version != 1 || manifest.GenerationId == Guid.Empty || seeds.IsDefaultOrEmpty || seeds.Length < 2 ||
            seeds.Any(seed => seed is null || !DemoSnapshot.ValidKey(seed.Key) ||
                seed.WorkspaceId == Guid.Empty || seed.AdministratorId == Guid.Empty) ||
            seeds.Select(seed => seed.Key).Distinct(StringComparer.Ordinal).Count() != seeds.Length ||
            seeds.Select(seed => seed.WorkspaceId).Distinct().Count() != seeds.Length)
        {
            throw new InvalidDataException("Invalid demo generation manifest.");
        }

        var market = SqliteFreightOffers.DatabasePath(Marketplace);
        SqliteStoragePaths.RequireSeparate(Central, market);
        RequireSchema(market, SqliteFreightOffers.SchemaVersion);
        var binding = DemoStoreBinding.FromManifest(manifest, bytes);
        binding.Require(Central, "central");
        SqliteUsers.RequireFixtureRegistry(Central, seeds.Select(seed =>
            new SeedMembership(new(seed.AdministratorId), new(seed.WorkspaceId), "administrator")));
        binding.Require(market, "marketplace");
        binding.Require(Forms, "forms");
        FormsModule.RequireSchema(Forms);
        var storage = new SqliteWorkspaceStorage(Workspaces, Central, market);
        foreach (var seed in seeds)
        {
            binding.Require(storage.DatabasePath(new(seed.WorkspaceId)), DemoStoreBinding.Workspace(seed.WorkspaceId));
            if (storage.ReadFixtureNote(new(seed.WorkspaceId)) is null)
            {
                throw new InvalidDataException("A required workspace fixture is missing.");
            }
        }
        return seeds;
    }

    private static void RequireSchema(string path, long version)
    {
        using var database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        database.Open();
        using var command = database.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        if (!Equals(command.ExecuteScalar(), version))
        {
            throw new InvalidDataException("A demo database has an unexpected schema version.");
        }
    }
}

internal sealed class DemoRoot
{
    internal const string DirectoryName = "routecontrol-demo-data";
    internal const string MarkerName = ".disposable";
    internal const string MarkerContents = "RouteControl disposable demo data v1";
    private readonly string path;

    private DemoRoot(string mode, string path)
    {
        Mode = mode;
        this.path = path;
    }

    public string Mode { get; }
    public DemoGeneration Published => new(Path.Combine(path, "generation"), path);

    public static void RequireMode(string mode)
    {
        if (mode is not ("Development" or "Test" or "Demo"))
        {
            throw new InvalidOperationException("Demo commands require Development, Test or Demo mode.");
        }
    }

    public static DemoRoot Open(string mode, string path, string publicRoot, params string[] ordinaryStoragePaths)
    {
        RequireMode(mode);
        if (!Path.IsPathFullyQualified(path) ||
            !string.Equals(Path.GetFullPath(path), path, StringComparison.Ordinal) ||
            Path.GetFileName(path) != DirectoryName ||
            (OperatingSystem.IsWindows() && path.StartsWith(@"\\", StringComparison.Ordinal)))
        {
            throw new IOException("Specify the absolute canonical path to a dedicated demo data directory.");
        }

        var root = new DemoRoot(mode, path);
        root.RequireSeparateFromApplicationStorage(publicRoot, ordinaryStoragePaths);
        var marker = Path.Combine(path, MarkerName);
        SqliteStoragePaths.RejectLinks(marker);
        for (var ancestor = new DirectoryInfo(path).Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            if (ancestor.Name.Equals(DirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("Demo roots cannot be nested.");
            }
        }
        if (File.ReadAllText(marker).TrimEnd('\r', '\n') != MarkerContents)
        {
            throw new IOException("A dedicated disposable demo root marker is required.");
        }
        return root;
    }

    public void RequireSeparateFromApplicationStorage(string publicRoot, IEnumerable<string> ordinaryStoragePaths)
    {
        SqliteStoragePaths.RejectLinkedDirectory(path);
        SqliteStoragePaths.RejectDescendantMounts(path);
        SqliteStoragePaths.RejectLinkedDirectory(publicRoot);
        if (SqliteStoragePaths.OverlapsDirectory(path, publicRoot) ||
            ordinaryStoragePaths.Any(storagePath => SqliteStoragePaths.OverlapsDirectory(path, storagePath)))
        {
            throw new IOException("Demo storage must be separate from public files and ordinary application storage.");
        }
    }

    public void RequireEmpty()
    {
        SqliteStoragePaths.RejectDescendantMounts(path);
        if (Directory.EnumerateFileSystemEntries(path).Any(entry => Path.GetFileName(entry) != MarkerName))
        {
            throw new IOException("Build requires a fresh marked demo root.");
        }
    }

    public DemoGeneration CreateStage()
    {
        SqliteStoragePaths.RejectDescendantMounts(path);
        var stage = new DemoGeneration(Path.Combine(path, "staging-" + Guid.NewGuid().ToString("N")), path);
        SqliteStoragePaths.RejectLinks(stage.Central);
        Directory.CreateDirectory(stage.DirectoryPath);
        return stage;
    }
}
