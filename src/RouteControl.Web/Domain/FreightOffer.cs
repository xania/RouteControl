using System.Buffers;
using System.Text;

namespace RouteControl.Domain;

public readonly record struct FreightOfferId(Guid Value);

public sealed record FreightTimeWindow(DateTimeOffset StartsAt, DateTimeOffset EndsAt);

// A missing start represents delivery by a deadline.
public sealed record FreightDelivery(DateTimeOffset? StartsAt, DateTimeOffset EndsAt);

public sealed record FreightCompensation(decimal Amount, string Currency);

public sealed record FreightRequirements(string Description, string? VehicleRequirements);

public sealed record FreightOfferDraft(
    string Origin,
    string Destination,
    FreightTimeWindow Pickup,
    FreightDelivery Delivery,
    FreightCompensation Compensation,
    FreightRequirements Requirements)
{
    public GeoCoordinates? PickupCoordinates { get; init; }
}

public sealed class FreightOffer
{
    private FreightOffer(FreightOfferId id, UserId owner, FreightOfferDraft details, DateTimeOffset publishedAt)
    {
        Id = id;
        Owner = owner;
        Details = details;
        PublishedAt = publishedAt.ToUniversalTime();
    }

    public FreightOfferId Id { get; }
    public UserId Owner { get; }
    public FreightOfferDraft Details { get; }
    public DateTimeOffset PublishedAt { get; }

    internal static FreightOffer Create(FreightOfferId id, UserId owner, FreightOfferDraft details,
        DateTimeOffset publishedAt)
    {
        ArgumentNullException.ThrowIfNull(details);
        if (id.Value == Guid.Empty || owner.Value == Guid.Empty)
        {
            throw new ArgumentException("An offer requires a valid ID and publisher.");
        }

        if (InvalidText(details.Origin) || InvalidText(details.Destination))
        {
            throw new ArgumentException("Origin and destination are required.", nameof(details));
        }

        if (details.Pickup is not { } pickup || details.Delivery is not { } delivery ||
            pickup.StartsAt > pickup.EndsAt || delivery.StartsAt > delivery.EndsAt ||
            pickup.StartsAt > delivery.EndsAt)
        {
            throw new ArgumentException("The pickup and delivery times are inconsistent.", nameof(details));
        }

        if (details.Compensation is not { Amount: >= 0, Currency: { Length: 3 } currency } ||
            currency.Any(character => character is < 'A' or > 'Z'))
        {
            throw new ArgumentException("Provide a nonnegative amount and a three-letter currency code.",
                nameof(details));
        }

        if (details.Requirements is not { } requirements || InvalidText(requirements.Description) ||
            (requirements.VehicleRequirements is { } vehicle && InvalidText(vehicle)))
        {
            throw new ArgumentException("Freight requirements contain missing or malformed text.", nameof(details));
        }

        return new FreightOffer(id, owner, details, publishedAt);
    }

    private static bool InvalidText(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\0'))
        {
            return true;
        }

        var remaining = value.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out _, out var consumed) != OperationStatus.Done)
            {
                return true;
            }
            remaining = remaining[consumed..];
        }

        return false;
    }
}

public interface IFreightOfferRepository
{
    void Add(FreightOffer offer);
    IReadOnlyList<FreightOffer> List();
}
