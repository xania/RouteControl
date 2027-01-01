using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.TestHost;
using RouteControl.Domain;
using Xunit;

namespace RouteControl.Tests;

public sealed partial class SignInTests
{
    [Fact]
    public async Task WorkspaceFreeUserCanFilterDemoPickupsAndClearTheRadius()
    {
        var demo = MarkDemoRoot("radius");
        BuildDemo(demo, DemoFixture);
        await using var app = await Start(demo: demo);
        using var client = app.GetTestClient();
        var boundary = PickupRadius.DistanceKm(new(0, 0), new(0, 1));
        Assert.Equal(111.19508, boundary, 5);
        var search = $"/marketplace?place=Alder%20depot&radius={boundary.ToString("R", CultureInfo.InvariantCulture)}";
        await Expect(Get(client, search, ""), HttpStatusCode.Redirect);
        var session = await SignIn(client, "bob");
        Assert.Empty(await Workspaces(client, session));

        using var filtered = await Get(client, search, session);
        filtered.EnsureSuccessStatusCode();
        var html = await filtered.Content.ReadAsStringAsync();
        Assert.Contains("<h3>Alder depot to Fern depot</h3>", html);
        Assert.Contains("<h3>Birch depot to Willow depot</h3>", html);
        Assert.Contains("<h3>Fern depot to Willow depot</h3>", html);
        Assert.DoesNotContain("<h3>Willow depot to Alder depot</h3>", html);
        Assert.DoesNotContain("<h3>Unsurveyed depot", html);
        Assert.DoesNotContain("Fictional dispatcher", html);
        Assert.DoesNotContain("Training dispatch", html);
        Assert.DoesNotContain("10000000-0000-4000-8000-000000000001", html);
        Assert.DoesNotContain("20000000-0000-4000-8000-000000000001", html);
        Assert.Contains("href=\"/marketplace\">Clear filter", html);
        var headings = new[] { "Alder depot to Fern depot", "Birch depot to Willow depot", "Fern depot to Willow depot" };
        Assert.Equal(headings.Reverse(), OfferHeadings(html));

        using var oldest = await Get(client, search + "&sort=oldest", session);
        oldest.EnsureSuccessStatusCode();
        var oldestHtml = await oldest.Content.ReadAsStringAsync();
        Assert.Equal(headings, OfferHeadings(oldestHtml));
        Assert.Contains("value=\"oldest\" selected", oldestHtml);
        Assert.Contains("href=\"/marketplace?sort=oldest\">Clear filter", oldestHtml);

        var justShort = Math.BitDecrement(boundary).ToString("R", CultureInfo.InvariantCulture);
        using var belowBoundary = await Get(client, $"/marketplace?centre=0%2C0&radius={justShort}", session);
        belowBoundary.EnsureSuccessStatusCode();
        Assert.DoesNotContain("<h3>Fern depot", await belowBoundary.Content.ReadAsStringAsync());

        using var smaller = await Get(client, "/marketplace?centre=0%2C0&radius=1", session);
        smaller.EnsureSuccessStatusCode();
        var smallerHtml = await smaller.Content.ReadAsStringAsync();
        Assert.Contains("<h3>Alder depot to Fern depot</h3>", smallerHtml);
        Assert.DoesNotContain("<h3>Birch depot", smallerHtml);
        Assert.DoesNotContain("<h3>Unsurveyed depot", smallerHtml);

        using var cleared = await Get(client, "/marketplace", session);
        cleared.EnsureSuccessStatusCode();
        var all = await cleared.Content.ReadAsStringAsync();
        Assert.Contains("<h3>Willow depot to Alder depot</h3>", all);
        Assert.Contains("<h3>Unsurveyed depot to Fern depot</h3>", all);

        foreach (var (query, message) in new[]
        {
            ("place=Training%20depot&radius=1", "Multiple locations matched"),
            ("place=%3Cunknown%3E&radius=1", "No location found"),
            ("radius=1", "Enter either a place or coordinates"),
            ("centre=91%2C0&radius=1", "Enter valid latitude and longitude"),
            ("centre=0%2C0&radius=-1", "positive, finite radius"),
            ("centre=0%2C0&radius=0", "positive, finite radius"),
            ("centre=0%2C0&radius=NaN", "positive, finite radius"),
            ("centre=0%2C0&radius=1e999", "positive, finite radius"),
            ("centre=0%2C0&radius=abc", "positive, finite radius"),
            ("centre=0%2C0&radius=1&radius=2", "single value")
        })
        {
            using var response = await Get(client, "/marketplace?" + query, session);
            response.EnsureSuccessStatusCode();
            var error = await response.Content.ReadAsStringAsync();
            Assert.Contains(message, error);
            Assert.DoesNotContain("<unknown>", error);
            Assert.DoesNotContain("<h3>Alder depot", error);
        }
    }

    [Fact]
    public void GreatCircleDistanceHandlesCoordinateBoundsAndLongitudeWraparound()
    {
        Assert.Equal(0, PickupRadius.DistanceKm(new(90, -180), new(90, 180)));
        Assert.Equal(0, PickupRadius.DistanceKm(new(-90, -180), new(-90, 45)));
        Assert.Equal(0, PickupRadius.DistanceKm(new(0, -180), new(0, 180)));
        var acrossDateLine = PickupRadius.DistanceKm(new(0, 179.5), new(0, -179.5));
        Assert.Equal(PickupRadius.DistanceKm(new(0, 0), new(0, 1)), acrossDateLine);
        Assert.Equal(acrossDateLine, PickupRadius.DistanceKm(new(0, -179.5), new(0, 179.5)));
        Assert.Equal(20015.11444, PickupRadius.DistanceKm(new(-90, 0), new(90, 180)), 5);
    }

    [Theory]
    [InlineData(-90.01, 0)]
    [InlineData(0, 180.01)]
    [InlineData(double.NaN, 0)]
    [InlineData(0, double.PositiveInfinity)]
    public void CoordinatesRejectOutOfRangeAndNonfiniteValues(double latitude, double longitude) =>
        Assert.Throws<ArgumentException>(() => new GeoCoordinates(latitude, longitude));
}
