using System.Collections.Immutable;

namespace RouteControl.Domain;

/// <summary>The shared starting position of one driver and one truck.</summary>
/// <param name="Location">An opaque location reference supplied by the planner.</param>
/// <param name="AsOf">The instant at which location and driver counters apply.</param>
public sealed record PlanningStart(string Location, DateTimeOffset AsOf);

/// <summary>The interval during which both the driver and truck are available.</summary>
public sealed record PlanningAvailability(DateTimeOffset StartsAt, DateTimeOffset EndsAt);

/// <summary>
/// Elapsed durations as of the planning start. Null means unknown and zero is a known duration.
/// </summary>
/// <param name="DrivingSinceLastRest">Accumulated driving since the last completed rest period.</param>
/// <param name="CurrentRest">Elapsed time in the current uninterrupted rest, or zero when off rest.</param>
public sealed record DrivingRestState(TimeSpan? DrivingSinceLastRest, TimeSpan? CurrentRest);

public sealed record SingleTruckPlanningInput(
    PlanningStart Start,
    PlanningAvailability Availability,
    DrivingRestState Driver,
    TruckCapabilities Truck);

public readonly record struct PayloadMass
{
    public PayloadMass(decimal kilograms)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(kilograms);
        Kilograms = kilograms;
    }

    public decimal Kilograms { get; }
}

public sealed class TruckCapabilities
{
    public TruckCapabilities(PayloadMass? payloadCapacity, IEnumerable<KeyValuePair<string, bool?>> features)
    {
        PayloadCapacity = payloadCapacity;
        Features = features.ToImmutableDictionary(StringComparer.Ordinal);
    }

    /// <summary>Maximum cargo mass. Null means the capacity is unknown.</summary>
    public PayloadMass? PayloadCapacity { get; }

    /// <summary>
    /// Feature identifiers are ordinal and case-sensitive. True means present, false means
    /// absent, and null or a missing entry means unknown.
    /// </summary>
    public ImmutableDictionary<string, bool?> Features { get; }
}

/// <summary>Structured freight requirements for an individual candidate offer.</summary>
public sealed class OfferPlanningRequirements
{
    public OfferPlanningRequirements(PayloadMass? requiredPayload, IEnumerable<string> requiredFeatures)
    {
        RequiredPayload = requiredPayload;
        RequiredFeatures = requiredFeatures.ToImmutableSortedSet(StringComparer.Ordinal);
    }

    /// <summary>Minimum payload capacity needed. Null means there is no payload constraint.</summary>
    public PayloadMass? RequiredPayload { get; }

    /// <summary>Ordinal, case-sensitive identifiers of features that must be present.</summary>
    public ImmutableSortedSet<string> RequiredFeatures { get; }
}

public enum CompatibilityFailure
{
    PayloadCapacityUnknown,
    PayloadCapacityExceeded,
    RequiredFeatureUnknown,
    RequiredFeatureAbsent
}

public sealed record CompatibilityReason(CompatibilityFailure Failure, string? Feature = null);

public sealed class FreightCompatibilityResult
{
    internal FreightCompatibilityResult(ImmutableArray<CompatibilityReason> reasons)
    {
        Reasons = reasons;
    }

    public bool IsCompatible => Reasons.IsEmpty;

    /// <summary>Payload failure first, followed by feature failures in ordinal identifier order.</summary>
    public ImmutableArray<CompatibilityReason> Reasons { get; }
}

public static class FreightCompatibility
{
    public static FreightCompatibilityResult Evaluate(TruckCapabilities truck, OfferPlanningRequirements offer)
    {
        var reasons = ImmutableArray.CreateBuilder<CompatibilityReason>();

        if (offer.RequiredPayload is { } requiredPayload)
        {
            if (truck.PayloadCapacity is not { } capacity)
            {
                reasons.Add(new(CompatibilityFailure.PayloadCapacityUnknown));
            }
            else if (requiredPayload.Kilograms > capacity.Kilograms)
            {
                reasons.Add(new(CompatibilityFailure.PayloadCapacityExceeded));
            }
        }

        foreach (var feature in offer.RequiredFeatures)
        {
            truck.Features.TryGetValue(feature, out var present);
            switch (present)
            {
                case null:
                    reasons.Add(new(CompatibilityFailure.RequiredFeatureUnknown, feature));
                    break;
                case false:
                    reasons.Add(new(CompatibilityFailure.RequiredFeatureAbsent, feature));
                    break;
            }
        }

        return new FreightCompatibilityResult(reasons.ToImmutable());
    }
}
