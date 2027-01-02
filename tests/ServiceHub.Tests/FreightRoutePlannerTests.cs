using ServiceHub.Domain;
using Xunit;

namespace ServiceHub.Tests;

public sealed class FreightRoutePlannerTests
{
    private static DateTimeOffset At(int minutes) =>
        new DateTimeOffset(2026, 1, 1, 8, 0, 0, TimeSpan.Zero).AddMinutes(minutes);

    [Fact]
    public void ExhaustiveSearchReturnsEveryFeasibleOrderAndRanksByNet()
    {
        var first = Candidate(1, "A", "B", 10, 60, null, 65, 100);
        var second = Candidate(2, "B", "A", 20, 40, 35, 65, 130);
        var third = Candidate(3, "C", "D", 0, 60, null, 65, 250);
        var request = new FreightRouteRequest("Depot", At(0), At(70), "EUR", [first, second, third]);

        var result = FreightRoutePlanner.Plan(request, Travel, Cost);
        Assert.Equal(FreightSearchCoverage.Exhaustive, result.Coverage);

        // C and D are disconnected from A and B. Both permutations of A and B fit.
        Assert.Equal(new[] { "1,2", "2,1", "2", "1", "3" }, result.Itineraries.Select(Order));
        Assert.Equal(new[] { 205m, 180m, 88m, 83m, -18m }, result.Itineraries.Select(route => route.Net));
        var best = result.Itineraries[0];
        Assert.Equal(230m, best.Gross);
        Assert.Equal(25m, best.Costs);
        Assert.Equal("EUR", best.Currency);
        Assert.Equal(new[] { At(10), At(25) }, best.Stops.Select(stop => stop.PickupAt));
        Assert.Equal(new[] { At(25), At(40) }, best.Stops.Select(stop => stop.DeliveredAt));
        var reverse = result.Itineraries[1];
        Assert.Equal(new[] { At(20), At(38) }, reverse.Stops.Select(stop => stop.PickupAt));
        Assert.Equal(new[] { At(38), At(53) }, reverse.Stops.Select(stop => stop.DeliveredAt));
        Assert.Collection(best.Stops.SelectMany(stop => stop.Segments),
            segment => Assert.Equal(new(FreightSegmentKind.EmptyTravel, "Depot", "A", At(0), At(5), 2), segment),
            segment => Assert.Equal(new(FreightSegmentKind.Wait, "A", "A", At(5), At(10), 0), segment),
            segment => Assert.Equal(new(FreightSegmentKind.Loading, "A", "A", At(10), At(12), 0), segment),
            segment => Assert.Equal(new(FreightSegmentKind.LoadedTravel, "A", "B", At(12), At(22), 2), segment),
            segment => Assert.Equal(new(FreightSegmentKind.Unloading, "B", "B", At(22), At(25), 0), segment),
            segment => Assert.Equal(new(FreightSegmentKind.Loading, "B", "B", At(25), At(27), 0), segment),
            segment => Assert.Equal(new(FreightSegmentKind.LoadedTravel, "B", "A", At(27), At(37), 2), segment),
            segment => Assert.Equal(new(FreightSegmentKind.Unloading, "A", "A", At(37), At(40), 0), segment));

        var repeat = FreightRoutePlanner.Plan(request with { Candidates = [third, second, first] }, Travel, Cost);
        Assert.Equal(result.Coverage, repeat.Coverage);
        Assert.Equal(result.Itineraries.Select(Order), repeat.Itineraries.Select(Order));
        Assert.Equal(result.Itineraries.Select(route => route.Net), repeat.Itineraries.Select(route => route.Net));
        Assert.Equal(result.Itineraries.SelectMany(route => route.Stops).SelectMany(stop => stop.Segments),
            repeat.Itineraries.SelectMany(route => route.Stops).SelectMany(stop => stop.Segments));
    }

    [Fact]
    public void StartAndHorizonDetermineWhetherPickupAndDeliveryFit()
    {
        var offer = Candidate(1, "A", "B", 0, 5, 17, 20, 100);
        var request = new FreightRouteRequest("Depot", At(0), At(20), "EUR", [offer]);

        var stop = Assert.Single(Assert.Single(FreightRoutePlanner.Plan(request, Travel, Cost).Itineraries).Stops);
        Assert.Equal(At(5), stop.PickupAt);
        Assert.Equal(At(20), stop.DeliveredAt);
        Assert.Empty(FreightRoutePlanner.Plan(request with { StartsAt = At(1) }, Travel, Cost).Itineraries);
        Assert.Empty(FreightRoutePlanner.Plan(request with { StartLocation = "C" }, Travel, Cost).Itineraries);
        Assert.Empty(FreightRoutePlanner.Plan(request with { HorizonEndsAt = At(19) }, Travel, Cost).Itineraries);

        var missedDelivery = Candidate(2, "A", "B", 0, 5, null, 19, 100);
        Assert.Empty(FreightRoutePlanner.Plan(request with { Candidates = [missedDelivery] }, Travel, Cost).Itineraries);

        var atOrigin = FreightRoutePlanner.Plan(request with { StartLocation = "A", StartsAt = At(1) }, Travel, Cost);
        var waiting = Assert.Single(Assert.Single(atOrigin.Itineraries).Stops);
        Assert.Equal(At(1), waiting.PickupAt);
        Assert.Contains(new(FreightSegmentKind.Wait, "B", "B", At(13), At(17), 0), waiting.Segments);
    }

    [Fact]
    public void BudgetReportsIncompleteSearchOnlyWhenAnExtensionIsSkipped()
    {
        var first = Candidate(1, "A", "B", 0, 60, null, 70, 100);
        var second = Candidate(2, "B", "A", 0, 60, null, 70, 100);
        var request = new FreightRouteRequest("Depot", At(0), At(70), "EUR", [second, first], MaxExtensions: 1);

        var result = FreightRoutePlanner.Plan(request, Travel, Cost);
        Assert.Equal(FreightSearchCoverage.BudgetLimited, result.Coverage);
        Assert.Equal("1", Order(Assert.Single(result.Itineraries)));
        Assert.Equal(FreightSearchCoverage.Exhaustive,
            FreightRoutePlanner.Plan(request with { MaxExtensions = 4 }, Travel, Cost).Coverage);
    }

    [Fact]
    public void RejectsMixedCurrenciesAndDuplicateOfferIds()
    {
        var first = Candidate(1, "A", "B", 0, 60, null, 70, 100);
        var request = new FreightRouteRequest("Depot", At(0), At(70), "USD", [first]);

        Assert.Throws<ArgumentException>(() => FreightRoutePlanner.Plan(request, Travel, Cost));
        Assert.Throws<ArgumentException>(() =>
            FreightRoutePlanner.Plan(request with { Currency = "EUR", Candidates = [first, first] }, Travel, Cost));
    }

    private static FreightRouteCandidate Candidate(int id, string origin, string destination,
        int pickupStart, int pickupEnd, int? deliveryStart, int deliveryEnd, decimal gross)
    {
        var offer = FreightOffer.Create(new(new Guid(id, 0, 0, new byte[8])),
            new(new Guid(99, 0, 0, new byte[8])),
            new(origin, destination, new(At(pickupStart), At(pickupEnd)),
                new(deliveryStart is { } start ? At(start) : null, At(deliveryEnd)),
                new(gross, "EUR"), new("Fixture goods", null)), At(-60));
        return new(offer, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(3));
    }

    private static FreightTravel? Travel(string from, string to) => (from, to) switch
    {
        ("Depot", "A") => new(TimeSpan.FromMinutes(5), 2),
        ("Depot", "B") => new(TimeSpan.FromMinutes(5), 8),
        ("Depot", "C") => new(TimeSpan.FromMinutes(5), 130),
        ("A", "B") or ("B", "A") => new(TimeSpan.FromMinutes(10), 2),
        ("C", "D") => new(TimeSpan.FromMinutes(10), 2),
        _ => null
    };

    private static decimal Cost(FreightSegmentKind kind, TimeSpan duration, decimal kilometers) =>
        kind switch
        {
            FreightSegmentKind.EmptyTravel => 2 * kilometers,
            FreightSegmentKind.LoadedTravel => 4 * kilometers,
            FreightSegmentKind.Wait => duration.Ticks / TimeSpan.TicksPerMinute,
            _ => 0
        };

    private static string Order(FreightItinerary route) =>
        string.Join(",", route.Stops.Select(stop => stop.OfferId.Value.ToByteArray()[0]));
}
