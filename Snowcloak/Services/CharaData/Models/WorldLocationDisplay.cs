using Dalamud.Utility;
using ElezenTools.Data;
using ElezenTools.Services;
using Lumina.Excel.Sheets;
using Snowcloak.API.Dto.CharaData;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace Snowcloak.Services.CharaData.Models;

internal sealed record WorldLocationDisplay(WorldData? Source, Map? Map, Vector2? Coordinates, string Description)
{
    public static WorldLocationDisplay Waiting { get; } = new(null, null, null, "Waiting for location");

    public static Task<WorldLocationDisplay> Create(WorldData? source, DalamudUtilService game)
    {
        return Service.RunOnFrameworkAsync(() =>
        {
            if (source is not { } worldData) return Waiting;
            var location = worldData.LocationInfo;
            var hasMap = game.Maps.TryGetValue(location.MapId, out var mapData) && mapData.Map.RowId != 0;
            Map? map = hasMap ? mapData.Map : null;
            Vector2? coordinates = hasMap
                ? MapUtil.WorldToMap(new Vector2(worldData.PositionX, worldData.PositionZ), mapData.Map)
                : null;
            var server = ElezenData.Worlds.GetById(location.ServerId)?.Name ?? "Unknown";
            var territory = game.TerritoryData.GetValueOrDefault(location.TerritoryId, "Unknown");
            StringBuilder description = new();
            description.AppendLine("Server: " + server);
            description.AppendLine("Territory: " + territory);
            description.AppendLine("Map: " + (hasMap ? mapData.MapName : "Unknown"));
            if (location.WardId != 0) description.AppendLine("Ward #: " + location.WardId);
            if (location.DivisionId != 0) description.AppendLine("Division #: " + location.DivisionId);
            if (location.HouseId != 0) description.AppendLine("House #: " + (location.HouseId == 100 ? "Apartments" : location.HouseId.ToString(CultureInfo.InvariantCulture)));
            if (location.RoomId != 0) description.AppendLine("Apartment #: " + location.RoomId);
            description.AppendLine(coordinates is { } position
                ? "Coordinates: X: " + position.X.ToString("0.0", CultureInfo.InvariantCulture) + ", Y: " + position.Y.ToString("0.0", CultureInfo.InvariantCulture)
                : "Coordinates: Unknown");
            return new WorldLocationDisplay(source, map, coordinates, description.ToString());
        });
    }
}
