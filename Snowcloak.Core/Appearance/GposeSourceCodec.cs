using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;
using CommonSync.Contracts;

namespace Snowcloak.Core.Appearance;

public static class GposeSourceCodec
{
    private static readonly string[] Groups = ["Bones", "MainHand", "OffHand", "Prop", "Ornament"];
    public static GposeBody Decode(string source)
    {
        var root = OptionalSourceJson.Parse(source); OptionalSourceJson.Known(root, "Bones", "MainHand", "OffHand", "Prop", "Ornament", "ModelDifference", "ModelAbsoluteValues", "Position", "Rotation", "Scale",
            "FileVersion", "TypeName", "ModelId", "RaceSexId", "FaceID", "GameVersion", "FileExtension", "Author", "Description", "Version", "Base64Image", "Tags");
        var groups = ImmutableArray.CreateBuilder<PoseGroup>();
        for (byte i = 0; i < Groups.Length; i++)
        {
            if (root[Groups[i]] is not JsonObject map) continue;
            groups.Add(new(i, map.Select(p => new PoseBone(p.Key, Transform(p.Value as JsonObject ?? throw new InvalidDataException("Invalid pose bone.")))).ToImmutableArray()));
        }
        PoseTransform identity = new(Vector3.Zero, Quaternion.Identity, Vector3.One);
        var metadata = new PoseMetadata(root["FileVersion"]?.GetValue<int>(), root["TypeName"]?.GetValue<string>(), root["ModelId"]?.GetValue<int>(), root["RaceSexId"]?.GetValue<string>(), root["FaceID"]?.GetValue<int>(),
            root["GameVersion"]?.GetValue<string>(), root["FileExtension"]?.GetValue<string>(), root["Author"]?.GetValue<string>(), root["Description"]?.GetValue<string>(), root["Version"]?.GetValue<string>(),
            root["Base64Image"] is { } image ? Convert.FromBase64String(image.GetValue<string>()).ToImmutableArray() : null,
            root["Tags"] is JsonArray tags ? tags.Select(t => t?.GetValue<string>() ?? throw new InvalidDataException("Invalid pose tag.")).ToImmutableArray() : null);
        return new(groups.ToImmutable(), root["ModelDifference"] is JsonObject diff ? Transform(diff) : identity, root["ModelAbsoluteValues"] is JsonObject absolute ? Transform(absolute) : identity,
            root.ContainsKey("Position") || root.ContainsKey("Rotation") || root.ContainsKey("Scale") ? new(OptionalSourceJson.Vector(root["Position"]), OptionalSourceJson.Rotation(root["Rotation"]), OptionalSourceJson.Vector(root["Scale"])) : null, metadata);
    }
    public static string Encode(GposeBody body)
    {
        var root = new JsonObject(); foreach (var group in body.Groups)
        {
            var map = new JsonObject(); foreach (var bone in group.Bones) map.Add(bone.Name, Transform(bone.Transform)); root[Groups[group.Group]] = map;
        }
        if (body.ModelDifference is { } difference) root["ModelDifference"] = Transform(difference);
        if (body.ModelAbsolute is { } absolute) root["ModelAbsoluteValues"] = Transform(absolute);
        if (body.LegacyTransform is { } legacy) { root["Position"] = OptionalSourceJson.Triple(legacy.Position); root["Rotation"] = OptionalSourceJson.Quad(legacy.Rotation); root["Scale"] = OptionalSourceJson.Triple(legacy.Scale); }
        if (body.Metadata is { } m)
        {
            root["FileVersion"] = m.FileVersion; root["TypeName"] = m.TypeName; root["ModelId"] = m.ModelId; root["RaceSexId"] = m.RaceSexId; root["FaceID"] = m.FaceId; root["GameVersion"] = m.GameVersion;
            root["FileExtension"] = m.FileExtension; root["Author"] = m.Author; root["Description"] = m.Description; root["Version"] = m.DocumentVersion;
            root["Base64Image"] = m.EmbeddedImage is { } image ? Convert.ToBase64String(image.AsSpan()) : null;
            root["Tags"] = m.Tags is { } tags ? new JsonArray(tags.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray()) : null;
        }
        return root.ToJsonString();
    }
    private static PoseTransform Transform(JsonObject obj)
    {
        OptionalSourceJson.Known(obj, "Position", "Rotation", "Scale"); return new(OptionalSourceJson.Vector(obj["Position"]), OptionalSourceJson.Rotation(obj["Rotation"]), OptionalSourceJson.Vector(obj["Scale"]));
    }
    private static JsonObject Transform(PoseTransform value) => new() { ["Position"] = OptionalSourceJson.Triple(value.Position), ["Rotation"] = OptionalSourceJson.Quad(value.Rotation), ["Scale"] = OptionalSourceJson.Triple(value.Scale) };
}
