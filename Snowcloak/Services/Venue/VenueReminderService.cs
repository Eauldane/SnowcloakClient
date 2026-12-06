using Dalamud.Game.Text;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Dto.Venue;
using Snowcloak.Configuration;
using Snowcloak.Configuration.Models;
using Snowcloak.Core.Venue;
using Snowcloak.WebAPI;
using System.Globalization;

namespace Snowcloak.Services.Venue;

public sealed class VenueReminderService : IHostedService, IDisposable
{
    private static readonly TimeSpan ReminderWindow = TimeSpan.FromHours(1);
    private static readonly TimeSpan DefaultRunningWindow = TimeSpan.FromHours(3);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan SentReminderRetention = TimeSpan.FromDays(2);

    private readonly ILogger<VenueReminderService> _logger;
    private readonly ApiController _apiController;
    private readonly VenueStateConfigService _venueStateConfig;
    private readonly IChatGui _chatGui;
    private readonly Lock _syncRoot = new();
    private readonly CancellationTokenSource _cancellationTokenSource = new();
    private sealed record SentReminder(DateTime StartsAtUtc, DateTime EndsAtUtc);
    private readonly Dictionary<Guid, SentReminder> _sentReminderByAd = [];
    private Task? _runTask;

    public VenueReminderService(ILogger<VenueReminderService> logger, ApiController apiController,
        VenueStateConfigService venueStateConfig, IChatGui chatGui)
    {
        _logger = logger;
        _apiController = apiController;
        _venueStateConfig = venueStateConfig;
        _chatGui = chatGui;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _runTask = Task.Run(RunAsync, _cancellationTokenSource.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _cancellationTokenSource.CancelAsync().ConfigureAwait(false);
        if (_runTask == null)
        {
            return;
        }

        try
        {
            await _runTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_cancellationTokenSource.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            // ignored
        }
    }

    public void Dispose()
    {
        _cancellationTokenSource.Dispose();
    }

    public IReadOnlyList<VenueReminderBookmark> GetBookmarks()
    {
        lock (_syncRoot)
        {
            return [.. GetBookmarkListUnsafe()
                .OrderBy(bookmark => bookmark.Scope)
                .ThenBy(bookmark => bookmark.VenueName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(bookmark => bookmark.CreatedAtUtc)
                .Select(CloneBookmark)];
        }
    }

    public bool IsVenueBookmarked(Guid venueId)
    {
        lock (_syncRoot)
        {
            return GetBookmarkListUnsafe().Any(bookmark =>
                bookmark.Scope == VenueReminderBookmarkScope.Venue && bookmark.VenueId == venueId);
        }
    }

    public bool IsEventBookmarked(Guid adId)
    {
        lock (_syncRoot)
        {
            return GetBookmarkListUnsafe().Any(bookmark =>
                bookmark.Scope == VenueReminderBookmarkScope.Event && bookmark.AdvertisementId == adId);
        }
    }

    public bool AddVenueBookmark(VenueRegistryEntryDto venue)
    {
        if (venue.Id == Guid.Empty)
            return false;

        lock (_syncRoot)
        {
            var bookmarks = GetBookmarkListUnsafe();
            var existing = bookmarks.FirstOrDefault(bookmark =>
                bookmark.Scope == VenueReminderBookmarkScope.Venue && bookmark.VenueId == venue.Id);
            if (existing != null)
            {
                existing.VenueName = NormalizeVenueName(venue.VenueName);
                SaveBookmarksUnsafe();
                return false;
            }

            bookmarks.Add(new VenueReminderBookmark()
            {
                Scope = VenueReminderBookmarkScope.Venue,
                VenueId = venue.Id,
                VenueName = NormalizeVenueName(venue.VenueName)
            });
            SaveBookmarksUnsafe();
            return true;
        }
    }

    public bool AddEventBookmark(VenueRegistryEntryDto venue, VenueAdvertisementDto ad)
    {
        if (venue.Id == Guid.Empty || ad.Id == Guid.Empty)
            return false;

        lock (_syncRoot)
        {
            var bookmarks = GetBookmarkListUnsafe();
            var existing = bookmarks.FirstOrDefault(bookmark =>
                bookmark.Scope == VenueReminderBookmarkScope.Event && bookmark.AdvertisementId == ad.Id);
            if (existing != null)
            {
                existing.VenueId = venue.Id;
                existing.VenueName = NormalizeVenueName(venue.VenueName);
                existing.EventSummary = BuildEventSummary(ad);
                existing.StartsAtUtc = ad.StartsAt;
                SaveBookmarksUnsafe();
                return false;
            }

            bookmarks.Add(new VenueReminderBookmark()
            {
                Scope = VenueReminderBookmarkScope.Event,
                VenueId = venue.Id,
                VenueName = NormalizeVenueName(venue.VenueName),
                AdvertisementId = ad.Id,
                EventSummary = BuildEventSummary(ad),
                StartsAtUtc = ad.StartsAt
            });
            SaveBookmarksUnsafe();
            return true;
        }
    }

    public bool RemoveVenueBookmark(Guid venueId)
    {
        if (venueId == Guid.Empty)
            return false;

        lock (_syncRoot)
        {
            var bookmarks = GetBookmarkListUnsafe();
            var removedCount = bookmarks.RemoveAll(bookmark =>
                bookmark.Scope == VenueReminderBookmarkScope.Venue && bookmark.VenueId == venueId);
            if (removedCount == 0)
                return false;

            SaveBookmarksUnsafe();
            return true;
        }
    }

    public bool RemoveEventBookmark(Guid adId)
    {
        if (adId == Guid.Empty)
            return false;

        lock (_syncRoot)
        {
            var bookmarks = GetBookmarkListUnsafe();
            var removedCount = bookmarks.RemoveAll(bookmark =>
                bookmark.Scope == VenueReminderBookmarkScope.Event && bookmark.AdvertisementId == adId);
            if (removedCount == 0)
                return false;

            SaveBookmarksUnsafe();
            return true;
        }
    }

    public bool RemoveBookmark(Guid bookmarkId)
    {
        if (bookmarkId == Guid.Empty)
            return false;

        lock (_syncRoot)
        {
            var bookmarks = GetBookmarkListUnsafe();
            var removedCount = bookmarks.RemoveAll(bookmark => bookmark.BookmarkId == bookmarkId);
            if (removedCount == 0)
                return false;

            SaveBookmarksUnsafe();
            return true;
        }
    }

    public bool ClearBookmarks()
    {
        lock (_syncRoot)
        {
            var bookmarks = GetBookmarkListUnsafe();
            if (bookmarks.Count == 0)
                return false;

            bookmarks.Clear();
            SaveBookmarksUnsafe();
            return true;
        }
    }

    private async Task RunAsync()
    {
        while (!_cancellationTokenSource.IsCancellationRequested)
        {
            try
            {
                await CheckForRemindersAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to check venue reminders");
            }

            try
            {
                await Task.Delay(PollInterval, _cancellationTokenSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task CheckForRemindersAsync()
    {
        if (!_apiController.IsConnected)
            return;

        List<VenueReminderBookmark> bookmarks;
        lock (_syncRoot)
        {
            bookmarks = [.. GetBookmarkListUnsafe()];
        }

        if (bookmarks.Count == 0)
            return;

        var eventBookmarks = bookmarks
            .Where(bookmark => bookmark.Scope == VenueReminderBookmarkScope.Event && bookmark.AdvertisementId.HasValue)
            .Select(bookmark => bookmark.AdvertisementId!.Value)
            .ToHashSet();
        var venueBookmarks = bookmarks
            .Where(bookmark => bookmark.Scope == VenueReminderBookmarkScope.Venue)
            .Select(bookmark => bookmark.VenueId)
            .ToHashSet();

        if (eventBookmarks.Count == 0 && venueBookmarks.Count == 0)
            return;

        var remainingVenues = bookmarks.Select(bookmark => bookmark.VenueId).Where(id => id != Guid.Empty).ToHashSet();
        var hasUnknownVenue = bookmarks.Any(bookmark => bookmark.VenueId == Guid.Empty);
        var nowUtc = DateTime.UtcNow;
        CleanupSentReminderTracker(nowUtc);
        const int pageSize = 50;
        var skip = 0;
        while (true)
        {
            _cancellationTokenSource.Token.ThrowIfCancellationRequested();
            var response = await _apiController.VenueRegistryList(new VenueRegistryListRequestDto(skip, pageSize)
            {
                IncludeAds = true,
                IncludeUnlisted = false
            }).ConfigureAwait(false);

            foreach (var venue in response.Registries)
            {
                remainingVenues.Remove(venue.Id);
                if (venue.Advertisements == null)
                    continue;

                foreach (var ad in venue.Advertisements)
                {
                    if (!ad.IsActive || !ad.StartsAt.HasValue || ad.Id == Guid.Empty)
                        continue;

                    var eventBookmarked = eventBookmarks.Contains(ad.Id);
                    var venueBookmarked = venueBookmarks.Contains(venue.Id);
                    if (!eventBookmarked && !venueBookmarked)
                        continue;

                    var startsUtc = DateTime.SpecifyKind(ad.StartsAt.Value, DateTimeKind.Utc);
                    if (!VenueReminderSchedule.IsWithinReminderWindow(nowUtc, startsUtc, ad.EndsAt, ReminderWindow, DefaultRunningWindow))
                        continue;

                    var endsUtc = VenueReminderSchedule.ResolveReminderEndUtc(startsUtc, ad.EndsAt, DefaultRunningWindow);
                    if (!TryTrackReminder(ad.Id, startsUtc, endsUtc))
                        continue;

                    PrintReminder(venue, ad, startsUtc, nowUtc, eventBookmarked, venueBookmarked);
                }
            }

            if (response.Registries.Count < pageSize || !hasUnknownVenue && remainingVenues.Count == 0)
                break;
            skip += response.Registries.Count;
        }
    }

    private bool TryTrackReminder(Guid adId, DateTime startUtc, DateTime endUtc)
    {
        lock (_syncRoot)
        {
            var alreadySent = _sentReminderByAd.TryGetValue(adId, out var existingReminder) && existingReminder.StartsAtUtc == startUtc;
            _sentReminderByAd[adId] = new SentReminder(startUtc, endUtc);
            return !alreadySent;
        }
    }

    private void CleanupSentReminderTracker(DateTime nowUtc)
    {
        lock (_syncRoot)
        {
            var staleKeys = _sentReminderByAd
                .Where(kvp => kvp.Value.EndsAtUtc < nowUtc.Subtract(SentReminderRetention))
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var staleKey in staleKeys)
            {
                _sentReminderByAd.Remove(staleKey);
            }
        }
    }

    private void PrintReminder(VenueRegistryEntryDto venue, VenueAdvertisementDto ad, DateTime startsUtc,
        DateTime nowUtc, bool eventBookmarked, bool venueBookmarked)
    {
        var venueName = NormalizeVenueName(venue.VenueName);
        var startsLocal = startsUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        var bookmarkKind = eventBookmarked
            ? "event bookmark"
            : venueBookmarked
                ? "venue bookmark"
                : "bookmark";
        var summary = BuildEventSummary(ad);
        var isRunning = VenueReminderSchedule.IsRunning(nowUtc, startsUtc);
        var timingText = isRunning
            ? $"{venueName} is currently running (started at {startsLocal})."
            : $"{venueName} starts at {startsLocal}.";

        var message = string.IsNullOrWhiteSpace(summary)
            ? $"[Snowcloak] Reminder ({bookmarkKind}): {timingText}"
            : $"[Snowcloak] Reminder ({bookmarkKind}): {timingText} {summary}";

        _chatGui.Print(new XivChatEntry()
        {
            Message = message,
            Type = XivChatType.SystemMessage
        });
    }

    private List<VenueReminderBookmark> GetBookmarkListUnsafe()
    {
        _venueStateConfig.Current.VenueReminderBookmarks ??= [];
        return _venueStateConfig.Current.VenueReminderBookmarks;
    }

    private void SaveBookmarksUnsafe()
    {
        _venueStateConfig.Update(_ => { });
    }

    private static string NormalizeVenueName(string? venueName)
    {
        return string.IsNullOrWhiteSpace(venueName) ? "Unnamed Venue" : venueName.Trim();
    }

    private static string BuildEventSummary(VenueAdvertisementDto ad)
    {
        if (string.IsNullOrWhiteSpace(ad.Text))
            return string.Empty;

        var summary = ad.Text
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();

        if (summary.Length <= 120)
            return summary;

        return summary[..117] + "...";
    }

    private static VenueReminderBookmark CloneBookmark(VenueReminderBookmark source)
    {
        return new VenueReminderBookmark()
        {
            BookmarkId = source.BookmarkId,
            Scope = source.Scope,
            VenueId = source.VenueId,
            VenueName = source.VenueName,
            AdvertisementId = source.AdvertisementId,
            EventSummary = source.EventSummary,
            StartsAtUtc = source.StartsAtUtc,
            CreatedAtUtc = source.CreatedAtUtc
        };
    }
}
