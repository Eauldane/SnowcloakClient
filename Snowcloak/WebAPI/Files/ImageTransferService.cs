using System.Collections.Concurrent;
using Blake3;
using Snowcloak.Configuration;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Data.Enum;
using Snowcloak.API.Dto.Files;
using Snowcloak.API.Routes;

namespace Snowcloak.WebAPI.Files;

public sealed partial class ImageTransferService : IDisposable
{
    private static readonly TimeSpan InitialFetchRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaximumFetchRetryDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ImageRequestTimeout = TimeSpan.FromSeconds(100);

    private readonly FileTransferOrchestrator _orchestrator;
    private readonly ILogger<ImageTransferService> _logger;
    private readonly ConcurrentDictionary<string, byte[]> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ImageFetchFailure> _fetchFailures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _disposeToken;
    private readonly string _draftImageDirectory;

    public ImageTransferService(ILogger<ImageTransferService> logger, FileTransferOrchestrator orchestrator, SnowcloakConfigService configService)
    {
        _logger = logger;
        _orchestrator = orchestrator;
        _disposeToken = _disposeCts.Token;
        _draftImageDirectory = Path.Combine(configService.ConfigurationDirectory, "rp-profile-draft-images");
    }

    public async Task<ImageUploadReplyDto?> UploadImageAsync(byte[] imageData, ImageKind kind, CancellationToken token)
    {
        if (!_orchestrator.IsInitialized) throw new InvalidOperationException("File transfer is not initialised.");

        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(token, _disposeToken);
        requestCts.CancelAfter(ImageRequestTimeout);
        var requestToken = requestCts.Token;
        using var content = new ByteArrayContent(imageData);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        using var response = await _orchestrator.SendRequestAsync(HttpMethod.Post,
            SnowFiles.ImageUploadFullPath(_orchestrator.FilesCdnUri!, kind), content, requestToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(requestToken).ConfigureAwait(false);
            _logger.LogWarning("Image upload failed with {status}: {body}", response.StatusCode, body);
            throw new ImageUploadException(DescribeUploadFailure(response.StatusCode, body));
        }

        var reply = await response.Content.ReadFromJsonAsync<ImageUploadReplyDto>(cancellationToken: requestToken).ConfigureAwait(false);
        if (reply != null && !string.IsNullOrEmpty(reply.Hash))
        {
            var normalized = reply.Hash.ToUpperInvariant();
            if (normalized.Length != 64 || !normalized.All(char.IsAsciiHexDigit))
                throw new ImageUploadException("The image service returned an invalid image hash.");
            _fetchFailures.TryRemove(normalized, out _);
            if (MatchesHash(imageData, normalized))
                _cache[normalized] = imageData;
            else if (!_cache.ContainsKey(normalized))
                await FetchAndCacheAsync(normalized, requestToken).ConfigureAwait(false);
        }

        return reply;
    }

    private static string DescribeUploadFailure(HttpStatusCode status, string? body)
    {
        return status switch
        {
            HttpStatusCode.RequestEntityTooLarge => "That image is too large to upload. Use a smaller PNG.",
            HttpStatusCode.BadRequest when !string.IsNullOrWhiteSpace(body) && !LooksLikeHtml(body) => body!.Trim(),
            HttpStatusCode.BadRequest => "That image could not be accepted. Make sure it is a valid PNG.",
            HttpStatusCode.NotFound => "The image service is unavailable right now. Please try again later.",
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "You are not authorised to upload images. Reconnect and try again.",
            _ => $"The image upload failed ({(int)status}). Please try again later.",
        };
    }

    private static bool LooksLikeHtml(string body)
        => body.TrimStart().StartsWith('<');

    public bool TryGetImage(string? hash, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(hash) || hash.Length != 64 || !hash.All(char.IsAsciiHexDigit))
        {
            return false;
        }

        var normalized = hash.ToUpperInvariant();
        if (_cache.TryGetValue(normalized, out var cached))
        {
            bytes = cached;
            return cached.Length > 0;
        }

        if (_fetchFailures.TryGetValue(normalized, out var failure)
            && failure.RetryAfterUtc > DateTimeOffset.UtcNow)
        {
            return false;
        }

        TriggerFetch(normalized);
        return false;
    }

    public async Task SaveDraftImageSourceAsync(string hash, byte[] source, CancellationToken token)
    {
        if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit))
            throw new ArgumentException("The image service returned an bad hash.", nameof(hash));
        var normalized = hash.ToUpperInvariant();
        await WriteDraftFileAsync(Path.Combine(_draftImageDirectory, normalized + ".png"), source, token).ConfigureAwait(false);
        if (_cache.TryGetValue(normalized, out var stored))
            await TrySaveDraftPreviewAsync(normalized, stored, token).ConfigureAwait(false);
    }

    private void TriggerFetch(string hash)
    {
        if (_disposeToken.IsCancellationRequested || !_inFlight.TryAdd(hash, 0))
            return;
        _ = Task.Run(async () =>
        {
            try { await FetchAndCacheAsync(hash, _disposeToken).ConfigureAwait(false); }
            finally { _inFlight.TryRemove(hash, out _); }
        });
    }

    private async Task FetchAndCacheAsync(string hash, CancellationToken token)
    {
        try
        {
            var bytes = await ReadDraftPreviewAsync(hash, token).ConfigureAwait(false);
            var downloaded = bytes == null;
            bytes ??= await DownloadAsync(hash, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (bytes is { Length: > 0 })
            {
                _cache[hash] = bytes;
                _fetchFailures.TryRemove(hash, out _);
                if (downloaded) await TrySaveDraftPreviewAsync(hash, bytes, token).ConfigureAwait(false);
            }
            else
                RecordFetchFailure(hash);
        }
        catch (Exception ex)
        {
            if (_disposeToken.IsCancellationRequested) return;
            _logger.LogWarning(ex, "Could not download image {hash}", hash);
            RecordFetchFailure(hash);
        }
    }

    private async Task<byte[]?> ReadDraftPreviewAsync(string hash, CancellationToken token)
    {
        foreach (var suffix in new[] { ".preview.png", ".png" })
        {
            var path = Path.Combine(_draftImageDirectory, hash + suffix);
            try
            {
                if (!File.Exists(path) || new FileInfo(path).Length > 8 * 1024 * 1024) continue;
                var bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
                if (MatchesHash(bytes, hash)) return bytes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not read draft image preview {hash}", hash);
            }
        }
        return null;
    }

    private async Task TrySaveDraftPreviewAsync(string hash, byte[] stored, CancellationToken token)
    {
        var source = Path.Combine(_draftImageDirectory, hash + ".png");
        var preview = Path.Combine(_draftImageDirectory, hash + ".preview.png");
        if (!File.Exists(source) && !File.Exists(preview)) return;
        try { await WriteDraftFileAsync(preview, stored, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not save draft image preview {hash}", hash);
        }
    }

    private static async Task WriteDraftFileAsync(string path, byte[] bytes, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, token).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static bool MatchesHash(byte[] bytes, string hash)
        => string.Equals(Hasher.Hash(bytes).ToString(), hash, StringComparison.OrdinalIgnoreCase);

    private async Task<byte[]?> DownloadAsync(string hash, CancellationToken token)
    {
        if (!_orchestrator.IsInitialized) return null;

        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(token, _disposeToken);
        requestCts.CancelAfter(ImageRequestTimeout);
        var requestToken = requestCts.Token;
        using var response = await _orchestrator.SendRequestAsync(HttpMethod.Get,
            SnowFiles.ImageGetFullPath(_orchestrator.FilesCdnUri!, hash), requestToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            LogImageDownloadFailed(_logger, hash, response.StatusCode);
            return null;
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(requestToken).ConfigureAwait(false);
        if (!MatchesHash(bytes, hash)) throw new InvalidDataException("The downloaded image may be corrupted.");
        return bytes;
    }

    private void RecordFetchFailure(string hash)
    {
        var now = DateTimeOffset.UtcNow;
        _fetchFailures.AddOrUpdate(
            hash,
            _ => new ImageFetchFailure(1, now + InitialFetchRetryDelay),
            (_, previous) =>
            {
                var attempts = Math.Min(previous.Attempts + 1, 6);
                var delaySeconds = Math.Min(
                    InitialFetchRetryDelay.TotalSeconds * Math.Pow(2, attempts - 1),
                    MaximumFetchRetryDelay.TotalSeconds);
                return new ImageFetchFailure(attempts, now + TimeSpan.FromSeconds(delaySeconds));
            });
    }

    public void Dispose()
    {
        _disposeCts.Cancel();
        _disposeCts.Dispose();
    }

    private readonly record struct ImageFetchFailure(int Attempts, DateTimeOffset RetryAfterUtc);

    [LoggerMessage(EventId = 0, Level = LogLevel.Warning, Message = "Image download {Hash} failed with {Status}")]
    private static partial void LogImageDownloadFailed(ILogger logger, string hash, HttpStatusCode status);
}

public sealed class ImageUploadException : Exception
{
    public ImageUploadException(string message) : base(message)
    {
    }
}
