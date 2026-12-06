using Snowcloak.Core.Groups;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using ElezenTools.UI;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Dto.Group;
using Snowcloak.API.Data.Enum;
using Snowcloak.API.Dto.Roleplay;
using Snowcloak.Core.IO;
using Snowcloak.PlayerData.Pairs;
using Snowcloak.Services;
using Snowcloak.Services.Mediator;
using Snowcloak.WebAPI;
using Snowcloak.WebAPI.Files;
using Snowcloak.UI.Components;
using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace Snowcloak.UI;

public sealed class SyncshellEventsWindow : WindowMediatorSubscriberBase
{
    private readonly GroupEventDraft _eventDraft = new(DateTime.Now.AddHours(1).ToString("g", CultureInfo.CurrentCulture));
    private static readonly Action<ILogger, Exception?> LogEventBannerUploadFailure = LoggerMessage.Define(
        LogLevel.Warning, new EventId(1, nameof(UploadEventBannerAsync)), "Could not upload event banner");
    private static readonly Action<ILogger, Exception?> LogEventBannerRenderFailure = LoggerMessage.Define(
        LogLevel.Warning, new EventId(2, nameof(DrawBannerImage)), "Failed to load event banner image");

    private readonly ApiController _apiController;
    private readonly FileDialogManager _fileDialogManager;
    private readonly PairManager _pairManager;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly TextureService _textureService;
    private readonly ImageTransferService _imageTransferService;
    private readonly Dictionary<string, IDalamudTextureWrap> _bannerTextures = new(StringComparer.Ordinal);
    private readonly AsyncOp<GroupCommunityDto> _communityLoadOperation = new();
    private readonly AsyncOp<GroupCommunityDto> _eventOperation = new();
    private readonly AsyncOp<GroupEventDigestConfigDto> _digestOperation = new();
    private GroupCommunityDto? _community;
    private string _status = string.Empty;
    private bool _eventBannerUploading;
    private bool _digestEnabled;
    private bool _digestLoaded, _digestSavePending;
    private string _digestLoadError = string.Empty;
    private string _digestWebhook = string.Empty;
    private int _digestMinuteUtc = 720;

    public SyncshellEventsWindow(ILogger<SyncshellEventsWindow> logger, SnowMediator mediator,
        ApiController apiController, PairManager pairManager, DalamudUtilService dalamudUtilService,
        TextureService textureService, ImageTransferService imageTransferService, FileDialogManager fileDialogManager,
        GroupFullInfoDto groupFullInfo, PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, BuildWindowTitle(groupFullInfo), performanceCollectorService)
    {
        ArgumentNullException.ThrowIfNull(groupFullInfo);
        GroupFullInfo = groupFullInfo;
        _apiController = apiController;
        _fileDialogManager = fileDialogManager;
        _pairManager = pairManager;
        _dalamudUtilService = dalamudUtilService;
        _textureService = textureService;
        _imageTransferService = imageTransferService;
        IsOpen = true;
        SetScaledSizeConstraints(new Vector2(420, 320), new Vector2(720, 1400));
        StartCommunityLoad();
    }

    public GroupFullInfoDto GroupFullInfo { get; private set; }

    private static string BuildWindowTitle(GroupFullInfoDto groupFullInfo)
    {
        ArgumentNullException.ThrowIfNull(groupFullInfo);
        return string.Format(CultureInfo.CurrentCulture, "Events - {0}###SnowcloakSyncshellEvents_{1}",
            groupFullInfo.GroupAliasOrGID, groupFullInfo.GID);
    }

    public override void OnClose()
    {
        Mediator.Publish(new RemoveWindowMessage(this));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var texture in _bannerTextures.Values)
                texture.Dispose();
            _bannerTextures.Clear();
        }
        base.Dispose(disposing);
    }

    protected override void DrawInternal()
    {
        ConsumeCommunityLoad();
        ConsumeEventOperation();
        ConsumeDigestOperation();

        if (_pairManager.Groups.TryGetValue(GroupFullInfo.Group, out var refreshed))
        {
            GroupFullInfo = refreshed;
        }

        using var id = ImRaii.PushId("syncshell_events_" + GroupFullInfo.GID);

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(string.Format(CultureInfo.CurrentCulture, "Events for {0}", GroupFullInfo.GroupAliasOrGID));
        ImGui.SameLine();
        using (ImRaii.Disabled(_communityLoadOperation.IsRunning))
        {
            if (ElezenImgui.ShowIconButton(FontAwesomeIcon.Retweet, "Refresh events"))
            {
                StartCommunityLoad();
            }
        }
        if (_communityLoadOperation.IsRunning)
        {
            ImGui.SameLine();
            ElezenImgui.ColouredText("Refreshing...", ImGuiColors.DalamudYellow);
        }
        ImGui.Separator();

        if (!string.IsNullOrWhiteSpace(_status))
        {
            ElezenImgui.ColouredWrappedText(_status, ImGuiColors.DalamudYellow);
        }

        var owner = string.Equals(GroupFullInfo.Owner.UID, _apiController.UID, StringComparison.Ordinal);
        var canAuthor = owner;
        if (canAuthor)
        {
            DrawEventAuthoring();
            ModernSection.SoftSeparator();
        }
        else if (owner)
        {
            ImGui.TextColored(SnowcloakColours.CompactTextMuted,
                "Roleplay event authoring is unavailable on this server.");
            ModernSection.SoftSeparator();
        }

        var community = _community;
        if (community == null)
        {
            if (_communityLoadOperation.IsRunning)
            {
                ElezenImgui.ColouredWrappedText("Loading events...", ImGuiColors.DalamudYellow);
            }

            return;
        }

        var locationText = _dalamudUtilService.GetWorldName(community.MainWorldId) ?? community.MainRegion;
        if (!string.IsNullOrEmpty(locationText))
        {
            ImGui.AlignTextToFramePadding();
            ElezenImgui.ShowIcon(FontAwesomeIcon.GlobeAmericas, SnowcloakColours.CompactTextMuted);
            ImGui.SameLine();
            using (ImRaii.PushColor(ImGuiCol.Text, SnowcloakColours.CompactTextMuted))
            {
                ImGui.TextUnformatted("Location: " + locationText);
            }
            ImGuiHelpers.ScaledDummy(2f);
        }

        var nowUtc = DateTime.UtcNow;
        var active = new List<GroupEventOccurrence>();
        var upcoming = new List<GroupEventOccurrence>();
        foreach (var series in community.Events)
        {
            if (GroupEventPresentation.Resolve(series, nowUtc) is not { } occurrence) continue;
            if (occurrence.IsActive) active.Add(occurrence);
            else upcoming.Add(occurrence);
        }

        if (active.Count == 0 && upcoming.Count == 0)
        {
            ElezenImgui.ColouredWrappedText("No upcoming or active events are scheduled.", ImGuiColors.DalamudGrey);
            return;
        }

        using var child = ImRaii.Child("events_list", new Vector2(-1, -1), false);

        if (active.Count > 0)
        {
            ImGui.TextUnformatted("Happening now");
            ImGui.Separator();
            foreach (var shellEvent in active.OrderBy(e => e.Display.StartsAtUtc))
            {
                DrawEventRow(shellEvent, nowUtc, active: true, canAuthor);
            }

            ImGuiHelpers.ScaledDummy(4f);
        }

        if (upcoming.Count > 0)
        {
            ImGui.TextUnformatted("Upcoming");
            ImGui.Separator();
            foreach (var shellEvent in upcoming.OrderBy(e => e.Display.StartsAtUtc))
            {
                DrawEventRow(shellEvent, nowUtc, active: false, canAuthor);
            }
        }
    }

    private void DrawEventRow(GroupEventOccurrence occurrence, DateTime nowUtc, bool active, bool canAuthor)
    {
        var shellEvent = occurrence.Display;
        using var id = ImRaii.PushId("event-" + shellEvent.Id.ToString("N"));
        var startUtc = DateTime.SpecifyKind(shellEvent.StartsAtUtc, DateTimeKind.Utc);
        var startLocal = startUtc.ToLocalTime();
        var accent = active ? ImGuiColors.HealerGreen : SnowcloakColours.OnlineBlue;

        ImGui.AlignTextToFramePadding();
        ElezenImgui.ShowIcon(active ? FontAwesomeIcon.CalendarCheck : FontAwesomeIcon.CalendarDay, accent);
        ImGui.SameLine();
        ImGui.TextColored(accent, shellEvent.Title);

        using (ImRaii.PushColor(ImGuiCol.Text, SnowcloakColours.CompactTextMuted))
        {
            if (active)
            {
                ImGui.TextUnformatted(string.Format(CultureInfo.CurrentCulture,
                    "In progress - started {0:g} ({1} ago)", startLocal, FormatDuration(nowUtc - startUtc)));
            }
            else
            {
                ImGui.TextUnformatted(string.Format(CultureInfo.CurrentCulture,
                    "{0:g} - {1}", startLocal, FormatStartsIn(startUtc - nowUtc)));
            }
        }

        if (!string.IsNullOrWhiteSpace(shellEvent.Description))
        {
            ElezenImgui.WrappedText(shellEvent.Description);
        }

        if (!string.IsNullOrWhiteSpace(shellEvent.BannerImageHash))
            DrawBannerImage(shellEvent.BannerImageHash);

        if (canAuthor)
        {
            if (ImGui.SmallButton("Edit")) LoadEventDraft(occurrence.Series);
            ImGui.SameLine();
            if (ImGui.SmallButton("Delete"))
                _ = _eventOperation.Run(() => _apiController.GroupDeleteEvent(new GroupEventDeleteDto(GroupFullInfo.Group, occurrence.Series.Id)));
        }

        ImGui.Separator();
    }

    private void StartCommunityLoad()
    {
        _status = string.Empty;
        _communityLoadOperation.Reset();
        _ = _communityLoadOperation.Run(() => _apiController.GroupGetCommunity(new GroupDto(GroupFullInfo.Group)));
        if (string.Equals(GroupFullInfo.Owner.UID, _apiController.UID, StringComparison.Ordinal))
            StartDigestLoad();
    }

    private void DrawEventAuthoring()
    {
        ModernSection.Header(FontAwesomeIcon.CalendarPlus, _eventDraft.Id == Guid.Empty ? "Create event" : "Edit event");
        ImGui.SetNextItemWidth(-1f);
        ImGui.InputTextWithHint("##event-title", "Event title", ref _eventDraft.Title, 120);
        ImGui.SetNextItemWidth(-1f);
        ImGui.InputTextMultiline("##event-description", ref _eventDraft.Description, 2000, new Vector2(-1f, 64f * ImGuiHelpers.GlobalScale));
        ImGui.SetNextItemWidth(190f * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##event-start", "Local start date and time", ref _eventDraft.Start, 80);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(115f * ImGuiHelpers.GlobalScale);
        ImGui.InputInt("Duration (min)", ref _eventDraft.DurationMinutes, 15, 60);
        _eventDraft.DurationMinutes = Math.Clamp(_eventDraft.DurationMinutes, 15, 10080);
        ImGui.SetNextItemWidth(200f * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##event-plot", "Plot / location", ref _eventDraft.Plot, 160);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(180f * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##event-tags", "Theme tags", ref _eventDraft.Tags, 200);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(180f * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##event-warnings", "Content warnings", ref _eventDraft.Warnings, 300);
        ImGui.SetNextItemWidth(180f * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##event-hosts", "Hosts, comma-separated", ref _eventDraft.Hosts, 300);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(100f * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##event-world", "World ID", ref _eventDraft.World, 12);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(100f * ImGuiHelpers.GlobalScale);
        ImGui.InputInt("Capacity", ref _eventDraft.Capacity);
        _eventDraft.Capacity = Math.Max(0, _eventDraft.Capacity);
        ImGui.TextUnformatted("Banner (720x300 PNG)");
        using (ImRaii.Disabled(_eventBannerUploading))
        {
            if (ElezenImgui.ShowIconButton(FontAwesomeIcon.FileUpload, "Upload banner"))
            {
                _fileDialogManager.OpenFileDialog("Select event banner", ".png", (success, file) =>
                {
                    if (success)
                        _ = UploadEventBannerAsync(file);
                });
            }
        }
        ElezenImgui.AttachTooltip("Upload a 720x300 PNG banner.");
        ImGui.SameLine();
        using (ImRaii.Disabled(_eventBannerUploading || string.IsNullOrWhiteSpace(_eventDraft.Banner)))
        {
            if (ElezenImgui.ShowIconButton(FontAwesomeIcon.Trash, "Clear banner"))
                _eventDraft.Banner = string.Empty;
        }
        if (_eventBannerUploading)
        {
            ImGui.SameLine();
            ImGui.TextColored(ImGuiColors.DalamudYellow, "Uploading...");
        }
        if (!string.IsNullOrWhiteSpace(_eventDraft.Banner))
            DrawBannerImage(_eventDraft.Banner.Trim());
        ImGui.Checkbox("Public directory listing", ref _eventDraft.IsPublic);
        ElezenImgui.AttachTooltip("Public events allow eligible players to join this syncshell without a password.");
        ImGui.SameLine();
        DrawEnumCombo("##event-rating", ref _eventDraft.Rating);
        ImGui.SameLine();
        ImGui.Checkbox("Recurring", ref _eventDraft.Recurring);
        if (_eventDraft.Recurring)
        {
            ImGui.SameLine();
            DrawEnumCombo("##event-frequency", ref _eventDraft.Frequency);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(90f * ImGuiHelpers.GlobalScale);
            ImGui.InputInt("Interval", ref _eventDraft.Interval);
            _eventDraft.Interval = Math.Clamp(_eventDraft.Interval, 1, 52);
            if (_eventDraft.Frequency == RpEventRecurrenceFrequency.Weekly)
            {
                string[] days = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
                foreach (var (day, index) in days.Select((day, index) => (day, index)))
                {
                    var selected = (_eventDraft.DaysMask & (1 << index)) != 0;
                    if (ImGui.Checkbox(day + "##event-day", ref selected))
                    {
                        if (selected) _eventDraft.DaysMask |= 1 << index; else _eventDraft.DaysMask &= ~(1 << index);
                    }
                    ImGui.SameLine();
                }
                ImGui.NewLine();
            }
            ImGui.SetNextItemWidth(180f * ImGuiHelpers.GlobalScale);
            ImGui.InputTextWithHint("##event-until", "Optional local end date", ref _eventDraft.Until, 80);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(110f * ImGuiHelpers.GlobalScale);
            ImGui.InputInt("Occurrences", ref _eventDraft.OccurrenceCount);
            _eventDraft.OccurrenceCount = Math.Max(0, _eventDraft.OccurrenceCount);
        }
        using (ImRaii.Disabled(_eventOperation.IsRunning || _eventBannerUploading || string.IsNullOrWhiteSpace(_eventDraft.Title)))
            if (ImGui.Button(_eventDraft.Id == Guid.Empty ? "Create event" : "Save event")) SaveEvent();
        if (_eventDraft.Id != Guid.Empty)
        {
            ImGui.SameLine();
            using (ImRaii.Disabled(_eventBannerUploading))
                if (ImGui.Button("Cancel edit")) ResetEventDraft();
        }

        ImGuiHelpers.ScaledDummy(8f);
        DrawDigestEditor();
    }

    private void DrawDigestEditor()
    {
        ImGui.TextColored(SnowcloakColours.CompactTextMuted, "Webhook digest");
        ElezenImgui.ColouredWrappedText("Includes private events. Moderated events are excluded.", ImGuiColors.DalamudGrey);
        if (!_digestLoaded)
        {
            ElezenImgui.ColouredWrappedText(_digestOperation.IsRunning ? "Loading digest settings..." : _digestLoadError, ImGuiColors.DalamudYellow);
            if (!_digestOperation.IsRunning && ImGui.Button("Retry digest settings")) StartDigestLoad();
            return;
        }
        using var digestDisabled = ImRaii.Disabled(_digestOperation.IsRunning);
        ImGui.Checkbox("Enabled##digest", ref _digestEnabled);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(260f * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##digest-webhook", "Webhook URL", ref _digestWebhook, 500);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(100f * ImGuiHelpers.GlobalScale);
        ImGui.InputInt("UTC minute", ref _digestMinuteUtc, 30, 60);
        _digestMinuteUtc = Math.Clamp(_digestMinuteUtc, 0, 1439);
        ImGui.SameLine();
        using (ImRaii.Disabled(_digestOperation.IsRunning))
            if (ImGui.Button("Save digest"))
            {
                _digestSavePending = true;
                _ = _digestOperation.Run(() => _apiController.RpEventDigestSet(new GroupEventDigestConfigDto
                {
                    Group = GroupFullInfo.Group,
                    Enabled = _digestEnabled,
                    WebhookUrl = string.IsNullOrWhiteSpace(_digestWebhook) ? null : _digestWebhook.Trim(),
                    MinuteOfDayUtc = _digestMinuteUtc,
                }));
            }
    }

    private void SaveEvent()
    {
        if (!DateTime.TryParse(_eventDraft.Start, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var start))
        { _status = "Enter a valid local start date and time."; return; }
        var shellEvent = _eventDraft.ToDto(start);
        _ = _eventOperation.Run(() => _apiController.GroupUpsertEvent(new GroupEventUpsertDto(GroupFullInfo.Group, shellEvent)));
    }

    private async Task UploadEventBannerAsync(string filePath)
    {
        _eventBannerUploading = true;
        _status = "Uploading event banner...";
        try
        {
            var bytes = await File.ReadAllBytesAsync(filePath).ConfigureAwait(false);
            using var stream = new MemoryStream(bytes);
            var dimensions = PngHeaderReader.TryExtractDimensions(stream);
            if (dimensions.Width != 720 || dimensions.Height != 300)
            {
                _status = "Event banners must be exactly 720x300 pixels.";
                return;
            }

            var reply = await _imageTransferService.UploadImageAsync(bytes, ImageKind.VenueBanner, CancellationToken.None).ConfigureAwait(false);
            if (reply == null || string.IsNullOrEmpty(reply.Hash))
            {
                _status = "Could not upload that event banner.";
                return;
            }

            _eventDraft.Banner = reply.Hash;
            _status = $"Banner uploaded. Image storage: {ImageQuotaFormatter.Format(reply.AccountUsageBytes, reply.AccountQuotaBytes)}. Save the event to publish it.";
        }
        catch (ImageUploadException ex)
        {
            _status = ex.Message;
        }
        catch (IOException ex)
        {
            SetEventBannerUploadFailure(ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            SetEventBannerUploadFailure(ex);
        }
        catch (HttpRequestException ex)
        {
            SetEventBannerUploadFailure(ex);
        }
        catch (InvalidOperationException ex)
        {
            SetEventBannerUploadFailure(ex);
        }
        catch (JsonException ex)
        {
            SetEventBannerUploadFailure(ex);
        }
        finally
        {
            _eventBannerUploading = false;
        }
    }

    private void SetEventBannerUploadFailure(Exception exception)
    {
        LogEventBannerUploadFailure(_logger, exception);
        _status = "Could not upload that event banner.";
    }

    private void LoadEventDraft(GroupEventDto shellEvent)
    {
        _eventDraft.Load(shellEvent);
    }

    private void ResetEventDraft()
    {
        _eventDraft.Reset(DateTime.Now.AddHours(1).ToString("g", CultureInfo.CurrentCulture));
    }

    private void ConsumeEventOperation()
    {
        if (!_eventOperation.IsCompleted) return;
        if (_eventOperation.Faulted) _status = _eventOperation.Error ?? "Unable to save the event.";
        else
        {
            _community = _eventOperation.Result;
            Mediator.Publish(new GroupCommunityUpdatedMessage(_community!));
            _status = "Event schedule updated.";
            ResetEventDraft();
        }
        _eventOperation.Reset();
    }

    private void StartDigestLoad()
    {
        if (_digestOperation.IsRunning) return;
        _digestLoaded = false;
        _status = string.Empty;
        _digestLoadError = string.Empty;
        _digestSavePending = false;
        _digestOperation.Reset();
        _ = _digestOperation.Run(() => _apiController.RpEventDigestGet(new GroupDto(GroupFullInfo.Group)));
    }

    private void ConsumeDigestOperation()
    {
        if (!_digestOperation.IsCompleted) return;
        if (_digestOperation.Faulted)
        {
            _status = _digestOperation.Error ?? "Unable to update the webhook digest.";
            _digestLoaded = _digestSavePending;
            if (!_digestSavePending) _digestLoadError = _status;
        }
        else
        {
            var digest = _digestOperation.Result!;
            _digestEnabled = digest.Enabled;
            _digestWebhook = digest.WebhookUrl ?? string.Empty;
            _digestMinuteUtc = digest.MinuteOfDayUtc;
            _digestLoaded = true;
            if (_digestSavePending) _status = "Discord digest settings saved.";
        }
        _digestSavePending = false;
        _digestOperation.Reset();
    }

    private static void DrawEnumCombo<T>(string id, ref T value) where T : struct, Enum
    {
        ImGui.SetNextItemWidth(120f * ImGuiHelpers.GlobalScale);
        if (!ImGui.BeginCombo(id, value.ToString())) return;
        foreach (var item in Enum.GetValues<T>())
            if (ImGui.Selectable(item.ToString(), EqualityComparer<T>.Default.Equals(item, value))) value = item;
        ImGui.EndCombo();
    }

    private void DrawBannerImage(string bannerHash)
    {
        if (_bannerTextures.TryGetValue(bannerHash, out var texture))
        {
            var availableWidth = Math.Max(0f, ImGui.GetContentRegionAvail().X);
            var sourceSize = new Vector2(texture.Width, texture.Height);
            var scale = sourceSize.X > 0f ? Math.Min(1f, availableWidth / sourceSize.X) : 1f;
            ImGui.Image(texture.Handle, sourceSize * scale);
            return;
        }

        if (_imageTransferService.TryGetImage(bannerHash, out var bytes) && bytes.Length > 0)
        {
            try
            {
                _bannerTextures[bannerHash] = _textureService.LoadImage(bytes);
                DrawBannerImage(bannerHash);
            }
            catch (Exception ex) when (IsExpectedTextureFailure(ex))
            {
                LogEventBannerRenderFailure(_logger, ex);
                ImGui.TextColored(ImGuiColors.DalamudRed, "Failed to load event banner.");
            }
            return;
        }

        ImGui.TextColored(SnowcloakColours.CompactTextMuted, "Loading event banner...");
    }


    private static bool IsExpectedTextureFailure(Exception exception)
        => exception is AggregateException or InvalidDataException or IOException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException or ObjectDisposedException or InvalidOperationException;

    private void ConsumeCommunityLoad()
    {
        if (!_communityLoadOperation.IsCompleted)
        {
            return;
        }

        if (!_communityLoadOperation.Faulted)
        {
            _community = _communityLoadOperation.Result;
        }
        else
        {
            _status = _communityLoadOperation.Error ?? "Unable to load events.";
        }

        _communityLoadOperation.Reset();
    }

    private static string FormatStartsIn(TimeSpan delta)
    {
        if (delta <= TimeSpan.Zero)
        {
            return "starting now";
        }

        if (delta.TotalMinutes < 1)
        {
            return "in less than a minute";
        }

        return "in " + FormatDuration(delta);
    }

    private static string FormatDuration(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero)
        {
            delta = TimeSpan.Zero;
        }

        if (delta.TotalDays >= 1)
        {
            return string.Format(CultureInfo.CurrentCulture, "{0}d {1}h", (int)delta.TotalDays, delta.Hours);
        }

        if (delta.TotalHours >= 1)
        {
            return string.Format(CultureInfo.CurrentCulture, "{0}h {1}m", (int)delta.TotalHours, delta.Minutes);
        }

        return string.Format(CultureInfo.CurrentCulture, "{0} min", Math.Max(1, (int)delta.TotalMinutes));
    }
}
