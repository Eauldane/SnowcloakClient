using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Snowcloak.API.Dto.CharaData;

namespace Snowcloak.Core.CharaData;

public static class PoseDataCodec
{
    public static PoseData FromBrioJson(string json)
    {
        return new PoseData { CommonSyncDocument = Snowcloak.API.CommonSync.GposeState.Encode(Snowcloak.Core.Appearance.GposeSourceCodec.Decode(json), Snowcloak.API.CommonSync.SyncDomain.GposePose) };
    }

    public static string ToBrioJson(PoseData pose)
    {
        if (pose.CommonSyncDocument is { Length: > 0 } document)
            return Snowcloak.Core.Appearance.GposeSourceCodec.Encode(Snowcloak.API.CommonSync.GposeState.Decode<CommonSync.Contracts.GposeBody>(document, Snowcloak.API.CommonSync.SyncDomain.GposePose));
        var node = new JsonObject
        {
            ["Bones"] = WriteSection(pose.Bones),
            ["MainHand"] = WriteSection(pose.MainHand),
            ["OffHand"] = WriteSection(pose.OffHand),
        };

        return node.ToJsonString();
    }

    private static JsonObject WriteSection(Dictionary<string, BoneData>? bones)
    {
        var section = new JsonObject();
        if (bones is null)
            return section;

        foreach (var (name, bone) in bones)
            section[name] = WriteBone(bone);

        return section;
    }

    private static JsonObject WriteBone(BoneData bone)
    {
        return new JsonObject
        {
            ["Position"] = FormatTriple(bone.PositionX, bone.PositionY, bone.PositionZ),
            ["Scale"] = FormatTriple(bone.ScaleX, bone.ScaleY, bone.ScaleZ),
            ["Rotation"] = FormatQuad(bone.RotationX, bone.RotationY, bone.RotationZ, bone.RotationW),
        };
    }

    private static string FormatTriple(float x, float y, float z)
        => $"{x.ToString(CultureInfo.InvariantCulture)}, {y.ToString(CultureInfo.InvariantCulture)}, {z.ToString(CultureInfo.InvariantCulture)}";

    private static string FormatQuad(float x, float y, float z, float w)
        => $"{x.ToString(CultureInfo.InvariantCulture)}, {y.ToString(CultureInfo.InvariantCulture)}, {z.ToString(CultureInfo.InvariantCulture)}, {w.ToString(CultureInfo.InvariantCulture)}";

}
