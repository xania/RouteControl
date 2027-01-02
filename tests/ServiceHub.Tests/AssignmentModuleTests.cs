using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ServiceHub.Assignments;
using Xunit;

namespace ServiceHub.Tests;

public sealed class AssignmentModuleTests : IDisposable
{
    private static readonly Guid Workspace = Guid.Parse("acf26031-5ab5-4bb1-a31b-46209e252be6");
    private static readonly Guid OtherWorkspace = Guid.Parse("f6507ab0-761c-40ed-b0e6-7be286ef21b4");
    private static readonly Guid Owner = Guid.Parse("8ecf9215-f1d5-480f-8df5-28589184b9f1");
    private static readonly Guid Provider = Guid.Parse("f8aa7b55-4bae-4ffc-a51d-072b06f129af");
    private static readonly Guid OtherMember = Guid.Parse("326d11d9-da1e-4aac-b6a9-8bde389cd0dc");
    private static readonly Guid Outsider = Guid.Parse("303181f4-0962-41e1-aa88-32afbb95004d");
    private static readonly string Root = $"/workspaces/{Workspace:D}/assignments";
    private const string PrivateTitle = "<script>private-title</script>";
    private const string PrivateDescription = "private-answer-fixture";
    private const string PrivateSource = "opaque-source-fixture";
    private const string PrivateAttachment = "opaque-attachment-fixture";
    private const string EventHeader = "Assignment-Event";
    private readonly string directory = Path.Combine(Path.GetTempPath(), "assignments-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task TwoSourcesCreatePrivateDraftsThatSurviveAnIsolatedHostRestart()
    {
        Guid firstId;
        Guid secondId;
        await using (var host = await Start())
        {
            using var owner = Client(host, Owner);
            firstId = await Create(owner, "synthetic-alpha");
            secondId = await Create(owner, "synthetic-beta");
            Assert.NotEqual(firstId, secondId);
            using var provider = Client(host, Provider);
            Assert.Empty((await provider.GetFromJsonAsync<AssignmentListing[]>(Root + "/api/catalog"))!);
        }

        await using var restarted = await Start();
        using var ownerAfterRestart = Client(restarted, Owner);
        var drafts = (await ownerAfterRestart.GetFromJsonAsync<OwnerAssignment[]>(Root + "/api/owned"))!;
        Assert.Equal(2, drafts.Length);
        Assert.Contains(drafts, draft => draft.AssignmentId == firstId &&
            draft.AssignmentTypeId == AlphaSource.Type.AssignmentTypeId);
        Assert.Contains(drafts, draft => draft.AssignmentId == secondId &&
            draft.AssignmentTypeId == BetaSource.Type.AssignmentTypeId);
        Assert.All(drafts, draft =>
        {
            Assert.Equal(AssignmentState.Draft, draft.State);
            Assert.Equal(PrivateTitle, draft.Title);
            Assert.Equal(PrivateDescription, draft.Description);
        });

        using var providerAfterRestart = Client(restarted, Provider);
        Assert.Empty((await providerAfterRestart.GetFromJsonAsync<OwnerAssignment[]>(Root + "/api/owned"))!);
        Assert.Empty((await providerAfterRestart.GetFromJsonAsync<AssignmentListing[]>(Root + "/api/catalog"))!);
    }

    [Fact]
    public async Task OwnerPublicationIsAtomicAndOnlyEligibleMembersSeeItsApprovedProjection()
    {
        Guid id;
        var first = new DiscoverySummary("First title", "First approved summary");
        var second = new DiscoverySummary("Second title", "Second approved summary");
        AssignmentPublished published;
        await using (var host = await Start())
        {
            using var owner = Client(host, Owner);
            using var provider = Client(host, Provider);
            using var otherMember = Client(host, OtherMember);
            using var outsider = Client(host, Outsider);
            using var anonymous = host.GetTestClient();
            id = await Create(owner, "synthetic-alpha");
            await Subscribe(provider, AlphaSource.Type.AssignmentTypeId);
            Assert.NotEqual(HttpStatusCode.OK, (await anonymous.GetAsync(Root + "/api/catalog")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync(Root + "/api/catalog")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Publish(provider, id, first)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Publish(owner, Guid.NewGuid(), first)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsJsonAsync(
                $"/workspaces/{OtherWorkspace:D}/assignments/api/{id:D}/publish", first)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await Withdraw(owner, id)).StatusCode);

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var contenders = new[] { first, second }.Select(summary => Task.Run(async () =>
            {
                await start.Task;
                return await Publish(owner, id, summary);
            })).ToArray();
            start.SetResult();
            var responses = await Task.WhenAll(contenders);
            Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
            var eventResponse = Assert.Single(responses, response => response.Headers.Contains(EventHeader));
            var payload = Encoding.UTF8.GetString(Convert.FromBase64String(eventResponse.Headers.GetValues(EventHeader).Single()));
            AssertPublicFields(payload);
            published = JsonSerializer.Deserialize<AssignmentPublished>(payload, JsonSerializerOptions.Web)!;
            Assert.Equal(id, published.AssignmentId);
            Assert.Equal(AlphaSource.Type.AssignmentTypeId, published.AssignmentTypeId);
            Assert.Contains(new DiscoverySummary(published.Title, published.Summary), new[] { first, second });

            var repeat = await Publish(owner, id, new("Overwrite attempt", "Overwrite attempt"));
            Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
            Assert.False(repeat.Headers.Contains(EventHeader));

            var beta = await Create(owner, "synthetic-beta");
            Assert.Equal(HttpStatusCode.OK, (await Publish(owner, beta, new("Beta listing", "Beta summary"))).StatusCode);
            var catalog = await provider.GetStringAsync(Root + "/api/catalog");
            AssertPublicFields(Assert.Single(JsonDocument.Parse(catalog).RootElement.EnumerateArray()).GetRawText());
            Assert.Equal(new AssignmentListing(id, published.AssignmentTypeId, published.Title, published.Summary),
                Assert.Single(JsonSerializer.Deserialize<AssignmentListing[]>(catalog, JsonSerializerOptions.Web)!));
            Assert.Empty((await otherMember.GetFromJsonAsync<AssignmentListing[]>(Root + "/api/catalog"))!);
            Assert.Empty((await provider.GetFromJsonAsync<AssignmentListing[]>(
                $"/workspaces/{OtherWorkspace:D}/assignments/api/catalog"))!);
        }

        await using var restarted = await Start();
        using var persistedOwner = Client(restarted, Owner);
        using var persistedProvider = Client(restarted, Provider);
        Assert.Equal(published.Summary, Assert.Single(
            (await persistedProvider.GetFromJsonAsync<AssignmentListing[]>(Root + "/api/catalog"))!).Summary);
        Assert.False((await Publish(persistedOwner, id, first)).Headers.Contains(EventHeader));
        Assert.Equal(HttpStatusCode.NotFound, (await Withdraw(persistedProvider, id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Withdraw(persistedOwner, Guid.NewGuid())).StatusCode);
        var withdrawn = await Withdraw(persistedOwner, id);
        Assert.Equal(HttpStatusCode.OK, withdrawn.StatusCode);
        Assert.False(withdrawn.Headers.Contains(EventHeader));
        Assert.Equal(HttpStatusCode.OK, (await Withdraw(persistedOwner, id)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Publish(persistedOwner, id, first)).StatusCode);
        Assert.Empty((await persistedProvider.GetFromJsonAsync<AssignmentListing[]>(Root + "/api/catalog"))!);
    }

    [Fact]
    public async Task OwnerPageEncodesPrivateTextAndRequiresAntiforgeryForFormMutations()
    {
        await using var host = await Start();
        using var owner = Client(host, Owner);
        using var provider = Client(host, Provider);
        var id = await Create(owner, "synthetic-alpha");
        await Subscribe(provider, AlphaSource.Type.AssignmentTypeId);
        var response = await owner.GetAsync(Root);
        var html = await response.Content.ReadAsStringAsync();
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Contains(HtmlEncoder.Default.Encode(PrivateTitle), html);
        Assert.DoesNotContain(PrivateTitle, html);
        Assert.DoesNotContain(PrivateDescription, await provider.GetStringAsync(Root));

        var publishPath = $"{Root}/{id:D}/publish";
        var fields = new Dictionary<string, string> { ["title"] = "Visible title", ["summary"] = "Visible summary" };
        Assert.Equal(HttpStatusCode.BadRequest,
            (await owner.PostAsync(publishPath, new FormUrlEncodedContent(fields))).StatusCode);

        var token = Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        owner.DefaultRequestHeaders.Add("Cookie", response.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
        fields["__RequestVerificationToken"] = WebUtility.HtmlDecode(token);
        var created = await owner.PostAsync(Root + "/draft", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["type"] = AlphaSource.Type.AssignmentTypeId.ToString("D"),
                ["title"] = "Second private draft",
                ["description"] = "Private draft created in the browser",
                ["__RequestVerificationToken"] = fields["__RequestVerificationToken"]
            }));
        Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        Assert.False(created.Headers.Contains(EventHeader));

        var published = await owner.PostAsync(publishPath, new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.Redirect, published.StatusCode);
        Assert.True(published.Headers.Contains(EventHeader));
        Assert.Contains("Visible summary", await provider.GetStringAsync(Root));

        var withdrawn = await owner.PostAsync($"{Root}/{id:D}/withdraw", new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.Redirect, withdrawn.StatusCode);
        Assert.DoesNotContain("Visible summary", await provider.GetStringAsync(Root));
    }

    [Fact]
    public async Task JsonDraftEndpointRequiresWorkspaceAccessAndRegisteredType()
    {
        await using var host = await Start();
        using var owner = Client(host, Owner);
        using var outsider = Client(host, Outsider);
        using var anonymous = host.GetTestClient();
        var url = Root + "/api/drafts";
        var draft = new CreateAssignmentDraft(AlphaSource.Type.AssignmentTypeId, PrivateTitle, PrivateDescription);

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(url, draft)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.PostAsJsonAsync(url, draft)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(url,
            draft with { AssignmentTypeId = Guid.NewGuid() })).StatusCode);
        Assert.Empty((await owner.GetFromJsonAsync<OwnerAssignment[]>(Root + "/api/owned"))!);

        var response = await owner.PostAsJsonAsync(url, draft);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.False(response.Headers.Contains(EventHeader));
        Assert.Equal(AssignmentState.Draft, Assert.Single(
            (await owner.GetFromJsonAsync<OwnerAssignment[]>(Root + "/api/owned"))!).State);
    }

    [Fact]
    public async Task InboxMatchesExactTypeAndSurvivesRetryRestartAndRevocation()
    {
        Guid alpha;
        await using (var host = await Start())
        {
            using var owner = Client(host, Owner);
            using var provider = Client(host, Provider);
            using var other = Client(host, OtherMember);
            using var outsider = Client(host, Outsider);
            alpha = await Create(owner, "synthetic-alpha");
            var beta = await Create(owner, "synthetic-beta");
            await Subscribe(provider, AlphaSource.Type.AssignmentTypeId);
            await Subscribe(provider, AlphaSource.Type.AssignmentTypeId);
            await Subscribe(other, BetaSource.Type.AssignmentTypeId);
            Assert.Equal(HttpStatusCode.NotFound, (await other.PutAsync(SubscriptionPath(AlphaSource.Type.AssignmentTypeId), null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await provider.PutAsync(SubscriptionPath(alpha), null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync(Root + "/api/inbox")).StatusCode);
            Assert.Empty(await Inbox(provider));

            Assert.Equal(HttpStatusCode.OK, (await Publish(owner, alpha, new("Alpha offer", "Alpha summary"))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Publish(owner, alpha, new("Retry", "Retry"))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Publish(owner, beta, new("Beta offer", "Beta summary"))).StatusCode);
            Assert.Equal(alpha, Assert.Single(await Inbox(provider)).AssignmentId);
            Assert.Equal(beta, Assert.Single(await Inbox(other)).AssignmentId);
            Assert.Equal(alpha, Assert.Single((await provider.GetFromJsonAsync<AssignmentListing[]>(Root + "/api/catalog"))!).AssignmentId);
            var inbox = await provider.GetStringAsync(Root + "/api/inbox");
            using var json = JsonDocument.Parse(inbox);
            Assert.Equal(new[] { "assignmentId", "assignmentTypeId", "kind" },
                Assert.Single(json.RootElement.EnumerateArray()).EnumerateObject().Select(property => property.Name).Order());
        }

        await using (var host = await Start())
        {
            using var provider = Client(host, Provider);
            Assert.Equal(alpha, Assert.Single(await Inbox(provider)).AssignmentId);
        }

        await using (var host = await Start(revokedProvider: Provider))
        {
            using var provider = Client(host, Provider);
            Assert.Empty(await Inbox(provider));
            Assert.Empty((await provider.GetFromJsonAsync<AssignmentListing[]>(Root + "/api/catalog"))!);
            Assert.Equal(HttpStatusCode.NotFound, (await Claim(provider, alpha)).StatusCode);
            var subscription = SubscriptionPath(AlphaSource.Type.AssignmentTypeId);
            Assert.Equal(HttpStatusCode.OK, (await provider.DeleteAsync(subscription)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await provider.DeleteAsync(subscription)).StatusCode);
        }

        await using var restored = await Start();
        using var unsubscribed = Client(restored, Provider);
        Assert.Empty(await Inbox(unsubscribed));
    }

    [Fact]
    public async Task ConcurrentAwardsGrantOnlySelectedResourcesAndConsentedContact()
    {
        await using var host = await Start();
        using var owner = Client(host, Owner);
        using var provider = Client(host, Provider);
        using var other = Client(host, OtherMember);
        using var outsider = Client(host, Outsider);
        var id = await Create(owner, "synthetic-beta");
        var path = $"{Root}/{id:D}";
        var api = $"{Root}/api/{id:D}";
        var attachment = path + "/resources/Attachment";
        var type = BetaSource.Type.AssignmentTypeId;
        await Subscribe(provider, type);
        Assert.Equal(HttpStatusCode.NotFound, (await Claim(provider, id)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Publish(owner, id, new("Offer", "Approved summary"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Claim(other, id)).StatusCode);
        await Subscribe(other, type);
        Assert.Equal(HttpStatusCode.OK, (await Claim(provider, id, "provider@example.invalid")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Claim(provider, id, "replacement@example.invalid")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Claim(other, id, "other@example.invalid")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await provider.GetAsync(attachment)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await provider.GetAsync(path + "/handoff")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await provider.GetAsync(api + "/interest")).StatusCode);
        Assert.Equal(new[] { OtherMember, Provider }.Order(),
            (await owner.GetFromJsonAsync<Guid[]>(api + "/interest"))!.Order());
        Assert.Equal(HttpStatusCode.NotFound, (await provider.PostAsJsonAsync(api + "/award",
            new AssignmentAward(Provider, false, true))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(api + "/award",
            new AssignmentAward(Provider, true, true))).StatusCode);

        var candidates = new[] { Provider, OtherMember };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contenders = candidates.Select(candidate => Task.Run(async () =>
        {
            await start.Task;
            using var response = await owner.PostAsJsonAsync(api + "/award",
                new AssignmentAward(candidate, false, true, "owner@example.invalid"));
            return response.StatusCode;
        })).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(contenders);
        var winnerIndex = Array.IndexOf(results, HttpStatusCode.OK);
        Assert.InRange(winnerIndex, 0, 1);
        Assert.Contains(results[1 - winnerIndex], new[] { HttpStatusCode.NotFound, HttpStatusCode.Conflict });
        var winner = winnerIndex == 0 ? provider : other;
        var loser = winnerIndex == 0 ? other : provider;
        Assert.Equal("selected attachment", await winner.GetStringAsync(attachment));
        Assert.Equal(HttpStatusCode.NotFound, (await winner.GetAsync(path + "/resources/Source")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await loser.GetAsync(attachment)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync(attachment)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await loser.GetAsync(path + "/handoff")).StatusCode);
        Assert.Equal("owner@example.invalid", (await winner.GetFromJsonAsync<AssignmentHandoff>(path + "/handoff"))!.SharedContact);
        Assert.Equal(winnerIndex == 0 ? "provider@example.invalid" : "other@example.invalid",
            (await owner.GetFromJsonAsync<AssignmentHandoff>(path + "/handoff"))!.SharedContact);
        Assert.Equal(AssignmentNoticeKind.Awarded, Assert.Single(await Inbox(winner)).Kind);
        Assert.Equal(AssignmentNoticeKind.AwardConfirmed, Assert.Single(await Inbox(owner)).Kind);
        Assert.Empty(await Inbox(loser));
        Assert.Equal(HttpStatusCode.Conflict, (await Withdraw(owner, id)).StatusCode);
        Assert.Equal(AssignmentState.Awarded,
            Assert.Single((await owner.GetFromJsonAsync<OwnerAssignment[]>(Root + "/api/owned"))!).State);

        await using var restarted = await Start(revokedProvider: candidates[winnerIndex]);
        using var revoked = Client(restarted, candidates[winnerIndex]);
        Assert.Empty(await Inbox(revoked));
        Assert.Equal(HttpStatusCode.NotFound, (await revoked.GetAsync(attachment)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await revoked.GetAsync(path + "/handoff")).StatusCode);
    }

    [Fact]
    public async Task OwnerCannotAwardAfterUnsubscribeRoleRevocationOrWithdrawal()
    {
        Guid id;
        await using (var host = await Start())
        {
            using var owner = Client(host, Owner);
            using var provider = Client(host, Provider);
            var type = AlphaSource.Type.AssignmentTypeId;
            id = await Create(owner, "synthetic-alpha");
            await Subscribe(provider, type);
            Assert.Equal(HttpStatusCode.OK, (await Publish(owner, id, new("Offer", "Approved summary"))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Claim(provider, id)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await provider.DeleteAsync(SubscriptionPath(type))).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync($"{Root}/api/{id:D}/award",
                new AssignmentAward(Provider, true, false))).StatusCode);
            await Subscribe(provider, type);
        }

        await using var restarted = await Start(revokedProvider: Provider);
        using var restartedOwner = Client(restarted, Owner);
        var api = $"{Root}/api/{id:D}";
        Assert.Empty((await restartedOwner.GetFromJsonAsync<Guid[]>(api + "/interest"))!);
        Assert.Equal(HttpStatusCode.Conflict, (await restartedOwner.PostAsJsonAsync(api + "/award",
            new AssignmentAward(Provider, true, false))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Withdraw(restartedOwner, id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await restartedOwner.PostAsJsonAsync(api + "/award",
            new AssignmentAward(Provider, true, false))).StatusCode);
    }

    private static string SubscriptionPath(Guid type) => $"{Root}/api/subscriptions/{type:D}";

    private static async Task Subscribe(HttpClient client, Guid type)
    {
        using var response = await client.PutAsync(SubscriptionPath(type), null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<AssignmentNotice[]> Inbox(HttpClient client) =>
        (await client.GetFromJsonAsync<AssignmentNotice[]>(Root + "/api/inbox"))!;

    private static Task<HttpResponseMessage> Claim(HttpClient client, Guid id, string? contact = null) =>
        client.PostAsJsonAsync($"{Root}/api/{id:D}/interest", new AssignmentInterest(contact));

    private static Task<HttpResponseMessage> Publish(HttpClient client, Guid id, DiscoverySummary summary) =>
        client.PostAsJsonAsync($"{Root}/api/{id:D}/publish", summary);

    private static Task<HttpResponseMessage> Withdraw(HttpClient client, Guid id) =>
        client.DeleteAsync($"{Root}/api/{id:D}/publication");

    private static async Task<Guid> Create(HttpClient client, string route)
    {
        using var response = await client.PostAsync($"{Root}/{route}", null);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.False(response.Headers.Contains(EventHeader));
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("assignmentId").GetGuid();
    }

    private static void AssertPublicFields(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(new[] { "assignmentId", "assignmentTypeId", "summary", "title" },
            document.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        foreach (var secret in new[] { PrivateTitle, PrivateDescription, PrivateSource, PrivateAttachment,
                     Owner.ToString("D"), Workspace.ToString("D") })
            Assert.DoesNotContain(secret, json);
    }

    private async Task<WebApplication> Start(Guid? revokedProvider = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.AddProvider(new PrivateDataGuard());
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("test", null);
        builder.Services.AddAuthorization();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddScoped<IAssignmentActor, TestActor>();
        builder.Services.AddSingleton<IAssignmentWorkspaceAccess, TestAccess>();
        builder.Services.AddSingleton<IAssignmentProviderEligibility>(new TestAccess(revokedProvider));
        builder.Services.AddSingleton<IAssignmentResourceAccess, BetaResources>();
        builder.Services.AddScoped<IAssignmentPublishedHandler, EventProbe>();
        builder.Services.AddAssignments(directory, AlphaSource.Type, BetaSource.Type);

        var app = builder.Build();
        app.MapAssignments();
        AlphaSource.Map(app);
        BetaSource.Map(app);
        await app.StartAsync();
        return app;
    }

    private static HttpClient Client(WebApplication host, Guid user)
    {
        var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("Test-User", user.ToString("D"));
        return client;
    }

    public void Dispose()
    {
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

    private static class AlphaSource
    {
        public static readonly AssignmentType Type = new(Guid.Parse("56d52f89-1649-4694-9aae-ab8fc58ea755"), "Alpha");

        public static void Map(WebApplication host) =>
            host.MapPost("/workspaces/{workspaceId:guid}/assignments/synthetic-alpha",
                (Guid workspaceId, AssignmentOperations assignments) => DraftResult(assignments.CreateDraft(workspaceId,
                    new(Type.AssignmentTypeId, PrivateTitle, PrivateDescription, SourceReference: PrivateSource))))
                .RequireAuthorization();
    }

    private static class BetaSource
    {
        public static readonly AssignmentType Type = new(Guid.Parse("38e7a400-aca2-455a-92c4-56a8019dba4d"), "Beta");

        public static void Map(WebApplication host) =>
            host.MapPost("/workspaces/{workspaceId:guid}/assignments/synthetic-beta",
                (Guid workspaceId, AssignmentOperations assignments) => DraftResult(assignments.CreateDraft(workspaceId,
                    new(Type.AssignmentTypeId, PrivateTitle, PrivateDescription, AttachmentReference: PrivateAttachment))))
                .RequireAuthorization();
    }

    private static IResult DraftResult(AssignmentResult result) => result.Outcome == AssignmentOutcome.Success
        ? Results.Json(new { result.AssignmentId }, statusCode: StatusCodes.Status201Created)
        : Results.NotFound();

    private sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Guid.TryParse(Request.Headers["Test-User"], out var user))
                return Task.FromResult(AuthenticateResult.NoResult());

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.ToString("D"))], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    private sealed class TestActor(IHttpContextAccessor context) : IAssignmentActor
    {
        public Guid? UserId => Guid.TryParse(context.HttpContext?.User.FindFirstValue(ClaimTypes.NameIdentifier), out var user)
            ? user : null;
    }

    private sealed class TestAccess(Guid? revokedProvider = null) : IAssignmentWorkspaceAccess, IAssignmentProviderEligibility
    {
        public bool CanAccess(Guid userId, Guid workspaceId) =>
            (workspaceId == Workspace || workspaceId == OtherWorkspace) &&
            (userId == Owner || userId == Provider || userId == OtherMember);

        public bool IsEligible(Guid userId, Guid workspaceId, Guid assignmentTypeId) =>
            userId != revokedProvider &&
            ((userId == Provider && assignmentTypeId == AlphaSource.Type.AssignmentTypeId) ||
             ((userId == Provider || userId == OtherMember) && assignmentTypeId == BetaSource.Type.AssignmentTypeId));
    }

    private sealed class BetaResources : IAssignmentResourceAccess
    {
        public Guid AssignmentTypeId => BetaSource.Type.AssignmentTypeId;

        public ValueTask<Stream?> OpenReadAsync(AssignmentResourceGrant grant, CancellationToken cancellationToken) =>
            ValueTask.FromResult<Stream?>(grant.WorkspaceId == Workspace && grant.OwnerId == Owner &&
                grant.Resource == AssignmentResource.Attachment && grant.OpaqueReference == PrivateAttachment
                ? new MemoryStream(Encoding.UTF8.GetBytes("selected attachment"))
                : null);
    }

    private sealed class EventProbe(IHttpContextAccessor context) : IAssignmentPublishedHandler
    {
        public ValueTask HandleAsync(AssignmentPublished publication)
        {
            var response = context.HttpContext!.Response;
            Assert.False(response.Headers.ContainsKey(EventHeader));
            response.Headers[EventHeader] = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
                publication, JsonSerializerOptions.Web));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PrivateDataGuard : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new PrivateDataLogger();
        public void Dispose() { }

        private sealed class PrivateDataLogger : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var message = formatter(state, exception);
                Assert.DoesNotContain("private-title", message);
                Assert.DoesNotContain(PrivateDescription, message);
                Assert.DoesNotContain(PrivateSource, message);
                Assert.DoesNotContain(PrivateAttachment, message);
            }
        }
    }
}
