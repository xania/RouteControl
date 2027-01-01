using System.Net;
using System.Text;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using RouteControl.Demo;
using RouteControl.Domain;
using RouteControl.Storage;
using RouteControl.Web;
using Xunit;

namespace RouteControl.Tests;

public sealed partial class SignInTests
{
    private static string DemoFixture => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "demo-v1.json"));

    [Fact]
    public async Task DemoCutoverUsesOnlyTheNewGenerationAndExistingInvitationFlow()
    {
        var first = MarkDemoRoot("first");
        var second = MarkDemoRoot("second");
        var outside = Path.Combine(directory.FullName, "outside.txt");
        File.WriteAllText(outside, "keep");
        BuildDemo(first, DemoFixture);
        var seeds = first.Published.ReadReady();
        var target = seeds.Single(seed => seed.Key == "demo-logistics");
        var other = seeds.Single(seed => seed.Key == "demo-freight");
        var firstCentral = first.Published.Central;
        var origin = new Uri("https://localhost");
        Assert.Throws<InvalidOperationException>(() => DemoInvitations.Create(first, "../unknown", origin));
        Assert.Throws<InvalidOperationException>(() => DemoInvitations.Create(first, "unknown", origin));
        var token = DemoInvitations.Create(first, target.Key, origin).Fragment[1..];
        var oldToken = DemoInvitations.Create(first, target.Key, origin).Fragment[1..];
        var expired = DemoInvitations.Create(first, other.Key, origin).Fragment[1..];
        Assert.Equal(64, token.Length);
        Assert.Equal(InvitationToken.Digest(token), DemoScalar(firstCentral,
            "SELECT token_hash FROM workspace_invitations ORDER BY rowid LIMIT 1"));
        DemoScalar(firstCentral, "UPDATE workspace_invitations SET expires_at = 0 WHERE rowid = 3");
        Assert.Equal(2L, DemoScalar(firstCentral, "SELECT count(*) FROM users"));
        Assert.Equal(2L, DemoScalar(firstCentral, "SELECT count(*) FROM memberships"));
        Assert.Equal("Training dispatch for fictional Alder depot.", DemoNote(first, target));
        Assert.Equal("Training dispatch for fictional Fern depot.", DemoNote(first, other));
        Assert.Equal(0L, DemoScalar(firstCentral, "SELECT count(*) FROM sqlite_schema WHERE name = 'demo_note'"));

        UserProfile oldProfile;
        await using (var app = await Start(demo: first))
        {
            using var client = app.GetTestClient();
            await Expect(Get(client, $"/workspaces/{target.WorkspaceId:N}", ""), HttpStatusCode.Redirect);
            await Expect(StageInvitation(client, target.Key), HttpStatusCode.NotFound);
            await Expect(StageInvitation(client, expired), HttpStatusCode.NotFound);
            var tampered = (token[0] == 'A' ? "B" : "A") + token[1..];
            await Expect(StageInvitation(client, tampered), HttpStatusCode.NotFound);
            using var staged = await StageInvitation(client, token);
            Assert.Equal(HttpStatusCode.Redirect, staged.StatusCode);
            var pending = Cookie(staged);
            using var guest = await Get(client, "/invitations/accept", pending);
            Assert.Equal("/login", guest.Headers.Location!.OriginalString);
            var session = await SignIn(client, "bob", pending);
            oldProfile = await GetProfile(client, session);
            Assert.Empty(await Workspaces(client, session));

            var offerStore = app.Services.GetRequiredService<IFreightOfferRepository>();
            var offer = Assert.Single(offerStore.List());
            Assert.Equal("Alder depot", offer.Details.Origin);
            Assert.Equal(target.AdministratorId, offer.Owner.Value);
            offerStore.Add(FreightOffer.Create(new(Guid.NewGuid()), oldProfile.Id, offer.Details));

            var acceptingSession = session + "; " + pending;
            using var confirm = await Get(client, "/invitations/accept", acceptingSession);
            confirm.EnsureSuccessStatusCode();
            var html = await confirm.Content.ReadAsStringAsync();
            var form = (Cookie(confirm), Field(html, "__RequestVerificationToken"));
            var id = Field(html, "invitation");
            await Expect(InvitationPost(client, "/invitations/accept", acceptingSession, form, "invitation", id),
                HttpStatusCode.Redirect);
            await Expect(StageInvitation(client, token), HttpStatusCode.NotFound);
            var membership = Assert.Single(await Workspaces(client, session));
            Assert.Equal(target.WorkspaceId.ToString("N"), membership.Id);
            Assert.Equal("member", membership.Role);
            await Expect(Get(client, $"/workspaces/{target.WorkspaceId:N}", session), HttpStatusCode.OK);
            await Expect(Get(client, $"/workspaces/{other.WorkspaceId:N}", session), HttpStatusCode.NotFound);
        }

        BuildDemo(second, DemoFixture.Replace("Alder depot", "Alder annex", StringComparison.Ordinal));
        Assert.Equal(3L, DemoScalar(firstCentral, "SELECT count(*) FROM users"));
        Assert.Equal(2L, DemoScalar(second.Published.Central, "SELECT count(*) FROM users"));
        Assert.Equal(2L, DemoScalar(second.Published.Central, "SELECT count(*) FROM memberships"));
        Assert.Equal(0L, DemoScalar(second.Published.Central, "SELECT count(*) FROM workspace_invitations"));
        Assert.Equal("keep", File.ReadAllText(outside));
        Assert.Equal("Training dispatch for fictional Alder annex.", DemoNote(second, target));
        await using var replacement = await Start(demo: second);
        using var replacementClient = replacement.GetTestClient();
        var replacementOffer = Assert.Single(replacement.Services.GetRequiredService<IFreightOfferRepository>().List());
        Assert.Equal("Alder annex", replacementOffer.Details.Origin);
        await Expect(StageInvitation(replacementClient, oldToken), HttpStatusCode.NotFound);
        var fresh = DemoInvitations.Create(second, target.Key, origin).Fragment[1..];
        using var freshStage = await StageInvitation(replacementClient, fresh);
        Assert.Equal(HttpStatusCode.Redirect, freshStage.StatusCode);
        var signedInAgain = await SignIn(replacementClient, "bob");
        Assert.NotEqual(oldProfile.Id, (await GetProfile(replacementClient, signedInAgain)).Id);
        Assert.Empty(await Workspaces(replacementClient, signedInAgain));
    }

    [Fact]
    public void DemoRejectsUnsafeRootsInvalidSnapshotsAndUnpublishedStages()
    {
        var active = MarkDemoRoot("active");
        BuildDemo(active, DemoFixture);
        Assert.Throws<IOException>(() => BuildDemo(active, DemoFixture));
        var previous = File.ReadAllBytes(active.Published.Central);
        var empty = MarkDemoRoot("next");
        Assert.Throws<System.Text.Json.JsonException>(() => BuildDemo(empty, "{"));
        Assert.Throws<System.Text.Json.JsonException>(() => BuildDemo(empty,
            DemoFixture.Replace("2030-01-02T09:00:00Z", "2030-01-02T09:00:00", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => BuildDemo(empty,
            DemoFixture.Replace("demo-freight", "demo-logistics", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => BuildDemo(empty,
            DemoFixture.Replace("10000000-0000-4000-8000-000000000001", "00000000-0000-0000-0000-000000000000",
                StringComparison.Ordinal)));
        Assert.Single(Directory.GetFileSystemEntries(Path.GetDirectoryName(empty.Published.DirectoryPath)!));

        // Model a process interrupted after creating an incomplete staging directory.
        Directory.CreateDirectory(empty.CreateStage().DirectoryPath);
        Assert.ThrowsAny<IOException>(() => empty.Published.ReadReady());
        Assert.Equal(previous, File.ReadAllBytes(active.Published.Central));

        var unmarked = Directory.CreateDirectory(Path.Combine(directory.FullName, DemoRoot.DirectoryName)).FullName;
        var sentinel = Path.Combine(unmarked, "unrelated.db");
        File.WriteAllText(sentinel, "keep");
        Assert.ThrowsAny<IOException>(() => DemoRoot.Open("Test", unmarked));
        Assert.Throws<InvalidOperationException>(() => DemoRoot.Open("Production", unmarked));
        Assert.Throws<InvalidOperationException>(() => DemoRoot.Open("Unknown", unmarked));
        Assert.Throws<IOException>(() => DemoRoot.Open("Demo", DemoRoot.DirectoryName));
        var nested = Directory.CreateDirectory(Path.Combine(active.Published.Workspaces, DemoRoot.DirectoryName));
        File.WriteAllText(Path.Combine(nested.FullName, DemoRoot.MarkerName), DemoRoot.MarkerContents);
        Assert.Throws<IOException>(() => DemoRoot.Open("Test", nested.FullName));
        if (OperatingSystem.IsLinux())
        {
            var aliasParent = Path.Combine(directory.FullName, "alias");
            Directory.CreateSymbolicLink(aliasParent, Path.Combine(directory.FullName, "active"));
            Assert.Throws<IOException>(() => DemoRoot.Open("Test", Path.Combine(aliasParent, DemoRoot.DirectoryName)));
            Directory.Delete(aliasParent);
        }
        Assert.Equal("keep", File.ReadAllText(sentinel));
    }

    private DemoRoot MarkDemoRoot(string release)
    {
        var path = Directory.CreateDirectory(Path.Combine(directory.FullName, release, DemoRoot.DirectoryName)).FullName;
        File.WriteAllText(Path.Combine(path, DemoRoot.MarkerName), DemoRoot.MarkerContents);
        return DemoRoot.Open("Test", path);
    }

    private static void BuildDemo(DemoRoot root, string fixture)
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(fixture));
        DemoRelease.Build(root, source);
    }

    private static object? DemoNote(DemoRoot root, SeedWorkspace seed)
    {
        var generation = root.Published;
        var storage = new SqliteWorkspaceStorage(generation.Workspaces, generation.Central,
            SqliteFreightOffers.DatabasePath(generation.Marketplace));
        return storage.ReadFixtureNote(new(seed.WorkspaceId));
    }

    private static object? DemoScalar(string path, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
