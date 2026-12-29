using Microsoft.Data.Sqlite;
using RouteControl.Domain;
using RouteControl.Storage;
using Xunit;

namespace RouteControl.Tests;

public sealed class FreightMarketplaceTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("routecontrol-marketplace-");
    private static DateTimeOffset Pickup => new(2030, 5, 10, 10, 0, 0, TimeSpan.FromHours(2));

    [Fact]
    public void GlobalCatalogueRoundTripsBothDeliveryFormsAcrossReopening()
    {
        var marketplace = OpenMarketplace();
        var firstPublisher = new UserId(Guid.NewGuid());
        var secondPublisher = new UserId(Guid.NewGuid());
        var draft = Draft();
        var first = marketplace.Publish(firstPublisher, draft);
        var deadlineDraft = draft with { Delivery = new FreightDelivery(null, draft.Delivery.EndsAt) };
        var second = OpenMarketplace().Publish(secondPublisher, deadlineDraft);

        Assert.NotEqual(first.Id, second.Id);
        var catalogue = OpenMarketplace().List();
        Assert.Equal(2, catalogue.Count);
        var storedFirst = Assert.Single(catalogue, offer => offer.Id == first.Id);
        var storedSecond = Assert.Single(catalogue, offer => offer.Id == second.Id);
        Assert.Equal(firstPublisher, storedFirst.Owner);
        Assert.Equal(secondPublisher, storedSecond.Owner);
        Assert.Equal(draft, storedFirst.Details);
        Assert.Equal(deadlineDraft, storedSecond.Details);
        Assert.True(draft.Pickup.StartsAt.EqualsExact(storedFirst.Details.Pickup.StartsAt));
    }

    [Fact]
    public void EqualBoundaryInstantsAreAcceptedAcrossOffsets()
    {
        var utc = Pickup.ToUniversalTime();
        var draft = Draft() with
        {
            Pickup = new FreightTimeWindow(Pickup, utc),
            Delivery = new FreightDelivery(Pickup, utc)
        };
        var marketplace = OpenMarketplace();
        marketplace.Publish(new UserId(Guid.NewGuid()), draft);
        marketplace.Publish(new UserId(Guid.NewGuid()), draft with { Delivery = new FreightDelivery(null, utc) });
        Assert.Equal(2, marketplace.List().Count);
    }

    [Fact]
    public void InvalidOffersDoNotReachTheCatalogue()
    {
        var marketplace = OpenMarketplace();
        var publisher = new UserId(Guid.NewGuid());
        var draft = Draft();
        var earlier = Pickup.ToOffset(TimeSpan.FromHours(4)).AddTicks(-1);
        FreightOfferDraft[] invalid =
        [
            draft with { Origin = null! },
            draft with { Destination = " " },
            draft with { Destination = "\uD800" },
            draft with { Pickup = null! },
            draft with { Pickup = new FreightTimeWindow(Pickup, earlier) },
            draft with { Delivery = null! },
            draft with { Delivery = new FreightDelivery(draft.Delivery.EndsAt, Pickup) },
            draft with { Delivery = new FreightDelivery(earlier, earlier) },
            draft with { Delivery = new FreightDelivery(null, earlier) },
            draft with { Compensation = draft.Compensation with { Amount = -0.01m } },
            draft with { Compensation = draft.Compensation with { Currency = "12x" } },
            draft with { Requirements = draft.Requirements with { VehicleRequirements = "" } }
        ];

        foreach (var offer in invalid)
        {
            Assert.Throws<ArgumentException>(() => marketplace.Publish(publisher, offer));
        }

        Assert.Throws<ArgumentException>(() => marketplace.Publish(default, draft));
        Assert.Empty(OpenMarketplace().List());
    }

    [Fact]
    public void RejectsAnExistingNonMarketplaceDatabase()
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory.FullName, "marketplace.db"),
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE workspace_identity (id TEXT PRIMARY KEY)";
        command.ExecuteNonQuery();

        Assert.Throws<InvalidOperationException>(() => OpenMarketplace());

        command.CommandText = "SELECT name FROM sqlite_schema WHERE type = 'table'";
        Assert.Equal("workspace_identity", command.ExecuteScalar());
    }

    private FreightMarketplace OpenMarketplace() => new(new SqliteFreightOffers(directory.FullName));

    private static FreightOfferDraft Draft() => new(
        "Synthetic depot A",
        "Synthetic depot B",
        new FreightTimeWindow(Pickup, Pickup.AddHours(1)),
        new FreightDelivery(Pickup.AddHours(2), Pickup.AddHours(3)),
        new FreightCompensation(1234567890123456789.012345678m, "EUR"),
        new FreightRequirements("One sealed crate", "Covered vehicle"));

    public void Dispose() => directory.Delete(recursive: true);
}
