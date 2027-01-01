using RouteControl.Domain;

namespace RouteControl.Web;

internal sealed record MarketplaceSearch(string Place, string Coordinates, string Distance)
{
    public (PickupRadius? Radius, string? Error) Resolve(ILocationLookup? lookup)
    {
        var hasPlace = !string.IsNullOrWhiteSpace(Place);
        var hasCoordinates = !string.IsNullOrWhiteSpace(Coordinates);
        if (!hasPlace && !hasCoordinates && string.IsNullOrWhiteSpace(Distance))
        {
            return (null, null);
        }

        if (!GeographicInput.TryNumber(Distance, out var kilometres) || !PickupRadius.IsValidDistance(kilometres))
        {
            return (null, "Enter a positive, finite radius in kilometres.");
        }

        if (hasPlace == hasCoordinates)
        {
            return (null, "Enter either a place or coordinates for the search centre.");
        }

        if (hasCoordinates)
        {
            return GeographicInput.ParseCoordinates(Coordinates) is { } centre
                ? (new PickupRadius(centre, kilometres), null)
                : (null, "Enter valid latitude and longitude, separated by a comma.");
        }

        if (lookup is null)
        {
            return (null, "Place lookup is unavailable. Enter coordinates for the search centre.");
        }

        var candidates = lookup.Find(Place.Trim());
        return candidates.Length switch
        {
            0 => (null, "No location found. Try another place or enter coordinates."),
            1 => (new PickupRadius(candidates[0], kilometres), null),
            _ => (null, "Multiple locations matched. Enter a more specific place or use coordinates.")
        };
    }
}
