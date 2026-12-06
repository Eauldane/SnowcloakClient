using ElezenTools.Services;
using Snowcloak.API.Dto.CharaData;
using ElezenTools.Core.Async;
using Microsoft.Extensions.Logging;
using Snowcloak.Services.CharaData.Models;
using Snowcloak.Services.ServerConfiguration;
using System.Collections.ObjectModel;
using Snowcloak.Utils;
using Snowcloak.WebAPI;
using System.Globalization;

namespace Snowcloak.Services.CharaData;

public sealed class OwnCharaDataStore : IDisposable
{
    private readonly ILogger<OwnCharaDataStore> _logger;
    private readonly ApiController _apiController;
    private readonly CharaDataFileHandler _fileHandler;
    private readonly MetaInfoCache _metaInfoCache;
    private readonly ServerRegistry _servers;
    private readonly Dictionary<(string Server, string Owner), DraftState> _draftsByScope = [];
    private DraftState? _activeState;
    private long _scopeEpoch;
    private static readonly IDictionary<string, CharaDataFullExtendedDto> EmptyData = new ReadOnlyDictionary<string, CharaDataFullExtendedDto>(new Dictionary<string, CharaDataFullExtendedDto>());
    private Dictionary<string, CharaDataFullExtendedDto> _ownCharaData => RequireState().Entries;
    private Dictionary<string, CharaDataExtendedUpdateDto> _updateDtos => RequireState().Edits;

    private sealed class DraftState((string Server, string Owner) key)
    {
        public (string Server, string Owner) Key { get; } = key;
        public Dictionary<string, CharaDataFullExtendedDto> Entries { get; } = [];
        public Dictionary<string, CharaDataExtendedUpdateDto> Edits { get; } = [];
        public HashSet<string> Missing { get; } = new(StringComparer.Ordinal);
        public bool Initialized { get; set; }
        public Cooldown CreationCooldown { get; } = new();
        public int CreationInFlight;
    }

    private readonly record struct RequestScope(DraftState State, long Epoch, ApiController.CharaDataConnection Connection);

    private DraftState? CurrentState => _activeState is { } state && Matches(state.Key) ? state : null;
    private bool Matches((string Server, string Owner) key) => _apiController.IsConnected
        && string.Equals(_apiController.UID, key.Owner, StringComparison.Ordinal)
        && ServiceMatches(_servers.CurrentApiUrl, key.Server)
        && ServiceMatches(_apiController.ConnectedServiceUri, key.Server);
    private static bool ServiceMatches(string? service, string normalized) => service != null
        && (service.AsSpan().TrimEnd('/').Equals(normalized.AsSpan(), StringComparison.Ordinal)
            || ServiceAddress.Equivalent(service, normalized));
    private DraftState RequireState() => CurrentState ?? throw new InvalidOperationException("Character data is not connected to its owner.");
    private RequestScope CaptureScope()
    {
        var epoch = Volatile.Read(ref _scopeEpoch);
        var state = RequireState();
        var connection = _apiController.BindCharaDataConnection(state.Key.Server, state.Key.Owner);
        if (epoch != Volatile.Read(ref _scopeEpoch)) throw new OperationCanceledException("Character-data owner changed.");
        return new(state, epoch, connection);
    }
    private bool IsCurrent(RequestScope request) => request.Epoch == Volatile.Read(ref _scopeEpoch)
        && ReferenceEquals(request.State, CurrentState) && request.Connection.IsCurrent;
    private void EnsureCurrent(RequestScope request)
    {
        if (!IsCurrent(request)) throw new OperationCanceledException("Character-data owner changed.");
    }
    private readonly SingleFlightCts _uploadCts = new();
    private long _refreshGeneration;

#if !DEBUG
    private static readonly TimeSpan CooldownDuration = TimeSpan.FromMinutes(1);
#else
    private static readonly TimeSpan CooldownDuration = TimeSpan.FromSeconds(5);
#endif

    public OwnCharaDataStore(ILogger<OwnCharaDataStore> logger, ApiController apiController,
        CharaDataFileHandler fileHandler, MetaInfoCache metaInfoCache, ServerRegistry servers)
    {
        _logger = logger;
        _apiController = apiController;
        _fileHandler = fileHandler;
        _metaInfoCache = metaInfoCache;
        _servers = servers;
    }

    public IDictionary<string, CharaDataFullExtendedDto> OwnCharaData => CurrentState?.Entries ?? EmptyData;
    public bool Initialized => CurrentState?.Initialized ?? false;
    public bool IsConnected => CurrentState != null;
    public int ServerEntryCount => CurrentState is { } state ? state.Entries.Count - state.Missing.Count : 0;
    public bool CreationOnCooldown => CurrentState?.CreationCooldown.IsActive == true;
    public bool CanCreateEntry => CurrentState is { Initialized: true } state && !DataCreation.IsRunning
        && Volatile.Read(ref state.CreationInFlight) == 0 && !state.CreationCooldown.IsActive
        && state.Entries.Count - state.Missing.Count < MaxCreatableCharaData;
    public int MaxCreatableCharaData { get; set; }
    public AsyncOp<List<CharaDataFullExtendedDto>> Download { get; } = new();
    public Cooldown Cooldown { get; } = new();
    public AsyncOp<(string Output, bool Success)> DataCreation { get; } = new();
    public AsyncOp CharaUpdate { get; } = new();
    public AsyncOp<(string Output, bool Success)> Upload { get; } = new();
    public ValueProgress<string>? UploadProgress { get; private set; }

    public Task<bool> Connect(CancellationToken token)
    {
        var key = (Server: ServiceAddress.Normalize(_apiController.ConnectedServiceUri ?? _servers.CurrentApiUrl), Owner: _apiController.UID);
        return Service.RunOnFrameworkAsync(() =>
        {
            if (token.IsCancellationRequested || !Matches(key)) return false;
            Disconnect();
            if (!_draftsByScope.TryGetValue(key, out var state))
                _draftsByScope[key] = state = new DraftState(key);
            state.Initialized = false;
            _activeState = state;
            return true;
        });
    }

    public void Disconnect()
    {
        _activeState = null;
        Interlocked.Increment(ref _scopeEpoch);
        Interlocked.Increment(ref _refreshGeneration);
        CancelOperations();
        Download.Reset();
        DataCreation.Reset();
        CharaUpdate.Reset();
        Upload.Reset();
        Cooldown.Clear();
        UploadProgress = null;
    }

    public CharaDataExtendedUpdateDto? GetUpdateDto(string id) => CurrentState?.Edits.GetValueOrDefault(id);

    public void CancelUpload() => _uploadCts.Cancel();

    public bool IsMissingDraft(string id) => CurrentState?.Missing.Contains(id) == true;

    public void DiscardMissingDraft(string id)
    {
        var state = CurrentState;
        if (state?.Missing.Remove(id) != true) return;
        state.Entries.Remove(id);
        state.Edits.Remove(id);
    }

    public async Task GetAllData(CancellationToken cancelToken)
    {
        if (cancelToken.IsCancellationRequested) return;
        var request = CaptureScope();
        var generation = Interlocked.Increment(ref _refreshGeneration);
        List<CharaDataFullExtendedDto> result;
        try
        {
            result = await Download.Run(async () =>
            {
                EnsureCurrent(request);
                var data = await request.Connection.GetOwn().ConfigureAwait(false);
                return data.OrderBy(u => u.CreatedDate).Select(k => new CharaDataFullExtendedDto(k)).ToList();
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not refresh own character data");
            return;
        }

        await Service.RunOnFrameworkAsync(() =>
        {
            if (!IsCurrent(request) || generation != Volatile.Read(ref _refreshGeneration) || cancelToken.IsCancellationRequested) return;
            request.State.Initialized = true;
            request.State.Missing.Clear();
            foreach (var existing in request.State.Entries.Values.ToList())
            {
                _metaInfoCache.Remove(existing.FullId);
                if (result.Exists(item => string.Equals(item.Id, existing.Id, StringComparison.Ordinal))) continue;
                if (request.State.Edits.TryGetValue(existing.Id, out var draft) && draft.HasChanges)
                    request.State.Missing.Add(existing.Id);
                else
                {
                    request.State.Entries.Remove(existing.Id);
                    request.State.Edits.Remove(existing.Id);
                }
            }
            foreach (var item in result)
            {
                request.State.Entries[item.Id] = item;
                if (!request.State.Edits.TryGetValue(item.Id, out var draft) || !draft.HasChanges)
                    request.State.Edits[item.Id] = new(item);
            }
            if (result.Count != 0) Cooldown.Trigger(CooldownDuration);
            _metaInfoCache.Distribute();
        }).ConfigureAwait(false);

        foreach (var item in result)
        {
            if (!IsCurrent(request) || generation != Volatile.Read(ref _refreshGeneration) || cancelToken.IsCancellationRequested) return;
            await _metaInfoCache.CacheOwn(item, () => IsCurrent(request) && generation == Volatile.Read(ref _refreshGeneration) && !cancelToken.IsCancellationRequested).ConfigureAwait(false);
        }
    }

    public void CreateCharaDataEntry(CancellationToken cancelToken)
    {
        if (cancelToken.IsCancellationRequested || !CanCreateEntry) return;
        var request = CaptureScope();
        if (Interlocked.CompareExchange(ref request.State.CreationInFlight, 1, 0) != 0) return;
        _ = DataCreation.Run(async () =>
        {
            try
            {
                EnsureCurrent(request);
                var result = await request.Connection.Create().ConfigureAwait(false);
                EnsureCurrent(request);
                if (result == null)
                    return ("Failed to create character data, see log for more information", false);
                await AddOrUpdateDto(result, request).ConfigureAwait(false);
                await Service.RunOnFrameworkAsync(() =>
                {
                    EnsureCurrent(request);
                    request.State.CreationCooldown.Trigger(TimeSpan.FromSeconds(10));
                }).ConfigureAwait(false);
                return ("Created Character Data", true);
            }
            finally { Interlocked.Exchange(ref request.State.CreationInFlight, 0); }
        });
    }

    public async Task DeleteCharaData(CharaDataFullExtendedDto dto)
    {
        var request = CaptureScope();
        if (!request.State.Entries.TryGetValue(dto.Id, out var existing) || !ReferenceEquals(existing, dto)) return;
        var accepted = await request.Connection.Delete(dto.Id).ConfigureAwait(false);
        await Service.RunOnFrameworkAsync(() =>
        {
            if (!accepted || !IsCurrent(request)) return;
            Interlocked.Increment(ref _refreshGeneration);
            request.State.Entries.Remove(dto.Id);
            request.State.Edits.Remove(dto.Id);
            request.State.Missing.Remove(dto.Id);
            _metaInfoCache.Remove(dto.FullId);
            _metaInfoCache.Distribute();
        }).ConfigureAwait(false);
    }

    public void SetAppearanceData(string dtoId)
    {
        var hasDto = _ownCharaData.TryGetValue(dtoId, out var dto);
        if (!hasDto || dto == null) return;

        var hasUpdateDto = _updateDtos.TryGetValue(dtoId, out var updateDto);
        if (!hasUpdateDto || updateDto == null) return;

        var request = CaptureScope();
        _ = Task.Run(async () =>
        {
            if (IsCurrent(request))
                await _fileHandler.UpdateCharaDataAsync(updateDto, () => IsCurrent(request)).ConfigureAwait(false);
        });
    }

    public void UploadAllCharaData()
    {
        var request = CaptureScope();
        var drafts = request.State.Edits.Values.Where(u => u.HasChanges && !request.State.Missing.Contains(u.Id)).ToArray();
        _ = Task.Run(async () =>
        {
            foreach (var draft in drafts)
            {
                if (!IsCurrent(request)) return;
                await CharaUpdate.Run(() => CharaUpdateAsync(draft, request)).ConfigureAwait(false);
            }
        });
    }

    public void UploadCharaData(string id)
    {
        var request = CaptureScope();
        if (request.State.Missing.Contains(id) || !request.State.Edits.TryGetValue(id, out var draft)) return;
        _ = CharaUpdate.Run(() => CharaUpdateAsync(draft, request));
    }

    public void UploadMissingFiles(string id)
    {
        var hasDto = _ownCharaData.TryGetValue(id, out var dto);
        if (!hasDto || dto == null) return;

        var request = CaptureScope();
        _ = Upload.Run(() => RestoreThenUpload(dto, request));
    }

    public async Task<(string Result, bool Success)> UploadFiles(List<GamePathEntry> missingFileList, Func<Task>? postUpload = null)
    {
        UploadProgress = new ValueProgress<string>();
        try
        {
            using var scope = _uploadCts.Begin();
            var missingFiles = await _fileHandler.UploadFiles([.. missingFileList.Select(k => k.HashOrFileSwap)], UploadProgress, scope.Token).ConfigureAwait(false);
            if (missingFiles.Any())
            {
                _logger.LogInformation("Failed to upload {files}", string.Join(", ", missingFiles));
                return (string.Format(CultureInfo.InvariantCulture,
                    "Upload failed: {0} missing or forbidden to upload local files.", missingFiles.Count), false);
            }

            if (postUpload != null)
                await postUpload.Invoke().ConfigureAwait(false);

            return ("Upload sucessful", true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during upload");
            if (ex is OperationCanceledException)
            {
                return ("Upload Cancelled", false);
            }
            return ("Error in upload, see log for more details", false);
        }
    }

    private async Task<(string Output, bool Success)> RestoreThenUpload(CharaDataFullExtendedDto dto, RequestScope request)
    {
        EnsureCurrent(request);
        var newDto = await request.Connection.Restore(dto.Id).ConfigureAwait(false);
        EnsureCurrent(request);
        if (newDto == null) return ("Could not restore character data. Retry to check it again.", false);

        await AddOrUpdateDto(newDto, request).ConfigureAwait(false);
        EnsureCurrent(request);
        _ = _ownCharaData.TryGetValue(dto.Id, out var extendedDto);

        if (!extendedDto!.HasMissingFiles)
        {
            return ("Restored successfully", true);
        }

        var missingFileList = extendedDto!.MissingFiles.ToList();
        var result = await UploadFiles(missingFileList, async () =>
        {
            EnsureCurrent(request);
            var newFilePaths = dto.FileGamePaths.ToList();
            foreach (var missing in missingFileList)
            {
                newFilePaths.Add(missing);
            }
            CharaDataUpdateDto updateDto = new(dto.Id)
            {
                FileGamePaths = newFilePaths
            };
            var res = await request.Connection.Update(updateDto).ConfigureAwait(false);
            await AddOrUpdateDto(res, request).ConfigureAwait(false);
        }).ConfigureAwait(false);

        return result;
    }

    private async Task CharaUpdateAsync(CharaDataExtendedUpdateDto editor, RequestScope request)
    {
        var submission = await Service.RunOnFrameworkAsync(() =>
        {
            EnsureCurrent(request);
            if (!request.State.Edits.TryGetValue(editor.Id, out var current) || !ReferenceEquals(editor, current)
                || request.State.Missing.Contains(editor.Id)) throw new OperationCanceledException("Character-data draft changed.");
            return (Patch: editor.BaseDto, Draft: editor.CaptureDraft());
        }).ConfigureAwait(false);
        if (submission.Patch.FileGamePaths != null)
        {
            var uploaded = await Upload.Run(() =>
            {
                EnsureCurrent(request);
                return UploadFiles(submission.Patch.FileGamePaths);
            }).ConfigureAwait(false);
            if (!uploaded.Success) throw new InvalidOperationException(uploaded.Output);
        }
        EnsureCurrent(request);
        var saved = await request.Connection.Update(submission.Patch).ConfigureAwait(false);
        EnsureCurrent(request);
        if (saved == null || !string.Equals(saved.Id, editor.Id, StringComparison.Ordinal))
            throw new InvalidOperationException("Character-data save was not confirmed.");
        await AddOrUpdateDto(saved, request, editor, submission.Draft).ConfigureAwait(false);
    }

    private async Task AddOrUpdateDto(CharaDataFullDto? dto, RequestScope request,
        CharaDataExtendedUpdateDto? submittedEditor = null, CharaDataUpdateDto? submittedDraft = null)
    {
        if (dto == null) return;
        CharaDataFullExtendedDto? accepted = null;
        await Service.RunOnFrameworkAsync(() =>
        {
            if (!IsCurrent(request)) return;
            if (submittedEditor != null && (request.State.Missing.Contains(dto.Id)
                || !request.State.Edits.TryGetValue(dto.Id, out var existingEditor) || !ReferenceEquals(existingEditor, submittedEditor))) return;
            if (!string.Equals(dto.Uploader.UID, request.State.Key.Owner, StringComparison.Ordinal))
                throw new InvalidDataException("Character data belongs to another owner.");
            Interlocked.Increment(ref _refreshGeneration);
            request.State.Missing.Remove(dto.Id);
            accepted = new(dto);
            request.State.Entries[dto.Id] = accepted;
            if (submittedEditor != null && submittedDraft != null
                && request.State.Edits.TryGetValue(dto.Id, out var current) && ReferenceEquals(current, submittedEditor))
                submittedEditor.Acknowledge(dto, submittedDraft);
            else if (!request.State.Edits.TryGetValue(dto.Id, out var draft) || !draft.HasChanges)
                request.State.Edits[dto.Id] = new(dto);
        }).ConfigureAwait(false);
        if (accepted != null)
            await _metaInfoCache.CacheOwn(accepted, () => IsCurrent(request)).ConfigureAwait(false);
    }

    public void CancelOperations()
    {
        _uploadCts.Cancel();
    }

    public IEnumerable<Task> GetKnownTasks()
    {
        Task?[] tasks = [Download.Task, DataCreation.Task, CharaUpdate.Task, Upload.Task];
        return tasks.Where(task => task is { IsCompleted: false }).Cast<Task>();
    }

    public void Dispose()
    {
        Disconnect();
        _draftsByScope.Clear();
        _uploadCts.Dispose();
    }
}
