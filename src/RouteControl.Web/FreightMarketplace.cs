using RouteControl.Domain;

namespace RouteControl;

public sealed class FreightMarketplace(IFreightOfferRepository offers)
{
    // The caller supplies the internal identity resolved from the authenticated session.
    public FreightOffer Publish(UserId publisher, FreightOfferDraft details)
    {
        var offer = FreightOffer.Create(new FreightOfferId(Guid.NewGuid()), publisher, details);
        offers.Add(offer);
        return offer;
    }

    public IReadOnlyList<FreightOffer> List() => offers.List();
}
