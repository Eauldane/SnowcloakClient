using System.Collections.Immutable;
using CommonSync.Contracts;
using Snowcloak.API.CommonSync;
using Snowcloak.Core.Appearance;
using ElezenTools.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Data.Enum;
using Snowcloak.Configuration.Models;
using Snowcloak.FileCache;
using Snowcloak.Interop.Ipc;
using Snowcloak.PlayerData.Data;
using Snowcloak.PlayerData.Handlers;
using Snowcloak.Services;
using Snowcloak.Services.Mediator;
using System.Diagnostics;

namespace Snowcloak.PlayerData.Services;

public sealed class SnapshotBuilder
{
    private static readonly long PapWarningIntervalTicks = Stopwatch.Frequency * 10;

    private readonly DalamudUtilService _dalamudUtil;
    private readonly FileCacheManager _fileCacheManager;
    private readonly IpcManager _ipcManager;
    private readonly ILogger<SnapshotBuilder> _logger;
    private readonly XivDataAnalyzer _modelAnalyzer;
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly SnowMediator _snowMediator;
    private readonly TransientResourceManager _transientResourceManager;
    private long _lastPapWarningTimestamp;

    public SnapshotBuilder(
        ILogger<SnapshotBuilder> logger,
        DalamudUtilService dalamudUtil,
        IpcManager ipcManager,
        TransientResourceManager transientResourceManager,
        FileCacheManager fileCacheManager,
        PerformanceCollectorService performanceCollector,
        XivDataAnalyzer modelAnalyzer,
        SnowMediator snowMediator)
    {
        _logger = logger;
        _dalamudUtil = dalamudUtil;
        _ipcManager = ipcManager;
        _transientResourceManager = transientResourceManager;
        _fileCacheManager = fileCacheManager;
        _performanceCollector = performanceCollector;
        _modelAnalyzer = modelAnalyzer;
        _snowMediator = snowMediator;
    }

    public async Task<CharacterDataFragment?> BuildCharacterData(GameObjectHandler playerRelatedObject, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(playerRelatedObject);

        if (!_ipcManager.Initialized)
        {
            throw new InvalidOperationException("Appearance or Resource provider is unavailable");
        }

        if (await HasNullDrawObject(playerRelatedObject).ConfigureAwait(false))
        {
            _logger.LogTrace("Pointer was zero for {objectKind}", playerRelatedObject.ObjectKind);
            if (playerRelatedObject.Address == nint.Zero) return null;
            throw new SnapshotCaptureDeferredException("Actor drawing is unavailable for capture.");
        }

        try
        {
            return await _performanceCollector.LogPerformance(this, $"CreateCharacterData>{playerRelatedObject.ObjectKind}", async () =>
            {
                return await BuildSnapshot(playerRelatedObject, token).ConfigureAwait(false);
            }).ConfigureAwait(true);
        }
        catch (SnapshotCaptureDeferredException) { throw; }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Cancelled creating Character data for {object}", playerRelatedObject);
            throw;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Failed to create {object} data", playerRelatedObject);
            throw;
        }
    }

    private async Task<bool> HasNullDrawObject(GameObjectHandler playerRelatedObject)
    {
        try
        {
            if (playerRelatedObject.Address == IntPtr.Zero)
            {
                return true;
            }

            return await CheckForNullDrawObject(playerRelatedObject.Address).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not create data for {object}", playerRelatedObject);
            return true;
        }
    }

    private async Task<CharacterDataFragment> BuildSnapshot(GameObjectHandler playerRelatedObject, CancellationToken token)
    {
        var objectKind = playerRelatedObject.ObjectKind;
        var stopwatch = Stopwatch.StartNew();

        _logger.LogDebug("Building character data for {obj}", playerRelatedObject);

        var state = await RunStage(objectKind, SnapshotBuildStage.Collect, ct => Collect(playerRelatedObject, ct), token).ConfigureAwait(false);
        await RunStage(objectKind, SnapshotBuildStage.Resolve, ct => Resolve(state, ct), token).ConfigureAwait(false);
        await RunStage(objectKind, SnapshotBuildStage.MergeTransients, ct => MergeTransients(state, ct), token).ConfigureAwait(false);
        await RunStage(objectKind, SnapshotBuildStage.Fragment, ct => PopulateFragment(state, ct), token).ConfigureAwait(false);

        await _ipcManager.Domains.ValidateCapturedActor(state.Handler, state.Identity).ConfigureAwait(false);
        _logger.LogInformation("Building character data for {obj} took {time}ms", objectKind, stopwatch.Elapsed.TotalMilliseconds);

        return state.Fragment;
    }

    private async Task<SnapshotBuildState> Collect(GameObjectHandler playerRelatedObject, CancellationToken ct)
    {
        await ObjectTableCache.WaitWhileCharacterIsDrawing(_logger, playerRelatedObject, Guid.NewGuid(), 30000, ct: ct).ConfigureAwait(false);

        var totalWaitTime = TimeSpan.FromSeconds(10);
        while (!await ObjectTableCache.IsObjectPresentAsync(await _dalamudUtil.CreateGameObjectAsync(playerRelatedObject.Address).ConfigureAwait(false)).ConfigureAwait(false)
               && totalWaitTime > TimeSpan.Zero)
        {
            _logger.LogTrace("Character is null but it shouldn't be, waiting");
            await Task.Delay(50, ct).ConfigureAwait(false);
            totalWaitTime -= TimeSpan.FromMilliseconds(50);
        }

        ct.ThrowIfCancellationRequested();

        Dictionary<string, List<ushort>>? boneIndices =
            playerRelatedObject.ObjectKind != ObjectKind.Player
                ? null
                : await Service.RunOnFrameworkAsync(() => _modelAnalyzer.GetSkeletonBoneIndices(playerRelatedObject)).ConfigureAwait(false);

        var identity = await _ipcManager.Domains.CaptureActorIdentity(playerRelatedObject).ConfigureAwait(false);
        return new(playerRelatedObject, CreateFragment(playerRelatedObject.ObjectKind), boneIndices, identity);
    }

    private async Task Resolve(SnapshotBuildState state, CancellationToken ct)
    {
        if (_ipcManager.Domains.UsesNativeResources)
        {
            var capture = await _ipcManager.Domains.CaptureResources(state.Handler).ConfigureAwait(false);
            _snowMediator.Publish(new NativeResourceSourcesMessage(state.ObjectKind,
                capture.Redirects.Where(redirect => redirect.Kind == LocalRedirectKind.SourceFile).Select(redirect => redirect.Target).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()));
            var replacements = new HashSet<FileReplacement>(FileReplacementComparer.Instance);
            foreach (var group in capture.Redirects.GroupBy(r => (r.Target, r.Kind)))
            {
                var gamePaths = group.Select(r => r.GamePath).ToArray();
                var replacement = new FileReplacement(gamePaths, group.Key.Target);
                if (group.Key.Kind == LocalRedirectKind.SourceFile)
                {
                    var source = await _fileCacheManager.NativeResources.IndexAsync(group.Key.Target,
                        SupportedFileTypes.GetCacheExtension(gamePaths), ct).ConfigureAwait(false);
                    replacement.Hash = source.Hash;
                }
                replacements.Add(replacement);
            }
            state.Fragment.FileReplacements = replacements;
            state.Fragment.ResourceMetadata = capture.MetadataBody!.Value.ToArray();
            return;
        }
        var resolvedPaths = await _ipcManager.Penumbra.GetCharacterData(_logger, state.Handler).ConfigureAwait(false);
        if (resolvedPaths == null)
        {
            throw new InvalidOperationException("Penumbra returned null data");
        }

        ct.ThrowIfCancellationRequested();

        state.Fragment.FileReplacements =
            new HashSet<FileReplacement>(resolvedPaths.Select(c => new FileReplacement([.. c.Value], c.Key)), FileReplacementComparer.Instance)
                .Where(p => p.HasFileReplacement)
                .ToHashSet(FileReplacementComparer.Instance);
        state.Fragment.FileReplacements.RemoveWhere(c => c.GamePaths.Any(g => !SupportedFileTypes.IsAllowedPath(g)));

        ct.ThrowIfCancellationRequested();

        _logger.LogDebug("== Static Replacements ==");
        foreach (var replacement in state.Fragment.FileReplacements.Where(i => i.HasFileReplacement).OrderBy(i => i.GamePaths.First(), StringComparer.OrdinalIgnoreCase))
        {
            _logger.LogDebug("=> {repl}", replacement);
            ct.ThrowIfCancellationRequested();
        }
    }

    private async Task MergeTransients(SnapshotBuildState state, CancellationToken ct)
    {
        if (_ipcManager.Domains.UsesNativeResources) return;
        await _transientResourceManager.WaitForRecording(ct).ConfigureAwait(false);

        if (state.ObjectKind == ObjectKind.Pet)
        {
            foreach (var item in state.Fragment.FileReplacements.Where(i => i.HasFileReplacement).SelectMany(p => p.GamePaths))
            {
                if (_transientResourceManager.AddTransientResource(state.ObjectKind, item))
                {
                    _logger.LogDebug("Marking static {item} for Pet as transient", item);
                }
            }

            _logger.LogTrace("Clearing {count} Static Replacements for Pet", state.Fragment.FileReplacements.Count);
            state.Fragment.FileReplacements.Clear();
        }

        ct.ThrowIfCancellationRequested();

        _logger.LogDebug("Handling transient update for {obj}", state.Handler);

        _transientResourceManager.ClearTransientPaths(state.ObjectKind, state.Fragment.FileReplacements.SelectMany(c => c.GamePaths).ToList());

        var transientPaths = ManageSemiTransientData(state.ObjectKind);
        var resolvedTransientPaths = await GetFileReplacementsFromPaths(transientPaths).ConfigureAwait(false);

        _logger.LogDebug("== Transient Replacements ==");
        foreach (var replacement in resolvedTransientPaths.Select(c => new FileReplacement([.. c.Value], c.Key)).OrderBy(f => f.ResolvedPath, StringComparer.Ordinal))
        {
            _logger.LogDebug("=> {repl}", replacement);
            state.Fragment.FileReplacements.Add(replacement);
        }

        _transientResourceManager.CleanUpSemiTransientResources(state.ObjectKind, [.. state.Fragment.FileReplacements]);

        ct.ThrowIfCancellationRequested();

        state.Fragment.FileReplacements =
            new HashSet<FileReplacement>(
                state.Fragment.FileReplacements.Where(v => v.HasFileReplacement).OrderBy(v => v.ResolvedPath, StringComparer.Ordinal),
                FileReplacementComparer.Instance);
    }

    private async Task PopulateFragment(SnapshotBuildState state, CancellationToken ct)
    {
        var getAppearance = _ipcManager.Domains.CaptureAppearance(state.Handler, state.ObjectKind);
        var getOptional = _ipcManager.Domains.CaptureOptional(state.Handler, state.ObjectKind);
        state.Fragment.AppearanceData = await getAppearance.ConfigureAwait(false);
        state.Fragment.OptionalData = await getOptional.ConfigureAwait(false);

        if (!_ipcManager.Domains.UsesNativeResources)
        {
            state.Fragment.ResourceMetadata = await _ipcManager.Domains.CaptureMetadata(state.Handler, state.ObjectKind, ct).ConfigureAwait(false);
        }

        if (state.ObjectKind == ObjectKind.Player)
        {
            var playerFragment = (CharacterDataFragmentPlayer)state.Fragment;

            playerFragment.MoodlesData = state.Fragment.OptionalData.TryGetValue(SyncDomain.StatusDisplays, out var statuses)
                ? StatusDisplaysSourceCodec.Encode((StatusDisplaysBody)OptionalState.Decode(statuses, ObjectKind.Player, SyncDomain.StatusDisplays).Actor.Modules[0].Body)
                : string.Empty;
            _logger.LogDebug("Moodles is now: {moodles}", playerFragment.MoodlesData);


        }

        ct.ThrowIfCancellationRequested();

        var toCompute = state.Fragment.FileReplacements.Where(f => !f.IsFileSwap && f.Hash.Length == 0).ToArray();
        _logger.LogDebug("Getting Hashes for {amount} Files", toCompute.Length);
        if (toCompute.Length > 0)
        {
            var computedPaths = _fileCacheManager.GetFileCachesByPaths(toCompute.Select(c => c.ResolvedPath).ToArray());
            foreach (var file in toCompute)
            {
                ct.ThrowIfCancellationRequested();
                file.Hash = computedPaths[file.ResolvedPath]?.Hash ?? string.Empty;
            }
        }

        var removed = state.Fragment.FileReplacements.RemoveWhere(f => !f.IsFileSwap && string.IsNullOrEmpty(f.Hash));
        if (removed > 0)
        {
            throw new InvalidOperationException("A required resource could not be hashed.");
        }

        ct.ThrowIfCancellationRequested();

        if (state.ObjectKind != ObjectKind.Player)
        {
            return;
        }

        try
        {
            await VerifyPlayerAnimationBones(state.BoneIndices, (CharacterDataFragmentPlayer)state.Fragment, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Cancelled during player animation verification");
            throw;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Failed to verify player animations, continuing without further verification");
        }
    }

    private async Task RunStage(ObjectKind objectKind, SnapshotBuildStage stage, Func<CancellationToken, Task> action, CancellationToken token)
    {
        await RunStage<object?>(objectKind, stage, async ct =>
        {
            await action(ct).ConfigureAwait(false);
            return null;
        }, token).ConfigureAwait(false);
    }

    private async Task<T> RunStage<T>(ObjectKind objectKind, SnapshotBuildStage stage, Func<CancellationToken, Task<T>> action, CancellationToken token)
    {
        var stopwatch = Stopwatch.StartNew();
        _logger.LogDebug("Starting own-data snapshot stage {stage} for {objectKind}", stage, objectKind);

        try
        {
            return await action(token).ConfigureAwait(false);
        }
        finally
        {
            _logger.LogDebug("Finished own-data snapshot stage {stage} for {objectKind} in {elapsed}ms", stage, objectKind, stopwatch.Elapsed.TotalMilliseconds);
        }
    }

    private static async Task<bool> CheckForNullDrawObject(IntPtr playerPointer)
    {
        return await Service.RunOnFrameworkAsync(() => CheckForNullDrawObjectUnsafe(playerPointer)).ConfigureAwait(false);
    }

    private static unsafe bool CheckForNullDrawObjectUnsafe(IntPtr playerPointer)
    {
        return ((Character*)playerPointer)->GameObject.DrawObject == null;
    }

    private async Task VerifyPlayerAnimationBones(Dictionary<string, List<ushort>>? boneIndices, CharacterDataFragmentPlayer fragment, CancellationToken ct)
    {
        if (boneIndices == null)
        {
            return;
        }

        foreach (var kvp in boneIndices)
        {
            _logger.LogDebug("Found {skellyname} ({idx} bone indices) on player: {bones}", kvp.Key, kvp.Value.Any() ? kvp.Value.Max() : 0, string.Join(',', kvp.Value));
        }

        if (boneIndices.All(u => u.Value.Count == 0))
        {
            return;
        }

        int noValidationFailed = 0;
        int papCount = 0;
        int cacheHitCount = 0;
        double totalQueueToCompletionMs = 0;
        double totalInvocationMs = 0;
        double maximumInvocationMs = 0;
        foreach (var file in fragment.FileReplacements.Where(f => !f.IsFileSwap && f.GamePaths.Any(path => path.EndsWith(".pap", StringComparison.OrdinalIgnoreCase))).ToList())
        {
            ct.ThrowIfCancellationRequested();

            bool cacheHit = false;
            double invocationMs = 0;
            var queuedAt = Stopwatch.GetTimestamp();
            var skeletonIndices = await Service.RunOnFrameworkAsync(() =>
            {
                var invokedAt = Stopwatch.GetTimestamp();
                try
                {
                    return _modelAnalyzer.GetBoneIndicesFromPap(file.Hash, out cacheHit);
                }
                finally
                {
                    invocationMs = Stopwatch.GetElapsedTime(invokedAt).TotalMilliseconds;
                }
            }).ConfigureAwait(false);
            papCount++;
            if (cacheHit) cacheHitCount++;
            totalQueueToCompletionMs += Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds;
            totalInvocationMs += invocationMs;
            maximumInvocationMs = Math.Max(maximumInvocationMs, invocationMs);
            bool validationFailed = false;
            if (skeletonIndices != null)
            {
                if (skeletonIndices.All(k => k.Value.Max() <= 105))
                {
                    _logger.LogTrace("All indices of {path} are <= 105, ignoring", file.ResolvedPath);
                    continue;
                }

                _logger.LogDebug("Verifying bone indices for {path}, found {x} skeletons", file.ResolvedPath, skeletonIndices.Count);

                foreach (var boneCount in skeletonIndices.Select(k => k).ToList())
                {
                    if (boneCount.Value.Max() > boneIndices.SelectMany(b => b.Value).Max())
                    {
                        _logger.LogWarning("Found more bone indices on the animation {path} skeleton {skl} (max indice {idx}) than on any player related skeleton (max indice {idx2})",
                            file.ResolvedPath, boneCount.Key, boneCount.Value.Max(), boneIndices.SelectMany(b => b.Value).Max());
                        validationFailed = true;
                        break;
                    }
                }
            }

            if (validationFailed)
            {
                noValidationFailed++;
                _logger.LogDebug("Removing {file} from sent file replacements and transient data", file.ResolvedPath);
                fragment.FileReplacements.Remove(file);
                foreach (var gamePath in file.GamePaths)
                {
                    _transientResourceManager.RemoveTransientResource(ObjectKind.Player, gamePath);
                }
            }
        }

        if (papCount > 0)
        {
            _logger.LogDebug(
                "PAP verification timing: {FileCount} files, {CacheHitCount} cache hits, {NativeAnalysisCount} native analyses, {QueueToCompletionMs:F2}ms queue-to-completion, {InvocationMs:F2}ms invocation, {MaximumInvocationMs:F2}ms maximum invocation",
                papCount, cacheHitCount, papCount - cacheHitCount, totalQueueToCompletionMs, totalInvocationMs, maximumInvocationMs);

            var now = Stopwatch.GetTimestamp();
            var previous = Volatile.Read(ref _lastPapWarningTimestamp);
            if ((totalQueueToCompletionMs >= 8 || maximumInvocationMs >= 8)
                && now - previous >= PapWarningIntervalTicks
                && Interlocked.CompareExchange(ref _lastPapWarningTimestamp, now, previous) == previous)
            {
                _logger.LogWarning(
                    "Slow PAP verification: {FileCount} files, {CacheHitCount} cache hits, {NativeAnalysisCount} native analyses, {QueueToCompletionMs:F2}ms queue-to-completion, {InvocationMs:F2}ms invocation, {MaximumInvocationMs:F2}ms maximum invocation; native Havok analysis remained framework-thread bound for safety",
                    papCount, cacheHitCount, papCount - cacheHitCount, totalQueueToCompletionMs, totalInvocationMs, maximumInvocationMs);
            }
        }

        if (noValidationFailed > 0)
        {
            _snowMediator.Publish(new NotificationMessage("Invalid Skeleton Setup",
                $"Your client is attempting to send {noValidationFailed} animation files with invalid bone data. Those animation files have been removed from your sent data. " +
                $"Verify that you are using the correct skeleton for those animation files (Check /xllog for more information).",
                NotificationType.Warning, TimeSpan.FromSeconds(10)));
        }
    }

    private async Task<IReadOnlyDictionary<string, string[]>> GetFileReplacementsFromPaths(HashSet<string> forwardResolve)
    {
        var forwardPaths = forwardResolve.ToArray();
        Dictionary<string, List<string>> resolvedPaths = new(StringComparer.Ordinal);
        var (forward, _) = await _ipcManager.Penumbra.ResolvePathsAsync(forwardPaths, []).ConfigureAwait(false);
        for (int i = 0; i < forwardPaths.Length; i++)
        {
            var filePath = forward[i].ToLowerInvariant();
            if (resolvedPaths.TryGetValue(filePath, out var list))
            {
                list.Add(forwardPaths[i].ToLowerInvariant());
            }
            else
            {
                resolvedPaths[filePath] = [forwardPaths[i].ToLowerInvariant()];
            }
        }

        return resolvedPaths.ToDictionary(k => k.Key, k => k.Value.ToArray(), StringComparer.OrdinalIgnoreCase).AsReadOnly();
    }

    private HashSet<string> ManageSemiTransientData(ObjectKind objectKind)
    {
        _transientResourceManager.PersistTransientResources(objectKind);

        HashSet<string> pathsToResolve = new(StringComparer.Ordinal);
        foreach (var path in _transientResourceManager.GetSemiTransientResources(objectKind).Where(path => !string.IsNullOrEmpty(path)))
        {
            pathsToResolve.Add(path);
        }

        return pathsToResolve;
    }

    private static CharacterDataFragment CreateFragment(ObjectKind objectKind)
    {
        return objectKind == ObjectKind.Player ? new CharacterDataFragmentPlayer() : new CharacterDataFragment();
    }

    private sealed record SnapshotBuildState(GameObjectHandler Handler, CharacterDataFragment Fragment, Dictionary<string, List<ushort>>? BoneIndices,
        (ushort Index, ulong Generation, nint Address) Identity)
    {
        public ObjectKind ObjectKind => Handler.ObjectKind;
    }
}

public enum SnapshotBuildStage
{
    Collect,
    Resolve,
    MergeTransients,
    Fragment,
}

public sealed class SnapshotCaptureDeferredException(string reason) : Exception(reason);
