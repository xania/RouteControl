using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ServiceHub.Domain;
using ServiceHub.Storage;
using Xunit;

namespace ServiceHub.Tests;

public sealed partial class SignInTests
{
    [Fact]
    public async Task PlanningUsesSharedOffersAndPrivateFactsWithAuthorizationBeforeStorage()
    {
        var first = new WorkspaceId(Guid.NewGuid());
        var second = new WorkspaceId(Guid.NewGuid());
        await using var app = await Start(planning: new FixturePlanningEntitlement(first, second));
        using var client = app.GetTestClient();
        var alice = await SignIn(client, "alice");
        var bob = await SignIn(client, "bob");
        var aliceForm = await FormCredentials(client, alice);
        var bobForm = await FormCredentials(client, bob);
        var aliceId = (await GetProfile(client, alice)).Id;
        var bobId = (await GetProfile(client, bob)).Id;
        var storage = app.Services.GetRequiredService<IWorkspaceStorage>();
        var registry = app.Services.GetRequiredService<SqliteUsers>();
        storage.Provision(first);
        storage.Provision(second);
        registry.RegisterWorkspace(aliceId, first, "First");
        registry.RegisterWorkspace(bobId, second, "Second");

        var start = DateTimeOffset.Parse("2030-01-02T08:00:00Z");
        var catalogue = app.Services.GetRequiredService<FreightMarketplace>();
        var offer = catalogue.Publish(aliceId, new("Pickup", "Delivery", new(start, start.AddHours(4)),
            new(null, start.AddHours(6)), new(300, "EUR"), new("Synthetic freight", "Ignored in preview"))
            { PickupCoordinates = new(52, 5) });
        var preview = new PlanningPreview([offer.Id.Value], "Depot", start, start.AddHours(6), "EUR", 20, 1);
        var facts = new PlanningFacts(TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(15),
            [new("Depot", "Pickup", TimeSpan.FromMinutes(30), 15),
             new("Pickup", "Delivery", TimeSpan.FromHours(1), 50)]);
        var otherFacts = facts with { Loading = TimeSpan.FromMinutes(45) };

        await Expect(Send(HttpMethod.Post, first, "preview", preview, alice, aliceForm), HttpStatusCode.Conflict);
        await Expect(Send(HttpMethod.Put, first, "facts", facts, alice, null), HttpStatusCode.BadRequest);
        await Expect(Send(HttpMethod.Put, first, "facts", facts, alice, aliceForm), HttpStatusCode.NoContent);
        await Expect(Send(HttpMethod.Put, second, "facts", otherFacts, bob, bobForm), HttpStatusCode.NoContent);
        await Expect(Send(HttpMethod.Put, first, "facts", otherFacts, bob, bobForm), HttpStatusCode.NotFound);
        await Expect(Send(HttpMethod.Post, first, "preview", preview with { OfferIds = [Guid.NewGuid()] }, alice, aliceForm),
            HttpStatusCode.BadRequest);

        await CheckPreview(first, alice, aliceForm, start.AddHours(2), 105);
        await CheckPreview(second, bob, bobForm, start.AddHours(2.5), 115);
        var unchanged = Assert.Single(catalogue.List());
        Assert.Equal(offer.Details, unchanged.Details);
        Assert.Equal(offer.Id, unchanged.Id);

        // An attempted open now fails, so denial proves the request stopped before storage.
        File.Delete(DatabaseFile(first.ToString()));
        await Expect(Send(HttpMethod.Post, first, "preview", preview, null, null), HttpStatusCode.Unauthorized);
        await Expect(Send(HttpMethod.Post, first, "preview", preview, bob, bobForm), HttpStatusCode.NotFound);
        await Expect(Send(HttpMethod.Post, first, "preview", preview, alice, aliceForm), HttpStatusCode.ServiceUnavailable);

        async Task CheckPreview(WorkspaceId workspace, string user, (string Cookie, string Token) form,
            DateTimeOffset delivery, decimal costs)
        {
            using var response = await Send(HttpMethod.Post, workspace, "preview", preview, user, form);
            response.EnsureSuccessStatusCode();
            Assert.True(response.Headers.CacheControl?.NoStore);
            var result = (await response.Content.ReadFromJsonAsync<FreightRouteResult>())!;
            var route = Assert.Single(result.Itineraries);
            var stop = Assert.Single(route.Stops);
            Assert.Equal(offer.Id, stop.OfferId);
            Assert.Equal(start.AddMinutes(30), stop.PickupAt);
            Assert.Equal(delivery, stop.DeliveredAt);
            Assert.Equal(300, route.Gross);
            Assert.Equal(costs, route.Costs);
            Assert.Equal(300 - costs, route.Net);
        }

        Task<HttpResponseMessage> Send(HttpMethod method, WorkspaceId workspace, string action, object payload,
            string? user, (string Cookie, string Token)? form) =>
            PlanningRequest(client, method, workspace.ToString(), action, payload, user, form);
    }

    [Fact]
    public async Task DefaultPlanningEntitlementDeniesEvenWorkspaceAdministratorsBeforeStorage()
    {
        await using var app = await Start();
        using var client = app.GetTestClient();
        var alice = await SignIn(client, "alice");
        var form = await FormCredentials(client, alice);
        await Expect(Post(client, "/workspaces", alice, form, "Private"), HttpStatusCode.Redirect);
        var workspace = Assert.Single(await Workspaces(client, alice)).Id;
        File.Delete(DatabaseFile(workspace));
        var preview = new PlanningPreview([Guid.NewGuid()], "Depot", DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch.AddHours(1), "EUR", 0, 0);
        await Expect(PlanningRequest(client, HttpMethod.Post, workspace, "preview", preview, alice, form),
            HttpStatusCode.NotFound);
        await Expect(PlanningRequest(client, HttpMethod.Put, workspace, "facts",
            new PlanningFacts(TimeSpan.Zero, TimeSpan.Zero, []), alice, form), HttpStatusCode.NotFound);
    }

    private static async Task<HttpResponseMessage> PlanningRequest(HttpClient client, HttpMethod method,
        string workspace, string action, object payload, string? session, (string Cookie, string Token)? form)
    {
        using var request = new HttpRequestMessage(method, $"https://localhost/workspaces/{workspace}/planning/{action}")
        {
            Content = JsonContent.Create(payload)
        };
        if (form is { } credentials)
        {
            request.Headers.Add("RequestVerificationToken", credentials.Token);
            session += "; " + credentials.Cookie;
        }
        if (session is not null)
            request.Headers.Add("Cookie", session);
        return await client.SendAsync(request);
    }

    private sealed class FixturePlanningEntitlement(WorkspaceId first, WorkspaceId second) : IPlanningEntitlement
    {
        public bool Allows(UserId user, WorkspaceId workspace) => workspace == first || workspace == second;
    }
}
