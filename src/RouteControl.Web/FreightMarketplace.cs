using RouteControl.Domain;

namespace RouteControl;

public sealed class FreightMarketplace(IFreightOfferRepository offers, TimeProvider? clock = null)
{
    private readonly TimeProvider publicationClock = clock ?? TimeProvider.System;

    // The caller supplies the internal identity resolved from the authenticated session.
    public FreightOffer Publish(UserId publisher, FreightOfferDraft details)
    {
        var offer = FreightOffer.Create(new FreightOfferId(Guid.NewGuid()), publisher, details,
            publicationClock.GetUtcNow());
        if (offer.Details.PickupCoordinates is null)
        {
            throw new ArgumentException("Pickup coordinates are required to publish an offer.", nameof(details));
        }

        offers.Add(offer);
        return offer;
    }

    public IReadOnlyList<FreightOffer> List(bool oldestFirst = false)
    {
        var catalogue = offers.List();
        var chronological = oldestFirst
            ? catalogue.OrderBy(offer => offer.PublishedAt)
            : catalogue.OrderByDescending(offer => offer.PublishedAt);
        return chronological.ThenBy(offer => offer.Id.Value).ToList().AsReadOnly();
    }
}
