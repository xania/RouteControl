using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace ServiceHub.Domain;

internal sealed record PlanningLeg(string From, string To,
    [property: JsonRequired] TimeSpan Duration, [property: JsonRequired] decimal Kilometers);

internal sealed record PlanningFacts([property: JsonRequired] TimeSpan Loading,
    [property: JsonRequired] TimeSpan Unloading, ImmutableArray<PlanningLeg> Legs)
{
    public bool IsValid() =>
        Loading >= TimeSpan.Zero && Unloading >= TimeSpan.Zero && !Legs.IsDefault &&
        Legs.All(leg => leg is not null && !string.IsNullOrWhiteSpace(leg.From) &&
            !string.IsNullOrWhiteSpace(leg.To) && leg.From != leg.To &&
            leg.Duration >= TimeSpan.Zero && leg.Kilometers >= 0) &&
        Legs.Select(leg => (leg.From, leg.To)).Distinct().Count() == Legs.Length;
}

internal sealed record PlanningPreview(
    ImmutableArray<Guid> OfferIds, string StartLocation, [property: JsonRequired] DateTimeOffset StartsAt,
    [property: JsonRequired] DateTimeOffset HorizonEndsAt, string Currency,
    [property: JsonRequired] decimal CostPerHour, [property: JsonRequired] decimal CostPerKilometer)
{
    public bool IsValid() =>
        !OfferIds.IsDefaultOrEmpty && OfferIds.Length <= FreightRoutePlanner.MaxCandidates &&
        !OfferIds.Contains(Guid.Empty) && OfferIds.Distinct().Count() == OfferIds.Length &&
        !string.IsNullOrWhiteSpace(StartLocation) && StartsAt <= HorizonEndsAt &&
        Currency is { Length: 3 } && Currency.All(character => character is >= 'A' and <= 'Z') &&
        CostPerHour >= 0 && CostPerKilometer >= 0;

    public FreightRouteResult Calculate(ImmutableArray<FreightOffer> offers, PlanningFacts facts)
    {
        var travel = facts.Legs.ToImmutableDictionary(leg => (leg.From, leg.To),
            leg => new FreightTravel(leg.Duration, leg.Kilometers));
        var candidates = offers.Select(offer => new FreightRouteCandidate(offer, facts.Loading, facts.Unloading))
            .ToImmutableArray();
        return FreightRoutePlanner.Plan(new(StartLocation, StartsAt, HorizonEndsAt, Currency, candidates),
            (from, to) => travel.GetValueOrDefault((from, to)),
            (_, duration, kilometers) => duration.Ticks / (decimal)TimeSpan.TicksPerHour * CostPerHour +
                kilometers * CostPerKilometer);
    }
}
