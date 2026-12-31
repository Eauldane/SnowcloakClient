using System.Collections.Concurrent;
using System.Collections.Immutable;
using CommonSync.Contracts;
using Microsoft.Extensions.Logging;
using Snowcloak.API.CommonSync;
using Snowcloak.API.Data.Enum;
using Snowcloak.Configuration.Configurations;
using Snowcloak.Core.Appearance;
using Snowcloak.PlayerData.Handlers;

namespace Snowcloak.Interop.Ipc;

public sealed partial class CommonSyncDomains
{
    private readonly OptionalLegacyAdapter _optional;
    private readonly IpcCallerBrio _gpose;
    private readonly IpcCallerKtisis _ktisis;
    private readonly Snowcloak.Services.DalamudUtilService _game;
    private readonly ConcurrentDictionary<string, long> _optionalEpochs = new(StringComparer.Ordinal);
    private string _optionalTokens = string.Empty;
    public bool KtisisBrioInteropEnabled => _config.Current.EnableKtisisBrioInterop;
    internal bool UsesKtisisForGposeTogether => KtisisBrioInteropEnabled && (_gpose.Status.State is IpcState.Missing or IpcState.Disabled) && _ktisis.APIAvailable
        && ProviderPrefix("gpose").Length == 0;
    internal bool GposeTogetherAvailable => OptionalAvailable(SyncDomain.GposePose) || UsesKtisisForGposeTogether;

    public async Task SetKtisisBrioInterop(bool enabled)
    {
        await WaitForGateAsync().ConfigureAwait(false);
        try
        {
            if (KtisisBrioInteropEnabled == enabled) return;
            if (!enabled)
                foreach (var lease in _leases.Values.Where(lease => lease.KtisisEpoch.HasValue).ToArray())
                    await Release(lease).ConfigureAwait(false);
            _config.Update(config => config.EnableKtisisBrioInterop = enabled);
            _mediator.Publish(new Snowcloak.Services.Mediator.CommonSyncProviderSelectionChangedMessage(RequiredProviderChanged: false));
        }
        catch (Exception error) { _logger.LogError(error, "Could not change Ktisis interop"); }
        finally { _gate.Release(); }
    }

    public string ConfiguredProvider(string domain) => domain switch
    {
        "appearance" => _config.Current.AppearanceProvider, "resources" => _config.Current.ResourceProvider, "morphs" => _config.Current.MorphsProvider,
        "title" => _config.Current.TitleProvider, "pet" => _config.Current.PetProvider, "positionals" => _config.Current.PositionalsProvider,
        "status-displays" => _config.Current.StatusDisplaysProvider,
        "gpose" or "gpose-pose" or "gpose-world" => _config.Current.GposeProvider, _ => throw new ArgumentOutOfRangeException(nameof(domain)),
    };
    public string ProviderPrefix(string domain)
    {
        var configured = ConfiguredProvider(domain);
        if (configured.Length == 0 && (domain == "gpose" || domain.StartsWith("gpose-", StringComparison.Ordinal))
            && _optional.Available("gpose-pose"))
            return string.Empty;
        return CommonSyncProviderSelection.Resolve(configured, domain, _coordinator.Providers.Select(provider => provider.Manifest));
    }
    public string ProviderName(string domain, string legacy)
    {
        var prefix = ProviderPrefix(domain);
        return prefix.Length == 0 ? legacy : _coordinator.Find(prefix, domain == "gpose" ? "gpose-pose" : domain)?.Name ?? prefix.Split('.')[0];
    }
    private static void SetProvider(SnowcloakConfig config, string domain, string prefix)
    {
        switch (domain)
        {
            case "appearance": config.AppearanceProvider = prefix; break;
            case "resources": config.ResourceProvider = prefix; break;
            case "morphs": config.MorphsProvider = prefix; break;
            case "title": config.TitleProvider = prefix; break;
            case "pet": config.PetProvider = prefix; break;
            case "positionals": config.PositionalsProvider = prefix; break;
            case "gpose": config.GposeProvider = prefix; break;
            case "status-displays": config.StatusDisplaysProvider = prefix; break;
            default: throw new ArgumentOutOfRangeException(nameof(domain));
        }
    }
    public bool OptionalAvailable(SyncDomain domain)
    {
        var id = OptionalState.Id(domain); var prefix = ProviderPrefix(id);
        return prefix.Length == 0 ? _optional.Available(id) : _coordinator.Find(prefix, id) != null;
    }
    private string OptionalTokens() => string.Join(':', Enum.GetValues<SyncDomain>().Select(d => _coordinator.Find(ProviderPrefix(OptionalState.Id(d)), OptionalState.Id(d))?.Token ?? string.Empty));
    public async Task<string> CaptureStatusDisplaysAsync(nint address)
    {
        using var target = await _handlers.Create(ObjectKind.Player, () => address, false).ConfigureAwait(false);
        var identity = await CaptureActorIdentity(target).ConfigureAwait(false);
        bool Current() => _coordinator.IsCurrent(identity.Index, identity.Generation, address);
        var body = ProviderPrefix("status-displays").Length == 0
            ? await _optional.Capture(SyncDomain.StatusDisplays, identity.Index, Current).ConfigureAwait(false)
            : await CaptureNative(SyncDomain.StatusDisplays, target, ObjectKind.Player).ConfigureAwait(false);
        await ValidateCapturedActor(target, identity).ConfigureAwait(false);
        return StatusDisplaysSourceCodec.Encode((StatusDisplaysBody)body!);
    }
    public async Task<Dictionary<SyncDomain, byte[]>> CaptureOptional(IGameObjectHandle handle, ObjectKind kind)
    {
        var result = new Dictionary<SyncDomain, byte[]>();
        foreach (var domain in new[] { SyncDomain.Morphs, SyncDomain.Title, SyncDomain.Pet, SyncDomain.Positionals, SyncDomain.StatusDisplays })
        {
            if (kind != ObjectKind.Player && domain != SyncDomain.Morphs) continue;
            var id = OptionalState.Id(domain);
            if (ProviderPrefix(id).Length == 0 && !_optional.Available(id)) continue;
            var identity = await _framework.RunOnFrameworkThread(() => Actor(handle)).ConfigureAwait(false);
            bool Current() => _coordinator.IsCurrent(identity.Index, identity.Generation, handle.Address);
            ModuleBody? body;
            if (ProviderPrefix(id).Length == 0) body = await _optional.Capture(domain, identity.Index, Current).ConfigureAwait(false);
            else body = await CaptureNative(domain, handle, kind).ConfigureAwait(false);
            await _framework.RunOnFrameworkThread(() => { if (!Current()) throw new InvalidOperationException("Optional capture actor changed."); }).ConfigureAwait(false);
            if (body != null) result.Add(domain, new OptionalState(domain, new((uint)kind, [new(body)])).Encode());
        }
        return result;
    }
    private Task<ModuleBody> CaptureNative(SyncDomain domain, IGameObjectHandle handle, ObjectKind kind) => _framework.RunOnFrameworkThread(() =>
    {
        var provider = Selected(OptionalState.Id(domain)); CheckRole(provider, domain, kind);
        var identity = Actor(handle); var capture = _coordinator.Capture(provider, identity.Index, identity.Generation, [(ushort)OptionalState.Module(domain)]);
        if (capture.Outcome != CaptureOutcome.Complete || capture.Document is not { } bytes) throw new InvalidOperationException("Native domain capture is unavailable.");
        var document = CanonicalCodec.DecodeDocument(bytes.AsMemory()); ProviderDomainDocument.Require(document, [OptionalState.Module(domain)]);
        return document.Actors[0].Modules[0].Body;
    });
    private static void CheckRole(CommonSyncCoordinator.Provider provider, SyncDomain domain, ObjectKind kind)
    {
        if (!provider.Manifest.Modules.Single(m => m.Id == (ushort)OptionalState.Module(domain)).ActorRoles.Contains((uint)kind))
            throw new NotSupportedException("The selected provider does not support this actor role.");
    }
    public async Task ApplyOptionalAsync(ILogger logger, string owner, IGameObjectHandle target, ObjectKind kind, SyncDomain domain, byte[]? document, Guid applicationId, CancellationToken token)
    {
        var id = OptionalState.Id(domain); await WaitForGateAsync(token).ConfigureAwait(false);
        try
        {
            if (document == null) { await ReleaseDomain(owner, kind, id).ConfigureAwait(false); return; }
            var state = OptionalState.Decode(document, kind, domain); var body = state.Actor.Modules[0].Body;
            if (body is MorphsBody { Bones.Length: 0 }) { await ReleaseDomain(owner, kind, id).ConfigureAwait(false); return; }
            if (!OptionalAvailable(domain)) { logger.LogTrace("Skipping unavailable {Domain} provider", domain); return; }
            var lease = await Acquire(owner, kind, id, target).ConfigureAwait(false);
            if (lease.Provider is { } provider)
            {
                CheckRole(provider, domain, kind); var request = await Request(lease, target, token).ConfigureAwait(false);
                await _coordinator.Call(provider, lease.Id, request, () => _coordinator.Apply(provider, lease.Index, lease.Generation, lease.Id, new(request, document.ToImmutableArray())), token).ConfigureAwait(false);
            }
            else
            {
                await EnsureCurrent(lease, target, token).ConfigureAwait(false);
                lease.Profile = await _optional.Apply(domain, body, lease.Index, () => IsCurrent(lease, target)).ConfigureAwait(false);
                if (domain is SyncDomain.Title or SyncDomain.Pet or SyncDomain.Positionals or SyncDomain.StatusDisplays) logger.LogTrace("{Domain} submitted through legacy IPC", domain);
            }
        }
        catch { await ReleaseDomainAfterFailure(owner, kind, id).ConfigureAwait(false); throw; }
        finally { _gate.Release(); }
    }
    public async Task ReleaseOptionalAsync(string owner)
    {
        await WaitForGateAsync().ConfigureAwait(false);
        try { foreach (var lease in _leases.Values.Where(l => l.Owner == owner && l.Domain is not ("appearance" or "resources")).ToArray()) await Release(lease).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }
    private async Task ReleaseOptional(Lease lease)
    {
        if (lease.KtisisEpoch is { } ktisisEpoch)
        {
            bool KtisisCurrent() => _game.IsInGpose && ktisisEpoch == Epoch("ktisis")
                && _coordinator.IsCurrent(lease.Index, lease.Generation, lease.Address);
            if (lease.Baseline is GposeBody baseline && await _framework.RunOnFrameworkThread(KtisisCurrent).ConfigureAwait(false))
            {
                try
                {
                    if (!await _ktisis.Apply(lease.Index, baseline, KtisisCurrent, requirePosing: false).ConfigureAwait(false))
                        _logger.LogDebug("Ktisis pose baseline could not be restored");
                }
                catch (Exception error) { _logger.LogWarning(error, "Ktisis pose release failed"); }
            }
            return;
        }
        bool Current() => lease.Epoch == Epoch(lease.Domain) && _coordinator.IsCurrent(lease.Index, lease.Generation, lease.Address);
        if (lease.Domain is "gpose-pose" or "gpose-world")
        {
            if (!_game.IsInGpose) return;
            if (!await _framework.RunOnFrameworkThread(Current).ConfigureAwait(false)) return;
            if (lease.Baseline is GposeBody pose && !await _gpose.SetPoseAsync(lease.Address, GposeSourceCodec.Encode(pose), Current).ConfigureAwait(false)) throw new InvalidOperationException("Gpose pose release failed.");
            if (lease.Baseline is WorldTransformBody world && !await _gpose.ApplyTransformAsync(lease.Address, GposeState.ToWorld(world), Current).ConfigureAwait(false)) throw new InvalidOperationException("Gpose world release failed.");
        }
        else await _optional.Release(lease.Domain, lease.Index, lease.Profile, Current).ConfigureAwait(false);
    }
    public async Task<byte[]> CaptureGposePose(nint address) =>
        await CaptureGposePoseCore(address, lobby: false).ConfigureAwait(false)
        ?? throw new InvalidOperationException("Gpose pose capture is unavailable.");

    internal Task<byte[]?> CaptureGposeTogetherPose(nint address) => CaptureGposePoseCore(address, lobby: true);

    private async Task<byte[]?> CaptureGposePoseCore(nint address, bool lobby)
    {
        using var target = await _handlers.Create(ObjectKind.Player, () => address, false).ConfigureAwait(false);
        var identity = await CaptureActorIdentity(target).ConfigureAwait(false);
        if (lobby && UsesKtisisForGposeTogether)
        {
            var ktisisEpoch = Epoch("ktisis");
            bool Current() => UsesKtisisForGposeTogether && ktisisEpoch == Epoch("ktisis")
                && _coordinator.IsCurrent(identity.Index, identity.Generation, identity.Address);
            var pose = await _ktisis.Capture(identity.Index, Current).ConfigureAwait(false);
            await ValidateCapturedActor(target, identity).ConfigureAwait(false);
            return pose == null || !UsesKtisisForGposeTogether || ktisisEpoch != Epoch("ktisis")
                ? null : GposeState.Encode(pose, SyncDomain.GposePose);
        }
        var body = ProviderPrefix("gpose-pose").Length == 0
            ? GposeSourceCodec.Decode(await _gpose.GetPoseAsync(address).ConfigureAwait(false) ?? throw new InvalidOperationException("Gpose pose capture is unavailable."))
            : await CaptureNative(SyncDomain.GposePose, target, ObjectKind.Player).ConfigureAwait(false);
        await ValidateCapturedActor(target, identity).ConfigureAwait(false); return GposeState.Encode(body, SyncDomain.GposePose);
    }
    public async Task<string?> GetGposePoseAsync(nint address) => GposeSourceCodec.Encode(GposeState.Decode<GposeBody>(await CaptureGposePose(address).ConfigureAwait(false), SyncDomain.GposePose));
    public async Task<Snowcloak.API.Dto.CharaData.WorldData> GetGposeWorldAsync(nint address)
    {
        if (ProviderPrefix("gpose-world").Length == 0) return await _gpose.GetTransformAsync(address, strict: true).ConfigureAwait(false);
        using var target = await _handlers.Create(ObjectKind.Player, () => address, false).ConfigureAwait(false); var identity = await CaptureActorIdentity(target).ConfigureAwait(false);
        var body = (WorldTransformBody)await CaptureNative(SyncDomain.GposeWorld, target, ObjectKind.Player).ConfigureAwait(false);
        await ValidateCapturedActor(target, identity).ConfigureAwait(false); return GposeState.ToWorld(body);
    }
    public async Task<bool> SetGposePoseAsync(nint address, string source) => await ApplyGpose(address, SyncDomain.GposePose, GposeSourceCodec.Decode(source)).ConfigureAwait(false);
    internal Task<bool> SetGposeTogetherPoseAsync(nint address, string source, CancellationToken token) =>
        ApplyGpose(address, SyncDomain.GposePose, GposeSourceCodec.Decode(source), lobby: true, token);
    public async Task<bool> SetGposeWorldAsync(nint address, Snowcloak.API.Dto.CharaData.WorldData world) => await ApplyGpose(address, SyncDomain.GposeWorld, GposeState.FromWorld(world)).ConfigureAwait(false);
    private async Task<bool> ApplyGpose(nint address, SyncDomain domain, ModuleBody body, bool lobby = false, CancellationToken token = default)
    {
        if (!_game.IsInGpose) throw new InvalidOperationException("Gpose application requires an active Gpose session.");
        if (body is WorldTransformBody { Absolute: true } world)
        {
            var location = await _game.GetMapDataAsync().ConfigureAwait(false);
            if (world.Location is not { } l || l.ServerId != location.ServerId || l.TerritoryId != location.TerritoryId || l.MapId != location.MapId || l.DivisionId != location.DivisionId
                || l.WardId != location.WardId || l.HouseId != location.HouseId || l.RoomId != location.RoomId) throw new InvalidOperationException("Gpose location does not match the placement.");
        }
        using var target = await _handlers.Create(ObjectKind.Player, () => address, false).ConfigureAwait(false);
        await WaitForGateAsync().ConfigureAwait(false);
        try
        {
            if (token.IsCancellationRequested) return false;
            var id = OptionalState.Id(domain);
            long? ktisisEpoch = lobby && UsesKtisisForGposeTogether ? Epoch("ktisis") : null;
            var lease = await Acquire("gpose:" + address.ToString("X"), ObjectKind.Player, id, target, ktisisEpoch).ConfigureAwait(false);
            if (lease.Provider is { } provider)
            {
                if (!provider.Manifest.Modules.Single(m => m.Id == (ushort)OptionalState.Module(domain)).Gpose) throw new NotSupportedException("The selected Gpose provider does not support session actors.");
                var request = await Request(lease, target, CancellationToken.None).ConfigureAwait(false);
                await _coordinator.Call(provider, lease.Id, request, () => _coordinator.Apply(provider, lease.Index, lease.Generation, lease.Id, new(request, GposeState.Encode(body, domain).ToImmutableArray())), CancellationToken.None).ConfigureAwait(false); return true;
            }
            if (ktisisEpoch.HasValue)
                return await ApplyKtisisPose(lease, target, (GposeBody)body, ktisisEpoch.Value, token).ConfigureAwait(false);
            await EnsureCurrent(lease, target, CancellationToken.None).ConfigureAwait(false);
            if (lease.Baseline == null)
                lease.Baseline = domain == SyncDomain.GposePose ? GposeSourceCodec.Decode(await _gpose.GetPoseAsync(address).ConfigureAwait(false) ?? throw new InvalidOperationException("Gpose baseline capture failed."))
                    : GposeState.FromWorld(await _gpose.GetTransformAsync(address, strict: true).ConfigureAwait(false), absolute: false);
            bool Current() => !token.IsCancellationRequested && IsCurrent(lease, target);
            await EnsureCurrent(lease, target, CancellationToken.None).ConfigureAwait(false);
            if (body is GposeBody incoming && lease.DesiredPose is { } previous)
            {
                var supplied = incoming.Groups.SelectMany(g => g.Bones.Select(b => (g.Group, b.Name))).ToHashSet();
                if (previous.Groups.SelectMany(g => g.Bones.Select(b => (g.Group, b.Name))).Any(b => !supplied.Contains(b))
                    && !await _gpose.SetPoseAsync(address, GposeSourceCodec.Encode((GposeBody)lease.Baseline), Current).ConfigureAwait(false)) throw new InvalidOperationException("Gpose replacement baseline could not be restored.");
            }
            var applied = body is GposeBody pose ? await _gpose.SetPoseAsync(address, GposeSourceCodec.Encode(pose), Current).ConfigureAwait(false)
                : await _gpose.ApplyTransformAsync(address, GposeState.ToWorld((WorldTransformBody)body), Current).ConfigureAwait(false);
            if (!applied) throw new InvalidOperationException("Gpose application was rejected."); lease.DesiredPose = body as GposeBody; return true;
        }
        finally { _gate.Release(); }
    }

    private async Task<bool> ApplyKtisisPose(Lease lease, IGameObjectHandle target, GposeBody incoming, long ktisisEpoch, CancellationToken token)
    {
        bool Current() => !token.IsCancellationRequested && _game.IsInGpose && UsesKtisisForGposeTogether
            && ktisisEpoch == Epoch("ktisis") && IsCurrent(lease, target);
        var groups = incoming.Groups.Where(group => group.Group == 0 && !group.Bones.IsEmpty).ToImmutableArray();
        if (groups.IsEmpty && lease.DesiredPose == null) return true;

        var baseline = lease.Baseline as GposeBody ?? await _ktisis.Capture(lease.Index, Current).ConfigureAwait(false);
        if (baseline == null) return false;

        if (lease.DesiredPose is { } previous)
        {
            var supplied = groups.SelectMany(group => group.Bones).Select(bone => bone.Name).ToHashSet(StringComparer.Ordinal);
            if (previous.Groups.SelectMany(group => group.Bones).Any(bone => !supplied.Contains(bone.Name))
                && !await _ktisis.Apply(lease.Index, baseline, Current).ConfigureAwait(false))
                return false;
        }

        var pose = incoming with { Groups = groups };
        lease.Baseline = baseline;
        if (!groups.IsEmpty && !await _ktisis.Apply(lease.Index, pose, Current).ConfigureAwait(false))
            return false;
        lease.DesiredPose = groups.IsEmpty ? null : pose;
        if (groups.IsEmpty) lease.Baseline = null;
        return true;
    }
    public async Task ReleaseGposeActorAsync(nint address)
    {
        if (address != nint.Zero) await ReleaseAsync("gpose:" + address.ToString("X")).ConfigureAwait(false);
    }
    public bool GposeActorsAvailable => ProviderPrefix("gpose").Length == 0 ? _gpose.APIAvailable : _coordinator.Find(ProviderPrefix("gpose"), "gpose-pose")?.Manifest.GposeActors == 1;
    public async Task<Dalamud.Game.ClientState.Objects.Types.IGameObject?> SpawnGposeActorAsync()
    {
        if (!_game.IsInGpose) throw new InvalidOperationException("Spawning an actor requires an active Gpose session.");
        if (ProviderPrefix("gpose").Length == 0) return await _gpose.SpawnActorAsync().ConfigureAwait(false);
        var address = await _framework.RunOnFrameworkThread(() =>
        {
            var provider = Selected("gpose-pose");
            if (provider.Manifest.GposeActors != 1) throw new NotSupportedException("The selected Gpose provider does not support actor creation.");
            var request = _coordinator.NextRequest(); var result = _coordinator.Spawn(provider, request);
            if (result.RequestId != request || result.Outcome != ApplyOutcome.Applied || result.ActorIndex is not { } index || result.ActorGeneration is not { } generation)
                throw new InvalidOperationException("Gpose actor creation was not completed.");
            var actor = _coordinator.ActorAddress(index, generation);
            if (actor == nint.Zero) throw new InvalidOperationException("The spawned Gpose actor is unavailable."); return actor;
        }).ConfigureAwait(false);
        return await _game.CreateGameObjectAsync(address).ConfigureAwait(false);
    }
    public async Task<bool> DespawnGposeActorAsync(nint address)
    {
        if (!_game.IsInGpose) throw new InvalidOperationException("Removing an actor requires an active Gpose session.");
        using var target = await _handlers.Create(ObjectKind.Player, () => address, false).ConfigureAwait(false);
        var identity = await CaptureActorIdentity(target).ConfigureAwait(false);
        await ReleaseGposeActorAsync(address).ConfigureAwait(false);
        bool Current() => _coordinator.IsCurrent(identity.Index, identity.Generation, address);
        if (ProviderPrefix("gpose").Length == 0) return await _gpose.DespawnActorAsync(address, Current).ConfigureAwait(false);
        var provider = Selected("gpose-pose");
        if (provider.Manifest.GposeActors != 1) throw new NotSupportedException("The selected Gpose provider does not support actor removal.");
        var request = await _framework.RunOnFrameworkThread(() => { if (!Current()) throw new InvalidOperationException("Gpose actor changed."); return _coordinator.NextRequest(); }).ConfigureAwait(false);
        var operation = "actor:" + Guid.NewGuid().ToString("N");
        await _coordinator.Call(provider, operation, request,
            () => { if (!Current()) throw new InvalidOperationException("Gpose actor changed."); return _coordinator.Despawn(provider, identity.Index, identity.Generation, operation, request); }, CancellationToken.None).ConfigureAwait(false);
        return true;
    }
    public async Task ReleaseGposeAsync()
    {
        await WaitForGateAsync().ConfigureAwait(false);
        try { foreach (var lease in _leases.Values.Where(l => l.Domain is "gpose-pose" or "gpose-world").ToArray()) await Release(lease).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }
}
