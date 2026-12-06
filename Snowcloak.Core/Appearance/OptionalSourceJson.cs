using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;

namespace Snowcloak.Core.Appearance;

internal static class OptionalSourceJson
{
    internal static readonly IComparer<string> Names = Comparer<string>.Create((a, b) => Encoding.UTF8.GetBytes(a).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(b)));
    internal static JsonObject Parse(string source, bool base64 = false) => JsonNode.Parse(base64 ? Encoding.UTF8.GetString(Convert.FromBase64String(source)) : source) as JsonObject ?? throw new InvalidDataException("Expected a source object.");
    internal static void Known(JsonObject source, params string[] fields)
    {
        foreach (var field in source) if (!fields.Contains(field.Key, StringComparer.Ordinal)) throw new NotSupportedException("Unsupported source field: " + field.Key);
    }
    internal static float Float(JsonNode? value, float fallback = 0)
    {
        var result = value?.GetValue<float>() ?? fallback;
        if (!float.IsFinite(result)) throw new InvalidDataException("Source float is not finite."); return result;
    }
    internal static bool Bool(JsonNode? value, bool fallback = false) => value?.GetValue<bool>() ?? fallback;
    internal static Vector3 Vector(JsonNode? value, Vector3 fallback = default)
    {
        if (value == null) return fallback;
        if (value is JsonObject obj) { Known(obj, "X", "Y", "Z"); return new(Float(obj["X"]), Float(obj["Y"]), Float(obj["Z"])); }
        var values = Components(value.GetValue<string>(), 3); return new(values[0], values[1], values[2]);
    }
    internal static Quaternion Rotation(JsonNode? value, Quaternion fallback = default)
    {
        if (value == null) return fallback;
        if (value is JsonObject obj) { Known(obj, "X", "Y", "Z", "W"); return new(Float(obj["X"]), Float(obj["Y"]), Float(obj["Z"]), Float(obj["W"])); }
        var values = Components(value.GetValue<string>(), 4); return new(values[0], values[1], values[2], values[3]);
    }
    internal static float[] Components(string value, int count)
    {
        var parts = value.Trim().Trim('<', '>').Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != count) throw new InvalidDataException("Invalid source vector.");
        var result = parts.Select(p => float.Parse(p, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
        if (result.Any(v => !float.IsFinite(v))) throw new InvalidDataException("Source vector is not finite."); return result;
    }
    internal static JsonObject Vector(Vector3 value) => new() { ["X"] = value.X, ["Y"] = value.Y, ["Z"] = value.Z };
    internal static string Triple(Vector3 value) => string.Join(", ", new[] { value.X, value.Y, value.Z }.Select(v => v.ToString("R", CultureInfo.InvariantCulture)));
    internal static string Quad(Quaternion value) => string.Join(", ", new[] { value.X, value.Y, value.Z, value.W }.Select(v => v.ToString("R", CultureInfo.InvariantCulture)));
    internal static string Base64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
}
