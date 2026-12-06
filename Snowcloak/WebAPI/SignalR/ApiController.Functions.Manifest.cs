using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Data;
using Snowcloak.API.Dto.Manifest;
using Snowcloak.API.Dto.User;
using Snowcloak.API.Protocol;
using Snowcloak.Core.Appearance;
using Snowcloak.Services.Mediator;
using Snowcloak.Services;
using System.Collections.Concurrent;

namespace Snowcloak.WebAPI;

public partial class ApiController
{
    private const int MaxConcurrentManifestFetches = 4;
    private static readonly TimeSpan[] ManifestResolveRetryDelays =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
    ];
    private static readonly TimeSpan ManifestSteadyStateRetryDelay = TimeSpan.FromSeconds(15);
    private readonly SemaphoreSlim _manifestFetchGate = new(MaxConcurrentManifestFetches, MaxConcurrentManifestFetches);
    private readonly ConcurrentDictionary<string, Guid> _manifestResolutionsInFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (long Generation, string Hash, AppearanceManifest Manifest)> _publishedManifestComponents = new(StringComparer.Ordinal);
    private readonly object _manifestComponentCacheGate = new();
    private readonly Dictionary<(long Generation, string Uid, string Audience), AppearanceManifest> _receivedManifestComponents = [];
    private const int MaxReceivedManifestComponentSets = 8;

    public async Task UserPushManifest(ManifestPushDto dto)
    {
        if (!IsConnected) return;
        try
        {
            await _snowHub!.InvokeAsync(nameof(UserPushManifest), dto).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to push appearance manifest");
        }
    }

    public async Task<List<ManifestPointerDto>> UserGetCurrentManifests(List<string> uids)
    {
        if (!IsConnected) return [];
        return await _snowHub!.InvokeAsync<List<ManifestPointerDto>>(
            nameof(UserGetCurrentManifests), uids, _connectionLifecycle.ConnectionToken).ConfigureAwait(false);
    }

    public async Task<List<ExtensionDataSnapshotDto>> UserGetCurrentExtensionData(
        List<string> uids,
        List<string> keys,
        Dictionary<string, string> knownManifestHashes)
    {
        if (!IsConnected) return [];
        return await _snowHub!.InvokeAsync<List<ExtensionDataSnapshotDto>>(
            nameof(UserGetCurrentExtensionData), uids, keys, knownManifestHashes).ConfigureAwait(false);
    }

    public async Task<byte[]?> UserGetManifest(string hash)
    {
        if (!IsConnected) return null;
        return await _snowHub!.InvokeAsync<byte[]?>(
            nameof(UserGetManifest), hash, _connectionLifecycle.ConnectionToken).ConfigureAwait(false);
    }

    public Task<ManifestTransferDto?> UserGetManifestComponents(string hash, Dictionary<ManifestSectionId, string> knownSections)
        => GetManifestComponentsAsync(hash, knownSections, _connectionLifecycle.ConnectionToken);

    private Task<ManifestTransferDto?> GetManifestComponentsAsync(string hash, Dictionary<ManifestSectionId, string> knownSections, CancellationToken token)
        => IsConnected ? _snowHub!.InvokeAsync<ManifestTransferDto?>(nameof(UserGetManifestComponents), hash, knownSections, token)
            : Task.FromResult<ManifestTransferDto?>(null);

    private async Task<bool> PushManifestInternal(CharacterData character, List<UserData> visibleCharacters, CancellationToken cancellationToken = default)
    {
        var extensionData = character.ExtensionData.ToDictionary(static entry => entry.Key, static entry => entry.Value, StringComparer.Ordinal);

        if (!IsConnected)
        {
            Mediator.Publish(new LocalCharacterDataPushFailedMessage(extensionData, "Snowcloak is not connected."));
            return false;
        }

        try
        {
            using var publicationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _connectionLifecycle.ConnectionToken);
            var publicationToken = publicationCts.Token;
            var visibleByUid = visibleCharacters.DistinctBy(user => user.UID, StringComparer.Ordinal).ToList();
            var durableRecipients = visibleByUid.Where(user => _pairManager.GetPairByUID(user.UID)?.HasDurableConnection == true).ToList();
            var temporaryRecipients = visibleByUid.Where(user =>
                _pairManager.GetPairByUID(user.UID) is { IsTemporaryAppearance: true, HasDurableConnection: false }).ToList();

            var manifest = AppearanceManifestCodec.ToManifest(character);
            await PublishManifestAudienceAsync(manifest,
                durableRecipients, ManifestAudience.Default, extensionData, publicationToken).ConfigureAwait(false);

            if (temporaryRecipients.Count > 0)
            {
                var restricted = new AppearanceManifest
                {
                    FormatVersion = manifest.FormatVersion,
                    Sections = manifest.Sections.Where(section => section.SectionId != ManifestSectionId.ExtensionData).ToArray()
                };
                await PublishManifestAudienceAsync(restricted, temporaryRecipients,
                    ManifestAudience.TemporaryAppearanceV1, new Dictionary<string, string>(StringComparer.Ordinal), publicationToken).ConfigureAwait(false);
            }
            return true;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to push the current appearance manifest");
            Mediator.Publish(new LocalCharacterDataPushFailedMessage(extensionData, "Snowcloak could not send the current manifest."));
            return false;
        }
    }

    private async Task PublishManifestAudienceAsync(AppearanceManifest manifest,
        List<UserData> recipients, string audience, IReadOnlyDictionary<string, string> extensionData, CancellationToken cancellationToken)
    {
        var bytes = ManifestCanonical.Serialize(manifest);
        var hash = ManifestCanonical.ComputeHash(manifest);
        var generation = _inboundDispatcher.Generation;
        var hub = _snowHub!;
        var dto = new ManifestPushDto
        {
            Recipients = recipients,
            Audience = audience,
            ManifestHash = hash,
            InlineManifest = bytes,
            FileHashes = [],
        };
        if (_publishedManifestComponents.TryGetValue(audience, out var baseline) && baseline.Generation == generation
            && baseline.Manifest.FormatVersion == manifest.FormatVersion && baseline.Hash != hash)
        {
            var reused = manifest.Sections.Where(section => baseline.Manifest.Sections.Any(old =>
                old.SectionId == section.SectionId && old.FormatVersion == section.FormatVersion && old.Encoding == section.Encoding
                && old.Payload.AsSpan().SequenceEqual(section.Payload))).Select(section => section.SectionId).ToHashSet();
            if (reused.Count > 0)
            {
                var delta = ManifestCanonical.Serialize(ManifestComponents.Without(manifest, reused));
                if (delta.Length + reused.Count + 80 < bytes.Length)
                {
                    dto.BaseManifestHash = baseline.Hash;
                    dto.ReusedSections = reused.Order().ToArray();
                    dto.InlineManifest = delta;
                }
            }
        }
        try { await hub.InvokeAsync(nameof(UserPushManifest), dto, cancellationToken).ConfigureAwait(false); }
        catch (HubException ex) when (dto.BaseManifestHash != null
            && ex.Message.EndsWith(ManifestComponents.MissingPublicationBase, StringComparison.Ordinal))
        {
            dto.BaseManifestHash = null;
            dto.ReusedSections = null;
            dto.InlineManifest = bytes;
            await hub.InvokeAsync(nameof(UserPushManifest), dto, cancellationToken).ConfigureAwait(false);
        }
        if (!cancellationToken.IsCancellationRequested && generation == _inboundDispatcher.Generation)
            _publishedManifestComponents[audience] = (generation, hash, manifest);
        Mediator.Publish(new LocalCharacterDataPushedMessage(recipients, hash, extensionData));
    }

    private async Task<byte[]?> FetchManifestAsync(string uid, string audience, string hash, long generation, CancellationToken token)
    {
        AppearanceManifest? baseline;
        lock (_manifestComponentCacheGate)
            _receivedManifestComponents.TryGetValue((generation, uid, audience), out baseline);
        if (baseline == null)
            return await UserGetManifest(hash).WaitAsync(token).ConfigureAwait(false);

        var known = baseline.Sections.ToDictionary(section => section.SectionId, ManifestComponents.Fingerprint);
        var transfer = await GetManifestComponentsAsync(hash, known, token).ConfigureAwait(false);
        if (transfer == null || transfer.ReusedSections.Length == 0) return transfer?.Manifest;
        try
        {
            var combined = ManifestComponents.Merge(ManifestCanonical.Deserialize(transfer.Manifest), baseline, transfer.ReusedSections);
            var bytes = ManifestCanonical.Serialize(combined);
            if (bytes.Length <= ManifestIdentityVerifier.HardMaxManifestBytes) return bytes;
        }
        catch (InvalidDataException ex)
        {
            Logger.LogDebug(ex, "Cached appearance could not be combined with the new manifest");
        }
        return await UserGetManifest(hash).WaitAsync(token).ConfigureAwait(false);
    }

    private Task RequestPairManifest(UserData user)
        => ResolveManifestsWithRetries([user.UID]);

    public Task ResolveManifestsForVisiblePairs(IReadOnlyList<OnlineUserIdentDto> visiblePairs)
    {
        var uids = (visiblePairs ?? [])
            .Select(p => p.User.UID)
            .Where(uid => !string.IsNullOrEmpty(uid))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return ResolveManifestsWithRetries(uids);
    }

    private async Task ResolveManifestsWithRetries(List<string> uids)
    {
        var owner = Guid.NewGuid();
        var ownedUids = uids
            .Where(uid => _manifestResolutionsInFlight.TryAdd(uid, owner))
            .ToList();
        if (ownedUids.Count == 0)
        {
            return;
        }

        var (generation, pairConnectionToken) = CapturePairConnection();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_connectionLifecycle.ConnectionToken, pairConnectionToken);
        var connectionToken = lifetime.Token;
        try
        {
            var unresolved = ownedUids;
            var attempt = 0;
            while (unresolved.Count > 0)
            {
                var result = await ResolveManifestsAttempt(unresolved, attempt, connectionToken, generation).ConfigureAwait(false);
                unresolved = result.UnresolvedUids;
                foreach (var uid in ownedUids.Except(unresolved, StringComparer.Ordinal))
                    ((ICollection<KeyValuePair<string, Guid>>)_manifestResolutionsInFlight).Remove(new(uid, owner));
                if (unresolved.Count == 0)
                {
                    return;
                }
                unresolved = unresolved
                    .Where(uid => _pairManager.GetPairByUID(uid)?.IsVisible == true)
                    .ToList();
                if (unresolved.Count == 0)
                {
                    return;
                }

                var isSteadyStateRetry = attempt >= ManifestResolveRetryDelays.Length;
                if (attempt == ManifestResolveRetryDelays.Length)
                {
                    Logger.LogWarning(
                        "Manifest resolution remained incomplete for {count} visible pairs after {attempts} attempts " +
                        "(missingPointers={missingPointers}, unavailablePairs={unavailablePairs}, missingBlobs={missingBlobs}, failures={failures}); " +
                        "continuing reconciliation every {delay}s while visible",
                        unresolved.Count, attempt + 1, result.MissingPointerCount, result.PairUnavailableCount,
                        result.ManifestUnavailableCount, result.FailureCount, ManifestSteadyStateRetryDelay.TotalSeconds);
                }

                var delay = isSteadyStateRetry
                    ? ManifestSteadyStateRetryDelay
                    : ManifestResolveRetryDelays[attempt];
                Logger.LogDebug("Retrying manifest resolution for {count} pairs in {delay}s (attempt {attempt})",
                    unresolved.Count, delay.TotalSeconds, attempt + 2);
                await Task.Delay(delay, connectionToken).ConfigureAwait(false);
                attempt++;
            }
        }
        catch (OperationCanceledException) when (connectionToken.IsCancellationRequested)
        {
            Logger.LogDebug("Manifest reconciliation canceled with its connection");
        }
        finally
        {
            foreach (var uid in ownedUids)
            {
                ((ICollection<KeyValuePair<string, Guid>>)_manifestResolutionsInFlight).Remove(new(uid, owner));
            }
        }
    }

    private async Task<ManifestResolutionAttemptResult> ResolveManifestsAttempt(
        List<string> uids, int attempt, CancellationToken connectionToken, long generation)
    {
        if (!IsConnected)
        {
            return ManifestResolutionAttemptResult.AllUnresolved(uids);
        }

        List<ManifestPointerDto> pointers;
        try
        {
            pointers = await UserGetCurrentManifests(uids).WaitAsync(connectionToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (connectionToken.IsCancellationRequested)
        {
            Logger.LogDebug("Manifest resolution attempt {attempt} was canceled with its connection", attempt + 1);
            return ManifestResolutionAttemptResult.AllUnresolved(uids);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Manifest resolution attempt {attempt} failed", attempt + 1);
            return ManifestResolutionAttemptResult.AllFailed(uids);
        }

        var requestedUids = uids.ToHashSet(StringComparer.Ordinal);
        var pointerByUid = pointers
            .Where(pointer => pointer is not null
                && !string.IsNullOrEmpty(pointer.User.UID)
                && !string.IsNullOrEmpty(pointer.ManifestHash)
                && requestedUids.Contains(pointer.User.UID))
            .GroupBy(pointer => pointer.User.UID, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);

        var orderedPointers = pointerByUid.Values
            .OrderBy(pointer => _pairManager.GetPairByUID(pointer.User.UID)?.UserPair is null ? 1 : 0)
            .ToList();
        var tasks = orderedPointers
            .Select(pointer => ResolveManifestPointer(pointer, connectionToken, generation))
            .ToArray();
        var pointerResults = await Task.WhenAll(tasks).ConfigureAwait(false);

        var resolvedUids = pointerResults
            .Where(result => result.Outcome == ManifestResolutionOutcome.Resolved)
            .Select(result => result.Uid)
            .ToHashSet(StringComparer.Ordinal);
        var missingPointerCount = uids.Count(uid => !pointerByUid.ContainsKey(uid));
        var pairUnavailableCount = pointerResults.Count(result => result.Outcome == ManifestResolutionOutcome.PairUnavailable);
        var manifestUnavailableCount = pointerResults.Count(result => result.Outcome == ManifestResolutionOutcome.ManifestUnavailable);
        var failures = pointerResults.Where(result => result.Outcome == ManifestResolutionOutcome.Failed).ToList();
        if (failures.Count > 0)
        {
            Logger.LogWarning(failures[0].Exception,
                "{count} manifest fetches failed during resolution attempt {attempt}", failures.Count, attempt + 1);
        }

        return new ManifestResolutionAttemptResult(
            uids.Where(uid => !resolvedUids.Contains(uid)).ToList(),
            missingPointerCount,
            pairUnavailableCount,
            manifestUnavailableCount,
            failures.Count);
    }

    private async Task<ManifestResolutionResult> ResolveManifestPointer(
        ManifestPointerDto pointer, CancellationToken connectionToken, long generation)
    {
        await _manifestFetchGate.WaitAsync(connectionToken).ConfigureAwait(false);
        try
        {
            var pair = _pairManager.GetPairByUID(pointer.User.UID);
            if (pair is null)
            {
                return new(pointer.User.UID, ManifestResolutionOutcome.PairUnavailable);
            }

            if (pair.LastReceivedCharacterData != null
                && string.Equals(pair.LastReceivedManifestHash, pointer.ManifestHash, StringComparison.Ordinal))
            {
                return new(pointer.User.UID, ManifestResolutionOutcome.Resolved);
            }

            if (generation != _inboundDispatcher.Generation)
                return new(pointer.User.UID, ManifestResolutionOutcome.PairUnavailable);
            var stateRevision = Volatile.Read(ref _pairEventRevision);
            var manifestHashBeforeFetch = pair.LastReceivedManifestHash;
            var bytes = await FetchManifestAsync(pointer.User.UID, pointer.Audience, pointer.ManifestHash, generation, connectionToken).ConfigureAwait(false);
            if (bytes is null || bytes.Length == 0)
            {
                return new(pointer.User.UID, ManifestResolutionOutcome.ManifestUnavailable);
            }
            if (!string.Equals(pair.LastReceivedManifestHash, manifestHashBeforeFetch, StringComparison.Ordinal)
                && !string.IsNullOrEmpty(pair.LastReceivedManifestHash))
            {
                return new(pointer.User.UID, ManifestResolutionOutcome.Resolved);
            }

            await _pairCallbackGate.WaitAsync(connectionToken).ConfigureAwait(false);
            try
            {
                lock (_connectionStateLock)
                {
                    if (generation != _inboundDispatcher.Generation || !ReferenceEquals(pair, _pairManager.GetPairByUID(pointer.User.UID)))
                        return new(pointer.User.UID, ManifestResolutionOutcome.PairUnavailable);
                    if (stateRevision != Volatile.Read(ref _pairEventRevision))
                        return new(pointer.User.UID, ManifestResolutionOutcome.ManifestUnavailable);
                    ApplyManifestBytes(pointer.User, bytes, pointer.Version, pointer.ReportedTriangles,
                        pointer.ReportedVramBytes, pointer.ManifestHash, pointer.Audience, generation);
                }
            }
            finally { _pairCallbackGate.Release(); }
            return new(pointer.User.UID, ManifestResolutionOutcome.Resolved);
        }
        catch (OperationCanceledException) when (connectionToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new(pointer.User.UID, ManifestResolutionOutcome.Failed, ex);
        }
        finally
        {
            _manifestFetchGate.Release();
        }
    }

    public async Task Client_UserReceiveManifest(ManifestNotificationDto dto)
    {
        if (!_chatPairStateReady) return;
        var (generation, token) = CapturePairConnection();
        await _inboundDispatcher.EnqueueAsync(dto.User.UID, InboundWorkDomain.Appearance,
            dto.InlineManifest?.Length ?? 1024, () => ProcessReceivedManifestAsync(dto, generation, token)).ConfigureAwait(false);
    }

    private async Task ProcessReceivedManifestAsync(ManifestNotificationDto dto, long generation, CancellationToken token)
    {
        var pair = _pairManager.GetPairByUID(dto.User.UID);
        var stateRevision = Volatile.Read(ref _pairEventRevision);
        try
        {
            var bytes = dto.InlineManifest ?? await FetchManifestAsync(dto.User.UID, dto.Audience, dto.ManifestHash, generation, token).ConfigureAwait(false);
            if (bytes is null || bytes.Length == 0)
            {
                Logger.LogWarning("Received a manifest notification without retrievable bytes; scheduling reconciliation");
                _ = _backgroundTasks.Run(() => RequestPairManifest(dto.User), nameof(RequestPairManifest));
                return;
            }

            lock (_connectionStateLock)
            {
                if (generation != _inboundDispatcher.Generation || pair == null
                    || !ReferenceEquals(pair, _pairManager.GetPairByUID(dto.User.UID))) return;
                if (stateRevision != Volatile.Read(ref _pairEventRevision))
                {
                    _ = _backgroundTasks.Run(() => RequestPairManifest(dto.User), nameof(RequestPairManifest));
                    return;
                }
                ApplyManifestBytes(dto.User, bytes, dto.Version, dto.ReportedTriangles, dto.ReportedVramBytes, dto.ManifestHash, dto.Audience, generation);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || _connectionLifecycle.ConnectionToken.IsCancellationRequested)
        {
            Logger.LogDebug("Received manifest was canceled with its connection");
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Received manifest could not be applied; scheduling reconciliation");
            if (generation == _inboundDispatcher.Generation)
                _ = _backgroundTasks.Run(() => RequestPairManifest(dto.User), nameof(RequestPairManifest));
        }
    }

    public Task Client_TemporaryAppearanceManifest(ManifestNotificationDto dto)
    {
        if (!string.Equals(dto.Audience, ManifestAudience.TemporaryAppearanceV1, StringComparison.Ordinal)
            || _pairManager.GetPairByUID(dto.User.UID)?.IsTemporaryAppearance != true)
            return Task.CompletedTask;
        return RouteSessionEvent(dto, Client_UserReceiveManifest);
    }

    private void ApplyManifestBytes(UserData user, byte[] bytes, long version, long? reportedTriangles, long? reportedVramBytes, string manifestHash,
        string audience, long generation)
    {
        var manifest = ManifestIdentityVerifier.VerifyAndDeserialize(bytes, manifestHash);
        var charaData = AppearanceManifestCodec.ToCharacterData(manifest);
        var charaDto = new OnlineUserCharaDataDto(user, charaData)
        {
            DataVersion = version,
            ReportedTriangles = reportedTriangles,
            ReportedVramBytes = reportedVramBytes,
        };
        
        _pairManager.ReceiveCharaData(charaDto, manifestHash);
        lock (_manifestComponentCacheGate)
        {
            var key = (generation, user.UID, audience);
            _receivedManifestComponents.Remove(key);
            if (_receivedManifestComponents.Count >= MaxReceivedManifestComponentSets)
                _receivedManifestComponents.Remove(_receivedManifestComponents.Keys.First());
            _receivedManifestComponents.Add(key, manifest);
        }
    }

    private enum ManifestResolutionOutcome
    {
        Resolved,
        PairUnavailable,
        ManifestUnavailable,
        Failed,
    }

    private sealed record ManifestResolutionResult(
        string Uid, ManifestResolutionOutcome Outcome, Exception? Exception = null);

    private sealed record ManifestResolutionAttemptResult(
        List<string> UnresolvedUids,
        int MissingPointerCount,
        int PairUnavailableCount,
        int ManifestUnavailableCount,
        int FailureCount)
    {
        public static ManifestResolutionAttemptResult AllUnresolved(List<string> uids)
            => new(uids, uids.Count, 0, 0, 0);

        public static ManifestResolutionAttemptResult AllFailed(List<string> uids)
            => new(uids, 0, 0, 0, uids.Count);
    }
}
