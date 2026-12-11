using System.Collections.Immutable;
using CommonSync.Contracts;
using Snowcloak.API.CommonSync;
using Snowcloak.Core.Appearance;
using Snowcloak.API.Data;
using Snowcloak.API.Data.Enum;
using Snowcloak.API.Data.Extensions;
using Snowcloak.API.Dto.TemporaryAppearance;

namespace Snowcloak.PlayerData.Handlers;

public static class InboundAppearancePolicy
{
    public static CharacterData Derive(CharacterData canonical, PairFilterContext context, HashSet<ObjectKind>? changedRedirects = null)
    {
        ArgumentNullException.ThrowIfNull(canonical);
        var data = canonical.Clone();
        StatusDisplaysProjection.Normalize(data);
        var allowed = context.AllowedCategories;

        if ((allowed & AppearanceCategoryMask.PlayerVisual) == 0)
        {
            data.FileReplacements.Remove(ObjectKind.Player);
            data.GlamourerData.Remove(ObjectKind.Player);
            data.AppearanceData.Remove(ObjectKind.Player); data.ResourceData.Remove(ObjectKind.Player);
            data.CustomizePlusData.Remove(ObjectKind.Player);
            data.MorphsData.Remove(ObjectKind.Player);
            data.ManipulationData = string.Empty;
            data.HeelsData = string.Empty;
        }
        if ((allowed & AppearanceCategoryMask.BodyScale) == 0)
        {
            data.CustomizePlusData.Remove(ObjectKind.Player); data.MorphsData.Remove(ObjectKind.Player);
        }
        if ((allowed & (AppearanceCategoryMask.Mount | AppearanceCategoryMask.Minion))
            != (AppearanceCategoryMask.Mount | AppearanceCategoryMask.Minion))
            RemoveKind(data, ObjectKind.MinionOrMount);
        RemoveKind(data, ObjectKind.FashionAccessory);
        if ((allowed & AppearanceCategoryMask.Pet) == 0)
            RemoveKind(data, ObjectKind.Pet);
        if ((allowed & AppearanceCategoryMask.Companion) == 0)
            RemoveKind(data, ObjectKind.Companion);
        if ((allowed & AppearanceCategoryMask.AppearanceExtras) == 0)
        {
            data.TitleData.Clear(); data.PetData.Clear(); data.StatusDisplaysData.Clear();
            data.HonorificData = string.Empty;
            data.MoodlesData = string.Empty;
            data.PetNamesData = string.Empty;
            data.ExtensionData.Clear();
        }
        if ((allowed & AppearanceCategoryMask.Vfx) == 0) StatusDisplaysProjection.SuppressCustomVfx(data);

        foreach (var kind in data.PositionalsData.Keys.ToArray())
        {
            var state = OptionalState.Decode(data.PositionalsData[kind], kind, SyncDomain.Positionals);
            var offsets = (PositionalsBody)state.Actor.Modules[0].Body;
            if ((allowed & AppearanceCategoryMask.PlayerVisual) == 0) offsets = offsets with { DefaultOffset = 0, Rules = [], Temporary = null, PreciseEmotePosition = null };
            if ((allowed & AppearanceCategoryMask.Minion) == 0) offsets = offsets with { MinionPosition = null };
            if ((allowed & AppearanceCategoryMask.Sound) == 0) offsets = offsets with { CustomVoiceId = null };
            if ((allowed & AppearanceCategoryMask.AppearanceExtras) == 0) offsets = offsets with { Tags = [], EchoPresent = false };
            data.PositionalsData[kind] = new OptionalState(SyncDomain.Positionals, new((uint)kind, [new(offsets)])).Encode();
        }

        const AppearanceCategoryMask fileCategories = AppearanceCategoryMask.Sound | AppearanceCategoryMask.Animation | AppearanceCategoryMask.Vfx;
        bool AllowsPath(string path) =>
            ((allowed & AppearanceCategoryMask.Sound) != 0 || !IsSound(path))
            && ((allowed & AppearanceCategoryMask.Animation) != 0 || !IsAnimation(path))
            && ((allowed & AppearanceCategoryMask.Vfx) != 0 || !IsVfx(path));

        foreach (var (kind, files) in data.FileReplacements)
        {
            if ((allowed & fileCategories) != fileCategories)
            {
                foreach (var file in files)
                {
                    if (Array.TrueForAll(file.GamePaths, AllowsPath)) continue;
                    file.GamePaths = Array.FindAll(file.GamePaths, AllowsPath);
                    changedRedirects?.Add(kind);
                }
            }
            files.RemoveAll(file => file.GamePaths.Length == 0);
        }

        return data;
    }

    private static void RemoveKind(CharacterData data, ObjectKind kind)
    {
        data.FileReplacements.Remove(kind);
        data.GlamourerData.Remove(kind);
        data.AppearanceData.Remove(kind); data.ResourceData.Remove(kind);
        data.CustomizePlusData.Remove(kind); data.MorphsData.Remove(kind);
    }

    private static bool IsSound(string path) => path.EndsWith("scd", StringComparison.OrdinalIgnoreCase);
    private static bool IsAnimation(string path) => path.EndsWith("tmb", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("pap", StringComparison.OrdinalIgnoreCase);
    private static bool IsVfx(string path) => path.EndsWith("atex", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("avfx", StringComparison.OrdinalIgnoreCase);
}
