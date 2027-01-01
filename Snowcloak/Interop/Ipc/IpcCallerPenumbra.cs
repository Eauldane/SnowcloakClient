using Dalamud.Plugin;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;
using Snowcloak.Configuration.Models;
using Snowcloak.PlayerData.Handlers;
using Snowcloak.Services;
using Snowcloak.Services.Events;
using ObjectKind = Snowcloak.API.Data.Enum.ObjectKind;
using Snowcloak.Services.Mediator;
using System.Diagnostics;

using ElezenTools.Services;
using Luna;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Snowcloak.Interop.Ipc;

public sealed partial class IpcCallerPenumbra : DisposableMediatorSubscriberBase, IPenumbraIpc
{
    private const string IpcName = "Penumbra";
    private const string RequiredVersion = "1.6.1.10";
    private const double SlowFrameworkIpcThresholdMs = 8.0;
    private static readonly Version MinimumPluginVersion = new(1, 6, 1, 10);
    private const IpcCapability SupportedCapabilities = IpcCapability.ModFiles
        | IpcCapability.MetaManipulations
        | IpcCapability.Redraw
        | IpcCapability.ResourcePaths;

    private enum ModBackend
    {
        None,
        Penumbra,
    }

    private readonly IDalamudPluginInterface _pi;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly SnowMediator _snowMediator;
    private readonly RedrawManager _redrawManager;
    private ModBackend _backend = ModBackend.None;
    private string? _penumbraModDirectory;

    public string? ModDirectory
    {
        get => _penumbraModDirectory;
        private set
        {
            if (!string.Equals(_penumbraModDirectory, value, StringComparison.Ordinal))
            {
                _penumbraModDirectory = value;
                _snowMediator.Publish(new PenumbraDirectoryChangedMessage(_penumbraModDirectory));
            }
        }
    }


    private readonly EventSubscriber _penumbraDispose;
    private readonly EventSubscriber<nint, string, string> _penumbraGameObjectResourcePathResolved;
    private readonly EventSubscriber _penumbraInit;
    private readonly EventSubscriber<ModSettingChange, Guid, string, bool> _penumbraModSettingChanged;
    private readonly EventSubscriber<nint, int> _penumbraObjectIsRedrawn;

    private readonly AddTemporaryMod _penumbraAddTemporaryMod;
    private readonly AssignTemporaryCollection _penumbraAssignTemporaryCollection;
    private readonly ConvertTextureFile _penumbraConvertTextureFile;
    private readonly CreateTemporaryCollection _penumbraCreateNamedTemporaryCollection;
    private readonly GetEnabledState _penumbraEnabled;
    private readonly GetPlayerMetaManipulations _penumbraGetMetaManipulations;
    private readonly GetMetaManipulations _actorMetadata;
    private readonly RedrawObject _penumbraRedraw;
    private readonly DeleteTemporaryCollection _penumbraRemoveTemporaryCollection;
    private readonly GetModDirectory _penumbraResolveModDir;
    private readonly ResolvePlayerPathsAsync _penumbraResolvePaths;
    private readonly GetGameObjectResourcePaths _penumbraResourcePaths;

    public IpcCallerPenumbra(ILogger<IpcCallerPenumbra> logger, IDalamudPluginInterface pi, DalamudUtilService dalamudUtil,
        SnowMediator snowMediator, RedrawManager redrawManager) : base(logger, snowMediator)
    {
        _pi = pi;
        _dalamudUtil = dalamudUtil;
        _snowMediator = snowMediator;
        _redrawManager = redrawManager;

        _penumbraInit = Initialized.Subscriber(pi, PenumbraInit);
        _penumbraDispose = Disposed.Subscriber(pi, PenumbraDispose);
        _penumbraResolveModDir = new GetModDirectory(pi);
        _penumbraRedraw = new RedrawObject(pi);
        _penumbraObjectIsRedrawn = GameObjectRedrawn.Subscriber(pi, (address, objectIndex) =>
        {
            if (_backend == ModBackend.Penumbra)
            {
                RedrawEvent(address, objectIndex);
            }
        });
        _penumbraGetMetaManipulations = new GetPlayerMetaManipulations(pi);
        _actorMetadata = new GetMetaManipulations(pi);
        _penumbraAddTemporaryMod = new AddTemporaryMod(pi);
        _penumbraCreateNamedTemporaryCollection = new CreateTemporaryCollection(pi);
        _penumbraRemoveTemporaryCollection = new DeleteTemporaryCollection(pi);
        _penumbraAssignTemporaryCollection = new AssignTemporaryCollection(pi);
        _penumbraResolvePaths = new ResolvePlayerPathsAsync(pi);
        _penumbraEnabled = new GetEnabledState(pi);
        _penumbraModSettingChanged = ModSettingChanged.Subscriber(pi, (change, _, _, _) =>
        {
            if (_backend == ModBackend.Penumbra && change == ModSettingChange.EnableState)
            {
                _snowMediator.Publish(new PenumbraModSettingChangedMessage());
            }
        });
        _penumbraConvertTextureFile = new ConvertTextureFile(pi);
        _penumbraResourcePaths = new GetGameObjectResourcePaths(pi);
        _penumbraGameObjectResourcePathResolved = GameObjectResourcePathResolved.Subscriber(pi, (ptr, gamePath, resolvedPath) =>
        {
            if (_backend == ModBackend.Penumbra)
            {
                ResourceLoaded(ptr, gamePath, resolvedPath);
            }
        });

        CheckAPI();
        CheckModDirectory();

        Mediator.Subscribe<PenumbraRedrawCharacterMessage>(this, msg => InvokeRedraw(msg.Character.ObjectIndex, RedrawType.AfterGPose,
            () => LogPlayerRedraw(msg.Character.Name.TextValue, "animation sync")));
    }

    public IpcStatus Status { get; private set; } = IpcStatus.Missing(IpcName, IpcRole.Required, SupportedCapabilities, RequiredVersion);
    public bool APIAvailable => Status.IsAvailable;

    public void CheckAPI()
    {
        var penumbraPlugin = IpcPluginProbe.Find(_pi, IpcName);
        var version = penumbraPlugin.Version?.ToString();

        if (!penumbraPlugin.IsInstalled)
        {
            Status = IpcStatus.Missing(IpcName, IpcRole.Required, SupportedCapabilities, RequiredVersion);
            _backend = ModBackend.None;
        }
        else if (!penumbraPlugin.IsLoaded)
        {
            Status = IpcStatus.Disabled(IpcName, IpcRole.Required, SupportedCapabilities, version, "plugin is installed but not loaded");
            _backend = ModBackend.None;
        }
        else if (penumbraPlugin.Version!.CompareTo(MinimumPluginVersion) < 0)
        {
            Status = IpcStatus.VersionMismatch(IpcName, IpcRole.Required, SupportedCapabilities, version, RequiredVersion);
            _backend = ModBackend.None;
        }
        else
        {
            try
            {
                var penumbraAvailable = _penumbraEnabled.Invoke();
                Status = penumbraAvailable
                    ? IpcStatus.Available(IpcName, IpcRole.Required, SupportedCapabilities, version)
                    : IpcStatus.Disabled(IpcName, IpcRole.Required, SupportedCapabilities, version, "Penumbra reports itself inactive");
                _backend = penumbraAvailable ? ModBackend.Penumbra : ModBackend.None;
            }
            catch (Exception ex)
            {
                Status = IpcStatus.Error(IpcName, IpcRole.Required, SupportedCapabilities, ex.Message, version, RequiredVersion);
                _backend = ModBackend.None;
            }
        }

    }

    public void CheckModDirectory()
    {
        ModDirectory = _backend == ModBackend.Penumbra
            ? _penumbraResolveModDir.Invoke().ToLowerInvariant()
            : string.Empty;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        _redrawManager.Cancel();

        _penumbraModSettingChanged.Dispose();
        _penumbraGameObjectResourcePathResolved.Dispose();
        _penumbraDispose.Dispose();
        _penumbraInit.Dispose();
        _penumbraObjectIsRedrawn.Dispose();
    }

    public Task AssignCommonSyncAsync(Guid collection, ushort index, Func<bool> isCurrent) => Service.RunOnFrameworkAsync(() =>
    {
        if (!APIAvailable || !isCurrent()) throw new InvalidOperationException("Resource assignment actor changed.");
        var started = Stopwatch.GetTimestamp();
        PenumbraApiEc result;
        try { result = _penumbraAssignTemporaryCollection.Invoke(collection, index, forceAssignment: true); }
        finally { WarnIfSlow(Logger, "AssignCommonSyncTemporaryCollection", started, 1); }
        if (result != PenumbraApiEc.Success) throw new InvalidOperationException($"Resource assignment was rejected: {result}.");
    });

    public async Task RedrawCommonSyncAsync(ILogger logger, IGameObjectHandle handler, Guid applicationId, Action? onRedraw, CancellationToken token, Func<bool> isCurrent)
    {
        if (!APIAvailable || _dalamudUtil.IsZoning) throw new InvalidOperationException("Resource redraw is unavailable.");
        await _redrawManager.RunWithRedrawSlotAsync(logger, (GameObjectHandler)handler, applicationId, actor =>
        {
            token.ThrowIfCancellationRequested();
            if (!isCurrent()) throw new InvalidOperationException("Resource redraw actor changed.");
            InvokeRedraw(actor.ObjectIndex, RedrawType.Redraw, onRedraw);
        }, token).ConfigureAwait(false);
    }

    public async Task AssignTemporaryCollectionAsync(ILogger logger, Guid collName, (ushort Index, nint Address, ulong GameObjectId) target)
    {
        if (!APIAvailable) throw new InvalidOperationException("Resource provider is unavailable.");

        await RunFrameworkIpcAsync(logger, "AssignTemporaryCollection", 1, () =>
        {
            var actor = _dalamudUtil.GetCharacterFromObjectTableByIndex(target.Index);
            if (target.Address == nint.Zero || actor?.Address != target.Address || actor.GameObjectId != target.GameObjectId)
                throw new InvalidOperationException("The collection target is no longer available.");
            var retAssign = _penumbraAssignTemporaryCollection.Invoke(collName, target.Index, forceAssignment: true);
            if (retAssign != PenumbraApiEc.Success) throw new InvalidOperationException($"Resource assignment was rejected: {retAssign}.");
            logger.LogTrace("Assigning Temp Collection {collName} to index {idx}, Success: {ret}", collName, target.Index, retAssign);
            return collName;
        }).ConfigureAwait(false);
    }

    public async Task ConvertTextureFiles(ILogger logger, Dictionary<string, (TextureType TextureType, string[] Duplicates)> textures, IProgress<(string, int)> progress, CancellationToken token)
    {
        if (!APIAvailable)
        {
            return;
        }

        _snowMediator.Publish(new HaltScanMessage(nameof(ConvertTextureFiles)));
        try
        {
            var currentTexture = 0;
            foreach (var texture in textures)
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                progress.Report((texture.Key, ++currentTexture));
                logger.LogInformation("Converting Texture {path} to {type}", texture.Key, texture.Value.TextureType);

                var convertTask = _penumbraConvertTextureFile.Invoke(texture.Key, texture.Key, texture.Value.TextureType, mipMaps: true);
                await convertTask.ConfigureAwait(false);
                var converted = convertTask.IsCompletedSuccessfully;

                if (converted && texture.Value.Duplicates.Any())
                {
                    foreach (var duplicatedTexture in texture.Value.Duplicates)
                    {
                        logger.LogInformation("Migrating duplicate {dup}", duplicatedTexture);
                        try
                        {
                            File.Copy(texture.Key, duplicatedTexture, overwrite: true);
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Failed to copy duplicate {dup}", duplicatedTexture);
                        }
                    }
                }
            }
        }
        finally
        {
            _snowMediator.Publish(new ResumeScanMessage(nameof(ConvertTextureFiles)));
        }

        await Service.RunOnFrameworkAsync(async () =>
        {
            var gameObject = await _dalamudUtil.CreateGameObjectAsync(await _dalamudUtil.GetPlayerPointerAsync().ConfigureAwait(false)).ConfigureAwait(false);
            if (gameObject != null)
            {
                InvokeRedraw(gameObject.ObjectIndex, RedrawType.Redraw, () => LogPlayerRedraw("Self", "textures converted"));
            }
        }).ConfigureAwait(false);
    }

    public async Task<Guid> CreateTemporaryCollectionAsync(ILogger logger, string uid)
    {
        if (!APIAvailable) throw new InvalidOperationException("Resource provider is unavailable.");

        return await RunFrameworkIpcAsync(logger, "CreateTemporaryCollection", 1, () =>
        {
            var random = new Random();
            var collName = "Snowcloak_" + uid + random.Next();

            Guid collId;
            var penumbraEc = _penumbraCreateNamedTemporaryCollection.Invoke(uid + random.Next(), collName, out collId);
            logger.LogTrace("Creating Temp Collection {collName}, GUID: {collId}", collName, collId);
            if (penumbraEc != PenumbraApiEc.Success)
            {
                throw new InvalidOperationException($"Resource collection creation was rejected: {penumbraEc}.");
            }

            return collId;
        }).ConfigureAwait(false);
    }

    public async Task<Dictionary<string, HashSet<string>>?> GetCharacterData(ILogger logger, IGameObjectHandle handler)
    {
        if (!APIAvailable)
        {
            return null;
        }

        return await RunFrameworkIpcAsync<Dictionary<string, HashSet<string>>?>(logger, "GetGameObjectResourcePaths", 1, () =>
        {
            logger.LogTrace("Calling resource path IPC via {backend}", _backend);
            var idx = handler.ObjectIndex;
            if (idx == null)
            {
                return null;
            }

            var paths = _penumbraResourcePaths.Invoke(idx.Value)[0];
            return paths;
        }).ConfigureAwait(false);
    }

    public Task<string> CaptureMetadataAsync(IGameObjectHandle target) => Service.RunOnFrameworkAsync(() =>
    {
        if (!APIAvailable || target.ObjectIndex is not { } index || _dalamudUtil.CreateGameObject(target.Address)?.ObjectIndex != index)
            throw new InvalidOperationException("Resource capture actor is unavailable.");
        return _actorMetadata.Invoke(index);
    });

    public string GetMetaManipulations()
    {
        if (!APIAvailable)
        {
            return string.Empty;
        }

        return _penumbraGetMetaManipulations.Invoke();
    }

    public async Task RedrawAsync(ILogger logger, IGameObjectHandle handler, Guid applicationId, Action? onRedraw, CancellationToken token)
    {
        using var restoreAdmission = Snowcloak.Core.EnvironmentSnapshots.SnapshotExclusion.Enter(token);
        token = restoreAdmission.Token;
        if (!APIAvailable || _dalamudUtil.IsZoning) throw new InvalidOperationException("Resource redraw is unavailable.");

        await _redrawManager.RunWithRedrawSlotAsync(logger, (GameObjectHandler)handler, applicationId, chara =>
        {
            logger.LogDebug("[{appid}] Calling redraw on {backend}", applicationId, _backend);
            var started = Stopwatch.GetTimestamp();
            InvokeRedraw(chara.ObjectIndex, RedrawType.Redraw, onRedraw);
            WarnIfSlow(logger, "RedrawObject", started, 1);
        }, token).ConfigureAwait(false);
    }

    public async Task RemoveTemporaryCollectionAsync(ILogger logger, Guid applicationId, Guid collId)
    {
        if (!APIAvailable) throw new InvalidOperationException("Resource provider is unavailable.");

        await RunFrameworkIpcAsync(logger, "DeleteTemporaryCollection", 1, () =>
        {
            using var scope = logger.BeginScope("{ApplicationId}", applicationId);
            logger.LogTrace("Removing temp collection for {collId}", collId);
            var ret = _penumbraRemoveTemporaryCollection.Invoke(collId);
            if (ret is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged or PenumbraApiEc.CollectionMissing))
                throw new InvalidOperationException($"Resource release was rejected: {ret}.");
            logger.LogTrace("RemoveTemporaryCollection: {ret}", ret);
            return ret;
        }).ConfigureAwait(false);
    }

    public async Task<(string[] forward, string[][] reverse)> ResolvePathsAsync(string[] forward, string[] reverse)
        => await _penumbraResolvePaths.Invoke(forward, reverse).ConfigureAwait(false);

    public async Task SetManipulationDataAsync(ILogger logger, Guid applicationId, Guid collId, string manipulationData)
    {
        if (!APIAvailable) throw new InvalidOperationException("Resource provider is unavailable.");

        await RunFrameworkIpcAsync(logger, "AddTemporaryMod.Meta", 1, () =>
        {
            using var scope = logger.BeginScope("{ApplicationId}", applicationId);
            var retAdd = _penumbraAddTemporaryMod.Invoke("SnowChara_Meta", collId, [], manipulationData, 0);
            if (retAdd != PenumbraApiEc.Success) throw new InvalidOperationException($"Resource metadata was rejected: {retAdd}.");
            logger.LogTrace("Setting temp meta mod for {collId}, Success: {ret}", collId, retAdd);
            return retAdd;
        }).ConfigureAwait(false);
    }

    public async Task SetTemporaryModsAsync(ILogger logger, Guid applicationId, Guid collId, Dictionary<string, string> modPaths)
    {
        if (!APIAvailable) throw new InvalidOperationException("Resource provider is unavailable.");

        await RunFrameworkIpcAsync(logger, "AddTemporaryMod.Files", modPaths.Count, () =>
        {
            using var scope = logger.BeginScope("{ApplicationId}", applicationId);
            if (logger.IsEnabled(LogLevel.Trace))
            {
                foreach (var mod in modPaths)
                {
                    logger.LogTrace("Change: {from} => {to}", mod.Key, mod.Value);
                }
            }

            var retAdd = _penumbraAddTemporaryMod.Invoke("SnowChara_Files", collId, modPaths, string.Empty, 0);
            if (retAdd != PenumbraApiEc.Success) throw new InvalidOperationException($"Resource files were rejected: {retAdd}.");
            logger.LogTrace("Setting temp files mod for {collId}, Success: {ret}", collId, retAdd);
            return retAdd;
        }).ConfigureAwait(false);
    }

    private static async Task<T> RunFrameworkIpcAsync<T>(ILogger logger, string operation, int itemCount, Func<T> action)
    {
        using var restoreAdmission = Snowcloak.Core.EnvironmentSnapshots.SnapshotExclusion.Enter();
        var queuedAt = Stopwatch.GetTimestamp();
        double invocationMs = 0;
        try
        {
            return await Service.RunOnFrameworkAsync(() =>
            {
                restoreAdmission.Token.ThrowIfCancellationRequested();
                var invokedAt = Stopwatch.GetTimestamp();
                try
                {
                    return action();
                }
                finally
                {
                    invocationMs = Stopwatch.GetElapsedTime(invokedAt).TotalMilliseconds;
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            var totalMs = Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds;
            if (totalMs >= SlowFrameworkIpcThresholdMs || invocationMs >= SlowFrameworkIpcThresholdMs)
            {
                LogSlowFrameworkDispatch(logger, operation, totalMs, invocationMs,
                    Math.Max(0, totalMs - invocationMs), itemCount);
            }
        }
    }

    private static void WarnIfSlow(ILogger logger, string operation, long started, int itemCount)
    {
        var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (elapsedMs >= SlowFrameworkIpcThresholdMs)
        {
            LogSlowFrameworkIpc(logger, operation, elapsedMs, itemCount);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Slow Penumbra framework IPC {Operation}: {ElapsedMs:F2}ms for {ItemCount} items")]
    private static partial void LogSlowFrameworkIpc(ILogger logger, string operation, double elapsedMs, int itemCount);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Slow Penumbra framework dispatch {Operation}: {TotalMs:F2}ms queue-to-completion, {InvocationMs:F2}ms invocation, {QueueAndContinuationMs:F2}ms queue/continuation for {ItemCount} items")]
    private static partial void LogSlowFrameworkDispatch(ILogger logger, string operation, double totalMs,
        double invocationMs, double queueAndContinuationMs, int itemCount);

    private void LogPlayerRedraw(string character, string reason)
        => _snowMediator.Publish(new EventMessage(Event.Redraw(character, null, nameof(IpcCallerPenumbra), ObjectKind.Player, reason)));

    private void InvokeRedraw(int? objectIndex, RedrawType setting, Action? onRedraw)
    {
        if (objectIndex == null)
        {
            return;
        }

        if (_backend == ModBackend.Penumbra)
        {
            onRedraw?.Invoke();
            _penumbraRedraw.Invoke(objectIndex.Value, setting);
        }
    }

    private void RedrawEvent(IntPtr objectAddress, int objectTableIndex)
    {
        _snowMediator.Publish(new PenumbraRedrawMessage(objectAddress, objectTableIndex, false));
    }

    private void ResourceLoaded(IntPtr ptr, string arg1, string arg2)
    {
        if (ptr != IntPtr.Zero && string.Compare(arg1, arg2, ignoreCase: true, System.Globalization.CultureInfo.InvariantCulture) != 0)
        {
            _snowMediator.Publish(new PenumbraResourceLoadMessage(ptr, arg1, arg2));
        }
    }

    private void PenumbraDispose()
    {
        if (_backend == ModBackend.Penumbra)
        {
            _redrawManager.Cancel();
            _snowMediator.Publish(new PenumbraDisposedMessage());
        }
    }

    private void PenumbraInit()
    {
        if (_backend == ModBackend.Penumbra)
        {
            Status = IpcStatus.Available(IpcName, IpcRole.Required, SupportedCapabilities, Status.Version);
            ModDirectory = _penumbraResolveModDir.Invoke();
            _snowMediator.Publish(new PenumbraInitializedMessage());
            InvokeRedraw(0, RedrawType.Redraw, () => LogPlayerRedraw("Self", "Penumbra initialized"));
        }
    }
}
