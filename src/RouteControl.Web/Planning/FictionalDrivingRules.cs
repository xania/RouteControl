using System.Collections.Immutable;
using RouteControl.Domain;

namespace RouteControl.Planning;

/// <summary>Explicit limits for one fixed fictional planning interval.</summary>
public sealed record FictionalRuleProfile(
    TimeSpan MaximumContinuousDriving,
    TimeSpan MinimumQualifyingBreak,
    TimeSpan MaximumIntervalDriving,
    DateTimeOffset IntervalStartsAt,
    DateTimeOffset IntervalEndsAt);

public enum ScheduleActivity
{
    Driving,
    LoadingOrUnloading,
    Waiting,
    Rest
}

/// <summary>A consecutive activity of supplied duration. Only driving supplies a destination.</summary>
public sealed record ScheduleSegment(
    ScheduleActivity Activity,
    TimeSpan Duration,
    string? Destination = null);

public enum ScheduleFailure
{
    InvalidProfile,
    InvalidPlanningWindow,
    InvalidInitialLocation,
    InvalidDriverHistory,
    InvalidRestLocations,
    InvalidSchedule,
    InvalidSegment,
    ScheduleOutsideWindow,
    ContinuousDrivingLimitExceeded,
    IntervalDrivingLimitExceeded
}

/// <summary>The first failure and its zero-based segment index, when applicable.</summary>
public sealed record ScheduleEvaluation(ScheduleFailure? Failure = null, int? SegmentIndex = null)
{
    public bool IsFeasible => Failure is null;
}

public static class FictionalDrivingRules
{
    /// <summary>
    /// Evaluates consecutive segments starting at the later of the snapshot and availability start.
    /// Supply driving already accrued from the profile interval start through the snapshot.
    /// An idle gap before availability adds no driving and earns no break credit.
    /// Only driving contributes to either limit. Only uninterrupted rest at a supplied
    /// rest location can reset continuous driving. Location identifiers are ordinal.
    /// </summary>
    public static ScheduleEvaluation Evaluate(
        FictionalRuleProfile profile,
        SingleTruckPlanningInput input,
        TimeSpan drivingAlreadyInInterval,
        ImmutableArray<ScheduleSegment> schedule,
        ImmutableArray<string> restLocations)
    {
        if (profile.MaximumContinuousDriving < TimeSpan.Zero ||
            profile.MinimumQualifyingBreak <= TimeSpan.Zero ||
            profile.MaximumIntervalDriving < TimeSpan.Zero ||
            profile.IntervalStartsAt >= profile.IntervalEndsAt)
        {
            return new(ScheduleFailure.InvalidProfile);
        }

        var asOf = input.Start.AsOf;
        var time = asOf > input.Availability.StartsAt ? asOf : input.Availability.StartsAt;
        var end = input.Availability.EndsAt < profile.IntervalEndsAt
            ? input.Availability.EndsAt : profile.IntervalEndsAt;
        if (input.Availability.StartsAt >= input.Availability.EndsAt ||
            asOf < profile.IntervalStartsAt || time > end)
        {
            return new(ScheduleFailure.InvalidPlanningWindow);
        }

        var location = input.Start.Location;
        if (string.IsNullOrWhiteSpace(location))
        {
            return new(ScheduleFailure.InvalidInitialLocation);
        }

        if (restLocations.IsDefault || restLocations.Any(string.IsNullOrWhiteSpace))
        {
            return new(ScheduleFailure.InvalidRestLocations);
        }

        if (schedule.IsDefault)
        {
            return new(ScheduleFailure.InvalidSchedule);
        }

        var elapsedInInterval = asOf - profile.IntervalStartsAt;
        if (input.Driver.DrivingSinceLastRest is not { } continuousDriving ||
            input.Driver.CurrentRest is not { } currentRest ||
            continuousDriving < TimeSpan.Zero || currentRest < TimeSpan.Zero ||
            drivingAlreadyInInterval < TimeSpan.Zero)
        {
            return new(ScheduleFailure.InvalidDriverHistory);
        }

        // Each earlier driving stint needs a completed break before the current stint.
        // Current rest is accounted for separately, even if it qualifies for a reset.
        var elapsedBeforeCurrentRest = elapsedInInterval - Min(currentRest, elapsedInInterval);
        var timeAvailableForEarlierBreaks = elapsedBeforeCurrentRest - drivingAlreadyInInterval;
        if (timeAvailableForEarlierBreaks < TimeSpan.Zero)
        {
            return new(ScheduleFailure.InvalidDriverHistory);
        }

        var earlierDriving = drivingAlreadyInInterval - continuousDriving;
        if (earlierDriving > TimeSpan.Zero)
        {
            var availableBreaks = timeAvailableForEarlierBreaks.Ticks / profile.MinimumQualifyingBreak.Ticks;
            // Compare ceil(earlier driving / limit) with the available break count without multiplying.
            if (restLocations.IsEmpty || profile.MaximumContinuousDriving == TimeSpan.Zero ||
                (earlierDriving.Ticks - 1) / profile.MaximumContinuousDriving.Ticks >= availableBreaks)
            {
                return new(ScheduleFailure.InvalidDriverHistory);
            }
        }

        var intervalDriving = drivingAlreadyInInterval;
        if (continuousDriving > profile.MaximumContinuousDriving)
        {
            return new(ScheduleFailure.ContinuousDrivingLimitExceeded);
        }

        if (intervalDriving > profile.MaximumIntervalDriving)
        {
            return new(ScheduleFailure.IntervalDrivingLimitExceeded);
        }

        var eligibleLocations = restLocations.ToImmutableHashSet(StringComparer.Ordinal);
        var breakRemaining = profile.MinimumQualifyingBreak;
        if (eligibleLocations.Contains(location))
        {
            breakRemaining -= Min(currentRest, breakRemaining);
            if (breakRemaining == TimeSpan.Zero)
            {
                continuousDriving = TimeSpan.Zero;
            }
        }

        if (time > asOf)
        {
            breakRemaining = profile.MinimumQualifyingBreak;
        }

        for (var index = 0; index < schedule.Length; index++)
        {
            var segment = schedule[index];
            if (segment is null || segment.Duration <= TimeSpan.Zero ||
                !Enum.IsDefined(segment.Activity) ||
                (segment.Activity == ScheduleActivity.Driving
                    ? string.IsNullOrWhiteSpace(segment.Destination)
                    : segment.Destination is not null))
            {
                return new(ScheduleFailure.InvalidSegment, index);
            }

            if (segment.Duration > end - time)
            {
                return new(ScheduleFailure.ScheduleOutsideWindow, index);
            }

            time += segment.Duration;
            if (segment.Activity == ScheduleActivity.Rest && eligibleLocations.Contains(location))
            {
                breakRemaining -= Min(segment.Duration, breakRemaining);
                if (breakRemaining == TimeSpan.Zero)
                {
                    continuousDriving = TimeSpan.Zero;
                }

                continue;
            }

            breakRemaining = profile.MinimumQualifyingBreak;
            if (segment.Activity != ScheduleActivity.Driving)
            {
                continue;
            }

            if (segment.Duration > profile.MaximumContinuousDriving - continuousDriving)
            {
                return new(ScheduleFailure.ContinuousDrivingLimitExceeded, index);
            }

            if (segment.Duration > profile.MaximumIntervalDriving - intervalDriving)
            {
                return new(ScheduleFailure.IntervalDrivingLimitExceeded, index);
            }

            continuousDriving += segment.Duration;
            intervalDriving += segment.Duration;
            location = segment.Destination!;
        }

        return new();
    }

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left < right ? left : right;
}
