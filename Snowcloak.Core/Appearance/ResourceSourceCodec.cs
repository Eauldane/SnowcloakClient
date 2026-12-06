using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CommonSync.Contracts;

namespace Snowcloak.Core.Appearance;

public static class ResourceSourceCodec
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly byte[] Order = [1, 3, 2, 4, 6, 5, 7, 8, 9, 10];
    private static readonly uint[] Tags = [0, 0x494D4300, 0x45514450, 0x45515000, 0x45535400, 0x474D5000, 0x52535000, 0x47455150, 0x41544348, 0x53485000, 0x41545200];
    public static MetadataBody Decode(string source)
    {
        if (source.Length == 0) return new([]);
        if (source.Length > 6 * 1024 * 1024) throw new InvalidDataException("Resource source exceeds the size limit.");
        var encoded = Convert.FromBase64String(source);
        using var input = new MemoryStream(encoded); using var gzip = new GZipStream(input, CompressionMode.Decompress); using var output = new MemoryStream();
        AppearanceSourceCodec.CopyBounded(gzip, output);
        var bytes = output.ToArray(); if (bytes.Length == 0) throw new InvalidDataException("Empty metadata source.");
        if (bytes[0] == 0)
        {
            using var json = JsonDocument.Parse(bytes.AsMemory(1));
            return new(ResourceMetadataJson.Read(json.RootElement));
        }
        if (bytes[0] is not (1 or 2) || bytes.Length < 9 || !bytes.AsSpan(1, 8).SequenceEqual(bytes[0] == 1 ? "META0001"u8 : "META0002"u8))
            throw new NotSupportedException("Unsupported resource metadata source profile.");
        var edits = ImmutableArray.CreateBuilder<MetadataEdit>();
        using var reader = new BinaryReader(new MemoryStream(bytes, 9, bytes.Length - 9));
        if (bytes[0] == 1)
        {
            foreach (var family in Order)
            {
                if (reader.BaseStream.Position == reader.BaseStream.Length && family is 8 or 9) break;
                ReadFamily(reader, family, edits);
            }
        }
        else
        {
            var seen = new HashSet<byte>();
            while (reader.BaseStream.Position < reader.BaseStream.Length)
            {
                var tag = reader.ReadUInt32(); var family = Array.IndexOf(Tags, tag);
                if (family <= 0 || !seen.Add((byte)family)) throw new InvalidDataException("Unknown or duplicate metadata family.");
                ReadFamily(reader, (byte)family, edits);
            }
        }
        if (reader.BaseStream.Position != reader.BaseStream.Length) throw new InvalidDataException("Trailing metadata source bytes.");
        var body = new MetadataBody(edits.ToImmutable()); _ = CanonicalCodec.EncodeBody(body); return body;
    }

    private static void ReadFamily(BinaryReader reader, byte family, ImmutableArray<MetadataEdit>.Builder edits)
    {
        var count = reader.ReadInt32();
        if (count < 0 || count > 65536 || edits.Count + count > 65536) throw new InvalidDataException("Invalid metadata count.");
        for (var i = 0; i < count; i++) edits.Add(Read(reader, family));
    }

    private static MetadataEdit Read(BinaryReader reader, byte family)
    {
        var identifier = Exact(reader, family switch { 1 => 8, 2 or 4 => 6, 3 => 4, 5 or 6 => 2, 7 or 8 => 8, 9 or 10 => 44, _ => throw new InvalidDataException("Unknown family.") });
        var b = identifier.AsSpan();
        switch (family)
        {
            case 1:
                var imc = Exact(reader, 6); var bits = U16(imc, 2);
                return new ImcEdit(new(U16(b), b[2], b[3], U16(b, 4), b[6], b[7]), new(imc[0], imc[1], (ushort)(bits & 1023), (byte)(bits >> 10), imc[4], imc[5]));
            case 2:
                var slot = b[2]; var shift = slot switch { 3 or 9 => 0, 4 or 10 => 2, 5 or 11 => 4, 7 or 12 => 6, 8 or 14 => 8, _ => throw new InvalidDataException("Invalid metadata slot.") };
                var eqdp = reader.ReadUInt16(); return new EqdpEdit(U16(b), slot, U16(b, 4), (eqdp & (1 << shift)) != 0, (eqdp & (2 << shift)) != 0);
            case 3: return new EqpEdit(U16(b), b[2], reader.ReadUInt64());
            case 4: return new EstEdit(U16(b), b[2], U16(b, 4), reader.ReadUInt16());
            case 5:
                var gmp = Exact(reader, 5); ulong packed = 0; for (var j = 0; j < 5; j++) packed |= (ulong)gmp[j] << (8 * j);
                return new GmpEdit(U16(b), (packed & 1) != 0, (packed & 2) != 0, (ushort)((packed >> 2) & 1023), (ushort)((packed >> 12) & 1023), (ushort)((packed >> 22) & 1023), (byte)((packed >> 32) & 15), (byte)((packed >> 36) & 15));
            case 6: return new RspEdit(b[0], b[1], reader.ReadSingle());
            case 7: return new GlobalEqpEdit(checked((byte)BinaryPrimitives.ReadUInt32LittleEndian(b)), U16(b, 4));
            case 8:
                var atch = Exact(reader, 64); if (atch[35] > 34) throw new InvalidDataException("Invalid attachment bone length.");
                return new AtchEdit(BinaryPrimitives.ReadUInt32LittleEndian(b), U16(b, 4), U16(b, 6), Utf8.GetString(atch.AsSpan(0, atch[35])), F32(atch, 36), new(F32(atch, 40), F32(atch, 44), F32(atch, 48)), new(F32(atch, 52), F32(atch, 56), F32(atch, 60)));
            case 9:
                return new ShpEdit(BinaryPrimitives.ReadUInt32LittleEndian(b), Optional(b), Shape(b), b[40], U16(b, 42), Boolean(reader));
            case 10:
                return new AtrEdit(BinaryPrimitives.ReadUInt32LittleEndian(b), Optional(b), Shape(b), U16(b, 40), Boolean(reader));
            default: throw new InvalidDataException("Unknown metadata family.");
        }
    }

    public static string Encode(MetadataBody body)
    {
        _ = CanonicalCodec.EncodeBody(body);
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, true))
        using (var writer = new BinaryWriter(gzip, Utf8, true))
        {
            writer.Write((byte)1); writer.Write("META0001"u8);
            foreach (var family in Order)
            {
                var edits = body.Edits.Where(e => e.Type == family).ToArray(); writer.Write(edits.Length);
                foreach (var edit in edits) Write(writer, edit);
            }
        }
        return Convert.ToBase64String(output.ToArray());
    }

    private static void Write(BinaryWriter writer, MetadataEdit edit)
    {
        switch (edit)
        {
            case ImcEdit e:
                writer.Write(e.Key.PrimaryId); writer.Write(e.Key.Variant); writer.Write(e.Key.ObjectType); writer.Write(e.Key.SecondaryId); writer.Write(e.Key.EquipSlot); writer.Write(e.Key.BodySlot);
                writer.Write(e.Value.MaterialId); writer.Write(e.Value.DecalId); writer.Write((ushort)(e.Value.AttributeMask | e.Value.SoundId << 10)); writer.Write(e.Value.VfxId); writer.Write(e.Value.MaterialAnimationId); break;
            case EqpEdit e: writer.Write(e.SetId); writer.Write(e.EquipSlot); writer.Write((byte)0); writer.Write(e.Value); break;
            case EqdpEdit e:
                writer.Write(e.SetId); writer.Write(e.EquipSlot); writer.Write((byte)0); writer.Write(e.GenderRace);
                var shift = e.EquipSlot switch { 3 or 9 => 0, 4 or 10 => 2, 5 or 11 => 4, 7 or 12 => 6, 8 or 14 => 8, _ => throw new InvalidDataException("Invalid EQDP slot.") };
                writer.Write((ushort)(((e.Material ? 1 : 0) | (e.Model ? 2 : 0)) << shift)); break;
            case EstEdit e: writer.Write(e.SetId); writer.Write(e.EstType); writer.Write((byte)0); writer.Write(e.GenderRace); writer.Write(e.SkeletonId); break;
            case RspEdit e: writer.Write(e.SubRace); writer.Write(e.Attribute); writer.Write(e.Value); break;
            case GmpEdit e:
                writer.Write(e.SetId); ulong bits = (e.Enabled ? 1UL : 0) | (e.Animated ? 2UL : 0) | ((ulong)e.RotationA << 2) | ((ulong)e.RotationB << 12) | ((ulong)e.RotationC << 22) | ((ulong)e.UnknownA << 32) | ((ulong)e.UnknownB << 36);
                for (var i = 0; i < 5; i++) writer.Write((byte)(bits >> (8 * i))); break;
            case GlobalEqpEdit e: writer.Write((uint)e.Operation); writer.Write(e.ConditionSetId); writer.Write((ushort)0); break;
            case AtchEdit e:
                writer.Write(e.AttachType); writer.Write(e.GenderRace); writer.Write(e.EntryIndex);
                var bone = Utf8.GetBytes(e.Bone); if (bone.Length > 34) throw new InvalidDataException("Attachment bone name is too long.");
                writer.Write(bone); writer.Write(new byte[35 - bone.Length]); writer.Write((byte)bone.Length); writer.Write(e.Scale);
                writer.Write(e.Offset.X); writer.Write(e.Offset.Y); writer.Write(e.Offset.Z); writer.Write(e.Rotation.X); writer.Write(e.Rotation.Y); writer.Write(e.Rotation.Z); break;
            case ShpEdit e: WriteShape(writer, e.HumanSlot, e.ModelId, e.Shape); writer.Write(e.ConnectorCondition); writer.Write((byte)0); writer.Write(e.GenderRaceCondition); writer.Write(e.Value); break;
            case AtrEdit e: WriteShape(writer, e.HumanSlot, e.ModelId, e.Attribute); writer.Write(e.GenderRaceCondition); writer.Write((ushort)0); writer.Write(e.Value); break;
            default: throw new NotSupportedException("Unsupported metadata family.");
        }
    }
    private static void WriteShape(BinaryWriter writer, uint slot, ushort? id, string name)
    {
        writer.Write(slot); writer.Write(id.HasValue); writer.Write((byte)0); writer.Write(id ?? 0);
        var bytes = Utf8.GetBytes(name); if (bytes.Length > 30) throw new InvalidDataException("Shape name is too long.");
        writer.Write(bytes); writer.Write(new byte[31 - bytes.Length]); writer.Write((byte)bytes.Length);
    }
    private static ushort? Optional(ReadOnlySpan<byte> b) => b[4] switch { 0 => null, 1 => U16(b, 6), _ => throw new InvalidDataException("Invalid nullable identifier.") };
    private static string Shape(ReadOnlySpan<byte> b) => b[39] <= 30 ? Utf8.GetString(b.Slice(8, b[39])) : throw new InvalidDataException("Invalid shape name length.");
    private static bool Boolean(BinaryReader r) => r.ReadByte() switch { 0 => false, 1 => true, _ => throw new InvalidDataException("Invalid boolean.") };
    private static ushort U16(ReadOnlySpan<byte> b, int offset = 0) => BinaryPrimitives.ReadUInt16LittleEndian(b[offset..]);
    private static float F32(ReadOnlySpan<byte> b, int offset) => BinaryPrimitives.ReadSingleLittleEndian(b[offset..]);
    private static byte[] Exact(BinaryReader reader, int count) { var bytes = reader.ReadBytes(count); return bytes.Length == count ? bytes : throw new EndOfStreamException(); }
}
