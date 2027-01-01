using CharacterData = Snowcloak.API.Data.CharacterData;
using FileReplacementData = Snowcloak.API.Data.FileReplacementData;
using ObjectKind = Snowcloak.API.Data.Enum.ObjectKind;

namespace Snowcloak.PlayerData.Data;

public static class CharacterDataDiffer
{
    private static readonly ObjectKind[] ObjectKinds = Enum.GetValues<ObjectKind>();

    public static CharacterDataChangeSet Diff(CharacterData? oldData, CharacterData newData, bool nativeResources = true)
    {
        ArgumentNullException.ThrowIfNull(newData);

        var initialSync = oldData == null;
        oldData ??= new CharacterData();
        CharacterDataChangeSet changes = new();

        foreach (var objectKind in ObjectKinds)
        {
            CompareFilesAndGlamourer(oldData, newData, objectKind, changes);
            if (objectKind == ObjectKind.Player)
                ComparePlayerData(oldData, newData, changes);
            oldData.AppearanceData.TryGetValue(objectKind, out var oldAppearance); newData.AppearanceData.TryGetValue(objectKind, out var newAppearance);
            if (!(oldAppearance ?? []).AsSpan().SequenceEqual(newAppearance ?? [])) changes.Add(objectKind, PlayerChanges.Appearance);
            oldData.ResourceData.TryGetValue(objectKind, out var oldResource); newData.ResourceData.TryGetValue(objectKind, out var newResource);
            if (!(oldResource ?? []).AsSpan().SequenceEqual(newResource ?? []))
            {
                if (nativeResources || oldResource == null || newResource == null)
                {
                    changes.Add(objectKind, PlayerChanges.ModFiles);
                    changes.Add(objectKind, PlayerChanges.ModManip);
                }
                else if (objectKind != ObjectKind.Player)
                {
                    changes.Add(objectKind, PlayerChanges.ModManip);
                }
                if (changes.RedrawReason(objectKind) == null)
                    changes.RequestRedraw(objectKind, "mod resources changed");
            }
            CompareDomain(oldData.MorphsData, newData.MorphsData, objectKind, PlayerChanges.Morphs, changes);
            CompareDomain(oldData.TitleData, newData.TitleData, objectKind, PlayerChanges.Title, changes);
            CompareDomain(oldData.PetData, newData.PetData, objectKind, PlayerChanges.Pet, changes);
            CompareDomain(oldData.PositionalsData, newData.PositionalsData, objectKind, PlayerChanges.Positionals, changes);
            CompareDomain(oldData.StatusDisplaysData, newData.StatusDisplaysData, objectKind, PlayerChanges.Moodles, changes);
            CompareCustomizePlus(oldData, newData, objectKind, changes);

            if (initialSync && changes.Contains(objectKind, PlayerChanges.ForcedRedraw))
                changes.RequestRedraw(objectKind, "initial sync");
        }

        return changes;
    }

    private static void CompareDomain(Dictionary<ObjectKind, byte[]> oldData, Dictionary<ObjectKind, byte[]> newData, ObjectKind kind, PlayerChanges change, CharacterDataChangeSet changes)
    {
        oldData.TryGetValue(kind, out var before); newData.TryGetValue(kind, out var after);
        if (!(before ?? []).AsSpan().SequenceEqual(after ?? [])) changes.Add(kind, change);
    }

    private static void CompareFilesAndGlamourer(CharacterData oldData, CharacterData newData, ObjectKind objectKind, CharacterDataChangeSet changes)
    {
        var hasOldFiles = oldData.FileReplacements.TryGetValue(objectKind, out var oldFiles);
        var hasNewFiles = newData.FileReplacements.TryGetValue(objectKind, out var newFiles);
        var hasOldGlamourer = oldData.GlamourerData.TryGetValue(objectKind, out var oldGlamourer);
        var hasNewGlamourer = newData.GlamourerData.TryGetValue(objectKind, out var newGlamourer);

        if (hasNewFiles != hasOldFiles || hasNewGlamourer != hasOldGlamourer)
        {
            changes.Add(objectKind, PlayerChanges.ModFiles);
            changes.Add(objectKind, PlayerChanges.Appearance);
            var reason = hasNewFiles ? "mod files added" : "mod files removed";
            if (hasNewFiles == hasOldFiles)
                reason = hasNewGlamourer ? "appearance added" : "appearance removed";
            changes.RequestRedraw(objectKind, reason);
            return;
        }

        if (hasOldFiles && hasNewFiles && oldFiles != null && newFiles != null && !FileReplacementsEqual(oldFiles, newFiles))
        {
            changes.Add(objectKind, PlayerChanges.ModFiles);
            changes.RequestRedraw(objectKind, "mod files changed");
        }

        if (hasOldGlamourer && hasNewGlamourer && !string.Equals(oldGlamourer, newGlamourer, StringComparison.Ordinal))
        {
            changes.Add(objectKind, PlayerChanges.Appearance);
        }
    }

    private static void CompareCustomizePlus(CharacterData oldData, CharacterData newData, ObjectKind objectKind, CharacterDataChangeSet changes)
    {
        oldData.CustomizePlusData.TryGetValue(objectKind, out var oldCustomizePlusData);
        newData.CustomizePlusData.TryGetValue(objectKind, out var newCustomizePlusData);

        oldCustomizePlusData ??= string.Empty;
        newCustomizePlusData ??= string.Empty;

        if (!string.Equals(oldCustomizePlusData, newCustomizePlusData, StringComparison.Ordinal))
        {
            changes.Add(objectKind, PlayerChanges.Morphs);
        }
    }

    private static void ComparePlayerData(CharacterData oldData, CharacterData newData, CharacterDataChangeSet changes)
    {
        if (!string.Equals(oldData.ManipulationData, newData.ManipulationData, StringComparison.Ordinal))
        {
            changes.Add(ObjectKind.Player, PlayerChanges.ModManip);
            changes.RequestRedraw(ObjectKind.Player, changes.RedrawReason(ObjectKind.Player) is { } reason
                ? reason + " + metadata" : "mod metadata changed");
        }

        if (!string.Equals(oldData.HeelsData, newData.HeelsData, StringComparison.Ordinal))
        {
            changes.Add(ObjectKind.Player, PlayerChanges.Positionals);
        }

        if (!string.Equals(oldData.HonorificData, newData.HonorificData, StringComparison.Ordinal))
        {
            changes.Add(ObjectKind.Player, PlayerChanges.Title);
        }

        if (!string.Equals(oldData.PetNamesData, newData.PetNamesData, StringComparison.Ordinal))
        {
            changes.Add(ObjectKind.Player, PlayerChanges.Pet);
        }

        if (!string.Equals(oldData.MoodlesData, newData.MoodlesData, StringComparison.Ordinal))
        {
            changes.Add(ObjectKind.Player, PlayerChanges.Moodles);
        }
    }

    private static bool FileReplacementsEqual(List<FileReplacementData> oldFiles, List<FileReplacementData> newFiles)
    {
        if (oldFiles.Count != newFiles.Count)
            return false;

        for (var i = 0; i < oldFiles.Count; i++)
        {
            if (!FileReplacementEquals(oldFiles[i], newFiles[i]))
                return false;
        }

        return true;
    }

    private static bool FileReplacementEquals(FileReplacementData oldFile, FileReplacementData newFile)
        => string.Equals(oldFile.Hash, newFile.Hash, StringComparison.Ordinal)
           && string.Equals(oldFile.FileSwapPath, newFile.FileSwapPath, StringComparison.Ordinal)
           && oldFile.GamePaths.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(newFile.GamePaths);
}
