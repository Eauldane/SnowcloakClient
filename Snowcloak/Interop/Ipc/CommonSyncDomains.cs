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
        public long Epoch { get; init; }
        public long? KtisisEpoch { get; init; }
        public ulong Request { get; set; }
        public bool Releasing { get; set; }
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

    public CommonSyncDomains(CommonSyncCoordinator coordinator, SnowcloakConfigService config, IPenumbraIpc resource, IGlamourerIpc appearance, IFramework framework, ILogger<CommonSyncDomains> logger, IpcCallerGlamourer appearanceSource, Snowcloak.Services.Mediator.SnowMediator mediator, IpcCallerPenumbra resourceSource, Snowcloak.PlayerData.Factories.GameObjectHandlerFactory handlers, OptionalLegacyAdapter optional, IpcCallerBrio gpose, Snowcloak.Services.DalamudUtilService game, IpcCallerKtisis ktisis)
    { _coordinator = coordinator; _config = config; _resource = resource; _appearance = appearance; _framework = framework; _logger = logger; _appearanceSource = appearanceSource; _mediator = mediator; _resourceSource = resourceSource; _handlers = handlers; _optional = optional; _gpose = gpose; _game = game;
        _ktisis = ktisis;
        coordinator.SelectedDomains = token => coordinator.Providers.Where(p => p.Token == token)
            .SelectMany(p => p.Manifest.Domains.Where(d => ProviderPrefix(d.Id) == p.Manifest.IpcPrefix).Select(d => d.Id)).ToArray();
        _selectedAppearanceToken = coordinator.Find(AppearanceProvider, "appearance")?.Token;
        _selectedResourceToken = coordinator.Find(ResourceProvider, "resources")?.Token;
        coordinator.ProvidersChanged += ProvidersChanged;
    }

    private void ProvidersChanged()
    {
        var appearance = _coordinator.Find(AppearanceProvider, "appearance")?.Token;
        var resources = _coordinator.Find(ResourceProvider, "resources")?.Token;
        var optional = OptionalTokens();
        if (appearance == _selectedAppearanceToken && resources == _selectedResourceToken && optional == _optionalTokens) return;
        _optionalTokens = optional;
        _selectedAppearanceToken = appearance; _selectedResourceToken = resources;
        _mediator.Publish(new Snowcloak.Services.Mediator.CommonSyncProviderSelectionChangedMessage());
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
            _mediator.Publish(new Snowcloak.Services.Mediator.CommonSyncProviderSelectionChangedMessage());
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
        var resource = await Task.Run(() =>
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
            return new ResourceState(new(0, [new(new ResourcesBody(bindings.ToImmutable())), new(savedMetadata ?? ResourceSourceCodec.Decode(metadata ?? string.Empty))])).Encode();
        }, token).ConfigureAwait(false);
        var state = savedAppearance; var legacy = false;
        if (!string.IsNullOrEmpty(appearance))
        {
            try { state = await Task.Run(() => AppearanceSourceCodec.Decode(appearance, ObjectKind.Player).Encode(), token).ConfigureAwait(false); }
            catch (NotSupportedException) when (AppearanceProvider.Length == 0) { legacy = true; }
        }
        var resolvedFiles = ResourceState.Decode(resource, ObjectKind.Player).Files.Bindings.Where(b => b.Target is ContentTarget)
            .GroupBy(b => ((ContentTarget)b.Target).Hash).ToDictionary(group => group.Key.ToString(), group => paths[group.First().GamePath], StringComparer.Ordinal);
        await ApplyResourceAsync(logger, owner, target, ObjectKind.Player, resource, resolvedFiles, applicationId, token).ConfigureAwait(false);
        var redrawAfterAppearance = UsesPenumbraAndGlamourer;
        if (!redrawAfterAppearance) await RedrawAsync(logger, owner, target, ObjectKind.Player, applicationId, token, replayAppearance: false).ConfigureAwait(false);
        if (legacy) await ApplyLegacyAppearance(logger, owner, target, ObjectKind.Player, appearance!, applicationId, token).ConfigureAwait(false);
        else await ApplyAppearanceAsync(logger, owner, target, ObjectKind.Player, state, applicationId, token).ConfigureAwait(false);
        if (redrawAfterAppearance) await RedrawAsync(logger, owner, target, ObjectKind.Player, applicationId, token, replayAppearance: false).ConfigureAwait(false);
    }

    public async Task ApplyResourceAsync(ILogger logger, string owner, IGameObjectHandle target, ObjectKind kind, byte[]? document, Dictionary<string, string> paths, Guid applicationId, CancellationToken token)
    {
        await WaitForGateAsync(token).ConfigureAwait(false);
        try
        {
            if (document == null) { await ReleaseDomain(owner, kind, "resources").ConfigureAwait(false); return; }
            var prepared = _preparedResources.GetValue(document, bytes =>
            {
                var state = ResourceState.Decode(bytes, kind);
                var hashes = state.Files.Bindings.Select(binding => binding.Target).OfType<ContentTarget>()
                    .Select(target => target.Hash).Distinct().ToImmutableArray();
                return new(kind, state, hashes, bytes.ToImmutableArray(), new(() => ResourceSourceCodec.Encode(state.Metadata)));
            });
            if (prepared.Kind != kind) throw new InvalidDataException("Resource actor role does not match.");
            var state = prepared.State;
            var lease = await Acquire(owner, kind, "resources", target).ConfigureAwait(false);
            var files = prepared.Hashes.Select(hash => new ResolvedFile(hash, paths.TryGetValue(hash.ToString(), out var path)
                ? path : throw new FileNotFoundException("A required resource was not resolved."))).ToImmutableArray();
            try
            {
                foreach (var file in files)
                {
                    var path = Path.GetFullPath(file.AbsoluteLocalPath);
                    if (!lease.Pins.ContainsKey(path)) lease.Pins.Add(path, File.OpenRead(path));
                }
                if (lease.Provider is { } provider)
                {
                    var bindRequest = await Request(lease, target, token).ConfigureAwait(false);
                    await _coordinator.Call(provider, lease.Id, bindRequest, () => _coordinator.Bind(provider, lease.Index, lease.Generation, lease.Id, new(bindRequest, prepared.Document, bindRequest, files)), token).ConfigureAwait(false);
                    var request = await Request(lease, target, token).ConfigureAwait(false);
                    await _coordinator.Call(provider, lease.Id, request, () => _coordinator.Apply(provider, lease.Index, lease.Generation, lease.Id, new(request, prepared.Document)), token).ConfigureAwait(false);
                }
                else
                {
                    var metadata = await Task.Run(() => prepared.LegacyMetadata.Value, token).ConfigureAwait(false);
                    if (lease.Collection == Guid.Empty)
                    {
                        lease.Collection = await _resource.CreateTemporaryCollectionAsync(logger, owner + ":" + kind).ConfigureAwait(false);
                        if (lease.Collection == Guid.Empty) throw new InvalidOperationException("Resource assignment was rejected.");
                        await EnsureCurrent(lease, target, token).ConfigureAwait(false);
                        await _resourceSource.AssignCommonSyncAsync(lease.Collection, lease.Index, () => IsCurrent(lease, target)).ConfigureAwait(false);
                    }
                    var replacements = state.Files.Bindings.ToDictionary(b => b.GamePath, b => b.Target is SwapTarget swap ? swap.GamePath : paths[((ContentTarget)b.Target).Hash.ToString()], StringComparer.Ordinal);
                    await EnsureCurrent(lease, target, token).ConfigureAwait(false);
                    await _resource.SetTemporaryModsAsync(logger, applicationId, lease.Collection, replacements).ConfigureAwait(false);
                    await EnsureCurrent(lease, target, token).ConfigureAwait(false);
                    await _resource.SetManipulationDataAsync(logger, applicationId, lease.Collection, metadata).ConfigureAwait(false);
                }
            }
            catch
            {
                await Release(lease).ConfigureAwait(false); throw;
            }
        }
        finally { _gate.Release(); }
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
        catch { await ReleaseDomain(owner, kind, "appearance").ConfigureAwait(false); throw; }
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
        catch { await ReleaseDomain(owner, kind, "appearance").ConfigureAwait(false); throw; }
        finally { _gate.Release(); }
    }

    public async Task<string?> RedrawAsync(ILogger logger, string owner, IGameObjectHandle target, ObjectKind kind, Guid applicationId, CancellationToken token, bool replayAppearance = true)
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
                    await _coordinator.Call(provider, lease.Id, request, () => _coordinator.Redraw(provider, lease.Index, lease.Generation, lease.Id, request), token).ConfigureAwait(false);
                }
                else await _resourceSource.RedrawCommonSyncAsync(logger, target, applicationId, token, () => IsCurrent(lease, target)).ConfigureAwait(false);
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
        try
        {
            var failures = new List<Exception>();
            foreach (var lease in _leases.Values.Where(l => l.Owner == owner).OrderBy(l => l.Domain).ToArray())
                try { await Release(lease).ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            if (failures.Count != 0) throw new AggregateException("Domain cleanup is incomplete.", failures);
        }
        finally { _gate.Release(); }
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
            if (previous.Provider != null && !_coordinator.Providers.Any(p => p.Token == previous.Provider.Token))
            {
                _retiredPins.AddRange(previous.Pins.Values); previous.Pins.Clear(); _leases.Remove(key);
                _logger.LogWarning("Retired an unavailable domain registration; file pins remain held until shutdown");
            }
            else await Release(previous).ConfigureAwait(false);
        }
        if (_leases.Values.Any(l => l.Domain == domain && l.Index == identity.Index && l.Generation == identity.Generation)) throw new InvalidOperationException("Actor domain is owned by another synchronisation lease.");
        var prefix = ProviderPrefix(domain);
        var provider = prefix.Length == 0 ? null : await _framework.RunOnFrameworkThread(() => Selected(domain)).ConfigureAwait(false);
        var lease = new Lease { Owner = owner, Kind = kind, Domain = domain, Index = identity.Index, Generation = identity.Generation, Address = target.Address, Id = Guid.NewGuid().ToString("N"), Provider = provider, Epoch = Epoch(domain), KtisisEpoch = ktisisEpoch };
        _leases.Add(key, lease); return lease;
    }
    private Task ReleaseDomain(string owner, ObjectKind kind, string domain) => _leases.TryGetValue((owner, kind, domain), out var lease) ? Release(lease) : Task.CompletedTask;
    private async Task Release(Lease lease)
    {
        lease.Releasing = true;
        if (lease.Provider is { } provider)
            await _coordinator.Call(provider, lease.Id, lease.Request, () => _coordinator.Release(provider, lease.Id), CancellationToken.None, release: true).ConfigureAwait(false);
        else if (lease.Domain == "resources" && lease.Collection != Guid.Empty)
        {
            await _resource.RemoveTemporaryCollectionAsync(_logger, Guid.NewGuid(), lease.Collection).ConfigureAwait(false);
            using var handler = await _handlers.Create(lease.Kind, () => _coordinator.IsCurrent(lease.Index, lease.Generation, lease.Address) ? lease.Address : nint.Zero, false).ConfigureAwait(false);
            if (handler.Address != nint.Zero) await _resource.RedrawAsync(_logger, handler, Guid.NewGuid(), CancellationToken.None).ConfigureAwait(false);
        }
        else if (lease.Domain == "appearance")
        {
            var current = await _framework.RunOnFrameworkThread(() => _coordinator.IsCurrent(lease.Index, lease.Generation, lease.Address)).ConfigureAwait(false);
            if (current) await _appearanceSource.ReleaseCommonSyncAsync(lease.Index, lease.Address).ConfigureAwait(false);
        }
        else if (lease.Domain != "resources") await ReleaseOptional(lease).ConfigureAwait(false);
        _leases.Remove((lease.Owner, lease.Kind, lease.Domain)); foreach (var pin in lease.Pins.Values) pin.Dispose(); lease.Pins.Clear();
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
        finally { foreach (var pin in _retiredPins) pin.Dispose(); _retiredPins.Clear(); _gate.Release(); _gate.Dispose(); }
    }
}
