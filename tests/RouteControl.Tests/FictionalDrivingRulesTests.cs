using System.Collections.Immutable;
using RouteControl.Domain;
using RouteControl.Planning;
using Xunit;

namespace RouteControl.Tests;

public sealed class FictionalDrivingRulesTests
{
    private static DateTimeOffset Start => new(2030, 1, 1, 8, 0, 0, TimeSpan.Zero);

    // All rule numbers are fictional test values.
    private static FictionalRuleProfile Profile => new(
        Minutes(60), Minutes(20), Minutes(120), Start.AddHours(-1), Start.AddHours(5));

    [Fact]
    public void SameScheduleHasDifferentResultsUnderDifferentProfiles()
    {
        ImmutableArray<ScheduleSegment> schedule = [Drive(60, "rest-stop")];

        Assert.True(Evaluate(schedule).IsFeasible);
        Assert.Equal(new(ScheduleFailure.ContinuousDrivingLimitExceeded, 0),
            Evaluate(schedule, Profile with { MaximumContinuousDriving = Minutes(59) }));
    }

    [Theory]
    [InlineData(ScheduleActivity.Rest, 20, "rest-stop", true)]
    [InlineData(ScheduleActivity.Rest, 19, "rest-stop", false)]
    [InlineData(ScheduleActivity.Rest, 20, "delivery", false)]
    [InlineData(ScheduleActivity.Rest, 20, "REST-STOP", false)]
    [InlineData(ScheduleActivity.Waiting, 20, "rest-stop", false)]
    [InlineData(ScheduleActivity.LoadingOrUnloading, 20, "rest-stop", false)]
    public void OnlySufficientRestAtAnEligibleLocationResetsDriving(
        ScheduleActivity activity, int duration, string location, bool feasible)
    {
        var result = Evaluate([Drive(60, location), new(activity, Minutes(duration)), Drive(60)]);

        Assert.Equal(feasible ? new() : new(ScheduleFailure.ContinuousDrivingLimitExceeded, 2), result);
    }

    [Fact]
    public void ConsecutiveRestSegmentsCombineButWaitingInterruptsRest()
    {
        var rest = new ScheduleSegment(ScheduleActivity.Rest, Minutes(10));
        var firstLeg = Drive(60, "rest-stop");

        Assert.True(Evaluate([firstLeg, rest, rest, Drive(1)]).IsFeasible);
        Assert.Equal(new(ScheduleFailure.ContinuousDrivingLimitExceeded, 4),
            Evaluate([firstLeg, rest, new(ScheduleActivity.Waiting, Minutes(1)), rest, Drive(1)]));
    }

    [Fact]
    public void SnapshotDrivingAndRestCarryIntoTheSchedule()
    {
        var driver = new DrivingRestState(Minutes(60), Minutes(15));

        Assert.Equal(new(ScheduleFailure.ContinuousDrivingLimitExceeded, 0),
            Evaluate([Drive(1)], driver: driver));
        Assert.True(Evaluate([new(ScheduleActivity.Rest, Minutes(5)), Drive(60)], driver: driver)
            .IsFeasible);
        Assert.True(Evaluate([Drive(60)], driver: driver with { CurrentRest = Minutes(20) }).IsFeasible);
        Assert.Equal(new(ScheduleFailure.ContinuousDrivingLimitExceeded, 1),
            Evaluate([new(ScheduleActivity.Rest, Minutes(5)), Drive(1)], driver: driver,
                availability: new(Start.AddMinutes(1), Start.AddHours(5))));
    }

    [Theory]
    [InlineData(60, 0, false)]
    [InlineData(40, 1, false)]
    [InlineData(40, 0, true)]
    public void ReducedContinuousDrivingRequiresTimeForAnEarlierBreak(
        int priorDriving, int currentRest, bool feasible)
    {
        var result = Evaluate([Drive(60)], driver: new(TimeSpan.Zero, Minutes(currentRest)),
            priorDriving: priorDriving);

        Assert.Equal(feasible ? new() : new(ScheduleFailure.InvalidDriverHistory), result);
    }

    [Fact]
    public void ContinuousDrivingCanStartBeforeTheInterval()
    {
        var profile = Profile with { IntervalStartsAt = Start.AddMinutes(-30) };
        var driver = new DrivingRestState(Minutes(50), TimeSpan.Zero);

        Assert.True(Evaluate([Drive(10)], profile, driver, priorDriving: 30).IsFeasible);
        Assert.Equal(new(ScheduleFailure.ContinuousDrivingLimitExceeded, 0),
            Evaluate([Drive(11)], profile, driver, priorDriving: 30));
    }

    [Theory]
    [InlineData(40, 60, false)]
    [InlineData(40, 79, false)]
    [InlineData(40, 80, true)]
    [InlineData(41, 100, false)]
    [InlineData(41, 101, true)]
    public void AllEarlierQualifyingBreaksMustFitInTheElapsedInterval(
        int priorDriving, int elapsed, bool feasible)
    {
        var profile = Profile with
        {
            MaximumContinuousDriving = Minutes(20),
            IntervalStartsAt = Start.AddMinutes(-elapsed)
        };

        var result = Evaluate([], profile, priorDriving: priorDriving);

        Assert.Equal(feasible ? new() : new(ScheduleFailure.InvalidDriverHistory), result);
    }

    [Fact]
    public void HistoricalBreakRequiresAtLeastOneQualifyingRestLocation()
    {
        Assert.Equal(new(ScheduleFailure.InvalidDriverHistory),
            Evaluate([], priorDriving: 40, restLocations: []));
        Assert.True(Evaluate([], priorDriving: 40, restLocations: ["rest-stop"]).IsFeasible);
    }

    [Fact]
    public void EmptyRestLocationsAllowHistoryWithoutAnyRequiredBreak()
    {
        var driver = new DrivingRestState(Minutes(40), TimeSpan.Zero);
        Assert.True(Evaluate([Drive(20)], driver: driver, priorDriving: 40, restLocations: []).IsFeasible);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void BreakNeverResetsDrivingAlreadyAccruedInTheInterval(int priorDriving, bool feasible)
    {
        var result = Evaluate(
            [Drive(60, "rest-stop"), new(ScheduleActivity.Rest, Minutes(20)), Drive(60)],
            priorDriving: priorDriving);

        Assert.Equal(feasible ? new() : new(ScheduleFailure.IntervalDrivingLimitExceeded, 2), result);
    }

    [Fact]
    public void RejectsInvalidInputsAndSchedulesOutsideTheWindow()
    {
        Assert.Equal(new(ScheduleFailure.InvalidProfile),
            Evaluate([], Profile with { MinimumQualifyingBreak = TimeSpan.Zero }));
        Assert.Equal(new(ScheduleFailure.InvalidDriverHistory),
            Evaluate([], driver: new(null, TimeSpan.Zero)));
        Assert.Equal(new(ScheduleFailure.InvalidDriverHistory),
            Evaluate([], driver: new(TimeSpan.Zero, Minutes(30)), priorDriving: 31));
        Assert.Equal(new(ScheduleFailure.InvalidSegment, 0),
            Evaluate([new(ScheduleActivity.Waiting, Minutes(0))]));
        Assert.Equal(new(ScheduleFailure.InvalidSegment, 0),
            Evaluate([new(ScheduleActivity.Waiting, Minutes(1), "rest-stop")]));
        Assert.Equal(new(ScheduleFailure.ScheduleOutsideWindow, 0),
            Evaluate([Drive(11)], Profile with { IntervalEndsAt = Start.AddMinutes(10) }));
        Assert.Equal(new(ScheduleFailure.ScheduleOutsideWindow, 0),
            Evaluate([Drive(11)], availability: new(Start, Start.AddMinutes(10))));
    }

    private static ScheduleEvaluation Evaluate(
        ImmutableArray<ScheduleSegment> schedule,
        FictionalRuleProfile? profile = null,
        DrivingRestState? driver = null,
        int priorDriving = 0,
        PlanningAvailability? availability = null,
        ImmutableArray<string>? restLocations = null)
    {
        var input = new SingleTruckPlanningInput(
            new("rest-stop", Start),
            availability ?? new(Start, Start.AddHours(5)),
            driver ?? new(TimeSpan.Zero, TimeSpan.Zero),
            new(null, []));
        return FictionalDrivingRules.Evaluate(profile ?? Profile, input, Minutes(priorDriving),
            schedule, restLocations ?? ["rest-stop"]);
    }

    private static ScheduleSegment Drive(int minutes, string destination = "delivery") =>
        new(ScheduleActivity.Driving, Minutes(minutes), destination);

    private static TimeSpan Minutes(int value) => TimeSpan.FromMinutes(value);
}
