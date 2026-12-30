using RouteControl.Domain;
using Xunit;

namespace RouteControl.Tests;

public sealed class FreightCompatibilityTests
{
    [Theory]
    [InlineData(999, true)]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public void PayloadCapacityIncludesExactBoundary(int requiredGrams, bool compatible)
    {
        // Both inputs use kilograms, including the fractional kilogram at either boundary.
        var truck = new TruckCapabilities(new PayloadMass(1m), []);
        var offer = new OfferPlanningRequirements(new PayloadMass(requiredGrams / 1000m), []);

        var result = FreightCompatibility.Evaluate(truck, offer);

        Assert.Equal(compatible, result.IsCompatible);
        if (compatible)
        {
            Assert.Empty(result.Reasons);
        }
        else
        {
            Assert.Equal(new CompatibilityReason(CompatibilityFailure.PayloadCapacityExceeded),
                Assert.Single(result.Reasons));
        }
    }

    [Fact]
    public void UnknownCapacityDoesNotSatisfyEvenAZeroPayloadRequirement()
    {
        var unknown = new TruckCapabilities(null, []);
        var knownZero = new TruckCapabilities(new PayloadMass(0m), []);
        var zeroPayload = new OfferPlanningRequirements(new PayloadMass(0m), []);
        var noPayloadConstraint = new OfferPlanningRequirements(null, []);

        Assert.Equal(new CompatibilityReason(CompatibilityFailure.PayloadCapacityUnknown),
            Assert.Single(FreightCompatibility.Evaluate(unknown, zeroPayload).Reasons));
        Assert.True(FreightCompatibility.Evaluate(knownZero, zeroPayload).IsCompatible);
        Assert.True(FreightCompatibility.Evaluate(unknown, noPayloadConstraint).IsCompatible);
    }

    [Fact]
    public void NegativeMassIsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PayloadMass(-0.001m));
    }

    [Fact]
    public void AllUnmetConstraintsAreNamedInStableOrder()
    {
        var truck = new TruckCapabilities(null, new Dictionary<string, bool?>
        {
            ["lift"] = false,
            ["refrigeration"] = true,
            ["seal"] = null,
            ["Anchor"] = true
        });
        var offer = new OfferPlanningRequirements(new PayloadMass(10m),
            ["seal", "refrigeration", "lift", "anchor", "lift"]);
        var reorderedOffer = new OfferPlanningRequirements(new PayloadMass(10m),
            ["anchor", "lift", "refrigeration", "seal"]);

        var result = FreightCompatibility.Evaluate(truck, offer);

        Assert.False(result.IsCompatible);
        Assert.Equal<CompatibilityReason>(
            [
                new(CompatibilityFailure.PayloadCapacityUnknown),
                new(CompatibilityFailure.RequiredFeatureUnknown, "anchor"),
                new(CompatibilityFailure.RequiredFeatureAbsent, "lift"),
                new(CompatibilityFailure.RequiredFeatureUnknown, "seal")
            ],
            result.Reasons);
        Assert.Equal<CompatibilityReason>(result.Reasons,
            FreightCompatibility.Evaluate(truck, reorderedOffer).Reasons);
    }

    [Fact]
    public void PlanningInputCarriesOneDriverAndTruckAndUsesCapabilitySnapshots()
    {
        var now = new DateTimeOffset(2030, 1, 1, 8, 0, 0, TimeSpan.Zero);
        var features = new Dictionary<string, bool?> { ["refrigeration"] = true };
        var requiredFeatures = new[] { "refrigeration" };
        var input = new SingleTruckPlanningInput(
            new PlanningStart("site-alpha", now),
            new PlanningAvailability(now.AddHours(1), now.AddHours(5)),
            new DrivingRestState(TimeSpan.FromMinutes(45), TimeSpan.Zero),
            new TruckCapabilities(new PayloadMass(500m), features));
        var offer = new OfferPlanningRequirements(new PayloadMass(500m), requiredFeatures);

        features["refrigeration"] = false;
        requiredFeatures[0] = "lift";

        Assert.Equal(new PlanningStart("site-alpha", now), input.Start);
        Assert.Equal(new PlanningAvailability(now.AddHours(1), now.AddHours(5)), input.Availability);
        Assert.Equal(new DrivingRestState(TimeSpan.FromMinutes(45), TimeSpan.Zero), input.Driver);
        Assert.True(FreightCompatibility.Evaluate(input.Truck, offer).IsCompatible);
    }
}
