using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using RouteControl.Domain;
using RouteControl.Storage;
using RouteControl.Web;
using Xunit;

namespace RouteControl.Tests;

public sealed partial class SignInTests
{
    private string WorkspaceRoot => Path.Combine(directory.FullName, "data", "workspaces");

    [Theory]
    [InlineData("data/marketplace", "local.db", "data/marketplace")]
    [InlineData("data", "local.db", "data/marketplace")]
    [InlineData("data/marketplace/workspaces", "local.db", "data/marketplace")]
    [InlineData("data/workspaces", "data/workspaces/profiles.db", "data/marketplace")]
    public void WorkspaceAndGlobalStorageCannotOverlap(string workspaceRoot, string profile, string marketplace)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = directory.FullName,
            EnvironmentName = "Production"
        });
        builder.Configuration["Storage:WorkspaceRoot"] = workspaceRoot;
        builder.Configuration["Storage:Path"] = profile;
        builder.Configuration["Marketplace:Directory"] = marketplace;
        var existing = Directory.GetFileSystemEntries(directory.FullName, "*", SearchOption.AllDirectories);
        var exception = Assert.Throws<InvalidOperationException>(() => RouteControlApplication.Build(builder));
        Assert.Contains("Workspace storage must be separate", exception.Message);
        Assert.Equal(existing.Order(), Directory.GetFileSystemEntries(directory.FullName, "*", SearchOption.AllDirectories).Order());
    }

    [Fact]
    public async Task MembershipSelectionAndStorageAreIsolatedAcrossRestarts()
    {
        var externalStorage = directory.CreateSubdirectory("external-storage");
        string first;
        string second;
        UserProfile aliceProfile;
        UserProfile bobProfile;
        await using (var app = await Start(externalStorage.FullName))
        {
            using var client = app.GetTestClient();
            var alice = await SignIn(client, "alice");
            var bob = await SignIn(client, "bob");
            aliceProfile = await GetProfile(client, alice);
            bobProfile = await GetProfile(client, bob);
            Assert.Empty(await Workspaces(client, alice));
            Assert.Empty(await Workspaces(client, bob));
            var aliceForm = await FormCredentials(client, alice);
            var bobForm = await FormCredentials(client, bob);
            await Expect(Post(client, "/workspaces", alice, aliceForm, "A1"), HttpStatusCode.Redirect);
            await Expect(Post(client, "/workspaces", alice, aliceForm, "A2"), HttpStatusCode.Redirect);
            var memberships = await Workspaces(client, alice);
            Assert.Equal(new[] { "A1", "A2" }, memberships.Select(item => item.Name));
            Assert.All(memberships, item => Assert.Equal("administrator", item.Role));
            first = memberships[0].Id;
            second = memberships[1].Id;
            Assert.NotEqual(first, second);
            Assert.True(File.Exists(DatabaseFile(first)));
            Assert.True(File.Exists(DatabaseFile(second)));
            Assert.Empty(externalStorage.EnumerateFileSystemInfos());
            Assert.Empty(await Workspaces(client, bob));

            foreach (var id in new[] { first, second, Guid.NewGuid().ToString("N"), first + "x", "%2e%2e%2fescape" })
            {
                await Expect(Post(client, $"/workspaces/{id}/select", bob, bobForm), HttpStatusCode.NotFound);
                await Expect(Get(client, $"/workspaces/{id}", bob), HttpStatusCode.NotFound);
                await Expect(WriteRecord(client, id, bob, "unauthorized"), HttpStatusCode.NotFound);
                await Expect(Get(client, $"/synthetic/{id}", bob), HttpStatusCode.NotFound);
            }
            await Expect(Post(client, $"/workspaces/{first}/select", alice, null), HttpStatusCode.BadRequest);
            await Expect(Post(client, $"/workspaces/{first}/select", alice, aliceForm), HttpStatusCode.Redirect);
            Assert.Equal(first, Assert.Single(await Workspaces(client, alice), item => item.IsSelected).Id);
            await Expect(Post(client, $"/workspaces/{second}/select", alice, aliceForm), HttpStatusCode.Redirect);
            await Expect(WriteRecord(client, first, alice, "first value"), HttpStatusCode.NoContent);
            await Expect(WriteRecord(client, second, alice, "second value"), HttpStatusCode.NoContent);
            await Expect(Get(client, $"/data/workspaces/{first}/workspace.db", alice), HttpStatusCode.Forbidden);

            GrantMembership(bobProfile.Id, first);
            Assert.Equal("member", Assert.Single(await Workspaces(client, bob)).Role);
            await Expect(Post(client, $"/workspaces/{first}/select", bob, bobForm), HttpStatusCode.Redirect);
            Assert.Equal("first value", await ReadRecord(client, first, bob));
            await Expect(WriteRecord(client, second, bob, "still unauthorized"), HttpStatusCode.NotFound);
            GrantMembership(bobProfile.Id, second);
            Assert.Equal("second value", await ReadRecord(client, second, bob));
        }

        var backup = Path.Combine(directory.FullName, "backup.db");
        File.Copy(DatabaseFile(first), backup);
        File.Delete(DatabaseFile(first));
        await using var restarted = await Start(externalStorage.FullName);
        using var restartedClient = restarted.GetTestClient();
        var newAlice = await SignIn(restartedClient, "alice");
        var newBob = await SignIn(restartedClient, "bob");
        Assert.Equal(second, Assert.Single(await Workspaces(restartedClient, newAlice), item => item.IsSelected).Id);
        Assert.Equal(first, Assert.Single(await Workspaces(restartedClient, newBob), item => item.IsSelected).Id);
        await Expect(Get(restartedClient, $"/workspaces/{first}", newAlice), HttpStatusCode.ServiceUnavailable);
        Assert.False(File.Exists(DatabaseFile(first)));
        Assert.Equal("second value", await ReadRecord(restartedClient, second, newBob));
        Assert.Equal(aliceProfile, await GetProfile(restartedClient, newAlice));
        Assert.Equal(bobProfile, await GetProfile(restartedClient, newBob));
        File.Copy(backup, DatabaseFile(first));
        Assert.Equal("first value", await ReadRecord(restartedClient, first, newAlice));
        Assert.Equal("second value", await ReadRecord(restartedClient, second, newAlice));
        var form = await FormCredentials(restartedClient, newAlice);
        await Expect(Post(restartedClient, $"/workspaces/{first}/select", newAlice, form), HttpStatusCode.Redirect);
        Assert.Equal(first, Assert.Single(await Workspaces(restartedClient, newAlice), item => item.IsSelected).Id);
        Assert.Empty(externalStorage.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task ProvisioningCanRetryAndUnauthorizedAccessNeverOpensStorage()
    {
        await using var app = await Start();
        using var client = app.GetTestClient();
        var alice = await SignIn(client, "alice");
        var bob = await SignIn(client, "bob");
        var form = await FormCredentials(client, alice);
        Directory.CreateDirectory(Path.GetDirectoryName(WorkspaceRoot)!);
        File.WriteAllText(WorkspaceRoot, "blocks provisioning");
        await Expect(Post(client, "/workspaces", alice, form, "Retry"), HttpStatusCode.ServiceUnavailable);
        Assert.Empty(await Workspaces(client, alice));
        File.Delete(WorkspaceRoot);

        // Force the central transaction to fail after workspace storage has been provisioned.
        ExecuteCentral("""
            CREATE TRIGGER reject_membership BEFORE INSERT ON memberships
            BEGIN SELECT RAISE(ABORT, 'simulated registration failure'); END;
            """);
        await Expect(Post(client, "/workspaces", alice, form, "Retry"), HttpStatusCode.ServiceUnavailable);
        Assert.Empty(await Workspaces(client, alice));
        var orphan = Path.GetFileName(Assert.Single(Directory.GetDirectories(WorkspaceRoot)));
        await Expect(Get(client, $"/workspaces/{orphan}", alice), HttpStatusCode.NotFound);
        ExecuteCentral("DROP TRIGGER reject_membership");
        await Expect(Post(client, "/workspaces", alice, form, "Retry"), HttpStatusCode.Redirect);
        var workspace = Assert.Single(await Workspaces(client, alice));
        Assert.NotEqual(orphan, workspace.Id);
        var access = new WorkspaceAccess(app.Services.GetRequiredService<SqliteUsers>(), new MustNotOpenStorage());
        Assert.Null(access.Open((await GetProfile(client, bob)).Id, new WorkspaceId(Guid.Parse(workspace.Id))));
        Assert.Null(access.Open((await GetProfile(client, alice)).Id, new WorkspaceId(Guid.NewGuid())));

        // Link creation on Windows can require privileges unavailable to the test runner.
        if (!OperatingSystem.IsWindows())
        {
            var original = DatabaseFile(workspace.Id);
            var relocated = Path.Combine(directory.FullName, "relocated.db");
            File.Move(original, relocated);
            File.CreateSymbolicLink(original, relocated);
            await Expect(Get(client, $"/workspaces/{workspace.Id}", alice), HttpStatusCode.ServiceUnavailable);
            File.Delete(original);
            File.Move(relocated, original);

            var workspaceDirectory = Path.GetDirectoryName(original)!;
            var relocatedDirectory = Path.Combine(directory.FullName, "relocated-workspace");
            Directory.Move(workspaceDirectory, relocatedDirectory);
            Directory.CreateSymbolicLink(workspaceDirectory, relocatedDirectory);
            await Expect(Get(client, $"/workspaces/{workspace.Id}", alice), HttpStatusCode.ServiceUnavailable);
            Directory.Delete(workspaceDirectory);
            Directory.Move(relocatedDirectory, workspaceDirectory);
        }
        await Expect(Get(client, $"/workspaces/{workspace.Id}", alice), HttpStatusCode.OK);
    }

    [Fact]
    public async Task UpgradingTheCentralStorePreservesExistingIdentities()
    {
        var id = Guid.NewGuid();
        ExecuteCentral("""
            CREATE TABLE users (
                id TEXT PRIMARY KEY NOT NULL,
                issuer TEXT NOT NULL,
                subject TEXT NOT NULL,
                display_name TEXT,
                email TEXT,
                UNIQUE (issuer, subject)
            );
            INSERT INTO users VALUES ($id, 'https://accounts.google.com', 'alice', 'Existing Alice', 'existing@example.test');
            PRAGMA user_version = 1;
            """, ("$id", id.ToString("D")));

        await using var app = await Start();
        using var client = app.GetTestClient();
        var session = await SignIn(client, "alice");
        Assert.Equal(new UserProfile(new UserId(id), "Existing Alice", "existing@example.test"),
            await GetProfile(client, session));
        Assert.Empty(await Workspaces(client, session));
    }

    private string DatabaseFile(string id) => Path.Combine(WorkspaceRoot, id, "workspace.db");

    private void GrantMembership(UserId user, string id) =>
        ExecuteCentral("INSERT INTO memberships VALUES ($user, $workspace, 'member')",
            ("$user", user.Value.ToString("D")), ("$workspace", id));

    private void ExecuteCentral(string sql, params (string Name, string Value)[] parameters)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory.FullName, "local.db"),
            Pooling = false,
            ForeignKeys = true
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        }
        command.ExecuteNonQuery();
    }

    private static async Task<WorkspaceItem[]> Workspaces(HttpClient client, string cookie)
    {
        using var response = await Get(client, "/workspaces", cookie);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<WorkspaceItem[]>())!;
    }

    private static async Task<(string Cookie, string Token)> FormCredentials(HttpClient client, string session)
    {
        using var response = await Get(client, "/dashboard", session);
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"");
        Assert.True(token.Success);
        var cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        return (cookie, WebUtility.HtmlDecode(token.Groups[1].Value));
    }

    private static async Task<HttpResponseMessage> Post(HttpClient client, string path, string session,
        (string Cookie, string Token)? credentials, string? name = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://localhost" + path);
        var fields = new Dictionary<string, string>();
        if (credentials is { } form)
        {
            session += "; " + form.Cookie;
            fields.Add("__RequestVerificationToken", form.Token);
        }
        if (name is not null)
        {
            fields.Add("name", name);
        }
        request.Headers.Add("Cookie", session);
        request.Content = new FormUrlEncodedContent(fields);
        return await client.SendAsync(request);
    }

    private static async Task Expect(Task<HttpResponseMessage> pending, HttpStatusCode status)
    {
        using var response = await pending;
        Assert.Equal(status, response.StatusCode);
    }

    private static async Task<HttpResponseMessage> WriteRecord(HttpClient client, string id, string cookie, string value)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"https://localhost/synthetic/{id}");
        request.Headers.Add("Cookie", cookie);
        request.Content = JsonContent.Create(value);
        return await client.SendAsync(request);
    }

    private static async Task<string> ReadRecord(HttpClient client, string id, string cookie)
    {
        using var response = await Get(client, $"/synthetic/{id}", cookie);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<string>())!;
    }

    private static void MapSyntheticRecords(WebApplication app)
    {
        app.MapGet("/synthetic/{id}", (string id, HttpContext context, WorkspaceAccess access) =>
            SyntheticRecord(id, context, access, null)).RequireAuthorization();
        app.MapPut("/synthetic/{id}", (string id, HttpContext context, WorkspaceAccess access, [FromBody] string value) =>
            SyntheticRecord(id, context, access, value)).RequireAuthorization();
    }

    private static IResult SyntheticRecord(string id, HttpContext context, WorkspaceAccess access, string? value)
    {
        if (!WorkspaceId.TryParse(id, out var workspace) ||
            RouteControlApplication.CurrentUser(context.User) is not { } user ||
            access.Open(user, workspace) is not { } authorized)
        {
            return Results.NotFound();
        }
        using var database = authorized.Database;
        using var command = database.CreateCommand();
        if (value is null)
        {
            command.CommandText = "SELECT value FROM synthetic WHERE id = 1";
            return Results.Ok(command.ExecuteScalar());
        }

        command.CommandText = """
            CREATE TABLE IF NOT EXISTS synthetic (id INTEGER PRIMARY KEY, value TEXT NOT NULL);
            INSERT INTO synthetic VALUES (1, $value) ON CONFLICT(id) DO UPDATE SET value = excluded.value;
            """;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "$value";
        parameter.Value = value;
        command.Parameters.Add(parameter);
        command.ExecuteNonQuery();
        return Results.NoContent();
    }

    private sealed record WorkspaceItem(string Id, string Name, string Role, bool IsSelected);

    private sealed class MustNotOpenStorage : IWorkspaceStorage
    {
        public void Provision(WorkspaceId id) => throw new InvalidOperationException("Unexpected provisioning.");

        public System.Data.Common.DbConnection Open(WorkspaceId id) =>
            throw new InvalidOperationException("Storage was opened before authorization.");
    }
}
