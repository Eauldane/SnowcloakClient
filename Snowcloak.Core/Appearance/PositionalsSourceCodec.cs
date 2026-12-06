using System.Collections.Immutable;
using System.Text.Json.Nodes;
using CommonSync.Contracts;

namespace Snowcloak.Core.Appearance;

public static class PositionalsSourceCodec
{
    public static PositionalsBody Decode(string source)
    {
        var root = string.IsNullOrEmpty(source) ? new JsonObject() : OptionalSourceJson.Parse(source);
        OptionalSourceJson.Known(root, "DefaultOffset", "EmoteConfigs", "TempOffset", "MinionPosition", "EmotePosition", "CustomVoiceId", "Tags", "Version", "PluginVersion", "E");
        var rules = ImmutableArray.CreateBuilder<EmoteRule>();
        foreach (var node in root["EmoteConfigs"] as JsonArray ?? new())
        {
            var rule = node as JsonObject ?? throw new InvalidDataException("Invalid positional rule.");
            OptionalSourceJson.Known(rule, "Emote", "LinkedEmotes", "Offset", "Rotation", "RelativeOffset");
            rules.Add(new(Emote(rule["Emote"]), (rule["LinkedEmotes"] as JsonArray ?? new()).Select(Emote).Distinct().OrderBy(e => e.ModeId).ThenBy(e => e.Cpose).ToImmutableArray(),
                OptionalSourceJson.Vector(rule["Offset"]), OptionalSourceJson.Float(rule["Rotation"]), OptionalSourceJson.Bool(rule["RelativeOffset"])));
        }
        return new(OptionalSourceJson.Float(root["DefaultOffset"]), rules.ToImmutable(), Offset(root["TempOffset"]), Offset(root["MinionPosition"]), Offset(root["EmotePosition"]), root["CustomVoiceId"]?.GetValue<ushort>(),
            (root["Tags"] as JsonObject ?? new()).Select(p => new KeyValuePair<string, string>(p.Key, p.Value?.GetValue<string>() ?? throw new InvalidDataException("Invalid tag value."))).ToImmutableArray(),
            new(root["Version"]?.GetValue<uint>() ?? 2, root["PluginVersion"]?.GetValue<string>() ?? string.Empty), OptionalSourceJson.Bool(root["E"]));
    }
    public static string Encode(PositionalsBody body)
    {
        var rules = new JsonArray(); foreach (var r in body.Rules) rules.Add(new JsonObject { ["Emote"] = Emote(r.Emote), ["LinkedEmotes"] = new JsonArray(r.Linked.Select(e => (JsonNode)Emote(e)).ToArray()),
            ["Offset"] = OptionalSourceJson.Vector(r.Offset), ["Rotation"] = r.Yaw, ["RelativeOffset"] = r.Relative });
        var tags = new JsonObject(); foreach (var p in body.Tags) tags.Add(p.Key, p.Value);
        return new JsonObject { ["DefaultOffset"] = body.DefaultOffset, ["EmoteConfigs"] = rules, ["TempOffset"] = Offset(body.Temporary), ["MinionPosition"] = Offset(body.MinionPosition), ["EmotePosition"] = Offset(body.PreciseEmotePosition),
            ["CustomVoiceId"] = body.CustomVoiceId, ["Tags"] = tags, ["Version"] = body.LegacyInfo?.SchemaVersion ?? 2, ["PluginVersion"] = body.LegacyInfo?.PluginVersion ?? string.Empty, ["E"] = body.EchoPresent }.ToJsonString();
    }
    private static EmoteId Emote(JsonNode? node)
    {
        var obj = node as JsonObject ?? throw new InvalidDataException("Missing emote identity."); OptionalSourceJson.Known(obj, "e", "c"); return new(obj["e"]?.GetValue<uint>() ?? 0, obj["c"]?.GetValue<byte>() ?? 0);
    }
    private static JsonObject Emote(EmoteId id) => new() { ["e"] = id.ModeId, ["c"] = id.Cpose };
    private static Offset6? Offset(JsonNode? node)
    {
        if (node == null) return null; var obj = node as JsonObject ?? throw new InvalidDataException("Invalid offset."); OptionalSourceJson.Known(obj, "X", "Y", "Z", "R", "Pitch", "Roll");
        return new(OptionalSourceJson.Float(obj["X"]), OptionalSourceJson.Float(obj["Y"]), OptionalSourceJson.Float(obj["Z"]), OptionalSourceJson.Float(obj["R"]), OptionalSourceJson.Float(obj["Pitch"]), OptionalSourceJson.Float(obj["Roll"]));
    }
    private static JsonObject? Offset(Offset6? v) => v is { } o ? new() { ["X"] = o.X, ["Y"] = o.Y, ["Z"] = o.Z, ["R"] = o.Yaw, ["Pitch"] = o.Pitch, ["Roll"] = o.Roll } : null;
}
