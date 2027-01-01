using RouteControl.Domain;

namespace RouteControl;

public sealed class FreightMarketplace(IFreightOfferRepository offers)
{
    // The caller supplies the internal identity resolved from the authenticated session.
    public FreightOffer Publish(UserId publisher, FreightOfferDraft details)
    {
        var offer = FreightOffer.Create(new FreightOfferId(Guid.NewGuid()), publisher, details);
        if (offer.Details.PickupCoordinates is null)
        {
            throw new ArgumentException("Pickup coordinates are required to publish an offer.", nameof(details));
        }

        offers.Add(offer);
        return offer;
    }

    public IReadOnlyList<FreightOffer> List() => offers.List();
}
