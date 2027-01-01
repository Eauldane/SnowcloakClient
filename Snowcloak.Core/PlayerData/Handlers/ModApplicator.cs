using Microsoft.Extensions.Logging;
using System.Diagnostics;
using Snowcloak.Interop.Ipc;
using Snowcloak.PlayerData.Data;
using Snowcloak.Core.Appearance;
using Snowcloak.API.CommonSync;
using CharacterData = Snowcloak.API.Data.CharacterData;
using ObjectKind = Snowcloak.API.Data.Enum.ObjectKind;

namespace Snowcloak.PlayerData.Handlers;

public sealed partial class ModApplicator
{
    private readonly ICommonSyncDomains? _domains;
    private bool _commonSync;
    private string _owner = string.Empty;
    private Dictionary<string, string> _paths = [];
    private readonly IPenumbraApply _penumbra;
    private readonly IGlamourerIpc _glamourer;
    private readonly ICustomizePlusIpc _customize;
    private readonly IHeelsIpc _heels;
    private readonly IHonorificIpc _honorific;
    private readonly IMoodlesIpc _moodles;
    private readonly IPetNamesIpc _petNames;
    private readonly IApplyGameState _gameState;

    public ModApplicator(IPenumbraApply penumbra, IGlamourerIpc glamourer, ICustomizePlusIpc customize,
        IHeelsIpc heels, IHonorificIpc honorific, IMoodlesIpc moodles, IPetNamesIpc petNames, IApplyGameState gameState, ICommonSyncDomains? domains = null)
    {
        _domains = domains;
        _penumbra = penumbra;
        _glamourer = glamourer;
        _customize = customize;
        _heels = heels;
        _honorific = honorific;
        _moodles = moodles;
        _petNames = petNames;
        _gameState = gameState;
    }

    public async Task<bool> ApplyModsAsync(ILogger logger, IApplyTarget target, IGameObjectHandle handle, string collectionOwnerUid,
        Func<Task<(ushort Index, nint Address, ulong GameObjectId)?>> resolveObjectIdentity, Guid applicationId, bool updateModdedPaths, bool updateManip,
        Dictionary<string, string> moddedPaths, string manipulationData, CancellationToken token, CharacterData? data = null)
    {
        _commonSync = data?.CommonSyncVersion >= 1 && _domains != null;
        _owner = collectionOwnerUid;
        if (_commonSync)
        {
            if (updateModdedPaths) _paths = moddedPaths;
            return true;
        }
        var identity = await resolveObjectIdentity().ConfigureAwait(false);
        if (identity == null || identity.Value.Address == nint.Zero)
        {
            LogAbortingNoObjectIndex(logger);
            return false;
        }
        if (target.PenumbraCollection == Guid.Empty)
            target.PenumbraCollection = await _penumbra.CreateTemporaryCollectionAsync(logger, collectionOwnerUid).ConfigureAwait(false);
        await _penumbra.AssignTemporaryCollectionAsync(logger, target.PenumbraCollection, identity.Value).ConfigureAwait(false);

        if (updateModdedPaths || updateManip)
            await _gameState.WaitWhileCharacterIsDrawing(logger, handle, applicationId, 30000, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        if (updateModdedPaths)
        {
            await _penumbra.SetTemporaryModsAsync(logger, applicationId, target.PenumbraCollection, moddedPaths).ConfigureAwait(false);
        }

        if (updateManip)
        {
            await _penumbra.SetManipulationDataAsync(logger, applicationId, target.PenumbraCollection, manipulationData).ConfigureAwait(false);
        }

        return true;
    }

    public static bool IsPlayerScopedOptionalChange(PlayerChanges change)
        => change is PlayerChanges.Morphs
            or PlayerChanges.Positionals
            or PlayerChanges.Title
            or PlayerChanges.Moodles
            or PlayerChanges.Pet;

    public async Task<string?> ApplyKindAsync(ILogger logger, IGameObjectHandle handle, ObjectKind kind, IReadOnlyCollection<PlayerChanges> changes,
        CharacterData charaData, PairAppliedState appliedState, Guid applicationId, Action? onRedraw, CancellationToken token)
    {
        var drawWaitStarted = Stopwatch.GetTimestamp();
        try { await _gameState.WaitWhileCharacterIsDrawing(logger, handle, applicationId, 30000, token).ConfigureAwait(false); }
        catch (TimeoutException error) when (changes.All(IsPlayerScopedOptionalChange))
        {
            token.ThrowIfCancellationRequested();
            logger.LogWarning(error, "Skipping optional changes for {Kind} in application {ApplicationId} because the draw wait timed out", kind, applicationId);
            return null;
        }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(drawWaitStarted).TotalMilliseconds;
            if (_commonSync && elapsed >= 1000)
                logger.LogWarning("Slow CommonSync actor draw wait for {Kind} in application {ApplicationId}: {WaitMs:F0} ms", kind, applicationId, elapsed);
        }
        token.ThrowIfCancellationRequested();

        if (kind == ObjectKind.Player && changes.Any(IsPlayerScopedOptionalChange))
        {
            appliedState.HasPlayerScopedOptionalDataApplied = true;
            appliedState.LastPlayerScopedOptionalAddress = handle.Address;
        }

        var legacyDrawOrder = _commonSync && _domains!.UsesPenumbraAndGlamourer;
        var redrawBeforeAppearance = _commonSync && !legacyDrawOrder && changes.Contains(PlayerChanges.ForcedRedraw) && changes.Contains(PlayerChanges.Appearance);
        if (_commonSync && changes.Any(change => change is PlayerChanges.ModFiles or PlayerChanges.ModManip or PlayerChanges.ForcedRedraw))
        {
            charaData.ResourceData.TryGetValue(kind, out var resource);
            await _domains!.ApplyResourceAsync(logger, _owner, handle, kind, resource, _paths, changes.Contains(PlayerChanges.ModFiles),
                changes.Contains(PlayerChanges.ModManip), applicationId, token).ConfigureAwait(false);
            if (redrawBeforeAppearance)
                await _domains.RedrawAsync(logger, _owner, handle, kind, applicationId, onRedraw, token, replayAppearance: false).ConfigureAwait(false);
        }
        string? unsupportedAppearance = null;
        foreach (var change in CharacterDataChangeSet.GetOrderedChanges(changes))
        {
            LogProcessingChange(logger, change, kind);
            if (IsPlayerScopedOptionalChange(change))
            {
                try
                {
                    await ApplyOptionalChangeAsync(logger, handle, kind, change, charaData, appliedState, applicationId, token).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    token.ThrowIfCancellationRequested();
                    logger.LogWarning(error, "Skipping optional {Change} for {Kind} in application {ApplicationId}", change, kind, applicationId);
                }
                token.ThrowIfCancellationRequested();
                continue;
            }

            switch (change)
            {
                case PlayerChanges.Appearance:
                    if (_commonSync)
                    {
                        charaData.AppearanceData.TryGetValue(kind, out var appearance);
                        try { await _domains!.ApplyAppearanceAsync(logger, _owner, handle, kind, appearance, applicationId, token).ConfigureAwait(false); }
                        catch (CommonSyncUnsupportedException error) { unsupportedAppearance = error.Message; }
                    }
                    else if (charaData.GlamourerData.TryGetValue(kind, out var glamourerData))
                    {
                        await _glamourer.ApplyAllAsync(logger, handle, glamourerData, applicationId, token).ConfigureAwait(false);
                    }
                    break;

                case PlayerChanges.ForcedRedraw:
                    // Glamourer only redraws for changes that its own state diff considers redraw-worthy.
                    // A successful IPC invocation therefore cannot satisfy Snowcloak's independent redraw
                    // obligation for newly installed Penumbra file redirects such as skeleton replacements.
                    if (redrawBeforeAppearance) break;
                    if (_commonSync)
                    {
                        var replayError = await _domains!.RedrawAsync(logger, _owner, handle, kind, applicationId, onRedraw, token, replayAppearance: !legacyDrawOrder).ConfigureAwait(false);
                        unsupportedAppearance ??= replayError;
                    }
                    else await _penumbra.RedrawAsync(logger, handle, applicationId, onRedraw, token).ConfigureAwait(false);
                    break;

                default:
                    break;
            }
            token.ThrowIfCancellationRequested();
        }
        return unsupportedAppearance;
    }

    private async Task ApplyOptionalChangeAsync(ILogger logger, IGameObjectHandle handle, ObjectKind kind, PlayerChanges change,
        CharacterData data, PairAppliedState appliedState, Guid applicationId, CancellationToken token)
    {
        if (_domains != null && (change == PlayerChanges.Moodles || data.CommonSyncVersion >= 2))
        {
            var (domain, documents) = change switch
            {
                PlayerChanges.Morphs => (SyncDomain.Morphs, data.MorphsData),
                PlayerChanges.Positionals => (SyncDomain.Positionals, data.PositionalsData),
                PlayerChanges.Title => (SyncDomain.Title, data.TitleData),
                PlayerChanges.Moodles => (SyncDomain.StatusDisplays, data.StatusDisplaysData),
                PlayerChanges.Pet => (SyncDomain.Pet, data.PetData),
                _ => throw new ArgumentOutOfRangeException(nameof(change)),
            };
            documents.TryGetValue(kind, out var document);
            if (domain == SyncDomain.StatusDisplays && document == null && data.CommonSyncVersion < 3)
                document = AppearanceManifestCodec.OptionalDocument(domain, kind, StatusDisplaysSourceCodec.DecodeLegacy(data.MoodlesData));
            await _domains.ApplyOptionalAsync(logger, _owner, handle, kind, domain, document, applicationId, token).ConfigureAwait(false);
            return;
        }

        switch (change)
        {
            case PlayerChanges.Morphs:
                if (data.CustomizePlusData.TryGetValue(kind, out var customizePlusData))
                {
                    appliedState.CustomizeIds[kind] = await _customize.SetBodyScaleAsync(handle.Address, customizePlusData).ConfigureAwait(false);
                }
                else if (appliedState.CustomizeIds.TryGetValue(kind, out var customizeId))
                {
                    await _customize.RevertByIdAsync(customizeId).ConfigureAwait(false);
                    appliedState.CustomizeIds.Remove(kind);
                }
                break;
            case PlayerChanges.Positionals:
                await _heels.SetOffsetForPlayerAsync(handle.Address, data.HeelsData).ConfigureAwait(false);
                break;
            case PlayerChanges.Title:
                await _honorific.SetTitleAsync(handle.Address, data.HonorificData).ConfigureAwait(false);
                break;
            case PlayerChanges.Moodles:
                await _moodles.SetStatusAsync(handle.Address, data.MoodlesData).ConfigureAwait(false);
                break;
            case PlayerChanges.Pet:
                await _petNames.SetPlayerData(handle.Address, data.PetNamesData).ConfigureAwait(false);
                break;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Processing {change} for {kind}")]
    private static partial void LogProcessingChange(ILogger logger, PlayerChanges change, ObjectKind kind);

    [LoggerMessage(Level = LogLevel.Information, Message = "Aborting application task, unable to obtain object index")]
    private static partial void LogAbortingNoObjectIndex(ILogger logger);

}
