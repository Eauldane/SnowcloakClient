using Microsoft.Extensions.Logging;
using Snowcloak.API.Data;
using Snowcloak.API.Dto.Files;
using Snowcloak.API.Routes;
using Snowcloak.CacheFile;
using Snowcloak.FileCache;
using Snowcloak.PlayerData.Handlers;
using Snowcloak.Services;
using Snowcloak.Services.Mediator;
using Snowcloak.Infrastructure.Transfers;
using Snowcloak.Utils;
using Snowcloak.WebAPI.Files.Models;
using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Http.Json;

namespace Snowcloak.WebAPI.Files;

public sealed partial class FileDownloadManager : DisposableMediatorSubscriberBase
{
    private const int DownloadBufferSize = 256 * 1024;
    private readonly FileCacheManager _fileDbManager;
    private readonly FileTransferOrchestrator _orchestrator;
    private readonly IFileDownloadTransport _transport;
    private readonly DownloadStatusStore _statusStore;
    private readonly UsageStatisticsService _usageStatisticsService;
    private readonly FileDownloadNegativeCache _negativeCache;
    private readonly Lazy<Snowcloak.FileRepair.FileRepairService> _repairService;
    private Snowcloak.FileRepair.FileRepairService Repair => _repairService.Value;
    private readonly ConcurrentDictionary<ThrottledStream, byte> _activeDownloadStreams = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenRegistration> _repairLeases = new();
    private Snowcloak.API.Dto.FileRepair.FileRepairRequest? _downloadRepairContext;
    private List<DownloadFileTransfer> _currentDownloads = [];
    private Dictionary<string, FileDownloadNegativeEntry> _preflightUnavailable = new(StringComparer.OrdinalIgnoreCase);

    public FileDownloadManager(ILogger<FileDownloadManager> logger, SnowMediator mediator,
        FileTransferOrchestrator orchestrator, IFileDownloadTransport transport,
        DownloadStatusStore statusStore, FileCacheManager fileCacheManager, UsageStatisticsService usageStatisticsService,
        FileDownloadNegativeCache negativeCache, Lazy<Snowcloak.FileRepair.FileRepairService> repair) : base(logger, mediator)
    {
        _orchestrator = orchestrator;
        _transport = transport;
        _statusStore = statusStore;
        _fileDbManager = fileCacheManager;
        _usageStatisticsService = usageStatisticsService;
        _negativeCache = negativeCache; _repairService = repair;

        Mediator.Subscribe<DownloadLimitChangedMessage>(this, _ =>
        {
            if (_activeDownloadStreams.IsEmpty)
            {
                return;
            }

            var newLimit = _orchestrator.DownloadLimitPerSlot();
            LogDownloadLimitChanged(Logger, newLimit);
            foreach (var stream in _activeDownloadStreams.Keys)
            {
                stream.BandwidthLimit = newLimit;
            }
        });
    }

    private string _availabilityScope = string.Empty;

    public bool IsHashForbidden(string hash)
        => _negativeCache.TryGet(_availabilityScope, hash, out var entry)
           && entry.Reason == FileDownloadNegativeReason.Forbidden;

    public async Task<List<DownloadFileTransfer>> InitiateDownloadList(GameObjectHandler gameObjectHandler,
        IReadOnlyCollection<FileReplacementData> fileReplacement, CancellationToken ct, bool revalidateMissing = false, Snowcloak.API.Dto.FileRepair.FileRepairRequest? repairContext = null)
    {
        ArgumentNullException.ThrowIfNull(gameObjectHandler);
        ArgumentNullException.ThrowIfNull(fileReplacement);
        var catalogue = _orchestrator.FilesCdnUri ?? throw new InvalidOperationException("File transfers are not initialized.");
        var scope = catalogue.AbsoluteUri;
        _availabilityScope = scope;
        LogDownloadStart(Logger, gameObjectHandler.Name);
        if (repairContext != null) _downloadRepairContext = repairContext;
        var requestedHashes = fileReplacement.Select(file => file.Hash).Distinct(StringComparer.Ordinal).ToList();
        if (revalidateMissing)
        {
            foreach (var hash in requestedHashes)
            {
                if (_negativeCache.TryGet(scope, hash, out var entry) && entry.Reason == FileDownloadNegativeReason.TemporarilyUnavailable)
                    _negativeCache.Clear(scope, hash);
                else
                    _negativeCache.ClearMissing(scope, hash);
            }
        }
        _preflightUnavailable = requestedHashes
            .Select(hash => _negativeCache.TryGet(scope, hash, out var entry) ? entry : null)
            .Where(entry => entry != null)
            .ToDictionary(entry => entry!.Hash, entry => entry!, StringComparer.OrdinalIgnoreCase);
        var eligibleHashes = requestedHashes.Where(hash => !_preflightUnavailable.ContainsKey(hash)).ToList();
        var fileInfo = eligibleHashes.Count == 0
            ? []
            : await FilesGetSizes(eligibleHashes, catalogue, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (_orchestrator.FilesCdnUri != catalogue) throw new OperationCanceledException("The file catalogue changed during preflight.");
        var returnedHashes = fileInfo.Select(file => file.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var missingHash in eligibleHashes.Where(hash => !returnedHashes.Contains(hash)))
        {
            var entry = _negativeCache.Record(scope, missingHash, FileDownloadNegativeReason.Missing, TimeSpan.FromMinutes(10),
                "The requested file is not available on the server. Snowcloak will check again later.");
            _preflightUnavailable[entry.Hash] = entry;
        }

        foreach (var dto in fileInfo.Where(file => file.IsForbidden))
        {
            _orchestrator.AddForbiddenTransfer(new ForbiddenTransfer(dto.Hash, dto.ForbiddenBy, ForbiddenTransferKind.Download));
            var entry = _negativeCache.Record(scope, dto.Hash, FileDownloadNegativeReason.Forbidden, TimeSpan.FromMinutes(30),
                "The requested file is blocked from transfer.");
            _preflightUnavailable[entry.Hash] = entry;
        }

        foreach (var dto in fileInfo.Where(file => !file.FileExists && !file.IsForbidden))
        {
            var entry = _negativeCache.Record(scope, dto.Hash, FileDownloadNegativeReason.Missing, TimeSpan.FromMinutes(10),
                "The requested file is not available on the server. Snowcloak will check again later.");
            _preflightUnavailable[entry.Hash] = entry;
        }

        var repairHashes = _preflightUnavailable.Values.Where(e => e.Reason == FileDownloadNegativeReason.Missing).Select(e => e.Hash).ToArray();
        if (repairContext != null && repairHashes.Length > 0)
        {
            repairContext.OperationId = Guid.NewGuid(); repairContext.Hashes = repairHashes;
            bool held = false;
            try
            {
                using var recovering = _statusStore.Begin(gameObjectHandler, repairContext.ContextId);
                recovering.AddGroup("File recovery", 0, repairHashes.Length).SetStatus(DownloadStatus.Recovering);
                var repaired = await Repair.WaitAsync(repairContext, null, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (_orchestrator.FilesCdnUri != catalogue) throw new OperationCanceledException("The file catalogue changed during repair.");
                if (repaired.Any(s => s.State == Snowcloak.API.Dto.FileRepair.FileRepairState.Complete))
                {
                    var downloads = await InitiateDownloadList(gameObjectHandler, fileReplacement, ct, true).ConfigureAwait(false);
                    if (downloads.Count > 0)
                    {
                        var operationId = repairContext.OperationId;
                        _repairLeases[operationId] = ct.Register(() => _ = ReleaseRepairAsync(operationId));
                        ct.ThrowIfCancellationRequested(); held = true;
                    }
                    return downloads;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Logger.LogDebug(ex, "Missing file repair deferred"); }
            finally { if (!held) await ReleaseRepairAsync(repairContext.OperationId).ConfigureAwait(false); }
        }

        _currentDownloads = fileInfo
            .Select(dto => new DownloadFileTransfer(dto) { ServiceScope = scope })
            .Where(transfer => transfer.CanBeTransferred)
            .GroupBy(transfer => transfer.Hash, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
        return _currentDownloads;
    }

    public async Task DownloadFiles(GameObjectHandler gameObject, IReadOnlyCollection<FileReplacementData> fileReplacementDto,
        CancellationToken ct, string? uid = null)
    {
        using var restoreAdmission = Snowcloak.Core.EnvironmentSnapshots.SnapshotExclusion.Enter(ct);
        ct = restoreAdmission.Token;
        ArgumentNullException.ThrowIfNull(gameObject);
        ArgumentNullException.ThrowIfNull(fileReplacementDto);
        var repairOperations = _repairLeases.Keys.ToHashSet();
        var context = _downloadRepairContext;
        Mediator.Publish(new HaltScanMessage(nameof(DownloadFiles)));
        try
        {
            await DownloadFilesInternal(gameObject, fileReplacementDto, uid, ct).ConfigureAwait(false);
            var lateMissing = _currentDownloads.Where(t => _negativeCache.TryGet(t.ServiceScope, t.Hash, out var entry)
                && entry.Reason is FileDownloadNegativeReason.Missing or FileDownloadNegativeReason.TemporarilyUnavailable).Select(t => t.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (context != null &&  lateMissing.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var retry = new Snowcloak.API.Dto.FileRepair.FileRepairRequest { Context = context.Context, ContextId = context.ContextId, Audience = context.Audience };
                var replacements = fileReplacementDto.Where(f => lateMissing.Contains(f.Hash)).ToArray();
                await InitiateDownloadList(gameObject, replacements, ct, true, retry).ConfigureAwait(false);
                if (retry.OperationId != Guid.Empty) repairOperations.Add(retry.OperationId);
                await DownloadFilesInternal(gameObject, replacements, uid, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            foreach (var operation in repairOperations) await ReleaseRepairAsync(operation).ConfigureAwait(false);
            Mediator.Publish(new ResumeScanMessage(nameof(DownloadFiles)));
        }
    }

    private async Task ReleaseRepairAsync(Guid operation)
    {
        if (_repairLeases.TryRemove(operation, out var registration)) registration.Dispose();
        await Repair.ReleaseAsync(operation).ConfigureAwait(false);
    }
    protected override void Dispose(bool disposing)
    {
        foreach (var stream in _activeDownloadStreams.Keys)
        {
            try
            {
                stream.Dispose();
            }
            catch (IOException ex)
            {
                LogDisposeError(Logger, ex);
            }
        }

        _activeDownloadStreams.Clear();
        foreach (var operation in _repairLeases.Keys) _ = ReleaseRepairAsync(operation);
        base.Dispose(disposing);
    }

    private async Task DownloadFilesInternal(GameObjectHandler gameObjectHandler, IReadOnlyCollection<FileReplacementData> replacements,
        string? uid, CancellationToken ct)
    {
        var expectedExtensionByHash = replacements
            .GroupBy(replacement => replacement.Hash, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => SupportedFileTypes.GetCacheExtension(group.SelectMany(replacement => replacement.GamePaths)),
                StringComparer.OrdinalIgnoreCase);
        var downloadGroups = _currentDownloads.GroupBy(GetDownloadGroupKey, StringComparer.Ordinal).ToList();

        using var download = _statusStore.Begin(gameObjectHandler, uid);
        var unavailable = new ConcurrentDictionary<string, FileDownloadNegativeEntry>(_preflightUnavailable, StringComparer.OrdinalIgnoreCase);
        if (!unavailable.IsEmpty)
        {
            var message = unavailable.Values.FirstOrDefault(entry => entry.Reason != FileDownloadNegativeReason.Missing)?.Message
                ?? string.Empty;
            download.AddGroup("Unavailable", 0, unavailable.Count).SetUnavailable(message);
        }
        var groupHandles = downloadGroups.ToDictionary(group => group.Key,
            group => download.AddGroup(group.Key, group.Sum(transfer => transfer.Total), group.Count()),
            StringComparer.Ordinal);

        await Parallel.ForEachAsync(_currentDownloads, new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, _currentDownloads.Count),
            CancellationToken = ct,
        }, async (transfer, token) =>
        {
            var groupHandle = groupHandles[GetDownloadGroupKey(transfer)];
            var tempPath = _fileDbManager.GetTemporaryCacheFilePath(Guid.NewGuid().ToString("N"), "scf");
            try
            {
                await DownloadAndExtractAsync(transfer, expectedExtensionByHash[transfer.Hash], groupHandle, tempPath, token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (FileDownloadUnavailableException ex)
            {
                unavailable.TryAdd(transfer.Hash, ex.Entry);
                groupHandle.SetUnavailable(ex.Entry.Reason == FileDownloadNegativeReason.Missing ? string.Empty : ex.Entry.Message);
                LogDownloadError(Logger, ex, transfer.Hash, gameObjectHandler.Name);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                LogDownloadError(Logger, ex, transfer.Hash, gameObjectHandler.Name);
            }
            finally
            {
                TryDeleteFile(tempPath);
            }
        }).ConfigureAwait(false);

        if (!unavailable.IsEmpty)
        {
            var actionableUnavailable = unavailable.Values
                .Where(entry => entry.Reason != FileDownloadNegativeReason.Missing)
                .ToList();
            if (actionableUnavailable.Count > 0)
            {
                var reasons = string.Join(" ", actionableUnavailable.Select(entry => entry.Message).Distinct(StringComparer.Ordinal).Take(2));
                Mediator.Publish(new NotificationMessage("Some files are temporarily unavailable",
                    $"{actionableUnavailable.Count} file(s) could not be downloaded. {reasons}",
                    Configuration.Models.NotificationType.Warning, TimeSpan.FromSeconds(8)));
            }
        }

        LogDownloadEnd(Logger, gameObjectHandler.Name);
    }

    private async Task DownloadAndExtractAsync(DownloadFileTransfer transfer, string expectedExtension,
        DownloadStatusStore.DownloadGroupHandle groupHandle, string tempPath, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            long attemptBytes = 0;
            try
            {
                groupHandle.SetStatus(DownloadStatus.WaitingForSlot);
                await _orchestrator.WaitForDownloadSlotAsync(ct).ConfigureAwait(false);
                long downloadedBytes;
                try
                {
                    downloadedBytes = await DownloadToFileAsync(transfer, groupHandle, tempPath, bytes =>
                    {
                        attemptBytes += bytes;
                        groupHandle.AddBytes(bytes);
                    }, ct).ConfigureAwait(false);
                }
                finally
                {
                    _orchestrator.ReleaseDownloadSlot();
                }

                groupHandle.SetStatus(DownloadStatus.WaitingForDecompression);
                await _orchestrator.WaitForDecompressionSlotAsync(ct).ConfigureAwait(false);
                try
                {
                    groupHandle.SetStatus(DownloadStatus.Decompressing);
                    var input = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await using (input.ConfigureAwait(false))
                    {
                        var extractedPath = await ExtractScfToCacheAsync(input, transfer.Hash, expectedExtension, ct).ConfigureAwait(false);
                        LogExtracted(Logger, transfer.Hash, downloadedBytes, extractedPath);
                        PersistFileToStorage(transfer.Hash, extractedPath, downloadedBytes);
                    }
                }
                finally
                {
                    _orchestrator.ReleaseDecompressionSlot();
                }

                _negativeCache.Clear(transfer.ServiceScope, transfer.Hash);
                groupHandle.MarkFileTransferred();
                _usageStatisticsService.RecordDownloadedBytes(downloadedBytes);
                return;
            }
            catch (Exception ex) when (attempt == 0
                                       && ex is IOException or HttpRequestException
                                       && ex is not FileDownloadUnavailableException)
            {
                groupHandle.AddBytes(-attemptBytes);
                TryDeleteFile(tempPath);
                LogDownloadError(Logger, ex, transfer.Hash, "whole-file retry");
            }
        }
    }

    private async Task<long> DownloadToFileAsync(DownloadFileTransfer transfer, DownloadStatusStore.DownloadGroupHandle groupHandle,
        string tempPath, Action<int> reportBytes, CancellationToken ct)
    {
        var response = await _transport.OpenAsync(new DownloadFileRequest(transfer.DownloadUri, transfer.Hash, transfer.Total, transfer.ServiceScope),
            groupHandle.SetStatus, ct).ConfigureAwait(false);
        await using (response.ConfigureAwait(false))
        {
            var directory = Path.GetDirectoryName(tempPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (output.ConfigureAwait(false))
            {
                var limit = _orchestrator.DownloadLimitPerSlot();
                LogStartingDownload(Logger, limit, tempPath);
                var throttled = new ThrottledStream(response.Stream, limit);
                _activeDownloadStreams.TryAdd(throttled, 0);
                try
                {
                    await CopyToFileAsync(throttled, output, reportBytes, ct).ConfigureAwait(false);
                }
                finally
                {
                    _activeDownloadStreams.TryRemove(throttled, out _);
                    await throttled.DisposeAsync().ConfigureAwait(false);
                }
            }

            var encodedLength = new FileInfo(tempPath).Length;
            if (response.ReportedTotalBytes is { } expectedLength && encodedLength != expectedLength)
            {
                throw new InvalidDataException($"The downloaded file length was {encodedLength}, expected {expectedLength}.");
            }
            return encodedLength;
        }
    }

    private static async Task<long> CopyToFileAsync(Stream source, Stream destination,
        Action<int> reportBytes, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(DownloadBufferSize);
        long total = 0;
        try
        {
            int bytesRead;
            while ((bytesRead = await source.ReadAsync(buffer.AsMemory(0, DownloadBufferSize), ct).ConfigureAwait(false)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                reportBytes(bytesRead);
                total += bytesRead;
            }

            await destination.FlushAsync(ct).ConfigureAwait(false);
            return total;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<string> ExtractScfToCacheAsync(Stream scfStream, string expectedHash, string expectedExtension,
        CancellationToken ct)
    {
        var start = scfStream.Position;
        var header = ScfFile.ReadHeader(scfStream, ScfReadLimits.Default);

        var actualExtension = header.FileExtension.ToString();
        if (!string.Equals(actualExtension, expectedExtension, StringComparison.OrdinalIgnoreCase))
        {
            LogExtractedExtensionMismatch(Logger, actualExtension, expectedExtension, expectedHash);
        }

        scfStream.Position = start;
        var finalPath = _fileDbManager.GetCacheFilePath(expectedHash, actualExtension);
        long? representationLength = scfStream.CanSeek ? scfStream.Length - start : null;
        await ClientScfIngestion.ValidateAndExtractAsync(scfStream, finalPath, expectedHash,
            representationLength, ct).ConfigureAwait(false);
        return finalPath;
    }

    private async Task<List<DownloadFileDto>> FilesGetSizes(List<string> hashes, Uri catalogue, CancellationToken ct)
    {
        if (!_orchestrator.IsInitialized)
        {
            throw new InvalidOperationException("FileTransferManager is not initialised");
        }

        using var response = await _orchestrator.SendRequestAsync(HttpMethod.Post,
            SnowFiles.ServerFilesGetSizesFullPath(catalogue, _orchestrator.PreferredDownloadTypeQueryValue()),
            hashes, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<DownloadFileDto>>(cancellationToken: ct).ConfigureAwait(false) ?? [];
    }

    private void PersistFileToStorage(string fileHash, string filePath, long compressedSize)
    {
        try
        {
            var entry = _fileDbManager.CreateCacheEntry(filePath, fileHash);
            if (entry != null)
            {
                entry.CompressedSize = compressedSize;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            LogCacheEntryError(Logger, ex);
        }
    }

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogTemporaryDeleteError(Logger, ex, path);
        }
    }

    private static string GetDownloadGroupKey(DownloadFileTransfer transfer) =>
        transfer.DownloadUri.Host + ":" + transfer.DownloadUri.Port;

    [LoggerMessage(Level = LogLevel.Trace, Message = "Starting download with a speed limit of {limit} to {tempPath}")]
    private static partial void LogStartingDownload(ILogger logger, long limit, string tempPath);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Extracted extension {ext} differs from expected {expectedExt} for {hash}")]
    private static partial void LogExtractedExtensionMismatch(ILogger logger, string ext, string expectedExt, string hash);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Extracted {file}:{length} => {dest}")]
    private static partial void LogExtracted(ILogger logger, string file, long length, string dest);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Setting new download speed limit to {Limit}")]
    private static partial void LogDownloadLimitChanged(ILogger logger, long limit);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Download start: {Id}")]
    private static partial void LogDownloadStart(ILogger logger, string id);

    [LoggerMessage(Level = LogLevel.Error, Message = "Error downloading {Hash} for {Id}")]
    private static partial void LogDownloadError(ILogger logger, Exception exception, string hash, string id);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Download end: {Id}")]
    private static partial void LogDownloadEnd(ILogger logger, string id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Error creating cache entry")]
    private static partial void LogCacheEntryError(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Could not delete temporary download file {Path}")]
    private static partial void LogTemporaryDeleteError(ILogger logger, Exception exception, string path);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Error disposing active download stream")]
    private static partial void LogDisposeError(ILogger logger, Exception exception);
}
