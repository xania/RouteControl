using System.Collections.Immutable;

namespace ServiceHub.Domain;

public sealed record FreightRouteCandidate(FreightOffer Offer, TimeSpan Loading, TimeSpan Unloading);

public sealed record FreightRouteRequest(
    string StartLocation,
    DateTimeOffset StartsAt,
    DateTimeOffset HorizonEndsAt,
    string Currency,
    ImmutableArray<FreightRouteCandidate> Candidates,
    int MaxExtensions = 10_000);

public enum FreightSegmentKind { EmptyTravel, LoadedTravel, Wait, Loading, Unloading }

public sealed record FreightTravel(TimeSpan Duration, decimal Kilometers);

public sealed record FreightRouteSegment(
    FreightSegmentKind Kind,
    string From,
    string To,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    decimal Kilometers);

public sealed record FreightRouteStop(FreightOfferId OfferId, ImmutableArray<FreightRouteSegment> Segments)
{
    public DateTimeOffset PickupAt => Segments.Single(segment => segment.Kind == FreightSegmentKind.Loading).StartsAt;
    public DateTimeOffset DeliveredAt => Segments[^1].EndsAt;
}

public sealed record FreightItinerary(
    ImmutableArray<FreightRouteStop> Stops,
    string Currency,
    decimal Gross,
    decimal Costs)
{
    public decimal Net => Gross - Costs;
}

public enum FreightSearchCoverage { Exhaustive, BudgetLimited }

public sealed record FreightRouteResult(
    ImmutableArray<FreightItinerary> Itineraries, FreightSearchCoverage Coverage);

public static class FreightRoutePlanner
{
    public const int MaxCandidates = 12;

    /// <summary>
    /// Enumerates earliest-service schedules, including feasible prefixes and loss-making routes.
    /// Travel is time-independent and null denotes an unavailable connection. Costs are nonnegative
    /// amounts in the request currency. Both models must be deterministic. Pickup is the start of
    /// loading, delivery is the end of unloading, and window endpoints are inclusive.
    /// Exhaustive coverage means every feasible offer order has its earliest schedule represented.
    /// </summary>
    public static FreightRouteResult Plan(
        FreightRouteRequest request,
        Func<string, string, FreightTravel?> travel,
        Func<FreightSegmentKind, TimeSpan, decimal, decimal> cost)
    {
        Validate(request);
        ArgumentNullException.ThrowIfNull(travel);
        ArgumentNullException.ThrowIfNull(cost);

        var candidates = request.Candidates.OrderBy(candidate => candidate.Offer.Id.Value).ToImmutableArray();
        var itineraries = ImmutableArray.CreateBuilder<FreightItinerary>();
        var pending = new Queue<(FreightItinerary Route, string Location, DateTimeOffset Time, int Used)>();
        pending.Enqueue((new([], request.Currency, 0, 0), request.StartLocation,
            request.StartsAt.ToUniversalTime(), 0));
        var remaining = request.MaxExtensions;
        var horizon = request.HorizonEndsAt.ToUniversalTime();

        while (pending.TryDequeue(out var prefix))
        {
            for (var index = 0; index < candidates.Length; index++)
            {
                var bit = 1 << index;
                if ((prefix.Used & bit) != 0)
                {
                    continue;
                }

                if (remaining == 0)
                {
                    return Result(FreightSearchCoverage.BudgetLimited);
                }

                remaining--;
                var candidate = candidates[index];
                var stop = Schedule(candidate, prefix.Location, prefix.Time, horizon, travel);
                if (stop is null)
                {
                    continue;
                }

                var details = candidate.Offer.Details;
                var route = new FreightItinerary(prefix.Route.Stops.Add(stop), request.Currency,
                    prefix.Route.Gross + details.Compensation.Amount, prefix.Route.Costs + Price(stop, cost));
                itineraries.Add(route);
                pending.Enqueue((route, details.Destination, stop.DeliveredAt, prefix.Used | bit));
            }
        }

        return Result(FreightSearchCoverage.Exhaustive);

        FreightRouteResult Result(FreightSearchCoverage coverage) =>
            new(itineraries.OrderByDescending(route => route.Net).ToImmutableArray(), coverage);
    }

    private static FreightRouteStop? Schedule(FreightRouteCandidate candidate, string location,
        DateTimeOffset start, DateTimeOffset horizon, Func<string, string, FreightTravel?> travel)
    {
        var details = candidate.Offer.Details;
        var segments = ImmutableArray.CreateBuilder<FreightRouteSegment>();
        var time = start;
        var pickupStart = details.Pickup.StartsAt.ToUniversalTime();
        var deliveryStart = details.Delivery.StartsAt?.ToUniversalTime();

        // A deadline-only delivery has no earliest unloading time.
        if (!Move(FreightSegmentKind.EmptyTravel, details.Origin) ||
            !WaitUntil(pickupStart) || time > details.Pickup.EndsAt ||
            !Add(FreightSegmentKind.Loading, location, candidate.Loading, 0) ||
            !Move(FreightSegmentKind.LoadedTravel, details.Destination) ||
            (deliveryStart is { } earliest && !WaitUntil(earliest)) ||
            !Add(FreightSegmentKind.Unloading, location, candidate.Unloading, 0) ||
            time > details.Delivery.EndsAt)
        {
            return null;
        }

        return new(candidate.Offer.Id, segments.ToImmutable());

        bool Move(FreightSegmentKind kind, string destination)
        {
            var leg = string.Equals(location, destination, StringComparison.Ordinal)
                ? new FreightTravel(TimeSpan.Zero, 0)
                : travel(location, destination);
            return leg is not null && Add(kind, destination, leg.Duration, leg.Kilometers);
        }

        bool WaitUntil(DateTimeOffset earliest) =>
            time >= earliest || Add(FreightSegmentKind.Wait, location, earliest - time, 0);

        bool Add(FreightSegmentKind kind, string destination, TimeSpan duration, decimal kilometers)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfNegative(kilometers);
            if (duration > horizon - time)
            {
                return false;
            }

            var end = time + duration;
            if (kind != FreightSegmentKind.EmptyTravel || location != destination)
            {
                segments.Add(new(kind, location, destination, time, end, kilometers));
            }

            time = end;
            location = destination;
            return true;
        }
    }

    private static decimal Price(FreightRouteStop stop, Func<FreightSegmentKind, TimeSpan, decimal, decimal> cost)
    {
        var total = 0m;
        foreach (var segment in stop.Segments)
        {
            var amount = cost(segment.Kind, segment.EndsAt - segment.StartsAt, segment.Kilometers);
            ArgumentOutOfRangeException.ThrowIfNegative(amount);
            total += amount;
        }

        return total;
    }

    private static void Validate(FreightRouteRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.StartLocation);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.HorizonEndsAt, request.StartsAt);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaxExtensions);
        if (request.Candidates.IsDefault || request.Candidates.Length > MaxCandidates)
        {
            throw new ArgumentException($"Supply between zero and {MaxCandidates} candidates.", nameof(request));
        }

        if (request.Currency is not { Length: 3 } || request.Currency.Any(character => character is < 'A' or > 'Z'))
        {
            throw new ArgumentException("Supply a three-letter currency code.", nameof(request));
        }

        var ids = new HashSet<FreightOfferId>();
        foreach (var candidate in request.Candidates)
        {
            if (!ids.Add(candidate.Offer.Id) || candidate.Offer.Details.Compensation.Currency != request.Currency)
            {
                throw new ArgumentException("Candidates must have unique IDs and use the request currency.", nameof(request));
            }

            ArgumentOutOfRangeException.ThrowIfLessThan(candidate.Loading, TimeSpan.Zero);
            ArgumentOutOfRangeException.ThrowIfLessThan(candidate.Unloading, TimeSpan.Zero);
        }
    }
}
