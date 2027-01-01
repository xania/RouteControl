using System.Text.Json.Serialization;

namespace RouteControl.Domain;

public sealed record GeoCoordinates
{
    [JsonConstructor]
    public GeoCoordinates(double latitude, double longitude)
    {
        if (!AreValid(latitude, longitude))
        {
            throw new ArgumentException("Latitude must be between -90 and 90 and longitude between -180 and 180.");
        }

        Latitude = latitude;
        Longitude = longitude;
    }

    public double Latitude { get; }
    public double Longitude { get; }

    public static bool AreValid(double latitude, double longitude) =>
        latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180;
}

internal sealed class PickupRadius(GeoCoordinates centre, double kilometres)
{
    private const double EarthRadiusKm = 6371.0088;

    public static bool IsValidDistance(double kilometres) => double.IsFinite(kilometres) && kilometres > 0;

    public IEnumerable<FreightOffer> Match(IEnumerable<FreightOffer> offers) =>
        offers.Where(offer => offer.Details.PickupCoordinates is { } pickup &&
            DistanceKm(centre, pickup) <= kilometres);

    internal static double DistanceKm(GeoCoordinates start, GeoCoordinates end)
    {
        const double radiansPerDegree = Math.PI / 180;
        var latitudeHalfDelta = (end.Latitude - start.Latitude) * radiansPerDegree / 2;
        var longitudeHalfDelta = Math.IEEERemainder(end.Longitude - start.Longitude, 360) * radiansPerDegree / 2;
        var latitudeSine = Math.Sin(latitudeHalfDelta);
        var longitudeSine = Math.Sin(longitudeHalfDelta);
        var haversine = latitudeSine * latitudeSine +
            LatitudeCosine(start.Latitude) * LatitudeCosine(end.Latitude) * longitudeSine * longitudeSine;
        var clamped = Math.Clamp(haversine, 0, 1);
        return EarthRadiusKm * (2 * Math.Atan2(Math.Sqrt(clamped), Math.Sqrt(1 - clamped)));
    }

    private static double LatitudeCosine(double degrees) =>
        Math.Abs(degrees) == 90 ? 0 : Math.Cos(degrees * (Math.PI / 180));
}
