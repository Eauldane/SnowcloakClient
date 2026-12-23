using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CommonSync.Contracts;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using Snowcloak.Services.Mediator;

namespace Snowcloak.Interop.Ipc;

public sealed class CommonSyncCoordinator : IAsyncDisposable
{
    public sealed class Provider
    {
        public required string Token { get; init; }
        public required string Name { get; init; }
        public required ProviderManifest Manifest { get; init; }
        public required ICallGateSubscriber<string, string, ulong, byte[], object> Completed { get; init; }
        public required Action<string, string, ulong, byte[]> OnCompleted { get; init; }
        public required ICallGateSubscriber<object> Disposed { get; init; }
        public required Action OnDisposed { get; init; }
    }
    private readonly IDalamudPluginInterface _plugin;
    internal readonly ICallGateSubscriber<string[], string[], Action<string, int, float>, CancellationToken, Task<int>> ConvertModTextures;
    private readonly IFramework _framework;
    private readonly IObjectTable _objects;
    private readonly SnowMediator _mediator;
    private readonly ILogger<CommonSyncCoordinator> _logger;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Provider> _providers = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Token, string Lease, ulong Request), TaskCompletionSource<ApplyResult>> _pending = [];
    private sealed class PendingRelease(TaskCompletionSource<ApplyResult> completion)
    {
        private ulong? _request;
        private readonly List<ApplyResult> _early = [];
        public TaskCompletionSource<ApplyResult> Completion { get; } = completion;
        public void Accept(ApplyResult result)
        {
            if (result.Outcome is ApplyOutcome.Applied or ApplyOutcome.Submitted) return;
            if (_request == null) _early.Add(result);
            else if (result.RequestId == _request) Completion.TrySetResult(result);
        }
        public void SetRequest(ulong request)
        {
            _request = request;
            foreach (var result in _early) Accept(result);
            _early.Clear();
        }
    }
    private readonly Dictionary<(string Token, string Lease), PendingRelease> _releases = [];
    private readonly Dictionary<ushort, (nint Address, ulong Id, ulong Generation)> _actors = [];
    private readonly List<Action> _unregister = [];
    private CoordinatorNetwork Network { get; }
    private ulong _generation, _request;
    private volatile bool _disposed;
    private volatile bool _discoveryComplete;
    internal bool DiscoveryComplete => _discoveryComplete;
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    public event Action? ProvidersChanged;
    public Func<string, string[]> SelectedDomains { get; set; } = _ => [];

    public CommonSyncCoordinator(IDalamudPluginInterface plugin, IFramework framework, IObjectTable objects, SnowMediator mediator, ILogger<CommonSyncCoordinator> logger)
    {
        _plugin = plugin; _framework = framework; _objects = objects; _mediator = mediator; _logger = logger;
        ConvertModTextures = plugin.GetIpcSubscriber<string[], string[], Action<string, int, float>, CancellationToken, Task<int>>("Weave.ConvertModTextures.V2");
        Network = new(plugin, "Snowcloak",
            error => logger.LogWarning(error, "CommonSync discovery failed"));
        var prefix = Network.Id.Prefix;
        try
        {
            var version = plugin.GetIpcProvider<(int, int)>($"{prefix}.ApiVersion.V1"); version.RegisterFunc(() => (1, 0)); _unregister.Add(version.UnregisterFunc);
            var generation = plugin.GetIpcProvider<ushort, ulong>($"{prefix}.GetActorGeneration.V1"); generation.RegisterFunc(ActorGeneration); _unregister.Add(generation.UnregisterFunc);
            var register = plugin.GetIpcProvider<string, string, string>($"{prefix}.RegisterProvider.V1"); register.RegisterFunc(Register); _unregister.Add(register.UnregisterFunc);
            var unregister = plugin.GetIpcProvider<string, string>($"{prefix}.UnregisterProvider.V1"); unregister.RegisterFunc(Unregister); _unregister.Add(unregister.UnregisterFunc);
            var status = plugin.GetIpcProvider<string, string>($"{prefix}.GetProviderStatus.V1"); status.RegisterFunc(Status); _unregister.Add(status.UnregisterFunc);
            var changed = plugin.GetIpcProvider<string, ushort, ulong, byte[], object>($"{prefix}.ProviderChanged.V1"); changed.RegisterAction(Changed); _unregister.Add(changed.UnregisterAction);
            framework.Update += Update;
        }
        catch
        {
            DisposeCore();
            throw;
        }
        framework.RunOnFrameworkThread(() =>
        {
            if (_disposed) return;
            try { Network.Start(); }
            catch { DisposeCore(); throw; }
            finally { _discoveryComplete = true; }
        });
    }

    public Provider[] Providers => _providers.Values.ToArray();
    public Provider? Find(string prefix, string domain) => _providers.Values.SingleOrDefault(p => p.Manifest.IpcPrefix == prefix && p.Manifest.Domains.Any(d => d.Id == domain));
    public ulong NextRequest() => ++_request;
    public ulong ActorGeneration(ushort index)
    {
        if (_disposed || index >= _objects.Length || _objects[index] is not { } actor) { _actors.Remove(index); return 0; }
        if (_actors.TryGetValue(index, out var previous) && previous.Address == actor.Address && previous.Id == actor.GameObjectId) return previous.Generation;
        var generation = ++_generation; _actors[index] = (actor.Address, actor.GameObjectId, generation); return generation;
    }
    public bool IsCurrent(ushort index, ulong generation, nint address) => ActorGeneration(index) == generation && _objects[index]?.Address == address;
    public T OnFramework<T>(Func<T> action)
    {
        if (!_framework.IsInFrameworkUpdateThread) throw new InvalidOperationException("CommonSync call requires the framework thread.");
        return action();
    }

    private string Register(string name, string json)
    {
        if (!_framework.IsInFrameworkUpdateThread) return Result(false, "InvalidManifest", null, "Registration requires the framework thread.");
        var installed = IpcPluginProbe.Find(_plugin, name);
        if (!installed.IsInstalled) return Result(false, "NotInstalled");
        if (!installed.IsLoaded) return Result(false, "NotLoaded");
        try
        {
            if (json.Length > 65536) throw new InvalidDataException("Manifest is too large.");
            var manifest = JsonSerializer.Deserialize<ProviderManifest>(json, Json) ?? throw new InvalidDataException("Manifest is absent.");
            Validate(name, manifest);
            if (_providers.Values.Any(p => p.Manifest.IpcPrefix == manifest.IpcPrefix)) return Result(false, "DuplicateProvider");
            var prefix = manifest.IpcPrefix;
            if (!_plugin.GetIpcSubscriber<string, ushort, ulong, byte[], byte[]>($"{prefix}.Capture.V1").HasFunction
                || !_plugin.GetIpcSubscriber<string, ushort, ulong, string, byte[], byte[]>($"{prefix}.Apply.V1").HasFunction
                || !_plugin.GetIpcSubscriber<string, string, byte[]>($"{prefix}.Release.V1").HasFunction
                || manifest.ResourceExchange == 1 && (!_plugin.GetIpcSubscriber<string, ushort, ulong, byte[]>($"{prefix}.CaptureResources.V1").HasFunction
                    || !_plugin.GetIpcSubscriber<string, ushort, ulong, string, byte[], byte[]>($"{prefix}.BindResources.V1").HasFunction
                    || !_plugin.GetIpcSubscriber<string, ushort, ulong, string, ulong, byte[]>($"{prefix}.RequestRedraw.V1").HasFunction))
                return Result(false, "EndpointUnavailable");
            if (manifest.GposeActors == 1 && (!_plugin.GetIpcSubscriber<string, ulong, byte[]>($"{prefix}.SpawnActor.V1").HasFunction
                || !_plugin.GetIpcSubscriber<string, ushort, ulong, string, ulong, byte[]>($"{prefix}.DespawnActor.V1").HasFunction)) return Result(false, "EndpointUnavailable");
            var token = Guid.NewGuid().ToString("N");
            var completed = _plugin.GetIpcSubscriber<string, string, ulong, byte[], object>($"{prefix}.ApplicationCompleted.V1");
            Action<string, string, ulong, byte[]> onCompleted = (registration, lease, request, bytes) =>
            {
                if (registration == token) Complete(token, lease, request, bytes);
            };
            var disposed = _plugin.GetIpcSubscriber<object>($"{prefix}.Disposed.V1"); Action onDisposed = () => Unregister(token);
            completed.Subscribe(onCompleted); disposed.Subscribe(onDisposed);
            _providers.TryAdd(token, new() { Token = token, Name = name, Manifest = manifest, Completed = completed, OnCompleted = onCompleted, Disposed = disposed, OnDisposed = onDisposed });
            _logger.LogInformation("Registered CommonSync provider {Prefix} for {Domains}", prefix, string.Join(", ", manifest.Domains.Select(d => d.Id)));
            ProvidersChanged?.Invoke(); return Result(true, "Ok", token);
        }
        catch (Exception exception) { _logger.LogDebug(exception, "CommonSync registration rejected"); return Result(false, "InvalidManifest", null, exception.Message); }
    }

    private static void Validate(string name, ProviderManifest manifest)
    {
        if (manifest.ApiMajor != 1 || manifest.ApiMinor != 0 || !manifest.GameProfiles.Contains(1)
            || !manifest.IpcPrefix.StartsWith(name + ".", StringComparison.Ordinal) || manifest.IpcPrefix.Length > 128
            || manifest.Domains.IsDefaultOrEmpty || manifest.Modules.IsDefaultOrEmpty)
            throw new InvalidDataException("Unsupported provider manifest.");
        var owned = new HashSet<ushort>();
        foreach (var domain in manifest.Domains)
        {
            ushort[] expected = domain.Id switch { "appearance" => [1, 2, 3, 4, 5], "resources" => [6, 7], "morphs" => [8], "positionals" => [9], "title" => [10], "status-displays" => [11], "pet" => [12], "gpose-pose" => [13], "gpose-world" => [14], _ => throw new InvalidDataException("Unsupported provider domain.") };
            if (!domain.Atomic || !domain.OwnedModules.Order().SequenceEqual(expected) || domain.OwnedModules.Any(id => !owned.Add(id))
                || domain.Redraw != (domain.Id is "appearance" or "resources" ? domain.Id : "none")) throw new InvalidDataException("Invalid domain ownership.");
        }
        if (!manifest.Modules.Select(m => m.Id).Order().SequenceEqual(owned.Order()) || manifest.ResourceExchange != (owned.Contains(6) ? 1 : 0))
            throw new InvalidDataException("Invalid resource exchange or module claims.");
        if (manifest.GposeActors is < 0 or > 1 || manifest.GposeActors == 1 && !owned.Contains(13)) throw new InvalidDataException("Invalid Gpose actor capability.");
        foreach (var module in manifest.Modules)
            if (!module.Capture || !module.Apply || !module.Release || module.Write != new ProviderSchemaVersion(1, 0)
                || module.Id is 13 or 14 && !module.Gpose
                || !module.Read.Any(r => r.Major == 1 && r.MinMinor == 0 && r.MaxMinor >= r.MinMinor) || !module.ActorRoles.Contains(0))
                throw new InvalidDataException("Required provider operations are unavailable.");
    }
    private string Status(string token) => _providers.ContainsKey(token)
        ? JsonSerializer.Serialize(new { success = true, code = "Ok", token, detail = "", selectedDomains = SelectedDomains(token), availability = "Available" })
        : Result(false, "NotRegistered");
    private string Unregister(string token)
    {
        if (!_providers.TryRemove(token, out var provider)) return Result(false, "NotRegistered");
        provider.Completed.Unsubscribe(provider.OnCompleted); provider.Disposed.Unsubscribe(provider.OnDisposed);
        foreach (var key in _pending.Keys.Where(k => k.Token == token).ToArray())
        { _pending[key].TrySetException(new InvalidOperationException("CommonSync provider was unloaded.")); _pending.Remove(key); }
        foreach (var key in _releases.Keys.Where(k => k.Token == token).ToArray())
        { _releases[key].Completion.TrySetException(new InvalidOperationException("CommonSync provider was unloaded.")); _releases.Remove(key); }
        ProvidersChanged?.Invoke(); return Result(true, "Ok", token);
    }
    private static string Result(bool success, string code, string? token = null, string detail = "") => JsonSerializer.Serialize(new { success, code, token, detail });
    private void Changed(string token, ushort index, ulong generation, byte[] ids)
    {
        if (!_providers.TryGetValue(token, out var provider) || generation == 0 || ActorGeneration(index) != generation) return;
        var modules = ProviderCodec.DecodeModuleIds(ids);
        if (modules.Any(id => !provider.Manifest.Modules.Any(m => m.Id == id))) return;
        _mediator.Publish(new CommonSyncChangedMessage(_objects[index]!.Address));
    }
    private void Complete(string token, string lease, ulong request, byte[] bytes)
    {
        if (_releases.TryGetValue((token, lease), out var releasing))
        {
            try
            {
                var result = ProviderCodec.DecodeResult(bytes);
                if (result.RequestId == request) releasing.Accept(result);
            }
            catch (Exception error) { releasing.Completion.TrySetException(error); }
            return;
        }
        if (!_pending.TryGetValue((token, lease, request), out var completion)) return;
        try
        {
            var result = ProviderCodec.DecodeResult(bytes);
            if (result.RequestId != request || result.Outcome == ApplyOutcome.Submitted) return;
            completion.TrySetResult(result);
        }
        catch (Exception error) { completion.TrySetException(error); }
    }
    public async Task<ApplyResult> Call(Provider provider, string lease, ulong request, Func<byte[]> invoke, CancellationToken token,
        bool release = false, [CallerMemberName] string operation = "")
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var retryDelay = 50;
        try
        {
            while (true)
            {
                var result = await CallOnce(provider, lease, request, invoke, timeout.Token, release, operation).ConfigureAwait(false);
                if (!IsBusy(result)) return result;
                await Task.Delay(retryDelay, timeout.Token).ConfigureAwait(false);
                retryDelay = Math.Min(retryDelay * 2, 500);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new TimeoutException("CommonSync provider did not complete the operation within 60 seconds.");
        }
    }
    private static bool IsBusy(ApplyResult result)
        => result.Outcome == ApplyOutcome.Retryable && !result.Issues.IsDefaultOrEmpty
            && result.Issues.All(issue => issue.Code == IssueCode.Busy)
            && result.Modules.All(module => module.Outcome == ApplyOutcome.Retryable && module.UnsupportedFeatures.IsDefaultOrEmpty);

    private async Task<ApplyResult> CallOnce(Provider provider, string lease, ulong request, Func<byte[]> invoke, CancellationToken token,
        bool release, string operation)
    {
        var key = (provider.Token, lease, request);
        var completion = new TaskCompletionSource<ApplyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasing = release ? new PendingRelease(completion) : null;
        var started = Stopwatch.GetTimestamp();
        double frameworkWaitMs = 0;
        double invokeMs = 0;
        var initial = await _framework.RunOnFrameworkThread(() =>
        {
            frameworkWaitMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            token.ThrowIfCancellationRequested();
            if (!_providers.ContainsKey(provider.Token)) throw new InvalidOperationException("CommonSync provider is unavailable.");
            if (releasing != null) _releases.Add((provider.Token, lease), releasing);
            else _pending.Add(key, completion);
            var invoking = Stopwatch.GetTimestamp();
            try
            {
                var result = ProviderCodec.DecodeResult(invoke());
                releasing?.SetRequest(result.RequestId);
                return result;
            }
            catch
            {
                if (releasing != null) _releases.Remove((provider.Token, lease));
                else _pending.Remove(key);
                throw;
            }
            finally
            {
                invokeMs = Stopwatch.GetElapsedTime(invoking).TotalMilliseconds;
                if (invokeMs >= 50)
                    _logger.LogWarning("Slow CommonSync framework IPC {Provider} {Operation} request {Request}: {InvokeMs:F2} ms synchronous invocation",
                        provider.Manifest.IpcPrefix, operation, request, invokeMs);
            }
        }).ConfigureAwait(false);
        var waiting = Stopwatch.GetTimestamp();
        try
        {
            if (!release && initial.RequestId != request) throw new InvalidDataException("Provider returned a different request ID.");
            var result = initial.Outcome == ApplyOutcome.Submitted
                ? await completion.Task.WaitAsync(TimeSpan.FromSeconds(60), token).ConfigureAwait(false) : initial;
            if (IsBusy(result)) return result;
            if (result.Modules.Any(module => !module.UnsupportedFeatures.IsDefaultOrEmpty || module.Outcome != (release ? ApplyOutcome.Released : ApplyOutcome.Applied)) || result.Outcome != (release ? ApplyOutcome.Released : ApplyOutcome.Applied))
            {
                var message = $"CommonSync operation {result.Outcome}: {string.Join("; ", result.Issues.Select(i => i.Detail))}";
                if (result.Outcome == ApplyOutcome.Unsupported) throw new CommonSyncUnsupportedException(message);
                throw new InvalidOperationException(message);
            }
            return result;
        }
        finally
        {
            var completionMs = initial.Outcome == ApplyOutcome.Submitted ? Stopwatch.GetElapsedTime(waiting).TotalMilliseconds : 0;
            if (frameworkWaitMs + invokeMs + completionMs >= 1000)
                _logger.LogWarning("Slow CommonSync provider {Provider} {Operation} request {Request}: framework {FrameworkMs:F0} ms, IPC {InvokeMs:F0} ms, completion wait {CompletionMs:F0} ms",
                    provider.Manifest.IpcPrefix, operation, request, frameworkWaitMs, invokeMs, completionMs);
            await _framework.RunOnFrameworkThread(() =>
            {
                if (releasing != null) _releases.Remove((provider.Token, lease));
                else _pending.Remove(key);
            }).ConfigureAwait(false);
        }
    }
    public byte[] Apply(Provider p, ushort index, ulong generation, string lease, LocalApply apply)
        => _plugin.GetIpcSubscriber<string, ushort, ulong, string, byte[], byte[]>($"{p.Manifest.IpcPrefix}.Apply.V1").InvokeFunc(p.Token, index, generation, lease, ProviderCodec.Encode(apply));
    public byte[] Bind(Provider p, ushort index, ulong generation, string lease, LocalResourceBinding binding)
        => _plugin.GetIpcSubscriber<string, ushort, ulong, string, byte[], byte[]>($"{p.Manifest.IpcPrefix}.BindResources.V1").InvokeFunc(p.Token, index, generation, lease, ProviderCodec.Encode(binding));
    public byte[] Redraw(Provider p, ushort index, ulong generation, string lease, ulong request)
        => _plugin.GetIpcSubscriber<string, ushort, ulong, string, ulong, byte[]>($"{p.Manifest.IpcPrefix}.RequestRedraw.V1").InvokeFunc(p.Token, index, generation, lease, request);
    public byte[] Release(Provider p, string lease) => _plugin.GetIpcSubscriber<string, string, byte[]>($"{p.Manifest.IpcPrefix}.Release.V1").InvokeFunc(p.Token, lease);
    public CaptureResult Capture(Provider p, ushort index, ulong generation, ushort[]? modules = null)
        => ProviderCodec.DecodeCapture(_plugin.GetIpcSubscriber<string, ushort, ulong, byte[], byte[]>($"{p.Manifest.IpcPrefix}.Capture.V1").InvokeFunc(p.Token, index, generation, ProviderCodec.EncodeModuleIds(modules == null ? [1, 2, 3, 4, 5] : modules.ToImmutableArray())));
    public LocalResourceCapture CaptureResources(Provider p, ushort index, ulong generation)
        => ProviderCodec.DecodeResources(_plugin.GetIpcSubscriber<string, ushort, ulong, byte[]>($"{p.Manifest.IpcPrefix}.CaptureResources.V1").InvokeFunc(p.Token, index, generation));
    internal string[]? GetInstalledResourcePaths(Provider provider)
    {
        var catalog = _plugin.GetIpcSubscriber<string, string[]?>($"{provider.Manifest.IpcPrefix}.GetInstalledResourcePaths.V1");
        return catalog.HasFunction ? catalog.InvokeFunc(provider.Token) : [];
    }
    public LocalActorResult Spawn(Provider p, ulong request)
        => ActorOperationCodec.Decode(_plugin.GetIpcSubscriber<string, ulong, byte[]>($"{p.Manifest.IpcPrefix}.SpawnActor.V1").InvokeFunc(p.Token, request));
    public byte[] Despawn(Provider p, ushort index, ulong generation, string operation, ulong request)
        => _plugin.GetIpcSubscriber<string, ushort, ulong, string, ulong, byte[]>($"{p.Manifest.IpcPrefix}.DespawnActor.V1").InvokeFunc(p.Token, index, generation, operation, request);
    public nint ActorAddress(ushort index, ulong generation) => ActorGeneration(index) == generation ? _objects[index]?.Address ?? nint.Zero : nint.Zero;
    private void Update(IFramework framework)
    {
        foreach (var index in _actors.Keys.ToArray()) ActorGeneration(index);
        foreach (var provider in _providers.Values.Where(p => !IpcPluginProbe.Find(_plugin, p.Name).IsLoaded).ToArray()) Unregister(provider.Token);
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        await _framework.RunOnFrameworkThread(DisposeCore).ConfigureAwait(false);
    }
    private void DisposeCore()
    {
        if (_disposed) return; _disposed = true;
        _framework.Update -= Update;
        Network.Dispose();
        foreach (var action in _unregister) action();
        _unregister.Clear();
        foreach (var token in _providers.Keys.ToArray()) Unregister(token);
        _actors.Clear();
    }
}
