using Snowcloak.API.Dto.CharaData;

namespace Snowcloak.Core.CharaData;

public readonly record struct GposeLocationMatch(bool IsKnown, bool SameMap, bool SameServer, bool SameLocation);

public static class GposeLocationComparison
{
    public static GposeLocationMatch Compare(LocationInfo? peer, LocationInfo? own)
    {
        if (peer is not { MapId: > 0, ServerId: > 0, TerritoryId: > 0 } peerLocation
            || own is not { MapId: > 0, ServerId: > 0, TerritoryId: > 0 } ownLocation)
            return default;

        return new GposeLocationMatch(true,
            peerLocation.MapId == ownLocation.MapId && peerLocation.TerritoryId == ownLocation.TerritoryId,
            peerLocation.ServerId == ownLocation.ServerId,
            peerLocation == ownLocation);
    }
}
