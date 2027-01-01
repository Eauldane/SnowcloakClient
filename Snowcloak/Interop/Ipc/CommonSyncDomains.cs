using System.Collections.Immutable;
using System.Collections.Concurrent;
using System.Diagnostics;
using CommonSync.Contracts;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using Snowcloak.API.CommonSync;
using Snowcloak.API.Data.Enum;
using Snowcloak.Configuration;
using Snowcloak.Core.Appearance;
using Snowcloak.PlayerData.Handlers;
using Snowcloak.Services.Events;
using Snowcloak.Services.Mediator;
using Newtonsoft.Json.Linq;
using System.Runtime.CompilerServices;

namespace Snowcloak.Interop.Ipc;

public sealed partial class CommonSyncDomains : ICommonSyncDomains, IAsyncDisposable
{
    private sealed class Lease
    {
        public required string Owner { get; init; }
        public required string Domain { get; init; }
        public required ObjectKind Kind { get; init; }
        public required ushort Index { get; init; }
        public required nint Address { get; init; }
        public required ulong Generation { get; init; }
        public required string Id { get; init; }
        public CommonSyncCoordinator.Provider? Provider { get; init; }
        public Guid Collection { get; set; }
        public bool CollectionRemoved { get; set; }
        public MetadataBody? AppliedMetadata { get; set; }
        public long Epoch { get; init; }
        public long? KtisisEpoch { get; init; }
        public ulong Request { get; set; }
        public bool Releasing { get; set; }
        public Task<bool>? ReleaseTask { get; set; }
        public byte[]? Appearance { get; set; }
        public Guid? Profile { get; set; }
        public ModuleBody? Baseline { get; set; }
        public GposeBody? DesiredPose { get; set; }
        public string? LegacyAppearance { get; set; }
        public Dictionary<string, FileStream> Pins { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
    private readonly CommonSyncCoordinator _coordinator;
    private readonly SnowcloakConfigService _config;
    private readonly IPenumbraIpc _resource;
    private readonly IpcCallerPenumbra _resourceSource;
    private readonly IGlamourerIpc _appearance;
    private readonly IpcCallerGlamourer _appearanceSource;
    private readonly IFramework _framework;
    private readonly Snowcloak.PlayerData.Factories.GameObjectHandlerFactory _handlers;
    private readonly Dictionary<(string Owner, ObjectKind Kind, string Domain), Lease> _leases = [];
    private readonly ConditionalWeakTable<byte[], PreparedAppearance> _preparedAppearances = new();
    private readonly ConditionalWeakTable<byte[], PreparedResource> _preparedResources = new();
    private readonly ConcurrentDictionary<ObjectKind, NativeAppearanceCapture> _nativeAppearanceCaptures = new();
    private readonly ConcurrentDictionary<ObjectKind, (string Source, byte[] Document)> _legacyMetadataCaptures = new();
    private sealed record PreparedAppearance(ObjectKind Kind, ImmutableArray<byte> Document, Lazy<JObject> Legacy);
    private sealed record PreparedResource(ObjectKind Kind, ResourceState State, ImmutableArray<ContentHash> Hashes,
        ImmutableArray<byte> Document, Lazy<string> LegacyMetadata);
    private sealed record NativeAppearanceCapture(string Provider, ulong Generation, nint Address, ImmutableArray<byte> Source, byte[] Document);
    private string? _selectedAppearanceToken, _selectedResourceToken;
    private long _appearanceEpoch, _resourceEpoch;
    public void InvalidateLegacy(string domain)
    {
        if (domain == "appearance") Interlocked.Increment(ref _appearanceEpoch); else if (domain == "resources") Interlocked.Increment(ref _resourceEpoch); else _optionalEpochs.AddOrUpdate(domain, 1, (_, value) => value + 1);
    }
    private long Epoch(string domain) => domain == "appearance" ? Volatile.Read(ref _appearanceEpoch) : domain == "resources" ? Volatile.Read(ref _resourceEpoch) : _optionalEpochs.GetValueOrDefault(domain);

    private readonly List<FileStream> _retiredPins = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger<CommonSyncDomains> _logger;
    private readonly Snowcloak.Services.Mediator.SnowMediator _mediator;
    public CommonSyncCoordinator Coordinator => _coordinator;
    public string AppearanceProvider => ProviderPrefix("appearance");
    public string ResourceProvider => ProviderPrefix("resources");
    public bool AppearanceAvailable => AppearanceProvider.Length == 0 ? _appearance.APIAvailable : _coordinator.Find(AppearanceProvider, "appearance") != null;
    public bool ResourceAvailable => ResourceProvider.Length == 0 ? _resource.APIAvailable : _coordinator.Find(ResourceProvider, "resources") != null;
    public bool UsesPenumbraAndGlamourer => ResourceProvider.Length == 0 && AppearanceProvider.Length == 0;
    public bool UsesNativeResources => ResourceProvider.Length != 0;
    internal bool CanConvertModTextures => string.Equals(ResourceProvider, "Weave.CommonSync", StringComparison.Ordinal) && ResourceAvailable
        && _coordinator.ConvertModTextures.HasFunction;

    internal Task<int> ConvertModTextures(string[] paths, string[] hashes, Action<string, int, float> progress, CancellationToken token)
        => _framework.RunOnTick(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!CanConvertModTextures) throw new InvalidOperationException("Weave texture conversion is unavailable.");
            return _coordinator.ConvertModTextures.InvokeFunc(paths, hashes, progress, token);
        }, cancellationToken: token);

    public CommonSyncDomains(CommonSyncCoordinator coordinator, SnowcloakConfigService config, IPenumbraIpc resource, IGlamourerIpc appearance, IFramework framework, ILogger<CommonSyncDomains> logger, IpcCallerGlamourer appearanceSource, Snowcloak.Services.Mediator.SnowMediator mediator, IpcCallerPenumbra resourceSource, Snowcloak.PlayerData.Factories.GameObjectHandlerFactory handlers, OptionalLegacyAdapter optional, IpcCallerBrio gpose, Snowcloak.Services.DalamudUtilService game, IpcCallerKtisis ktisis)
    { _coordinator = coordinator; _config = config; _resource = resource; _appearance = appearance; _framework = framework; _logger = logger; _appearanceSource = appearanceSource; _mediator = mediator; _resourceSource = resourceSource; _handlers = handlers; _optional = optional; _gpose = gpose; _game = game;
        _ktisis = ktisis;
        coordinator.SelectedDomains = token => coordinator.Providers.Where(p => p.Token == token)
            .SelectMany(p => p.Manifest.Domains.Where(d => ProviderPrefix(d.Id) == p.Manifest.IpcPrefix).Select(d => d.Id)).ToArray();
        _selectedAppearanceToken = coordinator.Find(AppearanceProvider, "appearance")?.Token;
        _selectedResourceToken = coordinator.Find(ResourceProvider, "resources")?.Token;
        _optionalTokens = OptionalTokens();
        coordinator.ProvidersChanged += ProvidersChanged;
    }

    private void ProvidersChanged()
    {
        var appearance = _coordinator.Find(AppearanceProvider, "appearance")?.Token;
        var resources = _coordinator.Find(ResourceProvider, "resources")?.Token;
        var optional = OptionalTokens();
        var requiredChanged = !string.Equals(appearance, _selectedAppearanceToken, StringComparison.Ordinal)
            || !string.Equals(resources, _selectedResourceToken, StringComparison.Ordinal);
        if (!requiredChanged && string.Equals(optional, _optionalTokens, StringComparison.Ordinal)) return;
        _optionalTokens = optional;
        _selectedAppearanceToken = appearance; _selectedResourceToken = resources;
        _mediator.Publish(new Snowcloak.Services.Mediator.CommonSyncProviderSelectionChangedMessage(requiredChanged));
    }

    public async Task SelectProvider(string domain, string prefix)
    {
        await WaitForGateAsync().ConfigureAwait(false);
        try
        {
            foreach (var lease in _leases.Values.Where(l => l.Domain == domain || domain == "gpose" && l.Domain.StartsWith("gpose-", StringComparison.Ordinal)).ToArray()) await Release(lease).ConfigureAwait(false);
            _config.Update(config => { SetProvider(config, domain, prefix); });
            _selectedAppearanceToken = _coordinator.Find(AppearanceProvider, "appearance")?.Token;
            _selectedResourceToken = _coordinator.Find(ResourceProvider, "resources")?.Token;
            _optionalTokens = OptionalTokens();
            _mediator.Publish(new Snowcloak.Services.Mediator.CommonSyncProviderSelectionChangedMessage(domain is "appearance" or "resources"));
        }
        catch (Exception error) { _logger.LogError(error, "Provider selection failed"); }
        finally { _gate.Release(); }
    }
    public Task<(ushort Index, ulong Generation, nint Address)> CaptureActorIdentity(IGameObjectHandle handle)
        => _framework.RunOnFrameworkThread(() => { var actor = Actor(handle); return (actor.Index, actor.Generation, handle.Address); });

    public Task ValidateCapturedActor(IGameObjectHandle handle, (ushort Index, ulong Generation, nint Address) identity)
        => _framework.RunOnFrameworkThread(() =>
        {
            if (handle.Address != identity.Address || !_coordinator.IsCurrent(identity.Index, identity.Generation, identity.Address))
                throw new InvalidOperationException("Capture actor changed.");
        });

    public async Task<byte[]> CaptureAppearance(IGameObjectHandle handle, ObjectKind kind)
    {
        if (AppearanceProvider.Length == 0)
        {
            var identity = await _framework.RunOnFrameworkThread(() => Actor(handle)).ConfigureAwait(false);
            var state = await _appearanceSource.CaptureCommonSyncAsync(handle, kind, identity.Generation, Epoch("appearance")).ConfigureAwait(false);
            await _framework.RunOnFrameworkThread(() => { if (!_coordinator.IsCurrent(identity.Index, identity.Generation, handle.Address)) throw new InvalidOperationException("Appearance capture actor changed."); }).ConfigureAwait(false);
            return state;
        }
        var capture = await _framework.RunOnFrameworkThread(() =>
        {
            var provider = Selected("appearance"); var (index, generation) = Actor(handle);
            var address = handle.Address;
            var result = _coordinator.Capture(provider, index, generation);
            if (result.Outcome != CaptureOutcome.Complete || result.Document is not { } document) throw new InvalidOperationException("Appearance capture is unavailable.");
            return (provider.Token, Identity: (index, generation, address), Document: document);
        }).ConfigureAwait(false);
        var encoded = await Task.Run(() =>
        {
            if (_nativeAppearanceCaptures.TryGetValue(kind, out var previous) && previous.Provider == capture.Token
                && previous.Generation == capture.Identity.generation && previous.Address == capture.Identity.address
                && previous.Source.AsSpan().SequenceEqual(capture.Document.AsSpan()))
                return previous.Document;
            var decoded = CanonicalCodec.DecodeDocument(capture.Document.AsMemory());
            if (decoded.Actors.Length != 1) throw new InvalidDataException("Appearance capture requires one actor.");
            var bytes = new AppearanceState(decoded.Actors[0] with { Role = (uint)kind }).Encode();
            _nativeAppearanceCaptures[kind] = new(capture.Token, capture.Identity.generation, capture.Identity.address, capture.Document, bytes);
            return bytes;
        }).ConfigureAwait(false);
        await ValidateCapturedActor(handle, capture.Identity).ConfigureAwait(false);
        if (_coordinator.Find(AppearanceProvider, "appearance")?.Token != capture.Token)
            throw new InvalidOperationException("Appearance provider changed during capture.");
        return encoded;
    }

    public async Task<byte[]> CaptureMetadata(IGameObjectHandle handle, ObjectKind kind, CancellationToken token)
    {
        var source = await _resourceSource.CaptureMetadataAsync(handle).ConfigureAwait(false);
        if (_legacyMetadataCaptures.TryGetValue(kind, out var previous) && string.Equals(source, previous.Source, StringComparison.Ordinal))
            return previous.Document;
        var bytes = await Task.Run(() => CanonicalCodec.EncodeBody(ResourceSourceCodec.Decode(source)), token).ConfigureAwait(false);
        _legacyMetadataCaptures[kind] = (source, bytes);
        return bytes;
    }

    public Task<LocalResourceCapture> CaptureResources(IGameObjectHandle handle) => _framework.RunOnFrameworkThread(() =>
    {
        var provider = Selected("resources"); var (index, generation) = Actor(handle);
        var result = _coordinator.CaptureResources(provider, index, generation);
        if (result.Outcome == CaptureOutcome.Unavailable && result.Issues.Any(issue => issue.Code == IssueCode.Busy))
            throw new Snowcloak.PlayerData.Services.SnapshotCaptureDeferredException("Resource provider is still preparing the collection.");
        if (result.Outcome != CaptureOutcome.Complete || result.MetadataBody is null) throw new InvalidOperationException("Resource capture is unavailable.");
        return result;
    });

    internal async Task<string[]> GetInstalledResourcePathsAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var paths = await _framework.RunOnFrameworkThread(() => _coordinator.Find(ResourceProvider, "resources") is { } provider
                ? _coordinator.GetInstalledResourcePaths(provider) : []).ConfigureAwait(false);
            if (paths != null) return paths;
            await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
        }
    }

    public async Task ApplyLocalAsync(ILogger logger, string owner, IGameObjectHandle target, Dictionary<string, string> paths, string? metadata, string? appearance,
        Guid applicationId, CancellationToken token, byte[]? savedAppearance, MetadataBody? savedMetadata)
    {
        var (resource, resolvedFiles) = await Task.Run(() =>
        {
            var bindings = ImmutableArray.CreateBuilder<ResourceBinding>();
            var hashes = new Dictionary<string, ContentHash>(StringComparer.OrdinalIgnoreCase);
            foreach (var (gamePath, path) in paths)
            {
                token.ThrowIfCancellationRequested();
                ResourceTarget value;
                if (Path.IsPathFullyQualified(path))
                {
                    if (!hashes.TryGetValue(path, out var hash))
                    {
                        using var stream = File.OpenRead(path);
                        using var hasher = Blake3.Hasher.New(); var buffer = new byte[81920]; int read;
                        while ((read = stream.Read(buffer)) != 0) { token.ThrowIfCancellationRequested(); hasher.Update(buffer.AsSpan(0, read)); }
                        hash = new ContentHash(hasher.Finalize().AsSpan()); hashes.Add(path, hash);
                    }
                    value = new ContentTarget(hash);
                }
                else value = new SwapTarget(path);
                bindings.Add(new(gamePath, value));
            }
            var encoded = new ResourceState(new(0, [new(new ResourcesBody(bindings.ToImmutable())), new(savedMetadata ?? ResourceSourceCodec.Decode(metadata ?? string.Empty))])).Encode();
            var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (path, hash) in hashes) resolved.TryAdd(hash.ToString(), path);
            return (encoded, resolved);
        }, token).ConfigureAwait(false);
        var state = savedAppearance; var legacy = false;
        if (!string.IsNullOrEmpty(appearance))
        {
            try { state = await Task.Run(() => AppearanceSourceCodec.Decode(appearance, ObjectKind.Player).Encode(), token).ConfigureAwait(false); }
            catch (NotSupportedException) when (AppearanceProvider.Length == 0) { legacy = true; }
        }
        await ApplyResourceAsync(logger, owner, target, ObjectKind.Player, resource, resolvedFiles, true, true, applicationId, token).ConfigureAwait(false);
        void LogLocalRedraw() => _mediator.Publish(new EventMessage(Event.Redraw((target as GameObjectHandler)?.Name,
            null, nameof(CommonSyncDomains), ObjectKind.Player, "applying saved appearance")));
        var redrawAfterAppearance = UsesPenumbraAndGlamourer;
        if (!redrawAfterAppearance) await RedrawAsync(logger, owner, target, ObjectKind.Player, applicationId, LogLocalRedraw, token, replayAppearance: false).ConfigureAwait(false);
        if (legacy) await ApplyLegacyAppearance(logger, owner, target, ObjectKind.Player, appearance!, applicationId, token).ConfigureAwait(false);
        else await ApplyAppearanceAsync(logger, owner, target, ObjectKind.Player, state, applicationId, token).ConfigureAwait(false);
        if (redrawAfterAppearance) await RedrawAsync(logger, owner, target, ObjectKind.Player, applicationId, LogLocalRedraw, token, replayAppearance: false).ConfigureAwait(false);
    }

    public async Task ApplyResourceAsync(ILogger logger, string owner, IGameObjectHandle target, ObjectKind kind, byte[]? document, Dictionary<string, string> paths, bool updateFiles, bool updateMetadata, Guid applicationId, CancellationToken token)
    {
        await WaitForGateAsync(token).ConfigureAwait(false);
        try
        {
            if (document == null) { await ReleaseDomain(owner, kind, "resources").ConfigureAwait(false); return; }
            var lease = await Acquire(owner, kind, "resources", target).ConfigureAwait(false);
            var initialize = lease.Provider == null && lease.Collection == Guid.Empty;
            if (lease.Provider == null && !initialize && !updateFiles && !updateMetadata) return;
            try
            {
                var (prepared, files, replacements, metadata) = await Task.Run(() =>
                    PrepareResources(document, kind, paths, lease, initialize || updateFiles, initialize || updateMetadata,
                        logger, applicationId, token), token).ConfigureAwait(false);
                if (lease.Provider is { } provider)
                {
                    var bindRequest = await Request(lease, target, token).ConfigureAwait(false);
                    await _coordinator.Call(provider, lease.Id, bindRequest, () => _coordinator.Bind(provider, lease.Index, lease.Generation, lease.Id, new(bindRequest, prepared.Document, bindRequest, files)), token).ConfigureAwait(false);
                    var request = await Request(lease, target, token).ConfigureAwait(false);
                    await _coordinator.Call(provider, lease.Id, request, () => _coordinator.Apply(provider, lease.Index, lease.Generation, lease.Id, new(request, prepared.Document)), token).ConfigureAwait(false);
                }
                else
                {
                    if (lease.Collection == Guid.Empty)
                    {
                        lease.Collection = await _resource.CreateTemporaryCollectionAsync(logger, owner + ":" + kind).ConfigureAwait(false);
                        if (lease.Collection == Guid.Empty) throw new InvalidOperationException("Resource assignment was rejected.");
                        await EnsureCurrent(lease, target, token).ConfigureAwait(false);
                        await _resourceSource.AssignCommonSyncAsync(lease.Collection, lease.Index, () => IsCurrent(lease, target)).ConfigureAwait(false);
                    }
                    if (replacements != null)
                    {
                        await EnsureCurrent(lease, target, token).ConfigureAwait(false);
                        await _resource.SetTemporaryModsAsync(logger, applicationId, lease.Collection, replacements).ConfigureAwait(false);
                    }
                    if (metadata != null)
                    {
                        await EnsureCurrent(lease, target, token).ConfigureAwait(false);
                        await _resource.SetManipulationDataAsync(logger, applicationId, lease.Collection, metadata).ConfigureAwait(false);
                        lease.AppliedMetadata = prepared.State.Metadata;
                    }
                }
            }
            catch
            {
                await ReleaseAfterFailure(lease).ConfigureAwait(false); throw;
            }
        }
        finally { _gate.Release(); }
    }
    private (PreparedResource Prepared, ImmutableArray<ResolvedFile> Files, Dictionary<string, string>? Replacements, string? Metadata)
        PrepareResources(byte[] document, ObjectKind kind, Dictionary<string, string> paths, Lease lease, bool updateFiles,
            bool updateMetadata, ILogger logger, Guid applicationId, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        var opened = 0;
        long openTicks = 0;
        using var frames = new FrameworkFrameWindow(_framework);
        try
        {
            var prepared = _preparedResources.GetValue(document, bytes =>
            {
                var state = ResourceState.Decode(bytes, kind);
                var hashes = state.Files.Bindings.Select(binding => binding.Target).OfType<ContentTarget>()
                    .Select(target => target.Hash).Distinct().ToImmutableArray();
                return new(kind, state, hashes, bytes.ToImmutableArray(), new(() => ResourceSourceCodec.Encode(state.Metadata)));
            });
            if (prepared.Kind != kind) throw new InvalidDataException("Resource actor role does not match.");
            var native = lease.Provider != null;
            var files = ImmutableArray.CreateBuilder<ResolvedFile>();
            if (native || updateFiles)
            {
                foreach (var hash in prepared.Hashes)
                {
                    token.ThrowIfCancellationRequested();
                    if (!paths.TryGetValue(hash.ToString(), out var path))
                        throw new FileNotFoundException("A required resource was not resolved.");
                    if (native) files.Add(new(hash, path));
                    var fullPath = Path.GetFullPath(path);
                    if (lease.Pins.ContainsKey(fullPath)) continue;
                    var opening = Stopwatch.GetTimestamp();
                    try { lease.Pins.Add(fullPath, File.OpenRead(fullPath)); }
                    finally { openTicks += Stopwatch.GetTimestamp() - opening; }
                    opened++;
                }
            }
            var replacements = !native && updateFiles ? prepared.State.Files.Bindings.ToDictionary(b => b.GamePath,
                b => b.Target is SwapTarget swap ? swap.GamePath : paths[((ContentTarget)b.Target).Hash.ToString()], StringComparer.Ordinal) : null;
            var sendMetadata = !native && updateMetadata && (kind == ObjectKind.Player || lease.AppliedMetadata == null
                || !lease.AppliedMetadata.Edits.SequenceEqual(prepared.State.Metadata.Edits));
            return (prepared, files.ToImmutable(), replacements, sendMetadata ? prepared.LegacyMetadata.Value : null);
        }
        finally
        {
            var gapMs = frames.LongestGap.TotalMilliseconds;
            var openMs = Stopwatch.GetElapsedTime(0, openTicks).TotalMilliseconds;
            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            logger.Log(elapsedMs >= 50 ? LogLevel.Warning : LogLevel.Debug,
                "Resource preparation {ApplicationId} {Kind}: {ElapsedMs:F2}ms worker time, {Opened} new file opens in {OpenMs:F2}ms, longest framework update gap during preparation {GapMs:F2}ms",
                applicationId, kind, elapsedMs, opened, openMs, gapMs);
        }
    }

    public async Task ApplyAppearanceAsync(ILogger logger, string owner, IGameObjectHandle target, ObjectKind kind, byte[]? document, Guid applicationId, CancellationToken token)
    {
        await WaitForGateAsync(token).ConfigureAwait(false);
        try
        {
            if (document == null) { await ReleaseDomain(owner, kind, "appearance").ConfigureAwait(false); return; }
            var prepared = await Task.Run(() => _preparedAppearances.GetValue(document, bytes =>
            {
                var state = AppearanceState.Decode(bytes, kind);
                return new(kind, bytes.ToImmutableArray(), new(() =>
                    JObject.Parse(System.Text.Encoding.UTF8.GetString(AppearanceSourceCodec.EncodeJson(state)))));
            }), token).ConfigureAwait(false);
            if (prepared.Kind != kind) throw new InvalidDataException("Appearance actor role does not match.");
            var lease = await Acquire(owner, kind, "appearance", target).ConfigureAwait(false);
            if (lease.Provider is { } provider)
            {
                var request = await Request(lease, target, token).ConfigureAwait(false);
                await _coordinator.Call(provider, lease.Id, request, () => _coordinator.Apply(provider, lease.Index, lease.Generation, lease.Id, new(request, prepared.Document)), token).ConfigureAwait(false);
            }
            else
            {
                var source = await Task.Run(() => prepared.Legacy.Value, token).ConfigureAwait(false);
                await EnsureCurrent(lease, target, token).ConfigureAwait(false);
                await _appearanceSource.ApplyCommonSyncAsync(logger, target, source, applicationId, token, () => IsCurrent(lease, target)).ConfigureAwait(false);
            }
            lease.Appearance = document; lease.LegacyAppearance = null;
        }
        catch { await ReleaseDomainAfterFailure(owner, kind, "appearance").ConfigureAwait(false); throw; }
        finally { _gate.Release(); }
    }
    private async Task ApplyLegacyAppearance(ILogger logger, string owner, IGameObjectHandle target, ObjectKind kind, string source, Guid applicationId, CancellationToken token)
    {
        await WaitForGateAsync(token).ConfigureAwait(false);
        try
        {
            var lease = await Acquire(owner, kind, "appearance", target).ConfigureAwait(false);
            await EnsureCurrent(lease, target, token).ConfigureAwait(false);
            await _appearanceSource.ApplyLegacyCommonSyncAsync(logger, target, source, applicationId, token, () => IsCurrent(lease, target)).ConfigureAwait(false);
            lease.LegacyAppearance = source;
        }
        catch { await ReleaseDomainAfterFailure(owner, kind, "appearance").ConfigureAwait(false); throw; }
        finally { _gate.Release(); }
    }

    public async Task<string?> RedrawAsync(ILogger logger, string owner, IGameObjectHandle target, ObjectKind kind, Guid applicationId, Action? onRedraw, CancellationToken token, bool replayAppearance = true)
    {
        byte[]? replay = null; string? legacyReplay = null;
        await WaitForGateAsync(token).ConfigureAwait(false);
        try
        {
            if (_leases.TryGetValue((owner, kind, "resources"), out var lease))
            {
                if (lease.Provider is { } provider)
                {
                    var request = await Request(lease, target, token).ConfigureAwait(false);
                    await _coordinator.Call(provider, lease.Id, request, () =>
                    {
                        Interlocked.Exchange(ref onRedraw, null)?.Invoke();
                        return _coordinator.Redraw(provider, lease.Index, lease.Generation, lease.Id, request);
                    }, token).ConfigureAwait(false);
                }
                else await _resourceSource.RedrawCommonSyncAsync(logger, target, applicationId, onRedraw, token, () => IsCurrent(lease, target)).ConfigureAwait(false);
            }
            if (replayAppearance && _leases.TryGetValue((owner, kind, "appearance"), out var appearance)) { replay = appearance.Appearance; legacyReplay = appearance.LegacyAppearance; }
        }
        finally { _gate.Release(); }
        if (legacyReplay != null) await ApplyLegacyAppearance(logger, owner, target, kind, legacyReplay, applicationId, token).ConfigureAwait(false);
        else if (replay != null)
        {
            try { await ApplyAppearanceAsync(logger, owner, target, kind, replay, applicationId, token).ConfigureAwait(false); }
            catch (CommonSyncUnsupportedException error) { return error.Message; }
        }
        return null;
    }
    public async Task ReleaseAsync(string owner)
    {
        await WaitForGateAsync().ConfigureAwait(false);
        (Lease Lease, Task<bool> Completion)[] releases;
        try
        {
            releases = _leases.Values.Where(l => l.Owner == owner).OrderBy(l => l.Domain)
                .Select(lease => (lease, BeginRelease(lease))).ToArray();
        }
        finally { _gate.Release(); }
        if (releases.Length == 0) return;
        var failures = new List<Exception>();
        foreach (var release in releases)
            try { await release.Completion.ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
        await WaitForGateAsync().ConfigureAwait(false);
        try
        {
            foreach (var release in releases.Where(r => r.Completion.IsCompletedSuccessfully)) FinishRelease(release.Lease, release.Completion.Result);
        }
        finally { _gate.Release(); }
        if (failures.Count != 0) throw new AggregateException("Domain cleanup is incomplete.", failures);
    }
    private async Task<Lease> Acquire(string owner, ObjectKind kind, string domain, IGameObjectHandle target, long? ktisisEpoch = null)
    {
        var identity = await _framework.RunOnFrameworkThread(() => Actor(target)).ConfigureAwait(false);
        var key = (owner, kind, domain);
        if (_leases.TryGetValue(key, out var previous))
        {
            var previousPrefix = ProviderPrefix(domain);
            var registrationCurrent = previous.Provider == null ? previousPrefix.Length == 0 && previous.Epoch == Epoch(domain)
                : _coordinator.Find(previousPrefix, domain)?.Token == previous.Provider.Token;
            if (!previous.Releasing && registrationCurrent && previous.KtisisEpoch == ktisisEpoch && previous.Generation == identity.Generation && previous.Index == identity.Index && previous.Address == target.Address) return previous;
            await Release(previous).ConfigureAwait(false);
        }
        if (_leases.Values.Any(l => l.Domain == domain && l.Index == identity.Index && l.Generation == identity.Generation)) throw new InvalidOperationException("Actor domain is owned by another synchronisation lease.");
        var prefix = ProviderPrefix(domain);
        var provider = prefix.Length == 0 ? null : await _framework.RunOnFrameworkThread(() => Selected(domain)).ConfigureAwait(false);
        var lease = new Lease { Owner = owner, Kind = kind, Domain = domain, Index = identity.Index, Generation = identity.Generation, Address = target.Address, Id = Guid.NewGuid().ToString("N"), Provider = provider, Epoch = Epoch(domain), KtisisEpoch = ktisisEpoch };
        _leases.Add(key, lease); return lease;
    }
    private Task ReleaseDomain(string owner, ObjectKind kind, string domain) => _leases.TryGetValue((owner, kind, domain), out var lease) ? Release(lease) : Task.CompletedTask;
    private Task ReleaseDomainAfterFailure(string owner, ObjectKind kind, string domain)
        => _leases.TryGetValue((owner, kind, domain), out var lease) ? ReleaseAfterFailure(lease) : Task.CompletedTask;
    private async Task ReleaseAfterFailure(Lease lease)
    {
        try { await Release(lease).ConfigureAwait(false); }
        catch (Exception error) { _logger.LogWarning(error, "Domain cleanup after failed application remains pending for {Domain}", lease.Domain); }
    }
    private Task<bool> CanRelease(Lease lease) => _framework.RunOnFrameworkThread(() => lease.Provider is { } provider
        ? _coordinator.Providers.Any(p => p.Token == provider.Token)
        : lease.Domain switch
        {
            "resources" => lease.Epoch == Epoch(lease.Domain) && _resource.APIAvailable,
            "appearance" => lease.Epoch == Epoch(lease.Domain) && _appearance.APIAvailable,
            _ => true,
        });
    private void Retire(Lease lease)
    {
        _retiredPins.AddRange(lease.Pins.Values); lease.Pins.Clear();
        _leases.Remove((lease.Owner, lease.Kind, lease.Domain));
        _logger.LogWarning("Retired an unavailable {Domain} registration; file pins held until shutdown", lease.Domain);
    }
    private async Task Release(Lease lease)
    {
        var released = await BeginRelease(lease).ConfigureAwait(false);
        FinishRelease(lease, released);
    }
    private Task<bool> BeginRelease(Lease lease)
    {
        lease.Releasing = true;
        if (lease.ReleaseTask == null || lease.ReleaseTask.IsFaulted || lease.ReleaseTask.IsCanceled)
            lease.ReleaseTask = ReleaseProvider(lease);
        return lease.ReleaseTask;
    }
    private void FinishRelease(Lease lease, bool released)
    {
        var key = (lease.Owner, lease.Kind, lease.Domain);
        if (!_leases.TryGetValue(key, out var current) || !ReferenceEquals(current, lease)) return;
        if (!released) { Retire(lease); return; }
        _leases.Remove(key); foreach (var pin in lease.Pins.Values) pin.Dispose(); lease.Pins.Clear();
    }
    private async Task<bool> ReleaseProvider(Lease lease)
    {
        if (!await CanRelease(lease).ConfigureAwait(false)) return false;
        try
        {
            if (lease.Provider is { } provider)
                await _coordinator.Call(provider, lease.Id, lease.Request, () => _coordinator.Release(provider, lease.Id), CancellationToken.None, release: true).ConfigureAwait(false);
            else if (lease.Domain == "resources" && lease.Collection != Guid.Empty)
            {
                if (!lease.CollectionRemoved)
                {
                    await _resource.RemoveTemporaryCollectionAsync(_logger, Guid.NewGuid(), lease.Collection).ConfigureAwait(false);
                    lease.CollectionRemoved = true;
                }
                using var handler = await _handlers.Create(lease.Kind, () => _coordinator.IsCurrent(lease.Index, lease.Generation, lease.Address) ? lease.Address : nint.Zero, false).ConfigureAwait(false);
                if (handler.Address != nint.Zero)
                    await _resource.RedrawAsync(_logger, handler, Guid.NewGuid(),
                        () => _mediator.Publish(new EventMessage(Event.Redraw(handler.Name, null, nameof(CommonSyncDomains),
                            lease.Kind, "removing synced mods"))), CancellationToken.None).ConfigureAwait(false);
            }
            else if (lease.Domain == "appearance")
            {
                var current = await _framework.RunOnFrameworkThread(() => _coordinator.IsCurrent(lease.Index, lease.Generation, lease.Address)).ConfigureAwait(false);
                if (current) await _appearanceSource.ReleaseCommonSyncAsync(lease.Index, lease.Address).ConfigureAwait(false);
            }
            else if (lease.Domain != "resources") await ReleaseOptional(lease).ConfigureAwait(false);
        }
        catch
        {
            if (await CanRelease(lease).ConfigureAwait(false)) throw;
            return false;
        }
        return true;
    }
    private bool IsCurrent(Lease lease, IGameObjectHandle target)
        => !lease.Releasing && target.Address == lease.Address && (lease.Provider != null || lease.Epoch == Epoch(lease.Domain))
            && _coordinator.IsCurrent(lease.Index, lease.Generation, lease.Address);

    private Task EnsureCurrent(Lease lease, IGameObjectHandle target, CancellationToken token) => _framework.RunOnFrameworkThread(() =>
    {
        token.ThrowIfCancellationRequested();
        if (!IsCurrent(lease, target)) throw new InvalidOperationException("Actor generation changed.");
    });
    private async Task<ulong> Request(Lease lease, IGameObjectHandle target, CancellationToken token)
    {
        await EnsureCurrent(lease, target, token).ConfigureAwait(false);
        return lease.Request = await _framework.RunOnFrameworkThread(_coordinator.NextRequest).ConfigureAwait(false);
    }
    private (ushort Index, ulong Generation) Actor(IGameObjectHandle handle)
    {
        if (handle.ObjectIndex is not { } index) throw new InvalidOperationException("Actor is unavailable.");
        var generation = _coordinator.ActorGeneration(index);
        if (generation == 0 || !_coordinator.IsCurrent(index, generation, handle.Address)) throw new InvalidOperationException("Actor is unavailable.");
        return (index, generation);
    }
    private CommonSyncCoordinator.Provider Selected(string domain) => _coordinator.Find(ProviderPrefix(domain), domain) ?? throw new InvalidOperationException("Selected domain provider is unavailable.");

    private async Task WaitForGateAsync(CancellationToken token = default, [CallerMemberName] string operation = "")
    {
        var started = Stopwatch.GetTimestamp();
        try { await _gate.WaitAsync(token).ConfigureAwait(false); }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (elapsed >= 1000)
                _logger.LogWarning("Slow CommonSync gate wait for {Operation}: {WaitMs:F0} ms", operation, elapsed);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _coordinator.ProvidersChanged -= ProvidersChanged;
        await WaitForGateAsync().ConfigureAwait(false);
        try
        {
            foreach (var lease in _leases.Values.OrderBy(l => l.Domain).ToArray())
                try { await Release(lease).ConfigureAwait(false); }
                catch (Exception error) { _logger.LogError(error, "Domain release could not be observed during unload"); }
        }
        finally { foreach (var pin in _retiredPins) pin.Dispose(); _retiredPins.Clear(); _gate.Release(); }
    }
}
