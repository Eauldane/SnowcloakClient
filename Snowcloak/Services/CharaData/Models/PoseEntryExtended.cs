using Lumina.Excel.Sheets;
using Snowcloak.API.Dto.CharaData;
using System.Numerics;


namespace Snowcloak.Services.CharaData.Models;

public sealed record PoseEntryExtended : PoseEntry
{
    private PoseEntryExtended(PoseEntry basePose, CharaDataMetaInfoExtendedDto parent) : base(basePose)
    {
        HasPoseData = !string.IsNullOrEmpty(basePose.PoseData);
        HasWorldData = (WorldData ?? default) != default;
        if (HasWorldData)
        {
            Position = new(basePose.WorldData!.Value.PositionX, basePose.WorldData!.Value.PositionY, basePose.WorldData!.Value.PositionZ);
            Rotation = new(basePose.WorldData!.Value.RotationX, basePose.WorldData!.Value.RotationY, basePose.WorldData!.Value.RotationZ, basePose.WorldData!.Value.RotationW);
        }
        MetaInfo = parent;
    }

    public CharaDataMetaInfoExtendedDto MetaInfo { get; }
    public bool HasPoseData { get; }
    public bool HasWorldData { get; }
    public Vector3 Position { get; } = new();
    public Vector2? MapCoordinates { get; private set; }
    public Quaternion Rotation { get; } = new();
    public Map? Map { get; private set; }
    public string WorldDataDescriptor { get; private set; } = string.Empty;

    public static async Task<PoseEntryExtended> Create(PoseEntry baseEntry, CharaDataMetaInfoExtendedDto parent, DalamudUtilService dalamudUtilService)
    {
        PoseEntryExtended newPose = new(baseEntry, parent);

        if (newPose.HasWorldData)
        {
            var display = await WorldLocationDisplay.Create(newPose.WorldData, dalamudUtilService).ConfigureAwait(false);
            newPose.MapCoordinates = display.Coordinates;
            newPose.Map = display.Map;
            newPose.WorldDataDescriptor = display.Description;
        }

        return newPose;
    }
}
