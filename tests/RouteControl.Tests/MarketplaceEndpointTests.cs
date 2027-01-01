using System.Net;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using RouteControl.Domain;
using Xunit;

namespace RouteControl.Tests;

public sealed partial class SignInTests
{
    [Fact]
    public async Task PublicationTimesSurviveRestartAndSortWithOrWithoutRadius()
    {
        var earlier = new DateTimeOffset(2027, 1, 1, 9, 0, 0, TimeSpan.Zero);
        var later = earlier.AddTicks(1);
        await using (var app = await Start(clock: new FixedPublicationClock(earlier)))
        {
            using var client = app.GetTestClient();
            var alice = await SignIn(client, "alice");
            var form = await FormCredentials(client, alice);
            await Expect(MarketplacePost(client, alice, form, "publishedAt", "1900-01-01T00:00:00Z"),
                HttpStatusCode.Redirect);
            await Expect(MarketplacePost(client, alice, form, "origin", "Second origin"), HttpStatusCode.Redirect);
        }

        await using (var app = await Start(clock: new FixedPublicationClock(later)))
        {
            using var client = app.GetTestClient();
            var bob = await SignIn(client, "bob");
            await Expect(MarketplacePost(client, bob, await FormCredentials(client, bob), "origin", "Fresh origin"),
                HttpStatusCode.Redirect);
        }

        await using var restarted = await Start();
        using var browser = restarted.GetTestClient();
        var session = await SignIn(browser, "bob");
        Assert.Empty(await Workspaces(browser, session));
        var repository = restarted.Services.GetRequiredService<IFreightOfferRepository>();
        var offers = repository.List();
        var fresh = Assert.Single(offers, offer => offer.Details.Origin == "Fresh origin");
        Assert.Equal(later, fresh.PublishedAt);
        Assert.Equal((await GetProfile(browser, session)).Id, fresh.Owner);
        var tied = offers.Where(offer => offer.Id != fresh.Id).OrderBy(offer => offer.Id.Value).ToArray();
        Assert.Equal(2, tied.Length);
        Assert.All(tied, offer =>
        {
            Assert.Equal(earlier, offer.PublishedAt);
            Assert.Equal(TimeSpan.Zero, offer.PublishedAt.Offset);
            Assert.NotEqual(fresh.Owner, offer.Owner);
        });
        var duplicate = FreightOffer.Create(tied[0].Id, tied[0].Owner, tied[0].Details, later);
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => repository.Add(duplicate));
        Assert.Equal(earlier, Assert.Single(repository.List(), offer => offer.Id == duplicate.Id).PublishedAt);

        foreach (var prefix in new[] { "/marketplace?", "/marketplace?centre=51.9%2C4.5&radius=1&" })
        {
            foreach (var sort in new[] { "", "newest", "oldest" })
            {
                var url = sort.Length == 0 ? prefix.TrimEnd('?', '&') : prefix + "sort=" + sort;
                using var response = await Get(browser, url, session);
                response.EnsureSuccessStatusCode();
                var html = await response.Content.ReadAsStringAsync();
                var ordered = sort == "oldest" ? tied.Append(fresh) : tied.Prepend(fresh);
                Assert.Equal(ordered.Select(offer =>
                    System.Text.Encodings.Web.HtmlEncoder.Default.Encode(offer.Details.Origin) + " to Antwerp"),
                    OfferHeadings(html));
                Assert.Contains("datetime=\"2027-01-01T09:00:00.0000001Z\"", html);
                Assert.DoesNotContain(tied[0].Owner.Value.ToString("D"), html);
                Assert.DoesNotContain("1900-01-01", html);
            }
        }
    }

    private static IEnumerable<string> OfferHeadings(string html) =>
        System.Text.RegularExpressions.Regex.Matches(html, "<h3>(.*?)</h3>").Select(match => match.Groups[1].Value);

    private sealed class FixedPublicationClock(DateTimeOffset instant) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => instant;
    }

    [Fact]
    public async Task MarketplaceSharesOnlyOfferDetailsAcrossAccountsAndRestarts()
    {
        string aliceId;
        await using (var app = await Start())
        {
            using var client = app.GetTestClient();
            var alice = await SignIn(client, "alice");
            var bob = await SignIn(client, "bob");
            var aliceProfile = await GetProfile(client, alice);
            var bobProfile = await GetProfile(client, bob);
            aliceId = aliceProfile.Id.Value.ToString("D");
            Assert.NotEqual(aliceProfile.Id, bobProfile.Id);
            Assert.Empty(await Workspaces(client, alice));
            Assert.Empty(await Workspaces(client, bob));

            using var dashboard = await Get(client, "/dashboard", alice);
            Assert.Contains("href=\"/marketplace\"", await dashboard.Content.ReadAsStringAsync());
            using var browse = await Get(client, "/marketplace", alice);
            browse.EnsureSuccessStatusCode();
            var form = (Cookie(browse), Field(await browse.Content.ReadAsStringAsync(), "__RequestVerificationToken"));

            await Expect(MarketplacePost(client, alice, form, "deliveryStart", "2027-02-02T09:00"),
                HttpStatusCode.Redirect);
            await Expect(MarketplacePost(client, alice, form, "owner", bobProfile.Id.Value.ToString("D")),
                HttpStatusCode.Redirect);

            var offers = app.Services.GetRequiredService<IFreightOfferRepository>().List();
            Assert.Equal(2, offers.Count);
            Assert.All(offers, offer => Assert.Equal(aliceProfile.Id, offer.Owner));
            Assert.Single(offers, offer => offer.Details.Delivery.StartsAt is null);
            Assert.Single(offers, offer => offer.Details.Delivery.StartsAt is not null);

            await Expect(Post(client, "/workspaces", alice, form, "Private workspace"), HttpStatusCode.Redirect);
            var workspace = Assert.Single(await Workspaces(client, alice));
            await Expect(WriteRecord(client, workspace.Id, alice, "Private freight record"), HttpStatusCode.NoContent);
            await AssertMarketplaceListing(client, bob, aliceId, workspace.Id);
        }

        await using var restarted = await Start();
        using var restartedClient = restarted.GetTestClient();
        var restartedBob = await SignIn(restartedClient, "bob");
        Assert.Empty(await Workspaces(restartedClient, restartedBob));
        await AssertMarketplaceListing(restartedClient, restartedBob, aliceId);
    }

    [Fact]
    public async Task MarketplaceRejectsAnonymousRequestsInvalidAntiforgeryAndInvalidOffers()
    {
        await using var app = await Start();
        using var client = app.GetTestClient();
        using var anonymousBrowse = await Get(client, "/marketplace", "");
        Assert.Equal(HttpStatusCode.Redirect, anonymousBrowse.StatusCode);
        Assert.Equal("/login", anonymousBrowse.Headers.Location!.AbsolutePath);
        var alice = await SignIn(client, "alice");
        var form = await FormCredentials(client, alice);
        await Expect(MarketplacePost(client, "", form), HttpStatusCode.Redirect);
        await Expect(MarketplacePost(client, alice, null), HttpStatusCode.BadRequest);
        var bob = await SignIn(client, "bob");
        await Expect(MarketplacePost(client, bob, form), HttpStatusCode.BadRequest);
        await Expect(Get(client, "/modules/example", alice), HttpStatusCode.Forbidden);

        foreach (var (field, invalid) in new[]
        {
            ("pickupEnd", "2027-02-01T07:00"),
            ("deliveryStart", "2027-02-03T09:00"),
            ("deliveryEnd", "2027-02-02"),
            ("amount", "-1"),
            ("amount", "-0.00000000000000000000000000001"),
            ("amount", "0.00000000000000000000000000001"),
            ("amount", "100.000000000000000000000000001"),
            ("currency", "EU"),
            ("pickupCoordinates", ""),
            ("pickupCoordinates", "91, 0"),
            ("pickupCoordinates", "0, NaN"),
            ("description", "")
        })
        {
            using var response = await MarketplacePost(client, alice, form, field, invalid);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.False(string.IsNullOrWhiteSpace(await response.Content.ReadAsStringAsync()));
        }
        Assert.Empty(app.Services.GetRequiredService<IFreightOfferRepository>().List());
    }

    private static async Task AssertMarketplaceListing(HttpClient client, string session, string aliceId,
        string? workspaceId = null)
    {
        using var response = await Get(client, "/marketplace", session);
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Rotterdam &lt;port&gt; to Antwerp", html);
        Assert.Contains("2027-02-01 08:00:00Z to 2027-02-01 10:00:00Z", html);
        Assert.Contains("2027-02-02 09:00:00Z to 2027-02-02 12:00:00Z", html);
        Assert.Contains("By 2027-02-02 12:00:00Z", html);
        Assert.Contains("125.50 EUR", html);
        Assert.Contains("Pallets &amp; crates", html);
        Assert.Contains("Liftgate", html);
        Assert.DoesNotContain("<port>", html);
        Assert.DoesNotContain(aliceId, html);
        Assert.DoesNotContain("shared@example.test", html);
        Assert.DoesNotContain("&lt;Alice&gt;", html);
        Assert.DoesNotContain("Private workspace", html);
        Assert.DoesNotContain("Private freight record", html);
        if (workspaceId is not null)
        {
            Assert.DoesNotContain(workspaceId, html);
        }
    }

    private static async Task<HttpResponseMessage> MarketplacePost(HttpClient client, string session,
        (string Cookie, string Token)? form, string? field = null, string? value = null)
    {
        var fields = new Dictionary<string, string>
        {
            ["origin"] = "Rotterdam <port>",
            ["pickupCoordinates"] = "51.9, 4.5",
            ["destination"] = "Antwerp",
            ["pickupStart"] = "2027-02-01T08:00",
            ["pickupEnd"] = "2027-02-01T10:00",
            ["deliveryEnd"] = "2027-02-02T12:00",
            ["amount"] = "125.50",
            ["currency"] = "EUR",
            ["description"] = "Pallets & crates",
            ["vehicleRequirements"] = "Liftgate"
        };
        if (field is not null)
        {
            fields[field] = value!;
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://localhost/marketplace");
        if (form is { } credentials)
        {
            fields["__RequestVerificationToken"] = credentials.Token;
            session = session.Length == 0 ? credentials.Cookie : session + "; " + credentials.Cookie;
        }
        request.Headers.Add("Cookie", session);
        request.Content = new FormUrlEncodedContent(fields);
        return await client.SendAsync(request);
    }
}
