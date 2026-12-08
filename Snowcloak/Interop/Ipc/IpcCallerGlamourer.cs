using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Glamourer.Api.Helpers;
using Glamourer.Api.IpcSubscribers;
using Glamourer.Api.Enums;
using Microsoft.Extensions.Logging;
using Snowcloak.Configuration.Models;
using Snowcloak.PlayerData.Handlers;
using Snowcloak.Services;
using Snowcloak.Services.Mediator;
using System.Diagnostics;
using System.Collections.Concurrent;
using Newtonsoft.Json.Linq;
using Snowcloak.API.Data.Enum;
using Snowcloak.Core.Appearance;
using Snowcloak.Game.Objects;

using ElezenTools.Services;

namespace Snowcloak.Interop.Ipc;

public sealed partial class IpcCallerGlamourer : DisposableMediatorSubscriberBase, IGlamourerIpc
{
    private const string IpcName = "Glamourer";
    private const string RequiredVersion = "plugin 1.6.1.7, IPC 1.1";
    private const double SlowFrameworkIpcThresholdMs = 8.0;
    private static readonly Version MinimumPluginVersion = new(1, 6, 1, 7);
    private const IpcCapability SupportedCapabilities = IpcCapability.Appearance;

    private const uint LockCode = 0x6D617265;

    private readonly ILogger<IpcCallerGlamourer> _logger;
    private readonly IDalamudPluginInterface _pi;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly SnowMediator _snowMediator;
    private readonly RedrawManager _redrawManager;

    private readonly ApiVersion _glamourerApiVersions;
    private readonly ApplyState _glamourerApplyAll;
    private readonly GetStateBase64 _glamourerGetAllCustomization;
    private readonly GetState _structuredState;
    private readonly RevertState _glamourerRevert;
    private readonly RevertStateName _glamourerRevertByName;
    private readonly UnlockState _glamourerUnlock;
    private readonly UnlockStateName _glamourerUnlockByName;
    private readonly EventSubscriber<nint> _glamourerStateChanged;
    private readonly ConcurrentDictionary<ObjectKind, AppearanceCapture> _commonSyncCaptures = new();
    private sealed record AppearanceCapture(nint Address, ulong Generation, long Epoch, JObject Source, byte[] Document);


    public IpcCallerGlamourer(ILogger<IpcCallerGlamourer> logger, IDalamudPluginInterface pi, DalamudUtilService dalamudUtil, SnowMediator snowMediator,
        RedrawManager redrawManager) : base(logger, snowMediator)
    {
        _logger = logger;
        _pi = pi;
        _dalamudUtil = dalamudUtil;
        _snowMediator = snowMediator;
        _redrawManager = redrawManager;

        _glamourerApiVersions = new ApiVersion(pi);
        _glamourerGetAllCustomization = new GetStateBase64(pi);
        _structuredState = new GetState(pi);
        _glamourerApplyAll = new ApplyState(pi);
        _glamourerRevert = new RevertState(pi);
        _glamourerRevertByName = new RevertStateName(pi);
        _glamourerUnlock = new UnlockState(pi);
        _glamourerUnlockByName = new UnlockStateName(pi);
        _glamourerStateChanged = StateChanged.Subscriber(pi, OnGlamourerStateChanged);
        _glamourerStateChanged.Enable();

        CheckAPI();
    }

    public IpcStatus Status { get; private set; } = IpcStatus.Missing(IpcName, IpcRole.Required, SupportedCapabilities, RequiredVersion);
    public bool APIAvailable => Status.IsAvailable;

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        _redrawManager.Cancel();
        _glamourerStateChanged.Dispose();
    }

    public void CheckAPI()
    {
        var glamourerPlugin = IpcPluginProbe.Find(_pi, IpcName);
        var version = glamourerPlugin.Version?.ToString();

        if (!glamourerPlugin.IsInstalled)
        {
            Status = IpcStatus.Missing(IpcName, IpcRole.Required, SupportedCapabilities, RequiredVersion);
        }
        else if (!glamourerPlugin.IsLoaded)
        {
            Status = IpcStatus.Disabled(IpcName, IpcRole.Required, SupportedCapabilities, version, "plugin is installed but not loaded");
        }
        else if (glamourerPlugin.Version!.CompareTo(MinimumPluginVersion) < 0)
        {
            Status = IpcStatus.VersionMismatch(IpcName, IpcRole.Required, SupportedCapabilities, version, RequiredVersion);
        }
        else
        {
            try
            {
                var apiVersion = _glamourerApiVersions.Invoke();
                var glamourerAvailable = apiVersion is { Major: 1, Minor: >= 1 };
                var statusVersion = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{version}; IPC {apiVersion.Major}.{apiVersion.Minor}");
                Status = glamourerAvailable
                    ? IpcStatus.Available(IpcName, IpcRole.Required, SupportedCapabilities, statusVersion)
                    : IpcStatus.VersionMismatch(IpcName, IpcRole.Required, SupportedCapabilities, statusVersion, RequiredVersion);
            }
            catch (Exception ex)
            {
                Status = IpcStatus.Error(IpcName, IpcRole.Required, SupportedCapabilities, ex.Message, version, RequiredVersion);
            }
        }

    }

    public async Task ApplyAllAsync(ILogger logger, IGameObjectHandle handler, string? customization, Guid applicationId, CancellationToken token, bool fireAndForget = false)
    {
        using var restoreAdmission = Snowcloak.Core.EnvironmentSnapshots.SnapshotExclusion.Enter(token);
        token = restoreAdmission.Token;
        if (!APIAvailable || string.IsNullOrEmpty(customization) || _dalamudUtil.IsZoning)
        {
            return;
        }

        await _redrawManager.RunWithRedrawSlotAsync(logger, (GameObjectHandler)handler, applicationId, chara =>
        {
            try
            {
                logger.LogDebug("[{appid}] Calling appearance apply on {backend}", applicationId, IpcName);
                var started = Stopwatch.GetTimestamp();
                _glamourerApplyAll.Invoke(customization, chara.ObjectIndex, LockCode);
                WarnIfSlow(logger, "ApplyState", started);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[{appid}] Failed to apply appearance data", applicationId);
            }
        }, token).ConfigureAwait(false);
    }

    public async Task<byte[]> CaptureCommonSyncAsync(IGameObjectHandle handler, ObjectKind kind, ulong generation, long epoch)
    {
        var address = handler.Address;
        var payload = await Service.RunOnFrameworkAsync(() =>
        {
            if (!APIAvailable || handler.ObjectIndex is not { } index
                || _dalamudUtil.CreateGameObject(address) is not ICharacter actor || actor.ObjectIndex != index)
                throw new InvalidOperationException("Appearance capture actor is unavailable.");
            var (result, state) = _structuredState.Invoke(index);
            if (result != Glamourer.Api.Enums.GlamourerApiEc.Success || state == null) throw new InvalidOperationException($"Appearance capture failed: {result}.");
            var owned = (JObject)state.DeepClone();
            if (owned["Customize"] is JObject custom && custom["Array"]?.Type == JTokenType.String
                && custom["ModelId"]?.Type == JTokenType.Integer && owned["Equipment"] is JObject equipment
                && equipment["Array"]?.Type == JTokenType.String)
            {
                var prefix = Convert.FromBase64String(equipment.Value<string>("Array")!);
                if (prefix.Length == 40 && DrawStateReader.CompleteNonhumanEquipment(address, custom.Value<long>("ModelId"),
                    Convert.FromBase64String(custom.Value<string>("Array")!), prefix) is { } complete)
                    equipment["Array"] = Convert.ToBase64String(complete);
            }
            return owned;
        }).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            if (_commonSyncCaptures.TryGetValue(kind, out var previous) && previous.Address == address
                && previous.Generation == generation && previous.Epoch == epoch && JToken.DeepEquals(previous.Source, payload))
                return previous.Document;
            var document = AppearanceSourceCodec.DecodeJson(System.Text.Encoding.UTF8.GetBytes(payload.ToString(Newtonsoft.Json.Formatting.None)), kind).Encode();
            _commonSyncCaptures[kind] = new(address, generation, epoch, payload, document);
            return document;
        }).ConfigureAwait(false);
    }

    public async Task ApplyCommonSyncAsync(ILogger logger, IGameObjectHandle handler, JObject prepared, Guid applicationId, CancellationToken token, Func<bool> isCurrent)
    {
        if (!APIAvailable) throw new InvalidOperationException("Appearance provider is unavailable.");
        var payload = (JObject)prepared.DeepClone();
        await _redrawManager.RunWithRedrawSlotAsync(logger, (GameObjectHandler)handler, applicationId, actor =>
        {
            token.ThrowIfCancellationRequested();
            if (actor.Address != handler.Address || !isCurrent()) throw new InvalidOperationException("Appearance actor changed.");
            var result = _glamourerApplyAll.Invoke(payload, actor.ObjectIndex, LockCode);
            if (result is GlamourerApiEc.ActorNotHuman or GlamourerApiEc.InvalidState
                || (result == GlamourerApiEc.ActorNotFound && HasNonhumanCustomization(prepared)))
                throw new CommonSyncUnsupportedException($"Glamourer could not apply this appearance ({result}).");
            if (result is not (GlamourerApiEc.Success or GlamourerApiEc.NothingDone))
                throw new InvalidOperationException($"Appearance application was rejected: {result}.");
        }, token).ConfigureAwait(false);
    }

    private static bool HasNonhumanCustomization(JObject prepared)
        => prepared["Customize"] is JObject customization
            && (customization["Array"] != null || customization.Value<long>("ModelId") != 0);

    public async Task ApplyLegacyCommonSyncAsync(ILogger logger, IGameObjectHandle handler, string source, Guid applicationId, CancellationToken token, Func<bool> isCurrent)
    {
        if (!APIAvailable) throw new InvalidOperationException("Appearance provider is unavailable.");
        await _redrawManager.RunWithRedrawSlotAsync(logger, (GameObjectHandler)handler, applicationId, actor =>
        {
            token.ThrowIfCancellationRequested();
            if (actor.Address != handler.Address || !isCurrent()) throw new InvalidOperationException("Appearance actor changed.");
            var result = _glamourerApplyAll.Invoke(source, actor.ObjectIndex, LockCode);
            if (result != Glamourer.Api.Enums.GlamourerApiEc.Success && result != Glamourer.Api.Enums.GlamourerApiEc.NothingDone)
                throw new InvalidOperationException($"Appearance application was rejected: {result}.");
        }, token).ConfigureAwait(false);
    }

    public Task ReleaseCommonSyncAsync(ushort index, nint address) => Service.RunOnFrameworkAsync(() =>
    {
        if (!APIAvailable) throw new InvalidOperationException("Appearance provider is unavailable.");
        var actor = _dalamudUtil.CreateGameObject(address);
        if (actor?.ObjectIndex != index) return;
        var unlocked = _glamourerUnlock.Invoke(index, LockCode);
        var result = _glamourerRevert.Invoke(index, LockCode);
        if (result is not (GlamourerApiEc.Success or GlamourerApiEc.NothingDone or GlamourerApiEc.ActorNotFound))
            throw new InvalidOperationException($"Appearance release was rejected: {result}.");
    });

    private static void WarnIfSlow(ILogger logger, string operation, long started)
    {
        var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (elapsedMs >= SlowFrameworkIpcThresholdMs)
        {
            LogSlowFrameworkIpc(logger, operation, elapsedMs);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Slow Glamourer framework IPC {Operation}: {ElapsedMs:F2}ms")]
    private static partial void LogSlowFrameworkIpc(ILogger logger, string operation, double elapsedMs);

    public async Task<string> GetCharacterCustomizationAsync(IntPtr character)
    {
        if (!APIAvailable)
        {
            return string.Empty;
        }

        try
        {
            return await RunFrameworkIpcAsync(_logger, "GetState", () =>
            {
                var gameObj = _dalamudUtil.CreateGameObject(character);
                if (gameObj is not ICharacter c)
                {
                    return string.Empty;
                }

                return _glamourerGetAllCustomization.Invoke(c.ObjectIndex).Item2 ?? string.Empty;
            }).ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }

    public async Task RevertAsync(ILogger logger, IGameObjectHandle handler, Guid applicationId, CancellationToken token)
    {
        using var restoreAdmission = Snowcloak.Core.EnvironmentSnapshots.SnapshotExclusion.Enter(token);
        token = restoreAdmission.Token;
        if (!APIAvailable || _dalamudUtil.IsZoning)
        {
            return;
        }

        await _redrawManager.RunWithRedrawSlotAsync(logger, (GameObjectHandler)handler, applicationId, chara =>
        {
            try
            {
                logger.LogDebug("[{appid}] Reverting appearance on {backend}", applicationId, IpcName);
                var started = Stopwatch.GetTimestamp();
                _glamourerUnlock.Invoke(chara.ObjectIndex, LockCode);
                _glamourerRevert.Invoke(chara.ObjectIndex, LockCode);
                WarnIfSlow(logger, "RevertState", started);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[{appid}] Error during appearance revert", applicationId);
            }
        }, token).ConfigureAwait(false);
    }

    public async Task RevertByNameAsync(ILogger logger, string name, Guid applicationId)
    {
        if (!APIAvailable || _dalamudUtil.IsZoning)
        {
            return;
        }

        // Change this back after we've done the measurements 
        await RunFrameworkIpcAsync(logger, "RevertStateName", () =>
        {
            RevertByName(logger, name, applicationId);
            return true;
        }).ConfigureAwait(false);
    }

    public void RevertByName(ILogger logger, string name, Guid applicationId)
    {
        if (!APIAvailable || _dalamudUtil.IsZoning)
        {
            return;
        }

        try
        {
            logger.LogDebug("[{appid}] Reverting appearance by name on {backend}", applicationId, IpcName);
            _glamourerRevertByName.Invoke(name, LockCode);
            _glamourerUnlockByName.Invoke(name, LockCode);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during appearance RevertByName");
        }
    }

    private static async Task<T> RunFrameworkIpcAsync<T>(ILogger logger, string operation, Func<T> action)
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
                    Math.Max(0, totalMs - invocationMs));
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Slow Glamourer framework dispatch {Operation}: {TotalMs:F2}ms queue-to-completion, {InvocationMs:F2}ms invocation, {QueueAndContinuationMs:F2}ms queue/continuation")]
    private static partial void LogSlowFrameworkDispatch(ILogger logger, string operation, double totalMs,
        double invocationMs, double queueAndContinuationMs);

    private void GlamourerChanged(nint address)
        => _snowMediator.Publish(new GlamourerChangedMessage(address));

    private void OnGlamourerStateChanged(nint address)
    {
        if (APIAvailable)
        {
            GlamourerChanged(address);
        }
    }
}
