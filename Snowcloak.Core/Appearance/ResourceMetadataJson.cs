using System.Collections.Immutable;
using System.Text.Json;
using CommonSync.Contracts;

namespace Snowcloak.Core.Appearance;

public static class ResourceMetadataJson
{
    private static readonly string[] Types = ["Unknown", "Imc", "Eqdp", "Eqp", "Est", "Gmp", "Rsp", "GlobalEqp", "Atch", "Shp", "Atr"];

    public static ImmutableArray<MetadataEdit> Read(JsonElement array)
    {
        var edits = new Dictionary<string, MetadataEdit>(StringComparer.Ordinal);
        foreach (var item in ResourceJson.Array(array))
        {
            var type = ResourceJson.Get(item, "Type");
            var name = type.ValueKind == JsonValueKind.Number ? type.GetInt32() is > 0 and <= 10 ? Types[type.GetInt32()] : "Unknown" : type.GetString();
            var data = ResourceJson.Get(item, "Manipulation");
            if (data.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Metadata manipulation data is absent.");
            var entry = ResourceJson.Get(data, "Entry");
            MetadataEdit edit = name?.ToUpperInvariant() switch
            {
                "IMC" => new ImcEdit(ReadImcKey(data), ReadImcValue(entry)),
                "EQDP" => ReadEqdp(data, entry),
                "EQP" => new EqpEdit(U16(data, "SetId"), Enum8(data, "Slot", "EquipSlot"), ResourceJson.Number(entry)),
                "EST" => new EstEdit(U16(data, "SetId"), Enum8(data, "Slot", "EstType"), GenderRace(data), checked((ushort)ResourceJson.Number(entry))),
                "GMP" => new GmpEdit(U16(data, "SetId"), ResourceJson.Bool(entry, "Enabled"), ResourceJson.Bool(entry, "Animated"), U16(entry, "RotationA"), U16(entry, "RotationB"), U16(entry, "RotationC"), U8(entry, "UnknownA"), U8(entry, "UnknownB")),
                "RSP" => new RspEdit(Enum8(data, "SubRace", "SubRace"), Enum8(data, "Attribute", "RspAttribute"), entry.GetSingle()),
                "GLOBALEQP" => new GlobalEqpEdit(Enum8(data, "Type", "GlobalEqpType", byte.MaxValue), U16(data, "Condition")),
                "ATCH" => new AtchEdit(AttachType(data), GenderRace(data), U16(data, "Index"), ResourceJson.Text(entry, "Bone"), ResourceJson.Float(entry, "Scale"),
                    new(ResourceJson.Float(entry, "OffsetX"), ResourceJson.Float(entry, "OffsetY"), ResourceJson.Float(entry, "OffsetZ")),
                    new(ResourceJson.Float(entry, "RotationX"), ResourceJson.Float(entry, "RotationY"), ResourceJson.Float(entry, "RotationZ"))),
                "SHP" => new ShpEdit(ResourceJson.Enum(data, "Slot", "HumanSlot", uint.MaxValue), OptionalId(data), ResourceJson.Text(data, "Shape"), Connector(data),
                    checked((ushort)ResourceJson.Enum(data, "GenderRaceCondition", "GenderRace")), entry.GetBoolean()),
                "ATR" => new AtrEdit(ResourceJson.Enum(data, "Slot", "HumanSlot", uint.MaxValue), OptionalId(data), ResourceJson.Text(data, "Attribute"),
                    checked((ushort)ResourceJson.Enum(data, "GenderRaceCondition", "GenderRace")), entry.GetBoolean()),
                _ => throw new NotSupportedException($"Unknown metadata family {name}."),
            };
            ValidateIdentifier(edit);
            if (!edits.TryAdd(CanonicalCodec.MetadataKey(edit), edit)) throw new InvalidDataException("Duplicate metadata identifier.");
        }
        var result = edits.Values.ToImmutableArray();
        _ = CanonicalCodec.EncodeBody(new MetadataBody(result), new(MaxDocumentBytes: 64 * 1024 * 1024, MaxListItems: 1000000));
        return result;
    }

    internal static ImcKey ReadImcKey(JsonElement data)
    {
        var type = Enum8(data, "ObjectType", "ObjectType");
        var body = Enum8(data, "BodySlot", "BodySlot");
        if (type == Value("ObjectType", "Monster") || type == Value("ObjectType", "Weapon")) body = (byte)Value("BodySlot", "Body");
        var key = new ImcKey(U16(data, "PrimaryId"), U8(data, "Variant"), type, U16(data, "SecondaryId"), Enum8(data, "EquipSlot", "EquipSlot"), body);
        if (type == Value("ObjectType", "Equipment") || type == Value("ObjectType", "Accessory"))
        {
            if (key.EquipSlot is not (3 or 4 or 5 or 7 or 8 or 9 or 10 or 11 or 12 or 14) || key.SecondaryId != 0 || key.BodySlot != 0)
                throw new InvalidDataException("Invalid equipment IMC identifier.");
        }
        else if (type == Value("ObjectType", "DemiHuman"))
        {
            if (key.EquipSlot is not (3 or 4 or 5 or 7 or 8 or 9 or 10 or 11 or 12 or 14) || key.BodySlot != 0)
                throw new InvalidDataException("Invalid demihuman IMC identifier.");
        }
        else if (type != Value("ObjectType", "Monster") && type != Value("ObjectType", "Weapon"))
            throw new InvalidDataException("Invalid IMC object type.");
        return key;
    }
    internal static ImcValue ReadImcValue(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object) throw new InvalidDataException("IMC entry is absent.");
        return new(U8(entry, "MaterialId"), U8(entry, "DecalId"), U16(entry, "AttributeMask"), U8(entry, "SoundId"), U8(entry, "VfxId"), U8(entry, "MaterialAnimationId"));
    }
    private static EqdpEdit ReadEqdp(JsonElement data, JsonElement entry)
    {
        var slot = Enum8(data, "Slot", "EquipSlot");
        var offset = slot switch { 3 or 9 => 0, 4 or 10 => 2, 5 or 11 => 4, 7 or 12 => 6, 8 or 14 => 8, _ => throw new InvalidDataException("Invalid EQDP slot.") };
        var bits = checked((ushort)ResourceJson.Number(entry));
        return new(U16(data, "SetId"), slot, GenderRace(data), (bits & (1 << offset)) != 0, (bits & (2 << offset)) != 0);
    }
    private static ushort GenderRace(JsonElement data)
    {
        var gender = ResourceJson.Enum(data, "Gender", "Gender"); var race = ResourceJson.Enum(data, "Race", "ModelRace");
        if (gender is < 1 or > 4) throw new InvalidDataException("Invalid metadata gender.");
        var result = race == 0 && gender is 3 or 4 ? (gender == 3 ? 9104u : 9204u)
            : ((race - 1) * 2 + (gender is 2 or 4 ? 2u : 1u)) * 100 + (gender >= 3 ? 4u : 1u);
        if (race == 0 && gender < 3 || !GameProfile1.IsDefined("GenderRace", result)) throw new InvalidDataException("Invalid metadata race.");
        return checked((ushort)result);
    }
    private static uint AttachType(JsonElement data)
    {
        var value = ResourceJson.Get(data, "Type");
        if (value.ValueKind == JsonValueKind.Number) return value.GetUInt32();
        var text = value.GetString()!;
        if (GameProfile1.TryParse("AtchType", text, out var known)) return checked((uint)known);
        if (text.Length is < 1 or > 4 || text.Any(c => c > 127)) throw new InvalidDataException("Invalid attachment type.");
        uint code = 0; foreach (var c in text) code = code << 8 | c;
        return code;
    }
    private static byte Connector(JsonElement data)
    {
        var value = ResourceJson.Get(data, "ConnectorCondition");
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return 0;
        if (value.ValueKind == JsonValueKind.Number) return value.GetByte();
        return value.GetString() switch { "None" => 0, "Wrists" => 1, "Waist" => 2, "Ankles" => 3, _ => throw new InvalidDataException("Unknown connector condition.") };
    }
    private static ushort? OptionalId(JsonElement data)
        => ResourceJson.Get(data, "Id").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : U16(data, "Id");
    private static byte U8(JsonElement data, string name) => checked((byte)ResourceJson.UInt(data, name));
    private static ushort U16(JsonElement data, string name) => checked((ushort)ResourceJson.UInt(data, name));
    private static byte Enum8(JsonElement data, string name, string enumeration, byte fallback = 0) => checked((byte)ResourceJson.Enum(data, name, enumeration, fallback));
    private static uint Value(string enumeration, string name) => checked((uint)GameProfile1.Enums[enumeration][name]);
    private static void ValidateIdentifier(MetadataEdit edit)
    {
        var valid = edit switch
        {
            EqpEdit e => e.EquipSlot is 3 or 4 or 5 or 7 or 8,
            EqdpEdit e => e.GenderRace != 0,
            EstEdit e => e.GenderRace != 0,
            RspEdit e => e.SubRace is >= 1 and <= 16 && e.Attribute < 14,
            GlobalEqpEdit e => e.Operation < 5 ? e.ConditionSetId != 0 : e.Operation <= 9 && e.ConditionSetId == 0,
            AtchEdit e => e.AttachType != 0 && e.EntryIndex != ushort.MaxValue && e.GenderRace % 100 == 1 && e.GenderRace / 100 <= 18 && !string.IsNullOrEmpty(e.Bone),
            ShpEdit e => e.HumanSlot != 17 && (e.HumanSlot != uint.MaxValue || e.ModelId is null) && !string.IsNullOrEmpty(e.Shape),
            AtrEdit e => e.HumanSlot != 17 && (e.HumanSlot != uint.MaxValue || e.ModelId is null) && !string.IsNullOrEmpty(e.Attribute),
            _ => true,
        };
        if (!valid) throw new InvalidDataException($"Invalid metadata identifier in family {edit.Type}.");
    }
}
