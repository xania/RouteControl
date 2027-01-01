using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ServiceHub.Authentication;
using ServiceHub.Domain;
using ServiceHub.Storage;
using ServiceHub.Web;
using Xunit;

namespace ServiceHub.Tests;

public sealed class FreightMarketplaceTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("servicehub-marketplace-");
    private static DateTimeOffset Pickup => new(2030, 5, 10, 10, 0, 0, TimeSpan.FromHours(2));

    [Fact]
    public void GlobalCatalogueRoundTripsBothDeliveryFormsAcrossReopening()
    {
        var marketplace = OpenMarketplace();
        var firstPublisher = new UserId(Guid.NewGuid());
        var secondPublisher = new UserId(Guid.NewGuid());
        var draft = Draft();
        var first = marketplace.Publish(firstPublisher, draft);
        var deadlineDraft = draft with { Delivery = new FreightDelivery(null, draft.Delivery.EndsAt) };
        var second = OpenMarketplace().Publish(secondPublisher, deadlineDraft);

        Assert.NotEqual(first.Id, second.Id);
        var catalogue = OpenMarketplace().List();
        Assert.Equal(2, catalogue.Count);
        var storedFirst = Assert.Single(catalogue, offer => offer.Id == first.Id);
        var storedSecond = Assert.Single(catalogue, offer => offer.Id == second.Id);
        Assert.Equal(firstPublisher, storedFirst.Owner);
        Assert.Equal(secondPublisher, storedSecond.Owner);
        Assert.Equal(draft, storedFirst.Details);
        Assert.Equal(deadlineDraft, storedSecond.Details);
        Assert.True(draft.Pickup.StartsAt.EqualsExact(storedFirst.Details.Pickup.StartsAt));
    }

    [Fact]
    public void EqualBoundaryInstantsAreAcceptedAcrossOffsets()
    {
        var utc = Pickup.ToUniversalTime();
        var draft = Draft() with
        {
            Pickup = new FreightTimeWindow(Pickup, utc),
            Delivery = new FreightDelivery(Pickup, utc)
        };
        var marketplace = OpenMarketplace();
        marketplace.Publish(new UserId(Guid.NewGuid()), draft);
        marketplace.Publish(new UserId(Guid.NewGuid()), draft with { Delivery = new FreightDelivery(null, utc) });
        Assert.Equal(2, marketplace.List().Count);
    }

    [Fact]
    public void InvalidOffersDoNotReachTheCatalogue()
    {
        var marketplace = OpenMarketplace();
        var publisher = new UserId(Guid.NewGuid());
        var draft = Draft();
        var earlier = Pickup.ToOffset(TimeSpan.FromHours(4)).AddTicks(-1);
        FreightOfferDraft[] invalid =
        [
            draft with { PickupCoordinates = null },
            draft with { Origin = null! },
            draft with { Destination = " " },
            draft with { Destination = "\uD800" },
            draft with { Pickup = null! },
            draft with { Pickup = new FreightTimeWindow(Pickup, earlier) },
            draft with { Delivery = null! },
            draft with { Delivery = new FreightDelivery(draft.Delivery.EndsAt, Pickup) },
            draft with { Delivery = new FreightDelivery(earlier, earlier) },
            draft with { Delivery = new FreightDelivery(null, earlier) },
            draft with { Compensation = draft.Compensation with { Amount = -0.01m } },
            draft with { Compensation = draft.Compensation with { Currency = "12x" } },
            draft with { Requirements = draft.Requirements with { VehicleRequirements = "" } }
        ];

        foreach (var offer in invalid)
        {
            Assert.Throws<ArgumentException>(() => marketplace.Publish(publisher, offer));
        }

        Assert.Throws<ArgumentException>(() => marketplace.Publish(default, draft));
        Assert.Empty(OpenMarketplace().List());
    }

    [Fact]
    public void RejectsAnExistingNonMarketplaceDatabase()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory.FullName, "marketplace.db"),
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE workspace_identity (id TEXT PRIMARY KEY)";
        command.ExecuteNonQuery();

        Assert.Throws<InvalidOperationException>(() => OpenMarketplace());

        command.CommandText = "SELECT name FROM sqlite_schema WHERE type = 'table'";
        Assert.Equal("workspace_identity", command.ExecuteScalar());
    }

    [Theory]
    [InlineData("marketplace.db", "marketplace.db")]
    [InlineData("marketplace.db-journal", "marketplace.db-journal")]
    [InlineData("marketplace.db-wal", "marketplace.db-wal")]
    [InlineData("marketplace.db-shm", "marketplace.db-shm")]
    [InlineData("marketplace.db", "MARKETPLACE.DB")]
    [InlineData("marketplace.db-journal", "MARKETPLACE.DB-JOURNAL")]
    [InlineData("marketplace.db-wal", "MARKETPLACE.DB-WAL")]
    [InlineData("marketplace.db-shm", "MARKETPLACE.DB-SHM")]
    public async Task StartupRejectsStorageCollisionsWithoutChangingExistingFiles(
        string conflictingFile, string configuredFile)
    {
        var identity = new ExternalIdentity("https://example.test", "synthetic-publisher");
        var profile = new ExternalProfile("Synthetic Publisher", "publisher@example.test");
        UserId publisher;
        FreightOffer offer;
        await using (var app = ServiceHubApplication.Build(CreateBuilder("profiles.db")))
        {
            publisher = app.Services.GetRequiredService<IExternalSignIns>().GetOrCreate(identity, profile);
            offer = app.Services.GetRequiredService<FreightMarketplace>().Publish(publisher, Draft());
        }

        var profilePath = Path.Combine(directory.FullName, "profiles.db");
        var marketplacePath = Path.Combine(directory.FullName, "market", "marketplace.db");
        var conflictingPath = Path.Combine(directory.FullName, "market", conflictingFile);
        var profileBytes = File.ReadAllBytes(profilePath);
        var marketplaceBytes = File.ReadAllBytes(marketplacePath);
        var savedMarketplacePath = marketplacePath + ".saved";
        if (conflictingPath == marketplacePath)
        {
            File.Move(marketplacePath, savedMarketplacePath);
        }
        File.Move(profilePath, conflictingPath);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ServiceHubApplication.Build(CreateBuilder($"market/../market/{configuredFile}")));
        Assert.Contains("separate SQLite database and sidecar paths", exception.Message);
        Assert.Equal(profileBytes, File.ReadAllBytes(conflictingPath));
        var preservedMarketplacePath = conflictingPath == marketplacePath ? savedMarketplacePath : marketplacePath;
        Assert.Equal(marketplaceBytes, File.ReadAllBytes(preservedMarketplacePath));
        Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(marketplacePath)!).Length);

        File.Move(conflictingPath, profilePath);
        if (File.Exists(savedMarketplacePath))
        {
            File.Move(savedMarketplacePath, marketplacePath);
        }
        Assert.Equal(marketplaceBytes, File.ReadAllBytes(marketplacePath));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(marketplacePath)!));

        await using var reopened = ServiceHubApplication.Build(CreateBuilder("profiles.db"));
        Assert.Equal(new UserProfile(publisher, profile.DisplayName, profile.Email),
            reopened.Services.GetRequiredService<IUserProfiles>().Find(publisher));
        var storedOffer = Assert.Single(reopened.Services.GetRequiredService<FreightMarketplace>().List());
        Assert.Equal(offer.Id, storedOffer.Id);
        Assert.Equal(publisher, storedOffer.Owner);
        Assert.Equal(offer.Details, storedOffer.Details);
    }

    [Theory]
    [InlineData("profiles.db", "profiles.db/market")]
    [InlineData("profiles.db", "profiles.db-journal/market")]
    [InlineData("profiles.db", "PROFILES.DB-WAL/market")]
    [InlineData("profiles.db", "profiles.db-shm")]
    [InlineData("market/marketplace.db/profiles.db", "market")]
    [InlineData("market/marketplace.db-journal/nested/profiles.db", "market")]
    [InlineData("market/MARKETPLACE.DB-WAL/nested/profiles.db", "market")]
    [InlineData("market/marketplace.db-shm/profiles.db", "market")]
    public async Task StartupRejectsFilesOverlappingRequiredDirectoriesWithoutChangingExistingFiles(
        string conflictingProfilePath, string conflictingMarketplaceDirectory)
    {
        var identity = new ExternalIdentity("https://example.test", "synthetic-publisher");
        var profile = new ExternalProfile("Synthetic Publisher", "publisher@example.test");
        UserId publisher;
        FreightOffer offer;
        await using (var app = ServiceHubApplication.Build(CreateBuilder("profiles.db")))
        {
            publisher = app.Services.GetRequiredService<IExternalSignIns>().GetOrCreate(identity, profile);
            offer = app.Services.GetRequiredService<FreightMarketplace>().Publish(publisher, Draft());
        }

        var profilePath = Path.Combine(directory.FullName, "profiles.db");
        var marketplacePath = Path.Combine(directory.FullName, "market", "marketplace.db");
        var profileBytes = File.ReadAllBytes(profilePath);
        var marketplaceBytes = File.ReadAllBytes(marketplacePath);
        var entries = Directory.GetFileSystemEntries(directory.FullName, "*", SearchOption.AllDirectories).Order().ToArray();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ServiceHubApplication.Build(CreateBuilder(conflictingProfilePath, conflictingMarketplaceDirectory)));
        Assert.Contains("do not overlap required directories", exception.Message);
        Assert.Equal(entries, Directory.GetFileSystemEntries(directory.FullName, "*", SearchOption.AllDirectories).Order().ToArray());
        Assert.Equal(profileBytes, File.ReadAllBytes(profilePath));
        Assert.Equal(marketplaceBytes, File.ReadAllBytes(marketplacePath));

        await using var reopened = ServiceHubApplication.Build(CreateBuilder("profiles.db"));
        Assert.Equal(new UserProfile(publisher, profile.DisplayName, profile.Email),
            reopened.Services.GetRequiredService<IUserProfiles>().Find(publisher));
        var storedOffer = Assert.Single(reopened.Services.GetRequiredService<FreightMarketplace>().List());
        Assert.Equal(offer.Id, storedOffer.Id);
        Assert.Equal(publisher, storedOffer.Owner);
        Assert.Equal(offer.Details, storedOffer.Details);
    }

    [Theory]
    [InlineData("caf\u00e9/marketplace.db", "cafe\u0301", false)]
    [InlineData("caf\u00e9/marketplace.db-journal", "cafe\u0301", false)]
    [InlineData("cafe\u0301/marketplace.db-wal", "caf\u00e9", false)]
    [InlineData("cafe\u0301/marketplace.db-shm/nested/profiles.db", "caf\u00e9", false)]
    public Task StartupRejectsFilesystemAliasesWithoutChangingEitherStore(
        string alias, string marketplaceDirectory, bool hardLink) =>
        AssertFilesystemAliasesRejected(alias, marketplaceDirectory, hardLink);

    [Theory]
    [Trait("FilesystemCapability", "HardLink")]
    [InlineData("market/marketplace.db", "market", true)]
    [InlineData("market/marketplace.db-journal", "market", true)]
    [InlineData("market/marketplace.db-wal", "market", true)]
    [InlineData("market/marketplace.db-shm", "market", true)]
    [InlineData("profiles.db-journal", "market", true)]
    public Task StartupRejectsHardLinkAliasesWithoutChangingEitherStore(
        string alias, string marketplaceDirectory, bool hardLink) =>
        AssertFilesystemAliasesRejected(alias, marketplaceDirectory, hardLink);

    private async Task AssertFilesystemAliasesRejected(
        string alias, string marketplaceDirectory, bool hardLink)
    {
        var identity = new ExternalIdentity("https://example.test", "synthetic-publisher");
        var profile = new ExternalProfile("Synthetic Publisher", "publisher@example.test");
        UserId publisher;
        FreightOffer offer;
        await using (var app = ServiceHubApplication.Build(CreateBuilder("profiles.db")))
        {
            publisher = app.Services.GetRequiredService<IExternalSignIns>().GetOrCreate(identity, profile);
            offer = app.Services.GetRequiredService<FreightMarketplace>().Publish(publisher, Draft());
        }

        var profilePath = Path.Combine(directory.FullName, "profiles.db");
        var marketplacePath = Path.Combine(directory.FullName, "market", "marketplace.db");
        var aliasPath = Path.GetFullPath(Path.Combine(directory.FullName, alias));
        var profileBytes = File.ReadAllBytes(profilePath);
        var marketplaceBytes = File.ReadAllBytes(marketplacePath);
        var savedMarketplacePath = marketplacePath + ".saved";
        if (aliasPath == marketplacePath)
        {
            File.Move(marketplacePath, savedMarketplacePath);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(aliasPath)!);
        if (hardLink)
        {
            var target = alias == "profiles.db-journal" ? marketplacePath : profilePath;
            var created = OperatingSystem.IsWindows()
                ? CreateHardLink(aliasPath, target, IntPtr.Zero)
                : Link(target, aliasPath) == 0;
            Assert.True(created, $"Hard-link fixture creation failed with error {Marshal.GetLastPInvokeError()}.");
        }
        else
        {
            File.Copy(profilePath, aliasPath);
        }

        var aliasBytes = File.ReadAllBytes(aliasPath);
        var preservedMarketplacePath = aliasPath == marketplacePath ? savedMarketplacePath : marketplacePath;
        var entries = Directory.GetFileSystemEntries(directory.FullName, "*", SearchOption.AllDirectories).Order().ToArray();
        if (hardLink)
        {
            var exception = Assert.Throws<IOException>(() =>
                ServiceHubApplication.Build(CreateBuilder("profiles.db", marketplaceDirectory)));
            Assert.Contains("exactly one hard link", exception.Message);
        }
        else
        {
            var exception = Assert.Throws<InvalidOperationException>(() =>
                ServiceHubApplication.Build(CreateBuilder(alias, marketplaceDirectory)));
            Assert.Contains("separate SQLite database and sidecar paths", exception.Message);
        }

        Assert.Equal(entries, Directory.GetFileSystemEntries(directory.FullName, "*", SearchOption.AllDirectories).Order().ToArray());
        Assert.Equal(aliasBytes, File.ReadAllBytes(aliasPath));
        Assert.Equal(profileBytes, File.ReadAllBytes(profilePath));
        Assert.Equal(marketplaceBytes, File.ReadAllBytes(preservedMarketplacePath));

        File.Delete(aliasPath);
        if (aliasPath == marketplacePath)
        {
            File.Move(savedMarketplacePath, marketplacePath);
        }

        await using var reopened = ServiceHubApplication.Build(CreateBuilder("profiles.db"));
        Assert.Equal(new UserProfile(publisher, profile.DisplayName, profile.Email),
            reopened.Services.GetRequiredService<IUserProfiles>().Find(publisher));
        var storedOffer = Assert.Single(reopened.Services.GetRequiredService<FreightMarketplace>().List());
        Assert.Equal(offer.Id, storedOffer.Id);
        Assert.Equal(publisher, storedOffer.Owner);
        Assert.Equal(offer.Details, storedOffer.Details);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupRejectsWindowsDevicePathsBeforeEitherStoreChanges(bool marketplaceAlias)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var identity = new ExternalIdentity("https://example.test", "synthetic-device-path");
        var profile = new ExternalProfile("Synthetic Publisher", "publisher@example.test");
        UserId publisher;
        FreightOffer offer;
        await using (var app = ServiceHubApplication.Build(CreateBuilder("profiles.db")))
        {
            publisher = app.Services.GetRequiredService<IExternalSignIns>().GetOrCreate(identity, profile);
            offer = app.Services.GetRequiredService<FreightMarketplace>().Publish(publisher, Draft());
        }

        var profilePath = Path.Combine(directory.FullName, "profiles.db");
        var marketplaceDirectory = Path.Combine(directory.FullName, "market");
        var marketplacePath = Path.Combine(marketplaceDirectory, "marketplace.db");
        var profileBytes = File.ReadAllBytes(profilePath);
        var marketplaceBytes = File.ReadAllBytes(marketplacePath);
        var entries = Directory.GetFileSystemEntries(directory.FullName, "*", SearchOption.AllDirectories).Order().ToArray();
        var aliasProfile = marketplaceAlias ? profilePath : @"\\?\" + marketplacePath + "-journal";
        var aliasMarketplace = marketplaceAlias ? @"\\?\" + marketplaceDirectory : marketplaceDirectory;

        var error = Assert.Throws<IOException>(() =>
            ServiceHubApplication.Build(CreateBuilder(aliasProfile, aliasMarketplace)));
        Assert.Contains("Windows device paths", error.Message);
        Assert.Equal(entries, Directory.GetFileSystemEntries(directory.FullName, "*", SearchOption.AllDirectories).Order().ToArray());
        Assert.Equal(profileBytes, File.ReadAllBytes(profilePath));
        Assert.Equal(marketplaceBytes, File.ReadAllBytes(marketplacePath));
        await using var reopened = ServiceHubApplication.Build(CreateBuilder("profiles.db"));
        Assert.Equal(new UserProfile(publisher, profile.DisplayName, profile.Email),
            reopened.Services.GetRequiredService<IUserProfiles>().Find(publisher));
        var storedOffer = Assert.Single(reopened.Services.GetRequiredService<FreightMarketplace>().List());
        Assert.Equal(offer.Id, storedOffer.Id);
        Assert.Equal(offer.Details, storedOffer.Details);
    }

    [Fact]
    public async Task ConcurrentPublicationAndListingTolerateDisappearingJournals()
    {
        var marketplace = OpenMarketplace();
        var publishers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            var publisher = new UserId(Guid.NewGuid());
            return Enumerable.Range(0, 12).Select(_ => marketplace.Publish(publisher, Draft()).Id).ToArray();
        })).ToArray();
        var readers = Enumerable.Range(0, 4).Select(readerIndex => Task.Run(() =>
        {
            for (var index = 0; index < 24; index++)
            {
                _ = marketplace.List();
            }
        })).ToArray();
        var published = await Task.WhenAll(publishers);
        await Task.WhenAll(readers);
        var expected = published.SelectMany(ids => ids).OrderBy(id => id.Value).ToArray();
        Assert.Equal(expected, marketplace.List().Select(offer => offer.Id).OrderBy(id => id.Value).ToArray());
    }

    [Fact]
    public void PhysicalDirectoryAliasesDetectSidecarAndAncestorCollisions()
    {
        var profiles = Path.Combine(directory.FullName, "profiles");
        var market = Path.Combine(directory.FullName, "market");
        Directory.CreateDirectory(profiles);
        Directory.CreateDirectory(market);
        var profileFile = Path.Combine(profiles, "marketplace.db-journal");
        var marketplaceFile = Path.Combine(market, "marketplace.db");
        var profileBytes = new byte[] { 1, 2, 3 };
        var marketplaceBytes = new byte[] { 4, 5, 6 };
        File.WriteAllBytes(profileFile, profileBytes);
        File.WriteAllBytes(marketplaceFile, marketplaceBytes);

        // Deterministic simulation of bind mounts exposing the same directory.
        // No privileged mount operation is performed and no real databases touched.
        string? SamePhysicalDirectory(string path) =>
            path == profiles || path == market ? "synthetic-device:synthetic-directory" : null;
        Assert.True(SqliteStoragePaths.HasPhysicalCollision(profileFile, marketplaceFile, SamePhysicalDirectory));
        Assert.True(SqliteStoragePaths.HasPhysicalCollision(marketplaceFile, profileFile, SamePhysicalDirectory));
        Assert.True(SqliteStoragePaths.HasPhysicalCollision(
            Path.Combine(profiles, "marketplace.db-wal", "nested", "profiles.db"),
            marketplaceFile, SamePhysicalDirectory));
        Assert.False(SqliteStoragePaths.HasPhysicalCollision(
            Path.Combine(profiles, "users.db"), marketplaceFile, SamePhysicalDirectory));
        Assert.Equal(profileBytes, File.ReadAllBytes(profileFile));
        Assert.Equal(marketplaceBytes, File.ReadAllBytes(marketplaceFile));
    }

    [Fact]
    public void RealDirectoryIdentitiesAreStableAndDistinct()
    {
        var first = Directory.CreateDirectory(Path.Combine(directory.FullName, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(directory.FullName, "second")).FullName;
        var identity = StorageFileLinkCount.ReadDirectoryIdentity(first);
        Assert.Equal(identity, StorageFileLinkCount.ReadDirectoryIdentity(first));
        Assert.NotEqual(identity, StorageFileLinkCount.ReadDirectoryIdentity(second));
    }


    [Fact]
    public void SingleFileMountAliasIsRejectedWithoutChangingEitherStore()
    {
        var profileDirectory = Directory.CreateDirectory(Path.Combine(directory.FullName, "profiles")).FullName;
        var marketDirectory = Directory.CreateDirectory(Path.Combine(directory.FullName, "market")).FullName;
        var profilePath = Path.Combine(profileDirectory, "profiles.db");
        var marketPath = Path.Combine(marketDirectory, "marketplace.db");
        var aliasPath = marketPath + "-journal";
        var profileBytes = new byte[] { 1, 2, 3 };
        var marketBytes = new byte[] { 4, 5, 6 };
        File.WriteAllBytes(profilePath, profileBytes);
        File.WriteAllBytes(marketPath, marketBytes);
        File.WriteAllBytes(aliasPath, profileBytes);
        Assert.NotEqual(StorageFileLinkCount.ReadDirectoryIdentity(profileDirectory),
            StorageFileLinkCount.ReadDirectoryIdentity(marketDirectory));
        Assert.NotEqual(StorageFileLinkCount.ReadIdentity(profilePath, directory: false),
            StorageFileLinkCount.ReadIdentity(marketPath, directory: false));

        string? FileMountAlias(string path) => path == profilePath || path == aliasPath
            ? "synthetic-device:shared-file" : path == marketPath ? "synthetic-device:market-file" : null;
        var exception = Assert.Throws<InvalidOperationException>(() =>
            SqliteStoragePaths.RequireDistinctExistingFiles(profilePath, marketPath, FileMountAlias));
        Assert.Contains("separate physical SQLite files", exception.Message);
        Assert.Equal(profileBytes, File.ReadAllBytes(profilePath));
        Assert.Equal(marketBytes, File.ReadAllBytes(marketPath));
        Assert.Equal(profileBytes, File.ReadAllBytes(aliasPath));
    }


    [Theory]
    [InlineData("profiles.db", "market", "market/marketplace.db", true)]
    [InlineData("profiles.db", "market/nested", "market", false)]
    [InlineData("profiles.db", "market", "profiles.db", true)]
    [InlineData("profiles/nested/profiles.db", "market", "profiles", false)]
    public void InvalidStoragePathTypesAreRejectedBeforeEitherStoreInitializes(
        string profilePath, string marketplaceDirectory, string invalidPath, bool directoryAtFile)
    {
        var invalid = Path.Combine(directory.FullName, invalidPath);
        Directory.CreateDirectory(Path.GetDirectoryName(invalid)!);
        var contents = new byte[] { 7, 8, 9 };
        if (directoryAtFile)
            Directory.CreateDirectory(invalid);
        else
            File.WriteAllBytes(invalid, contents);
        var entries = Directory.GetFileSystemEntries(directory.FullName, "*", SearchOption.AllDirectories).Order().ToArray();

        Assert.Throws<IOException>(() => ServiceHubApplication.Build(CreateBuilder(profilePath, marketplaceDirectory)));

        Assert.Equal(entries, Directory.GetFileSystemEntries(directory.FullName, "*", SearchOption.AllDirectories).Order().ToArray());
        if (directoryAtFile)
            Assert.True(Directory.Exists(invalid));
        else
            Assert.Equal(contents, File.ReadAllBytes(invalid));
    }


    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newPath, string existingPath, IntPtr reserved);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string existingPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath);

    [Fact]
    public async Task RenamedProjectReopensAllDefaultStoresFromTheOldProjectDirectory()
    {
        var oldRoot = Directory.CreateDirectory(Path.Combine(directory.FullName, "RouteControl.Web")).FullName;
        var newRoot = Directory.CreateDirectory(Path.Combine(directory.FullName, "ServiceHub.Web")).FullName;
        var externalWorkspaceRoot = Path.Combine(directory.FullName, "external-workspaces");
        var identity = new ExternalIdentity("https://example.test", "synthetic-publisher");
        var profile = new ExternalProfile("Synthetic Publisher", "publisher@example.test");
        UserId publisher;
        FreightOffer offer;
        var workspaceId = new WorkspaceId(Guid.NewGuid());
        await using (var app = ServiceHubApplication.Build(CreateBuilder(null, null, oldRoot, externalWorkspaceRoot)))
        {
            publisher = app.Services.GetRequiredService<IExternalSignIns>().GetOrCreate(identity, profile);
            offer = app.Services.GetRequiredService<FreightMarketplace>().Publish(publisher, Draft());
            var registry = app.Services.GetRequiredService<SqliteUsers>();
            app.Services.GetRequiredService<IWorkspaceStorage>().Provision(workspaceId);
            registry.RegisterWorkspace(publisher, workspaceId, "Synthetic Workspace");
            Assert.True(registry.SelectWorkspace(publisher, workspaceId));
            var initialWorkspace = app.Services.GetRequiredService<WorkspaceAccess>().Open(publisher, workspaceId)
                ?? throw new InvalidOperationException("Synthetic workspace could not be opened.");
            using var database = initialWorkspace.Database;
            using var command = database.CreateCommand();
            command.CommandText = "CREATE TABLE synthetic_records (value TEXT NOT NULL); INSERT INTO synthetic_records VALUES ('legacy workspace value');";
            command.ExecuteNonQuery();
        }

        await using var reopened = ServiceHubApplication.Build(CreateBuilder(null, null, newRoot, externalWorkspaceRoot));
        Assert.Equal(new UserProfile(publisher, profile.DisplayName, profile.Email),
            reopened.Services.GetRequiredService<IUserProfiles>().Find(publisher));
        var storedOffer = Assert.Single(reopened.Services.GetRequiredService<FreightMarketplace>().List());
        Assert.Equal(offer.Id, storedOffer.Id);
        Assert.Equal(publisher, storedOffer.Owner);
        Assert.Equal(offer.Details, storedOffer.Details);
        var access = reopened.Services.GetRequiredService<WorkspaceAccess>();
        var workspace = access.Open(publisher, workspaceId)
            ?? throw new InvalidOperationException("Legacy workspace could not be reopened.");
        Assert.Equal(new WorkspaceMembership(workspaceId, "Synthetic Workspace", "administrator", true), workspace.Membership);
        using (var database = workspace.Database)
        using (var command = database.CreateCommand())
        {
            command.CommandText = "SELECT value FROM synthetic_records";
            Assert.Equal("legacy workspace value", command.ExecuteScalar());
        }
        Assert.Null(access.Open(new UserId(Guid.NewGuid()), workspaceId));
        Assert.True(File.Exists(Path.Combine(oldRoot, "data", "workspaces", workspaceId.ToString(), "workspace.db")));
        Assert.False(Directory.Exists(Path.Combine(newRoot, "data")));
        Assert.True(File.Exists(Path.Combine(oldRoot, "data", "routecontrol.db")));
        Assert.True(File.Exists(Path.Combine(oldRoot, "data", "marketplace", "marketplace.db")));
        Assert.False(Directory.Exists(externalWorkspaceRoot));
    }

    [Fact]
    public async Task DifferentlyCasedProjectDirectoryRespectsPlatformNameComparison()
    {
        var oldRoot = Directory.CreateDirectory(Path.Combine(directory.FullName, "RouteControl.Web")).FullName;
        var newRoot = Directory.CreateDirectory(Path.Combine(directory.FullName, "servicehub.web")).FullName;
        var identity = new ExternalIdentity("https://example.test", "synthetic-casing");
        var profile = new ExternalProfile("Synthetic Casing", "casing@example.test");
        UserId existing;
        await using (var original = ServiceHubApplication.Build(CreateBuilder(null, null, oldRoot)))
        {
            existing = original.Services.GetRequiredService<IExternalSignIns>().GetOrCreate(identity, profile);
        }

        await using var reopened = ServiceHubApplication.Build(CreateBuilder(null, null, newRoot));
        var found = reopened.Services.GetRequiredService<IUserProfiles>().Find(existing);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(new UserProfile(existing, profile.DisplayName, profile.Email), found);
            Assert.False(Directory.Exists(Path.Combine(newRoot, "data")));
        }
        else
        {
            Assert.Null(found);
            Assert.True(File.Exists(Path.Combine(newRoot, "data", "routecontrol.db")));
        }
        Assert.True(File.Exists(Path.Combine(oldRoot, "data", "routecontrol.db")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RenamedProjectRejectsUnusableLegacyPathWithoutCreatingReplacementDatabase(bool fileAtRoot)
    {
        var oldRoot = Path.Combine(directory.FullName, "RouteControl.Web");
        var newRoot = Directory.CreateDirectory(Path.Combine(directory.FullName, "ServiceHub.Web")).FullName;
        var invalid = fileAtRoot ? oldRoot : Path.Combine(Directory.CreateDirectory(oldRoot).FullName, "data");
        var contents = new byte[] { 7, 8, 9 };
        File.WriteAllBytes(invalid, contents);

        Assert.Throws<IOException>(() => ServiceHubApplication.Build(CreateBuilder(null, null, newRoot)));

        Assert.False(Directory.Exists(Path.Combine(newRoot, "data")));
        Assert.Equal(contents, File.ReadAllBytes(invalid));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void RenamedProjectPropagatesLegacyProbeFailure(bool failureAtRoot, bool permissionDenied)
    {
        var oldRoot = Path.Combine(directory.FullName, "RouteControl.Web");
        var newRoot = Path.Combine(directory.FullName, "ServiceHub.Web");
        var failurePath = failureAtRoot ? oldRoot : Path.Combine(oldRoot, "data");
        Exception failure = permissionDenied
            ? new UnauthorizedAccessException("Synthetic access denial")
            : new IOException("Synthetic I/O failure");

        Assert.Same(failure, Record.Exception(() => ServiceHubApplication.DefaultStorageRoot(newRoot,
            path => path == failurePath ? throw failure : FileAttributes.Directory)));
        Assert.False(Directory.Exists(Path.Combine(newRoot, "data")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RenamedProjectCreatesDefaultDatabaseWhenLegacyDataIsActuallyAbsent(bool rootExists)
    {
        if (rootExists)
            Directory.CreateDirectory(Path.Combine(directory.FullName, "RouteControl.Web"));
        var newRoot = Directory.CreateDirectory(Path.Combine(directory.FullName, "ServiceHub.Web")).FullName;

        await using var app = ServiceHubApplication.Build(CreateBuilder(null, null, newRoot));

        Assert.True(File.Exists(Path.Combine(newRoot, "data", "routecontrol.db")));
    }

    private WebApplicationBuilder CreateBuilder(string? profilePath, string? marketplaceDirectory = "market",
        string? contentRoot = null, string? externalWorkspaceRoot = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = contentRoot ?? directory.FullName,
            EnvironmentName = "Production"
        });
        if (externalWorkspaceRoot is not null)
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:WorkspaceRoot"] = externalWorkspaceRoot });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:Path"] = profilePath,
            ["Storage:WorkspaceRoot"] = null,
            ["Marketplace:Directory"] = marketplaceDirectory,
            ["Authentication:Google:ClientId"] = "",
            ["Authentication:Google:ClientSecret"] = ""
        });
        return builder;
    }

    private FreightMarketplace OpenMarketplace() => new(new SqliteFreightOffers(directory.FullName));

    private static FreightOfferDraft Draft() => new(
        "Synthetic depot A",
        "Synthetic depot B",
        new FreightTimeWindow(Pickup, Pickup.AddHours(1)),
        new FreightDelivery(Pickup.AddHours(2), Pickup.AddHours(3)),
        new FreightCompensation(1234567890123456789.012345678m, "EUR"),
        new FreightRequirements("One sealed crate", "Covered vehicle"))
        { PickupCoordinates = new GeoCoordinates(52, 4) };

    public void Dispose() => directory.Delete(recursive: true);
}
