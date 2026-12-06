using System.Collections.Immutable;
using CommonSync.Contracts;
using Snowcloak.API.CommonSync;
using Snowcloak.API.Data;
using Snowcloak.API.Data.Enum;

namespace Snowcloak.PlayerData.Data;

public class CharacterData
{
    public Dictionary<ObjectKind, Dictionary<SyncDomain, byte[]>> OptionalData { get; } = [];
    public Dictionary<ObjectKind, byte[]> AppearanceData { get; } = [];
    public Dictionary<ObjectKind, byte[]> ResourceMetadata { get; } = [];
    public Dictionary<ObjectKind, string> CustomizePlusScale { get; set; } = [];
    public Dictionary<ObjectKind, HashSet<FileReplacement>> FileReplacements { get; set; } = [];
    public Dictionary<ObjectKind, string> GlamourerString { get; set; } = [];
    public string HeelsData { get; set; } = string.Empty;
    public string HonorificData { get; set; } = string.Empty;
    public string ManipulationString { get; set; } = string.Empty;
    public string MoodlesData { get; set; } = string.Empty;
    public string PetNamesData { get; set; } = string.Empty;
    public Dictionary<string, string> ExtensionData { get; } = new(StringComparer.Ordinal);

    public void SetFragment(ObjectKind kind, CharacterDataFragment? fragment)
    {
        if (kind == ObjectKind.Player)
        {
            var playerFragment = (fragment as CharacterDataFragmentPlayer);
            HeelsData = playerFragment?.HeelsData ?? string.Empty;
            HonorificData = playerFragment?.HonorificData ?? string.Empty;
            ManipulationString = playerFragment?.ManipulationString ?? string.Empty;
            MoodlesData = playerFragment?.MoodlesData ?? string.Empty;
            PetNamesData = playerFragment?.PetNamesData ?? string.Empty;
        }

        if (fragment is null)
        {
            OptionalData.Remove(kind);
            CustomizePlusScale.Remove(kind);
            FileReplacements.Remove(kind);
            GlamourerString.Remove(kind);
            AppearanceData.Remove(kind); ResourceMetadata.Remove(kind);
        }
        else
        {
            OptionalData[kind] = fragment.OptionalData;
            CustomizePlusScale[kind] = fragment.CustomizePlusScale;
            FileReplacements[kind] = fragment.FileReplacements;
            GlamourerString[kind] = fragment.GlamourerString;
            AppearanceData[kind] = fragment.AppearanceData; ResourceMetadata[kind] = fragment.ResourceMetadata;
        }
    }

    public API.Data.CharacterData ToAPI()
    {
        Dictionary<ObjectKind, List<FileReplacementData>> fileReplacements =
            FileReplacements.ToDictionary(k => k.Key, k => k.Value.Where(f => f.HasFileReplacement && !f.IsFileSwap)
            .GroupBy(f => f.Hash, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
        {
            return new FileReplacementData()
            {
                GamePaths = g.SelectMany(f => f.GamePaths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                Hash = g.First().Hash,
            };
        }).ToList());

        foreach (var item in FileReplacements)
        {
            var fileSwapsToAdd = item.Value.Where(f => f.IsFileSwap).Select(f => f.ToFileReplacementDto());
            fileReplacements[item.Key].AddRange(fileSwapsToAdd);
        }

        return new API.Data.CharacterData()
        {
            CommonSyncVersion = 3,
            MorphsData = OptionalData.Where(p => p.Value.ContainsKey(SyncDomain.Morphs)).ToDictionary(p => p.Key, p => p.Value[SyncDomain.Morphs].ToArray()),
            TitleData = OptionalData.Where(p => p.Value.ContainsKey(SyncDomain.Title)).ToDictionary(p => p.Key, p => p.Value[SyncDomain.Title].ToArray()),
            PetData = OptionalData.Where(p => p.Value.ContainsKey(SyncDomain.Pet)).ToDictionary(p => p.Key, p => p.Value[SyncDomain.Pet].ToArray()),
            PositionalsData = OptionalData.Where(p => p.Value.ContainsKey(SyncDomain.Positionals)).ToDictionary(p => p.Key, p => p.Value[SyncDomain.Positionals].ToArray()),
            StatusDisplaysData = OptionalData.Where(p => p.Value.ContainsKey(SyncDomain.StatusDisplays)).ToDictionary(p => p.Key, p => p.Value[SyncDomain.StatusDisplays].ToArray()),

            FileReplacements = fileReplacements,
            AppearanceData = AppearanceData.ToDictionary(p => p.Key, p => p.Value.ToArray()),
            ResourceData = fileReplacements.ToDictionary(p => p.Key, p => new ResourceState(new((uint)p.Key,
                [new(new ResourcesBody(p.Value.SelectMany(f => f.GamePaths.Select(path => new ResourceBinding(path,
                    f.FileSwapPath.Length == 0 ? (ResourceTarget)new ContentTarget(ContentHash.Parse(f.Hash)) : new SwapTarget(f.FileSwapPath)))).ToImmutableArray())),
                 new(CanonicalCodec.DecodeBody(ModuleId.Metadata, ResourceMetadata[p.Key]))])).Encode()),
            GlamourerData = AppearanceData.ToDictionary(p => p.Key, p => Snowcloak.Core.Appearance.AppearanceSourceCodec.Encode(AppearanceState.Decode(p.Value, p.Key), validateReader: false)),
            ManipulationData = ResourceMetadata.TryGetValue(ObjectKind.Player, out var metadata) ? Snowcloak.Core.Appearance.ResourceSourceCodec.Encode((MetadataBody)CanonicalCodec.DecodeBody(ModuleId.Metadata, metadata)) : string.Empty,
            HeelsData = HeelsData,
            CustomizePlusData = OptionalData.Where(p => p.Value.ContainsKey(SyncDomain.Morphs)).ToDictionary(p => p.Key, p => "CSS1:" + Convert.ToBase64String(p.Value[SyncDomain.Morphs])),
            HonorificData = HonorificData,
            MoodlesData = MoodlesData,
            PetNamesData = PetNamesData,
            ExtensionData = ExtensionData.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal)
        };
    }
}
