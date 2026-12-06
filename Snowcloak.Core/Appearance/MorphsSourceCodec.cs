using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;
using CommonSync.Contracts;

namespace Snowcloak.Core.Appearance;

public static class MorphsSourceCodec
{
    public static MorphsBody Decode(string source)
    {
        if (string.IsNullOrEmpty(source)) return new([]);
        if (source.StartsWith("CSS1:", StringComparison.Ordinal)) return Snowcloak.API.CommonSync.GposeState.Decode<MorphsBody>(Convert.FromBase64String(source[5..]), Snowcloak.API.CommonSync.SyncDomain.Morphs);
        var root = OptionalSourceJson.Parse(source, base64: true); OptionalSourceJson.Known(root, "Bones");
        var bones = ImmutableArray.CreateBuilder<MorphBone>();
        foreach (var pair in root["Bones"] as JsonObject ?? new())
        {
            var bone = pair.Value as JsonObject ?? throw new InvalidDataException("Invalid morph bone.");
            OptionalSourceJson.Known(bone, "Translation", "Rotation", "Scaling", "ChildScaling", "ChildScaleIndependent", "PropagateTranslation", "PropagateRotation", "PropagateScale");
            bones.Add(new(pair.Key, OptionalSourceJson.Vector(bone["Translation"]), OptionalSourceJson.Vector(bone["Rotation"]), OptionalSourceJson.Vector(bone["Scaling"]), OptionalSourceJson.Vector(bone["ChildScaling"]),
                (byte)((OptionalSourceJson.Bool(bone["ChildScaleIndependent"]) ? 1 : 0) | (OptionalSourceJson.Bool(bone["PropagateTranslation"]) ? 2 : 0) | (OptionalSourceJson.Bool(bone["PropagateRotation"]) ? 4 : 0) | (OptionalSourceJson.Bool(bone["PropagateScale"]) ? 8 : 0))));
        }
        return new(bones.ToImmutable());
    }
    public static string Encode(MorphsBody body)
    {
        if (body.Bones.IsEmpty) return string.Empty;
        var bones = new JsonObject();
        foreach (var bone in body.Bones)
        {
            if (new[] { bone.Translation.X, bone.Translation.Y, bone.Translation.Z, bone.Scaling.X, bone.Scaling.Y, bone.Scaling.Z, bone.ChildScaling.X, bone.ChildScaling.Y, bone.ChildScaling.Z }.Any(v => v is < -512 or > 512)
                || new[] { bone.Rotation.X, bone.Rotation.Y, bone.Rotation.Z }.Any(v => v is < -180 or > 180)) throw new NotSupportedException("Morph values exceed the legacy reader's range.");
            bones.Add(bone.Name, new JsonObject { ["Translation"] = OptionalSourceJson.Vector(bone.Translation), ["Rotation"] = OptionalSourceJson.Vector(bone.Rotation), ["Scaling"] = OptionalSourceJson.Vector(bone.Scaling), ["ChildScaling"] = OptionalSourceJson.Vector(bone.ChildScaling),
                ["ChildScaleIndependent"] = (bone.Behavior & 1) != 0, ["PropagateTranslation"] = (bone.Behavior & 2) != 0, ["PropagateRotation"] = (bone.Behavior & 4) != 0, ["PropagateScale"] = (bone.Behavior & 8) != 0 });
        }
        return OptionalSourceJson.Base64(new JsonObject { ["Bones"] = bones }.ToJsonString());
    }
}
