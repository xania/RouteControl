using System.Collections.Immutable;
using RouteControl.Domain;

namespace RouteControl;

// The provider returns every candidate for a place or address. The caller decides how to handle ambiguity.
internal interface ILocationLookup
{
    ImmutableArray<GeoCoordinates> Find(string location);
}

internal sealed class FictionalLocationLookup : ILocationLookup
{
    public ImmutableArray<GeoCoordinates> Find(string location) => location.ToUpperInvariant() switch
    {
        "ALDER DEPOT" => [new(0, 0)],
        "BIRCH DEPOT" => [new(0, 0.5)],
        "FERN DEPOT" => [new(0, 1)],
        "WILLOW DEPOT" => [new(0, 2)],
        "TRAINING DEPOT" => [new(0, 0), new(0, 1)],
        _ => []
    };
}
