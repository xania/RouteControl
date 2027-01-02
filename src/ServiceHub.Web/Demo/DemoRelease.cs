using System.Text.Json;
using Microsoft.Data.Sqlite;
using ServiceHub.Forms;
using ServiceHub.Storage;

namespace ServiceHub.Demo;

internal static class DemoRelease
{
    public static void Build(DemoRoot root, Stream snapshot)
    {
        root.RequireEmpty();
        var data = DemoSnapshot.Read(snapshot);
        var stage = root.CreateStage();
        var market = SqliteFreightOffers.DatabasePath(stage.Marketplace);
        SqliteStoragePaths.RequireSeparate(stage.Central, market);

        var users = new SqliteUsers(stage.Central);
        users.Initialize();
        users.AddFixtures(
            data.Fixtures.Profiles.Select(profile => new SeedProfile(new(profile.Id), profile.Name)).ToArray(),
            data.Fixtures.Workspaces.Select(workspace => new SeedRegistryWorkspace(new(workspace.Id), workspace.Name)).ToArray(),
            data.Fixtures.Memberships.Select(member => new SeedMembership(new(member.ProfileId), new(member.WorkspaceId), member.Role)).ToArray());
        var workspaces = new SqliteWorkspaceStorage(stage.Workspaces, stage.Central, market);
        foreach (var workspace in data.Fixtures.Workspaces)
        {
            workspaces.Provision(new(workspace.Id));
            workspaces.AddFixtureNote(new(workspace.Id), workspace.Note);
        }

        var offers = new SqliteFreightOffers(stage.Marketplace);
        foreach (var offer in data.Offers)
        {
            offers.Add(offer);
        }
        FormsModule.Initialize(stage.Forms);
        if (data.Fixtures.FormsTemplate is { } template)
            FormsModule.SeedSample(stage.Forms, template);

        var manifest = new DemoManifest(1, Guid.NewGuid(), data.Seeds);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        var binding = DemoStoreBinding.FromManifest(manifest, bytes);
        binding.Stamp(stage.Central, "central");
        binding.Stamp(market, "marketplace");
        binding.Stamp(stage.Forms, "forms");
        ValidateDatabase(stage.Central);
        ValidateDatabase(market);
        ValidateDatabase(stage.Forms);
        foreach (var workspace in data.Fixtures.Workspaces)
        {
            var path = workspaces.DatabasePath(new(workspace.Id));
            binding.Stamp(path, DemoStoreBinding.Workspace(workspace.Id));
            ValidateDatabase(path);
        }

        using (var file = File.Open(stage.Manifest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(bytes);
        }
        stage.ReadReady();
        Directory.Move(stage.DirectoryPath, root.Published.DirectoryPath);
    }

    private static void ValidateDatabase(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check";
        using (var result = command.ExecuteReader())
        {
            if (!result.Read() || result.GetString(0) != "ok" || result.Read())
            {
                throw new InvalidDataException("Demo database integrity check failed.");
            }
        }

        command.CommandText = "PRAGMA foreign_key_check";
        if (command.ExecuteScalar() is not null)
        {
            throw new InvalidDataException("Demo database foreign key check failed.");
        }
    }
}
