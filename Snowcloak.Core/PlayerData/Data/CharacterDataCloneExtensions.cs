using CharacterData = Snowcloak.API.Data.CharacterData;
using FileReplacementData = Snowcloak.API.Data.FileReplacementData;
using ObjectKind = Snowcloak.API.Data.Enum.ObjectKind;

namespace Snowcloak.PlayerData.Data;

public static class CharacterDataCloneExtensions
{
    public static CharacterData Clone(this CharacterData source)
    {
        ArgumentNullException.ThrowIfNull(source);

        return new CharacterData
        {
            CustomizePlusData = CloneDictionary(source.CustomizePlusData),
            FileReplacements = source.FileReplacements.ToDictionary(
                kvp => kvp.Key,
                kvp => kvp.Value.Select(Clone).ToList()),
            GlamourerData = CloneDictionary(source.GlamourerData),
            AppearanceData = source.AppearanceData.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray()),
            ResourceData = source.ResourceData.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray()),
            CommonSyncVersion = source.CommonSyncVersion,
            MorphsData = source.MorphsData.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray()),
            TitleData = source.TitleData.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray()),
            PetData = source.PetData.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray()),
            PositionalsData = source.PositionalsData.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray()),
            StatusDisplaysData = source.StatusDisplaysData.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray()),

            HeelsData = source.HeelsData,
            HonorificData = source.HonorificData,
            ManipulationData = source.ManipulationData,
            MoodlesData = source.MoodlesData,
            PetNamesData = source.PetNamesData,
            ExtensionData = source.ExtensionData.ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal),
        };
    }

    public static FileReplacementData Clone(this FileReplacementData source)
    {
        ArgumentNullException.ThrowIfNull(source);

        return new FileReplacementData
        {
            FileSwapPath = source.FileSwapPath,
            GamePaths = [.. source.GamePaths],
            Hash = source.Hash,
        };
    }

    private static Dictionary<ObjectKind, string> CloneDictionary(Dictionary<ObjectKind, string> source)
        => source.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
}
