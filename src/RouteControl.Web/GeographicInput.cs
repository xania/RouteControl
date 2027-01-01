using System.Globalization;
using RouteControl.Domain;

namespace RouteControl.Web;

internal static class GeographicInput
{
    public static GeoCoordinates? ParseCoordinates(string value)
    {
        var separator = value.IndexOf(',');
        return separator >= 0 && TryNumber(value.AsSpan(0, separator), out var latitude) &&
            TryNumber(value.AsSpan(separator + 1), out var longitude) &&
            GeoCoordinates.AreValid(latitude, longitude)
            ? new GeoCoordinates(latitude, longitude)
            : null;
    }

    public static bool TryNumber(ReadOnlySpan<char> value, out double number) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
}
