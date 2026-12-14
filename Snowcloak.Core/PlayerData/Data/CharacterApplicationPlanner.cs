using CharacterData = Snowcloak.API.Data.CharacterData;
using ObjectKind = Snowcloak.API.Data.Enum.ObjectKind;

namespace Snowcloak.PlayerData.Data;

public static class CharacterApplicationPlanner
{
    public static void ApplyForceModifiers(CharacterDataChangeSet changes, CharacterData? oldData, CharacterData newData,
        bool forceApplyCustomization, bool forceApplyMods)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(newData);

        oldData ??= new CharacterData();

        if (forceApplyMods)
            ApplyForcedModChanges(changes, oldData, newData);

        if (forceApplyCustomization || forceApplyMods)
            ApplyForcedCustomizationChanges(changes, oldData, newData);
    }

    private static void ApplyForcedModChanges(CharacterDataChangeSet changes, CharacterData oldData, CharacterData newData)
    {
        foreach (var objectKind in Enum.GetValues<ObjectKind>())
        {
            if (newData.ResourceData.ContainsKey(objectKind) || oldData.ResourceData.ContainsKey(objectKind) || oldData.FileReplacements.ContainsKey(objectKind) && newData.FileReplacements.ContainsKey(objectKind))
            {
                changes.Add(objectKind, PlayerChanges.ModFiles);
                changes.Add(objectKind, PlayerChanges.ForcedRedraw);
            }
        }

        changes.Add(ObjectKind.Player, PlayerChanges.ModManip);
        changes.Add(ObjectKind.Player, PlayerChanges.ForcedRedraw);
    }

    private static void ApplyForcedCustomizationChanges(CharacterDataChangeSet changes, CharacterData oldData, CharacterData newData)
    {
        foreach (var objectKind in Enum.GetValues<ObjectKind>())
        {
            if (newData.AppearanceData.ContainsKey(objectKind) || oldData.AppearanceData.ContainsKey(objectKind) || oldData.GlamourerData.ContainsKey(objectKind) && newData.GlamourerData.ContainsKey(objectKind))
                changes.Add(objectKind, PlayerChanges.Appearance);

            newData.CustomizePlusData.TryGetValue(objectKind, out var customizePlusData);
            if (newData.MorphsData.ContainsKey(objectKind) || oldData.MorphsData.ContainsKey(objectKind) || !string.IsNullOrEmpty(customizePlusData))
                changes.Add(objectKind, PlayerChanges.Morphs);
        }

        AddForcedPlayerCustomization(changes, newData);
    }

    private static void AddForcedPlayerCustomization(CharacterDataChangeSet changes, CharacterData newData)
    {
        if (newData.PositionalsData.Count > 0 || !string.IsNullOrEmpty(newData.HeelsData))
            changes.Add(ObjectKind.Player, PlayerChanges.Positionals);

        if (newData.TitleData.Count > 0 || !string.IsNullOrEmpty(newData.HonorificData))
            changes.Add(ObjectKind.Player, PlayerChanges.Title);

        if (newData.PetData.Count > 0 || !string.IsNullOrEmpty(newData.PetNamesData))
            changes.Add(ObjectKind.Player, PlayerChanges.Pet);

        if (newData.StatusDisplaysData.Count > 0 || !string.IsNullOrEmpty(newData.MoodlesData))
            changes.Add(ObjectKind.Player, PlayerChanges.Moodles);
    }
}
