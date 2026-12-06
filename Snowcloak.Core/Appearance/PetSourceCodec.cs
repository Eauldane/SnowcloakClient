using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text;
using CommonSync.Contracts;

namespace Snowcloak.Core.Appearance;

public static class PetSourceCodec
{
    public static PetBody Decode(string source)
    {
        var text = new UnicodeEncoding(false, false, true).GetString(Convert.FromBase64String(source)); var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length < 5 || lines[0] != "[PetNicknames(4)]") throw new NotSupportedException("Unsupported pet export version.");
        var owner = new PetOwner(lines[1], ushort.Parse(lines[2], CultureInfo.InvariantCulture), ulong.Parse(lines[3], CultureInfo.InvariantCulture));
        var remaps = lines[4].Trim('[', ']').Split(',').Select(Id).ToImmutableArray(); if (remaps.Length != 5) throw new InvalidDataException("Five pet remaps are required.");
        var entries = ImmutableArray.CreateBuilder<PetName>();
        foreach (var line in lines.Skip(5))
        {
            var fields = line.Split('^'); if (fields.Length != 5) throw new InvalidDataException("Invalid pet entry.");
            entries.Add(new(Id(fields[0] + "^" + fields[1]), fields[2], Color(fields[3]), Color(fields[4])));
        }
        if (entries.Select(e => e.Id).Distinct().Count() != entries.Count) throw new NotSupportedException("Duplicate legacy pet entries cannot be normalized.");
        return new(owner, remaps, entries.ToImmutable());
    }
    public static string Encode(PetBody body)
    {
        static string Safe(string value) => value.IndexOfAny(['^', '\r', '\n']) < 0 ? value : throw new NotSupportedException("The legacy Pet provider cannot represent delimiters in a name.");
        static string IdText(PetId id) => unchecked((int)id.LeadingId).ToString(CultureInfo.InvariantCulture) + "^" + id.Kind.ToString(CultureInfo.InvariantCulture);
        static string ColorText(Vector3? color) => color.HasValue ? "<" + OptionalSourceJson.Triple(color.Value) + ">" : "null";
        var lines = new List<string> { "[PetNicknames(4)]", Safe(body.Owner.Name), body.Owner.HomeWorld.ToString(CultureInfo.InvariantCulture), body.Owner.ContentId.ToString(CultureInfo.InvariantCulture), "[" + string.Join(',', body.SoftSkeletons.Select(IdText)) + "]" };
        lines.AddRange(body.Entries.Select(e => IdText(e.Id) + "^" + Safe(e.Name) + "^" + ColorText(e.Edge) + "^" + ColorText(e.Text)));
        return Convert.ToBase64String(Encoding.Unicode.GetBytes(string.Join("\r\n", lines)));
    }
    private static PetId Id(string value)
    {
        var parts = value.Split('^'); if (parts.Length != 2) throw new InvalidDataException("Invalid pet identity.");
        return new(byte.Parse(parts[1], CultureInfo.InvariantCulture), uint.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var unsigned) ? unsigned : unchecked((uint)int.Parse(parts[0], CultureInfo.InvariantCulture)));
    }
    private static Vector3? Color(string value) { if (value == "null") return null; var v = OptionalSourceJson.Components(value, 3); return new(v[0], v[1], v[2]); }
}
