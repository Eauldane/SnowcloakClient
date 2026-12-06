using System.Collections.Immutable;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommonSync.Contracts;
using Snowcloak.API.CommonSync;
using Snowcloak.API.Data.Enum;

namespace Snowcloak.Core.Appearance;

public static class AppearanceSourceCodec
{
    private static readonly string[] Fields = "Race Gender BodyType Height Clan Face Hairstyle Highlights SkinColor EyeColorRight HairColor HighlightsColor FacialFeature1 FacialFeature2 FacialFeature3 FacialFeature4 FacialFeature5 FacialFeature6 FacialFeature7 LegacyTattoo TattooColor Eyebrows EyeColorLeft EyeShape SmallIris Nose Jaw Mouth Lipstick LipColor MuscleMass TailShape BustSize FacePaint FacePaintReversed FacePaintColor".Split(' ');
    private static readonly string[] Slots = "MainHand OffHand Head Body Hands Legs Feet Ears Neck Wrists RFinger LFinger".Split(' ');
    private static readonly string[] Parameters = "SkinDiffuse MuscleTone LipDiffuse HairDiffuse HairHighlight LeftEye RightEye FeatureColor FacePaintUvMultiplier FacePaintUvOffset DecalColor LeftLimbalIntensity RightLimbalIntensity".Split(' ');
    private static readonly string[] MaterialFields = "DiffuseR DiffuseG DiffuseB SpecularR SpecularG SpecularB EmissiveR EmissiveG EmissiveB SpecularA Gloss Roughness Metalness Sheen SheenTint SheenAperture Exposure Anisotropy SphereMapMask".Split(' ');

    public static AppearanceState Decode(string source, ObjectKind kind)
    {
        if (source.Length > 6 * 1024 * 1024) throw new InvalidDataException("Appearance source exceeds the size limit.");
        var bytes = Convert.FromBase64String(source);
        if (bytes.Length == 0 || bytes[0] != 6) throw new NotSupportedException("Unsupported appearance source profile.");
        using var input = new MemoryStream(bytes, 1, bytes.Length - 1);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        CopyBounded(gzip, output);
        return DecodeJson(output.ToArray(), kind);
    }

    public static AppearanceState DecodeJson(ReadOnlyMemory<byte> source, ObjectKind kind)
    {
        using var json = JsonDocument.Parse(source);
        var root = json.RootElement;
        if (root.GetProperty("FileVersion").GetInt32() != 1) throw new NotSupportedException("Unsupported appearance design version.");
        var customize = Get(root, "Customize"); var equipment = Get(root, "Equipment");
        RequireFields(customize, Fields.Concat(["ModelId", "Array", "Wetness"]));
        RequireFields(equipment, Slots.Concat(["Hat", "Visor", "Weapon", "VieraEars", "Array"]));
        RequireFields(Get(root, "Bonus"), ["Glasses"]);
        RequireFields(Get(root, "Parameters"), Parameters);
        var nonhuman = Get(customize, "Array").ValueKind == JsonValueKind.String;
        var values = nonhuman ? Convert.FromBase64String(Get(customize, "Array").GetString()!).ToImmutableArray()
            : Fields.Select(name => Byte(Get(customize, name), "Value")).ToImmutableArray();
        ulong mask = 0;
        for (var i = 0; i < Fields.Length; i++) if (Bool(Get(customize, Fields[i]), "Apply")) mask |= 1UL << i;
        var slots = ImmutableArray.CreateBuilder<EquipmentSlot>();
        for (byte i = 0; i < Slots.Length; i++)
        {
            var item = Get(equipment, Slots[i]); if (item.ValueKind == JsonValueKind.Undefined) continue;
            var flags = (byte)((Bool(item, "Apply") ? 1 : 0) | (Bool(item, "ApplyStain") ? 2 : 0) | (Bool(item, "Crest") ? 4 : 0) | (Bool(item, "ApplyCrest") ? 8 : 0));
            slots.Add(new(i, UInt(item, "ItemId"), Byte(item, "Stain"), Byte(item, "Stain2"), flags));
        }
        var bonus = ImmutableArray.CreateBuilder<BonusSlot>();
        var glasses = Get(Get(root, "Bonus"), "Glasses");
        if (glasses.ValueKind != JsonValueKind.Undefined) bonus.Add(new(0, UInt(glasses, "BonusId"), Bool(glasses, "Apply")));
        byte visibility = 0, apply = 0;
        var meta = new[] { (customize, "Wetness", "Value"), (equipment, "Hat", "Show"), (equipment, "Visor", "IsToggled"), (equipment, "Weapon", "Show"), (equipment, "VieraEars", "Show") };
        for (var i = 0; i < meta.Length; i++)
        {
            var entry = Get(meta[i].Item1, meta[i].Item2);
            if (Bool(entry, meta[i].Item3)) visibility |= (byte)(1 << i);
            if (Bool(entry, "Apply")) apply |= (byte)(1 << i);
        }
        var parameters = ImmutableArray.CreateBuilder<AppearanceParameter>();
        for (byte i = 0; i < Parameters.Length; i++)
        {
            var entry = Get(Get(root, "Parameters"), Parameters[i]); if (entry.ValueKind == JsonValueKind.Undefined) continue;
            parameters.Add(new(i, Bool(entry, "Apply"), Components(i).Select(name => Float(entry, name)).ToImmutableArray()));
        }
        var materials = ImmutableArray.CreateBuilder<MaterialRow>(); var rows = Get(root, "Materials");
        if (rows.ValueKind == JsonValueKind.Object)
            foreach (var row in rows.EnumerateObject())
            {
                var address = uint.Parse(row.Name, System.Globalization.NumberStyles.HexNumber); var entry = row.Value;
                uint presence = 0; var data = ImmutableArray.CreateBuilder<float>();
                for (var i = 0; i < MaterialFields.Length; i++)
                    if (Get(entry, MaterialFields[i]) is { ValueKind: JsonValueKind.Number } value)
                    { presence |= 1u << i; data.Add(value.GetSingle()); }
                RequireFields(entry, MaterialFields.Concat(["Enabled", "Revert", "Mode", "SphereMapIndex"]));
                var modeToken = Get(entry, "Mode");
                var mode = modeToken.ValueKind == JsonValueKind.Undefined ? (byte)0 : modeToken.GetString() switch { "Legacy" => (byte)0, "Dawntrail" => (byte)1, _ => throw new NotSupportedException("Unknown material mode.") };
                materials.Add(new((byte)(address >> 24), (byte)(address >> 16), (byte)(address >> 8), (byte)address,
                    (byte)((Bool(entry, "Enabled") ? 1 : 0) | (Bool(entry, "Revert") ? 2 : 0)), mode, presence, data.ToImmutable(),
                    Get(entry, "SphereMapIndex").ValueKind == JsonValueKind.Number && UInt(entry, "SphereMapIndex") != ushort.MaxValue ? checked((ushort)UInt(entry, "SphereMapIndex")) : null));
            }
        var raw = Get(equipment, "Array");
        return new(new((uint)kind, [
            new(new CustomizationBody(checked((uint)UInt(customize, "ModelId")), (byte)(nonhuman ? 1 : 0), values, mask)),
            new(new EquipmentBody(slots.ToImmutable(), bonus.ToImmutable(), raw.ValueKind == JsonValueKind.String ? Convert.FromBase64String(raw.GetString()!).ToImmutableArray() : null)),
            new(new VisibilityBody(visibility, apply)), new(new ParametersBody(parameters.ToImmutable())), new(new MaterialsBody(materials.ToImmutable()))]));
    }

    public static string Encode(AppearanceState state, bool validateReader = true)
    {
        var json = EncodeJson(state, validateReader);
        using var output = new MemoryStream(); output.WriteByte(6);
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, true)) gzip.Write(json);
        return Convert.ToBase64String(output.ToArray());
    }

    public static byte[] EncodeJson(AppearanceState state, bool validateReader = true)
    {
        var root = new JsonObject { ["FileVersion"] = 1 };
        var customize = new JsonObject(); var equipment = new JsonObject(); var bonus = new JsonObject(); var parameters = new JsonObject(); var materials = new JsonObject();
        root["Customize"] = customize; root["Equipment"] = equipment; root["Bonus"] = bonus; root["Parameters"] = parameters; root["Materials"] = materials;
        foreach (var module in state.Actor.Modules)
            switch (module.Body)
            {
                case CustomizationBody body:
                    if (validateReader && (body.Representation == 1 || body.ModelId != 0))
                        throw new NotSupportedException("Glamourer cannot apply nonhuman appearance. Use Weave for this.");
                    customize["ModelId"] = body.ModelId;
                    if (body.Representation == 1) customize["Array"] = Convert.ToBase64String(body.Values.AsSpan());
                    else for (var i = 0; i < Fields.Length; i++) customize[Fields[i]] = new JsonObject { ["Value"] = body.Values[i], ["Apply"] = (body.ApplyMask & (1UL << i)) != 0 };
                    break;
                case EquipmentBody body:
                    foreach (var item in body.Slots) equipment[Slots[item.Slot]] = new JsonObject { ["ItemId"] = item.ItemId, ["Stain"] = item.Stain1, ["Stain2"] = item.Stain2, ["Apply"] = item.ApplyItem, ["ApplyStain"] = item.ApplyStains, ["Crest"] = item.Crest, ["ApplyCrest"] = item.ApplyCrest };
                    foreach (var item in body.Bonus.Where(item => item.Slot == 0))
                    {
                        bonus["Glasses"] = new JsonObject { ["BonusId"] = item.ItemId, ["Apply"] = item.Apply };
                    }
                    if (body.NonhumanEquipment is { } raw)
                    {
                        if (validateReader && raw.Length != 80) throw new NotSupportedException("Appearance source reader requires 80 nonhuman equipment bytes.");
                        equipment["Array"] = Convert.ToBase64String(raw.AsSpan());
                    }
                    break;
                case VisibilityBody body:
                    var targets = new[] { (customize, "Wetness", "Value"), (equipment, "Hat", "Show"), (equipment, "Visor", "IsToggled"), (equipment, "Weapon", "Show"), (equipment, "VieraEars", "Show") };
                    for (var i = 0; i < targets.Length; i++) targets[i].Item1[targets[i].Item2] = new JsonObject { [targets[i].Item3] = (body.Values & (1 << i)) != 0, ["Apply"] = (body.Apply & (1 << i)) != 0 };
                    break;
                case ParametersBody body:
                    foreach (var parameter in body.Parameters)
                    {
                        var entry = new JsonObject { ["Apply"] = parameter.Apply }; var names = Components(parameter.Id);
                        for (var i = 0; i < names.Length; i++) entry[names[i]] = parameter.Values[i];
                        parameters[Parameters[parameter.Id]] = entry;
                    }
                    break;
                case MaterialsBody body:
                    foreach (var row in body.Rows)
                    {
                        var entry = new JsonObject { ["Enabled"] = (row.Flags & 1) != 0, ["Revert"] = (row.Flags & 2) != 0, ["Mode"] = row.Mode == 0 ? "Legacy" : "Dawntrail" };
                        var index = 0;
                        for (var i = 0; i < MaterialFields.Length; i++) if ((row.ValueMask & (1u << i)) != 0) entry[MaterialFields[i]] = row.Values[index++];
                        if (row.SphereMapIndex is { } sphere) entry["SphereMapIndex"] = sphere;
                        materials[row.Address.ToString("X8")] = entry;
                    }
                    break;
            }
        return JsonSerializer.SerializeToUtf8Bytes(root);
    }

    private static void RequireFields(JsonElement source, IEnumerable<string> names)
    {
        if (source.ValueKind != JsonValueKind.Object) return;
        var known = names.ToHashSet(StringComparer.Ordinal);
        if (source.EnumerateObject().Any(property => !known.Contains(property.Name)))
            throw new NotSupportedException("Appearance source contains fields outside the supported profile.");
    }

    private static string[] Components(int id) => id switch { 1 or 11 or 12 => ["Percentage"], 8 or 9 => ["Value"], 2 or 10 => ["Red", "Green", "Blue", "Alpha"], _ => ["Red", "Green", "Blue"] };
    private static JsonElement Get(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;
    private static bool Bool(JsonElement element, string name) => Get(element, name).ValueKind == JsonValueKind.True;
    private static ulong UInt(JsonElement element, string name) => Get(element, name) is { ValueKind: JsonValueKind.Number } value ? value.GetUInt64() : 0;
    private static byte Byte(JsonElement element, string name) => checked((byte)UInt(element, name));
    private static float Float(JsonElement element, string name) => Get(element, name) is { ValueKind: JsonValueKind.Number } value ? value.GetSingle() : 0;
    internal static void CopyBounded(Stream input, Stream output)
    {
        var buffer = new byte[8192]; int count;
        while ((count = input.Read(buffer)) != 0)
        {
            if (output.Length + count > 4 * 1024 * 1024) throw new InvalidDataException("Source state exceeds the size limit.");
            output.Write(buffer, 0, count);
        }
    }
}
