using System.Collections.Immutable;
using CommonSync.Contracts;
using Snowcloak.API.CommonSync;
using Snowcloak.API.Data;
using Snowcloak.API.Data.Enum;
using Snowcloak.Core.Appearance;

namespace Snowcloak.Core.CharaData;

internal sealed record SavedAppearance(byte[] Appearance, MetadataBody Metadata, byte[]? Morphs)
{
    private const string Prefix = "CSSA1:";
    private const string Family = "CSSA";
    private const ObjectKind Kind = ObjectKind.Player;

    public static string? Write(CharacterData data)
    {
        if (!data.AppearanceData.TryGetValue(Kind, out var appearance))
            return data.GlamourerData.GetValueOrDefault(Kind);

        var modules = AppearanceState.Decode(appearance, Kind).Actor.Modules.ToBuilder();
        var metadata = data.ResourceData.TryGetValue(Kind, out var resource)
            ? ResourceState.Decode(resource, Kind).Metadata
            : ResourceSourceCodec.Decode(data.ManipulationData);
        modules.Add(new(metadata));
        if (data.MorphsData.TryGetValue(Kind, out var morphs))
            modules.AddRange(OptionalState.Decode(morphs, Kind, SyncDomain.Morphs).Actor.Modules);
        return Prefix + Convert.ToBase64String(CanonicalCodec.EncodeDocument(new(1, [new(0, modules.ToImmutable())]), compress: true));
    }

    public static SavedAppearance? Read(string? source)
    {
        if (source == null || !source.StartsWith(Family, StringComparison.Ordinal) || !source.Contains(':'))
            return null;
        if (!source.StartsWith(Prefix, StringComparison.Ordinal))
            throw new NotSupportedException("This saved appearance uses a newer or unsupported format.");
        var limits = new CodecLimits();
        if (source.Length - Prefix.Length > (limits.MaxDocumentBytes + 2) / 3 * 4)
            throw new InvalidDataException("Saved appearance is too large.");

        var document = CanonicalCodec.DecodeDocument(Convert.FromBase64String(source[Prefix.Length..]), limits);
        if (document.Actors.Length != 1 || document.Actors[0].Role != 0)
            throw new InvalidDataException("Saved appearance must contain one player.");

        var modules = document.Actors[0].Modules;
        if (modules.Any(m => m.Id is < ModuleId.Customization or > ModuleId.BodyTransforms or ModuleId.Resources))
            throw new NotSupportedException("This saved appearance contains an unsupported component.");
        if (modules.SingleOrDefault(m => m.Id == ModuleId.Metadata)?.Body is not MetadataBody metadata)
            throw new InvalidDataException("Saved appearance is missing resource metadata.");

        var appearance = new AppearanceState(new(0, modules.Where(m => m.Id <= ModuleId.Materials).ToImmutableArray())).Encode();
        var morph = modules.SingleOrDefault(m => m.Id == ModuleId.BodyTransforms);
        return new(appearance, metadata, morph == null ? null : new OptionalState(SyncDomain.Morphs, new(0, [morph])).Encode());
    }
}
