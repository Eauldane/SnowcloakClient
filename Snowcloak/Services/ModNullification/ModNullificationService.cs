using System.Collections.Immutable;
using CommonSync.Contracts;
using Snowcloak.API.CommonSync;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Data;
using Snowcloak.API.Data.Enum;
using Snowcloak.Configuration;
using Snowcloak.Core.ModNullification;
using Snowcloak.Core.Appearance;
using Snowcloak.PlayerData.Moodles;

namespace Snowcloak.Services.ModNullification;

public sealed class ModNullificationService
{
    private readonly HumanCmpDefaultsProvider _humanCmpDefaultsProvider;
    private readonly ILogger<ModNullificationService> _logger;
    private readonly PlayerPerformanceConfigService _performanceConfigService;

    public ModNullificationService(ILogger<ModNullificationService> logger,
        PlayerPerformanceConfigService performanceConfigService,
        HumanCmpDefaultsProvider humanCmpDefaultsProvider)
    {
        _logger = logger;
        _performanceConfigService = performanceConfigService;
        _humanCmpDefaultsProvider = humanCmpDefaultsProvider;
    }

    public ModNullificationKind Apply(CharacterData data, bool isWhitelisted, HashSet<ObjectKind>? changedRedirects = null)
    {
        var config = _performanceConfigService.Current;
        if (isWhitelisted)
        {
            return ModNullificationKind.None;
        }

        var kinds = ModNullificationKind.None;

        var removedVfxCount = config.NullifyVfx ? RemoveFileReplacements(data, changedRedirects, ".atex", ".avfx") : 0;
        if (removedVfxCount > 0)
        {
            kinds |= ModNullificationKind.Vfx;
            _logger.LogDebug("Nullified {count} custom VFX replacements", removedVfxCount);
        }
        if (config.NullifyVfx && StatusDisplaysProjection.SuppressCustomVfx(data)) kinds |= ModNullificationKind.Vfx;

        var removedSfxCount = config.NullifySfx ? RemoveFileReplacements(data, changedRedirects, ".scd") : 0;
        if (removedSfxCount > 0)
        {
            kinds |= ModNullificationKind.Sfx;
            _logger.LogDebug("Nullified {count} custom SFX replacements", removedSfxCount);
        }

        var nullifyAllHeightMods = config.NullifyAllHeightMods;
        var evaluation = default(HeightEvaluation);
        if (nullifyAllHeightMods || ShouldNullifyHeight(data, out evaluation))
        {
            if (data.ResourceData.Count != 0)
            {
                foreach (var kind in data.ResourceData.Keys.ToArray())
                {
                    var state = ResourceState.Decode(data.ResourceData[kind], kind);
                    var edits = state.Metadata.Edits.Where(edit => edit is not RspEdit rsp || rsp.Attribute is not (0 or 1 or 4 or 5)).ToImmutableArray();
                    if (edits.Length == state.Metadata.Edits.Length) continue;
                    kinds |= ModNullificationKind.Height;
                    var metadata = new MetadataBody(edits);
                    data.ResourceData[kind] = new ResourceState(new((uint)kind, [new(state.Files), new(metadata)])).Encode();
                    if (kind == ObjectKind.Player) data.ManipulationData = ResourceSourceCodec.Encode(metadata);
                }
            }
            else if (PenumbraMetaManipulationCodec.TryRemoveHeightEntries(data.ManipulationData, out var filteredManipulations, out var removedCount))
            {
                if (removedCount > 0)
                {
                    data.ManipulationData = filteredManipulations;
                    kinds |= ModNullificationKind.Height;
                    if (nullifyAllHeightMods)
                    {
                        _logger.LogDebug("Nullified {count} height RSP entries because all height mods are disabled", removedCount);
                    }
                    else
                    {
                        _logger.LogDebug(
                            "Nullified {count} height RSP entries: clan={clan}, female={female}, slider={slider}, scale={scale}, estimatedCm={estimatedCm}",
                            removedCount, evaluation.Clan, evaluation.Female, evaluation.HeightSlider, evaluation.EffectiveScale, evaluation.EstimatedCentimeters);
                    }
                }
            }
            else
            {
                _logger.LogWarning("Unable to remove height RSP entries from the received Penumbra manipulation payload");
            }
        }

        if (config.ShowModNullificationMoodles
            && kinds != ModNullificationKind.None
            && !TryAppendMoodles(data, kinds))
        {
            _logger.LogWarning("Unable to append local mod nullification Moodles markers");
        }

        return kinds;
    }

    private static bool TryAppendMoodles(CharacterData data, ModNullificationKind kinds)
    {
        if (!ModNullificationMoodles.TryAppend(data.MoodlesData, kinds, out var composedMoodlesData))
        {
            return false;
        }

        data.MoodlesData = composedMoodlesData;
        StatusDisplaysProjection.SetPlayer(data, StatusDisplaysSourceCodec.Decode(composedMoodlesData));
        return true;
    }

    private bool ShouldNullifyHeight(CharacterData data, out HeightEvaluation evaluation)
    {
        evaluation = default;
        var config = _performanceConfigService.Current;
        if (!config.NullifyHeightAboveNormalMaxPercent
            && !config.NullifyHeightAboveEstimatedCentimeters)
        {
            return false;
        }

        GlamourerAppearance appearance;
        IReadOnlyDictionary<RspIdentifier, float> rspEntries;
        if (data.AppearanceData.TryGetValue(ObjectKind.Player, out var domain))
        {
            var customization = AppearanceState.Decode(domain, ObjectKind.Player).Actor.Modules.Select(m => m.Body).OfType<CustomizationBody>().SingleOrDefault();
            if (customization is not { Representation: 0 }) return false;
            appearance = new(customization.Values[1], customization.Values[0], customization.Values[4], customization.Values[3]);
            rspEntries = data.ResourceData.TryGetValue(ObjectKind.Player, out var resources)
                ? ResourceState.Decode(resources, ObjectKind.Player).Metadata.Edits.OfType<RspEdit>()
                    .Where(e => e.Attribute is 0 or 1 or 4 or 5).ToDictionary(e => new RspIdentifier(e.SubRace, (RspModifier)e.Attribute), e => e.Value)
                : new Dictionary<RspIdentifier, float>();
        }
        else
        {
            if (!data.GlamourerData.TryGetValue(ObjectKind.Player, out var source)
                || !GlamourerAppearanceReader.TryRead(source, out appearance)
                || !appearance.Clan.HasValue || !appearance.Gender.HasValue || !appearance.Height.HasValue
                || !PenumbraMetaManipulationCodec.TryReadHeightEntries(data.ManipulationData, out rspEntries)) return false;
        }

        if (appearance.Clan is not { } clan || appearance.Gender is not { } gender || appearance.Height is not { } height) return false;
        var female = gender != 0;
        var minimumModifier = female ? RspModifier.FemaleMinSize : RspModifier.MaleMinSize;
        var maximumModifier = female ? RspModifier.FemaleMaxSize : RspModifier.MaleMaxSize;
        var minimumIdentifier = new RspIdentifier(clan, minimumModifier);
        var maximumIdentifier = new RspIdentifier(clan, maximumModifier);

        var hasMinimumOverride = rspEntries.TryGetValue(minimumIdentifier, out var minimum);
        var hasMaximumOverride = rspEntries.TryGetValue(maximumIdentifier, out var maximum);
        if (!hasMinimumOverride && !hasMaximumOverride)
        {
            return false;
        }

        if (!_humanCmpDefaultsProvider.TryGetHeightScales(clan, female, out var defaultMinimum, out var defaultMaximum))
        {
            _logger.LogWarning("Unable to read vanilla height defaults for clan {clan}, female={female}", clan, female);
            return false;
        }

        minimum = hasMinimumOverride ? minimum : defaultMinimum;
        maximum = hasMaximumOverride ? maximum : defaultMaximum;
        var effectiveScale = (maximum - minimum) * height / 100f + minimum;

        HeightReference.TryConvertToCentimeters(clan, female, effectiveScale, out var estimatedCentimeters);
        evaluation = new HeightEvaluation(clan, female, height, effectiveScale, estimatedCentimeters);

        return config.NullifyHeightAboveNormalMaxPercent
                && effectiveScale > defaultMaximum * config.HeightNormalMaxPercent / 100f
            || config.NullifyHeightAboveEstimatedCentimeters
                && estimatedCentimeters > config.HeightEstimatedCentimeters;
    }

    private static int RemoveFileReplacements(CharacterData data, HashSet<ObjectKind>? changedRedirects, params string[] extensions)
    {
        var removedCount = 0;
        foreach (var (kind, files) in data.FileReplacements)
        {
            var removed = files.RemoveAll(replacement => replacement.GamePaths.Any(path =>
                extensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))));
            if (removed > 0) changedRedirects?.Add(kind);
            removedCount += removed;
        }

        return removedCount;
    }

    private readonly record struct HeightEvaluation(byte Clan, bool Female, byte HeightSlider, float EffectiveScale, float EstimatedCentimeters);
}
