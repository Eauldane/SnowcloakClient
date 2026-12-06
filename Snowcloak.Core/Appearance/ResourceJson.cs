using System.Globalization;
using System.Text.Json;
using CommonSync.Contracts;

namespace Snowcloak.Core.Appearance;

internal static class ResourceJson
{
    internal static JsonElement Get(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;
    internal static string Text(JsonElement obj, string name, string fallback = "")
    {
        var value = Get(obj, name); return value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? fallback : value.GetString()!;
    }
    internal static ulong UInt(JsonElement obj, string name, ulong fallback = 0)
    {
        var value = Get(obj, name);
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return fallback;
        return Number(value);
    }
    internal static ulong Number(JsonElement value)
        => value.ValueKind == JsonValueKind.String ? ulong.Parse(value.GetString()!, CultureInfo.InvariantCulture) : value.GetUInt64();
    internal static int Int(JsonElement obj, string name, int fallback = 0)
    {
        var value = Get(obj, name); return value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? fallback : value.GetInt32();
    }
    internal static bool Bool(JsonElement obj, string name, bool fallback = false)
    {
        var value = Get(obj, name); return value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? fallback : value.GetBoolean();
    }
    internal static float Float(JsonElement obj, string name, float fallback = 0)
    {
        var value = Get(obj, name); return value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? fallback : value.GetSingle();
    }
    internal static uint Enum(JsonElement obj, string name, string enumeration, uint fallback = 0)
    {
        var value = Get(obj, name);
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return fallback;
        if (value.ValueKind == JsonValueKind.Number)
        {
            var numeric = value.GetUInt32();
            if (GameProfile1.IsDefined(enumeration, numeric)) return numeric;
        }
        else if (GameProfile1.TryParse(enumeration, value.GetString()!, out var numeric)) return checked((uint)numeric);
        throw new InvalidDataException($"Unknown {enumeration} value in {name}.");
    }
    internal static IEnumerable<JsonElement> Array(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return [];
        if (value.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Expected a JSON array.");
        return value.EnumerateArray();
    }
}
