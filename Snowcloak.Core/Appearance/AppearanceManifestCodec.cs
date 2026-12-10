using System.Collections.Immutable;
using CommonSync.Contracts;
using Snowcloak.API.CommonSync;
using System.Text;
using MessagePack;
using Snowcloak.API.Data;
using Snowcloak.API.Data.Enum;
using Snowcloak.API.Dto.Manifest;

namespace Snowcloak.Core.Appearance;

public static class AppearanceManifestCodec
{
    private const int MaxExtensionSectionBytes = 136 * 1024;
    private static readonly MessagePackSerializerOptions Options = MessagePackSerializerOptions.Default;

    public static AppearanceManifest ToManifest(CharacterData data)
    {
        ArgumentNullException.ThrowIfNull(data);

        var sections = new List<ManifestSection>();

        var appearance = data.AppearanceData.Count != 0 ? data.AppearanceData : data.GlamourerData
            .Where(p => !string.IsNullOrEmpty(p.Value)).ToDictionary(p => p.Key, p => AppearanceSourceCodec.Decode(p.Value, p.Key).Encode());
        var resources = data.ResourceData.Count != 0 ? data.ResourceData : data.FileReplacements.ToDictionary(p => p.Key, p =>
            new ResourceState(new((uint)p.Key, [new(new ResourcesBody(p.Value.SelectMany(file => file.GamePaths.Select(path =>
                new ResourceBinding(path, string.IsNullOrEmpty(file.FileSwapPath) ? (ResourceTarget)new ContentTarget(ContentHash.Parse(file.Hash)) : new SwapTarget(file.FileSwapPath)))).ToImmutableArray())),
                new(p.Key == ObjectKind.Player ? ResourceSourceCodec.Decode(data.ManipulationData) : new MetadataBody([]))])).Encode());
        sections.Add(BuildSection(ManifestSectionId.Appearance, DomainState.Combine(appearance, true), allowCompression: false));
        sections.Add(BuildSection(ManifestSectionId.Resource, DomainState.Combine(resources, false), allowCompression: false));

        AddOptional(sections, ManifestSectionId.Morphs, SyncDomain.Morphs, data.MorphsData, data.CommonSyncVersion >= 2 ? [] : data.CustomizePlusData
            .Where(p => !string.IsNullOrEmpty(p.Value)).ToDictionary(p => p.Key, p => OptionalDocument(SyncDomain.Morphs, p.Key, MorphsSourceCodec.Decode(p.Value))));
        AddOptional(sections, ManifestSectionId.Title, SyncDomain.Title, data.TitleData, Legacy(SyncDomain.Title, data.CommonSyncVersion >= 2 ? string.Empty : data.HonorificData, TitleSourceCodec.Decode));
        AddOptional(sections, ManifestSectionId.Pet, SyncDomain.Pet, data.PetData, Legacy(SyncDomain.Pet, data.CommonSyncVersion >= 2 ? string.Empty : data.PetNamesData, PetSourceCodec.Decode));
        AddOptional(sections, ManifestSectionId.Positionals, SyncDomain.Positionals, data.PositionalsData, Legacy(SyncDomain.Positionals, data.CommonSyncVersion >= 2 ? string.Empty : data.HeelsData, PositionalsSourceCodec.Decode));

        AddOptional(sections, ManifestSectionId.StatusDisplays, SyncDomain.StatusDisplays, data.StatusDisplaysData,
            Legacy(SyncDomain.StatusDisplays, data.CommonSyncVersion >= 3 ? string.Empty : data.MoodlesData, StatusDisplaysSourceCodec.DecodeLegacy));

        if (data.ExtensionData.Count > 0)
        {
            var extensionData = new ExtensionDataSection
            {
                Entries = data.ExtensionData
                    .OrderBy(static entry => entry.Key, StringComparer.Ordinal)
                    .Select(static entry => new ExtensionDataEntry { Key = entry.Key, Data = entry.Value })
                    .ToArray(),
            };
            sections.Add(BuildSection(ManifestSectionId.ExtensionData, Serialize(extensionData), allowCompression: true));
        }

        sections.Sort(static (a, b) => a.SectionId.CompareTo(b.SectionId));
        return new AppearanceManifest { FormatVersion = 4, Sections = sections.ToArray() };
    }

    public static CharacterData ToCharacterData(AppearanceManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var data = new CharacterData { CommonSyncVersion = manifest.FormatVersion >= 4 ? (ushort)3 : manifest.FormatVersion == 3 ? (ushort)2 : manifest.FormatVersion == 2 ? (ushort)1 : (ushort)0 };
        foreach (var section in manifest.Sections ?? [])
        {
            if (section.FormatVersion != 1)
            {
                continue;
            }

            var payload = RawPayload(section);
            switch (section.SectionId)
            {
                case ManifestSectionId.Appearance:
                    data.AppearanceData = DomainState.Split(payload, true);
                    data.GlamourerData = data.AppearanceData.ToDictionary(p => p.Key, p => AppearanceSourceCodec.Encode(AppearanceState.Decode(p.Value, p.Key)));
                    break;
                case ManifestSectionId.Resource:
                    data.ResourceData = DomainState.Split(payload, false);
                    data.ManipulationData = string.Empty;
                    data.FileReplacements = [];
                    foreach (var (kind, document) in data.ResourceData)
                    {
                        var resource = ResourceState.Decode(document, kind);
                        data.FileReplacements.Add(kind, resource.FileReplacements());
                        if (kind == ObjectKind.Player) data.ManipulationData = ResourceSourceCodec.Encode(resource.Metadata);
                    }
                    break;
                case ManifestSectionId.Morphs: data.MorphsData = OptionalState.Split(payload, SyncDomain.Morphs); break;
                case ManifestSectionId.Title: data.TitleData = OptionalState.Split(payload, SyncDomain.Title); break;
                case ManifestSectionId.Pet: data.PetData = OptionalState.Split(payload, SyncDomain.Pet); break;
                case ManifestSectionId.Positionals: data.PositionalsData = OptionalState.Split(payload, SyncDomain.Positionals); break;
                case ManifestSectionId.StatusDisplays: data.StatusDisplaysData = OptionalState.Split(payload, SyncDomain.StatusDisplays); break;
                case ManifestSectionId.Files:
                    ApplyFiles(data, Deserialize<FilesSection>(payload));
                    break;
                case ManifestSectionId.PenumbraManip:
                    data.ManipulationData = Convert.ToBase64String(payload);
                    break;
                case ManifestSectionId.Glamourer:
                    foreach (var entry in Deserialize<GlamourerSection>(payload).Entries)
                    {
                        data.GlamourerData[(ObjectKind)entry.ObjectKind] = Convert.ToBase64String(entry.State);
                    }

                    break;
                case ManifestSectionId.CustomizePlus:
                    foreach (var entry in Deserialize<CustomizePlusSection>(payload).Entries)
                    {
                        data.CustomizePlusData[(ObjectKind)entry.ObjectKind] = Convert.ToBase64String(entry.Profile);
                    }

                    break;
                case ManifestSectionId.Moodles:
                    data.MoodlesData = Encoding.UTF8.GetString(payload);
                    break;
                case ManifestSectionId.Honorific:
                    data.HonorificData = Convert.ToBase64String(payload);
                    break;
                case ManifestSectionId.Heels:
                    data.HeelsData = Encoding.UTF8.GetString(payload);
                    break;
                case ManifestSectionId.PetNames:
                    data.PetNamesData = Encoding.UTF8.GetString(payload);
                    break;
                case ManifestSectionId.ExtensionData:
                    data.ExtensionData = ReadExtensionEntries(payload);
                    break;
                default:
                    break;
            }
        }

        if (data.StatusDisplaysData.TryGetValue(ObjectKind.Player, out var statuses))
            data.MoodlesData = StatusDisplaysSourceCodec.Encode((StatusDisplaysBody)OptionalState.Decode(statuses, ObjectKind.Player, SyncDomain.StatusDisplays).Actor.Modules[0].Body);
        else if (manifest.FormatVersion < 4 && !string.IsNullOrEmpty(data.MoodlesData))
            data.StatusDisplaysData[ObjectKind.Player] = OptionalDocument(SyncDomain.StatusDisplays, ObjectKind.Player, StatusDisplaysSourceCodec.DecodeLegacy(data.MoodlesData));
        return data;
    }

    public static byte[] OptionalDocument(SyncDomain domain, ObjectKind kind, ModuleBody body) => new OptionalState(domain, new((uint)kind, [new(body)])).Encode();
    private static Dictionary<ObjectKind, byte[]> Legacy(SyncDomain domain, string source, Func<string, ModuleBody> decode)
        => string.IsNullOrEmpty(source) ? [] : new() { [ObjectKind.Player] = OptionalDocument(domain, ObjectKind.Player, decode(source)) };
    private static void AddOptional(List<ManifestSection> sections, ManifestSectionId section, SyncDomain domain, Dictionary<ObjectKind, byte[]> source, Dictionary<ObjectKind, byte[]> legacy)
        => sections.Add(BuildSection(section, OptionalState.Combine(source.Count > 0 ? source : legacy, domain), allowCompression: false));

    public static string ComputeHash(CharacterData data)
    {
        return ManifestCanonical.ComputeHash(ToManifest(data));
    }

    private static FilesSection BuildFilesSection(Dictionary<ObjectKind, List<FileReplacementData>> replacements)
    {
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (_, list) in replacements)
        {
            foreach (var replacement in list)
            {
                foreach (var gamePath in replacement.GamePaths)
                {
                    if (!string.IsNullOrEmpty(gamePath))
                    {
                        paths.Add(gamePath);
                    }
                }

                if (!string.IsNullOrEmpty(replacement.FileSwapPath))
                {
                    paths.Add(replacement.FileSwapPath);
                }
            }
        }

        var table = paths.ToArray();
        var index = new Dictionary<string, int>(table.Length, StringComparer.Ordinal);
        for (var i = 0; i < table.Length; i++)
        {
            index[table[i]] = i;
        }

        var groups = new List<FilesGroup>();
        foreach (var kind in replacements.Keys.OrderBy(static k => (byte)k))
        {
            var list = replacements[kind];
            if (list is not { Count: > 0 })
            {
                continue;
            }

            var entries = new List<FileEntry>(list.Count);
            foreach (var replacement in list)
            {
                var refs = replacement.GamePaths
                    .Where(static p => !string.IsNullOrEmpty(p))
                    .Select(p => index[p])
                    .Distinct()
                    .OrderBy(static i => i)
                    .ToArray();
                var swapRef = string.IsNullOrEmpty(replacement.FileSwapPath) ? -1 : index[replacement.FileSwapPath];
                entries.Add(new FileEntry { GamePathRefs = refs, Hash = replacement.Hash ?? string.Empty, FileSwapRef = swapRef });
            }

            entries.Sort((a, b) =>
            {
                var pathA = a.GamePathRefs.Length > 0 ? table[a.GamePathRefs[0]] : string.Empty;
                var pathB = b.GamePathRefs.Length > 0 ? table[b.GamePathRefs[0]] : string.Empty;
                var compare = string.CompareOrdinal(pathA, pathB);
                return compare != 0 ? compare : string.CompareOrdinal(a.Hash, b.Hash);
            });

            groups.Add(new FilesGroup { ObjectKind = (byte)kind, Entries = entries.ToArray() });
        }

        return new FilesSection { StringTable = table, Groups = groups.ToArray() };
    }

    private static (byte Kind, byte[] Payload)[] BuildBlobSection(Dictionary<ObjectKind, string> source, Func<string, byte[]> decode)
    {
        return source.Keys
            .Where(kind => !string.IsNullOrEmpty(source[kind]))
            .OrderBy(static k => (byte)k)
            .Select(kind => ((byte)kind, decode(source[kind])))
            .ToArray();
    }

    private static void ApplyFiles(CharacterData data, FilesSection files)
    {
        var table = files.StringTable ?? [];
        foreach (var group in files.Groups ?? [])
        {
            var list = new List<FileReplacementData>(group.Entries.Length);
            foreach (var entry in group.Entries)
            {
                list.Add(new FileReplacementData
                {
                    GamePaths = entry.GamePathRefs.Select(i => PathAt(table, i)).ToArray(),
                    Hash = entry.Hash ?? string.Empty,
                    FileSwapPath = entry.FileSwapRef >= 0 ? PathAt(table, entry.FileSwapRef) : string.Empty,
                });
            }

            data.FileReplacements[(ObjectKind)group.ObjectKind] = list;
        }
    }

    private static string PathAt(string[] table, int index)
    {
        return (uint)index < (uint)table.Length ? table[index] : string.Empty;
    }

    private static ManifestSection BuildSection(ManifestSectionId id, byte[] rawPayload, bool allowCompression)
    {
        if (allowCompression)
        {
            var deflated = ManifestCompression.Deflate(rawPayload);
            if (deflated.Length < rawPayload.Length)
            {
                return new ManifestSection { SectionId = id, FormatVersion = 1, Encoding = SectionEncoding.Deflate, Payload = deflated };
            }
        }

        return new ManifestSection { SectionId = id, FormatVersion = 1, Encoding = SectionEncoding.Raw, Payload = rawPayload };
    }

    private static byte[] RawPayload(ManifestSection section)
    {
        if (section.SectionId == ManifestSectionId.ExtensionData)
        {
            if (section.Encoding == SectionEncoding.Deflate)
            {
                return ManifestCompression.Inflate(section.Payload, MaxExtensionSectionBytes);
            }

            if (section.Payload.Length > MaxExtensionSectionBytes)
            {
                throw new InvalidDataException("Extension data section exceeds its size limit.");
            }
        }

        return section.Encoding == SectionEncoding.Deflate
            ? ManifestCompression.Inflate(section.Payload)
            : section.Payload;
    }

    private static byte[] Serialize<T>(T value)
    {
        return MessagePackSerializer.Serialize(value, Options);
    }

    private static Dictionary<string, string> ReadExtensionEntries(byte[] payload)
        => MessagePackSerializer.Deserialize<ExtensionDataSection>(payload, Options).Entries
            .Where(static entry => !string.IsNullOrEmpty(entry.Key))
            .GroupBy(static entry => entry.Key, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Last().Data, StringComparer.Ordinal);

    private static T Deserialize<T>(byte[] bytes)
    {
        return MessagePackSerializer.Deserialize<T>(bytes, Options);
    }
}
