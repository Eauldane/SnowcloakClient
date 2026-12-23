using Snowcloak.API.Data.Enum;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Style;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Utility;
using ElezenTools.UI;
using Snowcloak.API.Data.Extensions;
using Snowcloak.API.Dto.Account;
using Snowcloak.API.Dto.User;
using Microsoft.Extensions.Logging;
using Snowcloak.Configuration;
using Snowcloak.Configuration.Models;
using Snowcloak.PlayerData.Handlers;
using Snowcloak.PlayerData.Pairs;
using Snowcloak.Services;
using Snowcloak.Services.CharaData;
using Snowcloak.Services.Mediator;
using Snowcloak.Services.ServerConfiguration;
using Snowcloak.UI.Components;
using Snowcloak.UI.Handlers;
using Snowcloak.UI.PairingAvailability;
using Snowcloak.API.Dto.TemporaryAppearance;
using Snowcloak.Utils;
using Snowcloak.WebAPI;
using Snowcloak.WebAPI.Files;
using Snowcloak.WebAPI.Files.Models;
using Snowcloak.WebAPI.SignalR.Utils;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Reflection;

namespace Snowcloak.UI;

public partial class CompactUi
{
    private void DrawPendingPairRequestsSection()
    {
        var availability = _pairRequestService.AvailabilityStore.State;
        if (!availability.PairingEnabled || availability.PendingRequestCount == 0) return;
        if (!_pairGroupsUi.DrawSectionHeader(TagHandler.CustomPairRequestsTag, $"Pair Requests ({availability.PendingRequestCount})")) return;
        using var indent = ImRaii.PushIndent(14f * ImGuiHelpers.GlobalScale);
        PendingPairRequestSection.Draw(availability.PendingRequests, _availabilityDispatcher);
    }

    private readonly FrostbrandPlayerMenu _temporaryMenu = new();

    private readonly Dictionary<Guid, RequesterPairRow> _requesterRows = [];

    private sealed class RequesterPairRow(CompactUi ui, Pair pair, TemporaryPairDto grant)
        : DrawPairBase("requester-" + grant.Id, pair, ui._apiController, ui._uidDisplayHandler)
    {
        protected override void DrawLeftSide(float textPosY, float originalY)
        {
            ImGui.SetCursorPosY(textPosY);
            using var font = ImRaii.PushFont(UiBuilder.IconFont);
            ElezenImgui.ColouredText((Pair.IsVisible ? FontAwesomeIcon.Eye : FontAwesomeIcon.Snowflake).ToIconString(), SnowcloakColours.OnlineBlue);
            if (Pair.IsVisible && ImGui.IsItemClicked()) ui.Mediator.Publish(new TargetPairMessage(Pair));
        }

        protected override float DrawRightSide(float textPosY, float originalY)
        {
            var right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - RowActionButtonSize.X;
            ImGui.SameLine(right);
            ImGui.SetCursorPosY(originalY);
            if (DrawRowActionButton(FontAwesomeIcon.Bars, "menu", SnowcloakColours.CompactTextMuted))
                ui._temporaryMenu.Select(grant.Ident);
            ElezenImgui.AttachTooltip("More actions");
            right -= RowActionButtonSize.X + ImGui.GetStyle().ItemSpacing.X;
            ImGui.SameLine(right);
            ImGui.SetCursorPosY(originalY);
            if (DrawRowActionButton(FontAwesomeIcon.Stop, "stop"))
                ui._availabilityDispatcher.Dispatch(new StopTemporaryPairIntent(grant.Id));
            ElezenImgui.AttachTooltip("Stop sync");
            return right - ImGui.GetStyle().ItemSpacing.X;
        }
    }

    private List<DrawPairBase> RequesterRows(IReadOnlyList<TemporaryPairDto> grants)
    {
        foreach (var id in _requesterRows.Keys.Where(id => !grants.Any(g => g.Id == id)).ToArray())
            _requesterRows.Remove(id);

        var rows = new List<DrawPairBase>();
        foreach (var grant in grants)
        {
            if (grant.Duration != TemporaryPairDuration.Hidden
                || _pairManager.GetPairByUID(grant.PeerUid) is not { UserPair: null } pair || !MatchesFilter(pair)) continue;
            if (!_requesterRows.TryGetValue(grant.Id, out var row) || row.Pair != pair)
                _requesterRows[grant.Id] = row = new RequesterPairRow(this, pair, grant);
            rows.Add(row);
        }
        return rows;
    }

    private void DrawTemporaryPairsSection(IReadOnlyList<TemporaryPairDto> pairs)
    {
        if (pairs.Count == 0) return;

        using var section = ImRaii.PushId("temporary-pairs");
        if (!_pairGroupsUi.DrawSectionHeader(TagHandler.CustomTemporaryPairsTag, $"Temporary Pairs ({pairs.Count})")) return;
        var scale = ImGuiHelpers.GlobalScale;
        using var indent = ImRaii.PushIndent(14f * scale);
        var stopWidth = ElezenImgui.GetIconButtonSize(FontAwesomeIcon.Stop).X;
        using (var table = ImRaii.Table("##active", 2, ImGuiTableFlags.SizingStretchProp))
        {
            if (!table) return;
            ImGui.TableSetupColumn("Character", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Stop", ImGuiTableColumnFlags.WidthFixed, stopWidth);
            foreach (var pair in pairs)
            {
                using var id = ImRaii.PushId(pair.Id.ToString());
                var duration = pair.Duration == TemporaryPairDuration.UntilLogout ? "Until logout"
                    : $"{Math.Max(0, Math.Ceiling((DateTimeOffset.FromUnixTimeMilliseconds(pair.ExpiresAtUnixMs) - DateTimeOffset.UtcNow).TotalMinutes))} min left";
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                var name = PlayerName(pair);
                var start = ImGui.GetCursorScreenPos();
                var wrap = ImGui.CalcTextSize(name).X + ImGui.CalcTextSize(duration).X + 12 * scale > ImGui.GetContentRegionAvail().X;
                var height = ImGui.GetFrameHeight() + (wrap ? ImGui.GetTextLineHeightWithSpacing() : 0);
                if (ImGui.Selectable("##player", false, ImGuiSelectableFlags.None, new Vector2(0, height))
                    || ImGui.IsItemClicked(ImGuiMouseButton.Right))
                    _temporaryMenu.Select(pair.Ident);
                ImGui.SetCursorScreenPos(start);
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(name);
                if (!wrap) ImGui.SameLine();
                ImGui.TextColored(SnowcloakColours.CompactTextMuted, duration);
                ImGui.TableNextColumn();
                if (ElezenImgui.IconButton(FontAwesomeIcon.Stop))
                    _availabilityDispatcher.Dispatch(new StopTemporaryPairIntent(pair.Id));
                ElezenImgui.AttachTooltip("Stop temporary pairing");
            }
        }
    }

    private void DrawPairMenu(IReadOnlyList<TemporaryPairDto> pairs)
    {
        if (_temporaryMenu.Target is { } target)
        {
            var selected = pairs.FirstOrDefault(p => string.Equals(p.Ident, target, StringComparison.Ordinal));
            var store = _pairRequestService.AvailabilityStore;
            var offer = store.State.PairingEnabled && _pairRequestService.SnoozedUntil == null ? store.RequestOffer(target) : null;
            _temporaryMenu.Draw(_availabilityDispatcher, selected == null ? null : PlayerName(selected), offer != null, offer?.AllowIntroductions == true);
        }
    }

    private string PlayerName(TemporaryPairDto pair)
    {
        var player = _dalamudUtilService.FindPlayerByNameHash(pair.Ident);
        return string.IsNullOrWhiteSpace(player.Name) ? pair.PeerUid : player.Name;
    }

    private void DrawAddPair()
    {
        var framePadding = ImGui.GetStyle().FramePadding;
        var tallPadding = new Vector2(framePadding.X, framePadding.Y + 4f * ImGuiHelpers.GlobalScale);
        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, tallPadding))
        {
            const string addLabel = "Add Pair";
            var buttonWidth = MathF.Ceiling(ImGui.CalcTextSize(addLabel).X + tallPadding.X * 2f);
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - buttonWidth - ImGui.GetStyle().ItemSpacing.X);
            ImGui.InputTextWithHint("##otheruid", "Player UID or alias", ref _pairToAdd, 25);

            ImGui.SameLine();
            var target = _pairToAdd.Trim();
            var canAdd = target.Length > 0 && !_pairManager.DirectPairs.Any(pair =>
                string.Equals(pair.UserData.UID, target, StringComparison.Ordinal)
                || string.Equals(pair.UserData.Alias, target, StringComparison.Ordinal));
            using (ImRaii.Disabled(!canAdd))
            {
                if (ImGui.Button(addLabel, new Vector2(buttonWidth, 0)))
                {
                    _ = _apiController.UserAddPair(new(new(target)));
                    _pairToAdd = string.Empty;
                }
            }
        }

        ImGuiHelpers.ScaledDummy(10);
    }

    private void DrawRpStatusPresets()
    {
        if (!ImGui.BeginPopup("rp-status-presets"))
            return;

        foreach (var status in new[] { "Open to RP", "Seeking hooks", "In a scene", "OOC", "AFK" })
        {
            if (ImGui.MenuItem(status))
                PublishQuickRpStatus(status);
        }

        ImGui.Separator();
        if (ImGui.MenuItem("Clear"))
            PublishQuickRpStatus(string.Empty);
        ImGui.EndPopup();
    }

    private void PublishQuickRpStatus(string status)
        => _ = PublishQuickRpStatusAsync(status);

    private async Task PublishQuickRpStatusAsync(string status)
    {
        try { await _snowProfileManager.SetOwnRpStatusAsync(status).ConfigureAwait(false); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not update RP status");
            Mediator.Publish(new NotificationMessage("RP status failed", ex.Message, NotificationType.Error));
        }
    }

    private void DrawFilter()
    {
        ImGuiHelpers.ScaledDummy(6);
        var scale = ImGuiHelpers.GlobalScale;

        var users = GetFilteredUsers();
        var userCount = users.Count;

        var framePadding = ImGui.GetStyle().FramePadding;
        var filterPadding = new Vector2(framePadding.X, framePadding.Y + 4f * scale);
        var filterHeight = ImGui.GetFontSize() + filterPadding.Y * 2f;
        var button = _buttonState ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause;
        var playButtonSize = ElezenImgui.GetIconButtonSize(button) with { Y = filterHeight };
        var spacing = userCount > 0
            ? playButtonSize.X + ImGui.GetStyle().ItemSpacing.X
            : 0;
        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, filterPadding))
        {
            ImGui.SetNextItemWidth(_windowContentWidth - spacing);
            ImGui.InputTextWithHint("##filter", "Filter for UID/notes", ref _characterOrCommentFilter, 255);
        }
        
        if (userCount == 0) return;

        var pausedUsers = users.Where(u => u.UserPair!.OwnPermissions.IsPaused() && u.UserPair.OtherPermissions.IsPaired()).ToList();
        var resumedUsers = users.Where(u => !u.UserPair!.OwnPermissions.IsPaused() && u.UserPair.OtherPermissions.IsPaired()).ToList();

        if (pausedUsers.Count == 0 && resumedUsers.Count == 0) return;
        ImGui.SameLine();

        switch (_buttonState)
        {
            case true when pausedUsers.Count == 0:
                _buttonState = false;
                break;

            case false when resumedUsers.Count == 0:
                _buttonState = true;
                break;

            case true:
                users = pausedUsers;
                break;

            case false:
                users = resumedUsers;
                break;
        }

        if (_timeout.ElapsedMilliseconds > 5000)
            _timeout.Reset();

        button = _buttonState ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause;

        using (ImRaii.Disabled(_timeout.IsRunning))
        {
            if (ElezenImgui.IconButton(button, filterHeight) && ElezenImgui.CtrlPressed())
            {
                foreach (var entry in users)
                {
                    var perm = entry.UserPair!.OwnPermissions;
                    perm.SetPaused(!perm.IsPaused());
                    _ = _apiController.UserSetPairPermissions(new UserPermissionsDto(entry.UserData, perm, UserPermissions.Paused));
                }

                _timeout.Start();
                _buttonState = !_buttonState;
            }
            if (!_timeout.IsRunning)
                ElezenImgui.AttachTooltip(string.Format(CultureInfo.InvariantCulture, "Hold Control to {0} pairing with {1} out of {2} displayed users.", button == FontAwesomeIcon.Play ? "resume" : "pause", users.Count, userCount));
            else
                ElezenImgui.AttachTooltip(string.Format(CultureInfo.InvariantCulture, "Next execution is available at {0} seconds", (5000 - _timeout.ElapsedMilliseconds) / 1000));
        }
    }

    private void DrawPairList()
    {
        using (ImRaii.PushId("addpair")) DrawAddPair();
        using (ImRaii.PushId("pairs")) DrawPairs();
        _transferPartHeight = ImGui.GetCursorPosY();
        using (ImRaii.PushId("filter")) DrawFilter();
    }

    private void DrawPairs()
    {
        var bottomReserve = Math.Max(_transferPartHeight, ImGui.GetFrameHeightWithSpacing() + 16f * ImGuiHelpers.GlobalScale);
        var ySize = (ImGui.GetWindowContentRegionMax().Y - ImGui.GetWindowContentRegionMin().Y) - bottomReserve - ImGui.GetCursorPosY();
        ySize = Math.Max(1f, ySize);
        var users = GetFilteredUsers()
            .Where(u => u.UserPair != null)
            .OrderBy(u => u.GetPairSortKey(), StringComparer.Ordinal)
            .ToList();

        var onlineUsers = new List<DrawUserPair>();
        var pausedUsers = new List<DrawUserPair>();
        var visibleUsers = new List<DrawUserPair>();
        var offlineUsers = new List<DrawUserPair>();

        foreach (var user in users)
        {
            var pair = user.UserPair!;
            var isPaired = pair.OtherPermissions.IsPaired();
            var otherPaused = pair.OtherPermissions.IsPaused();
            var ownPaused = pair.OwnPermissions.IsPaused();

            if (isPaired && user.IsOnline && !user.IsVisible && !otherPaused && !ownPaused)
                onlineUsers.Add(GetPairRow("Online", user));
            if (isPaired && ownPaused)
                pausedUsers.Add(GetPairRow("Paused", user));
            if (user.IsVisible)
                visibleUsers.Add(GetPairRow("Visible", user));
            if (!isPaired || (!ownPaused && (!user.IsOnline || otherPaused)))
                offlineUsers.Add(GetPairRow("Offline", user));
        }

        PrunePairRowCache(users.Count);

        using var listBg = ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0.018f, 0.052f, 0.078f, 0.16f));
        using var listPadding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(6f, 4f) * ImGuiHelpers.GlobalScale);
        ImGui.BeginChild("list", new Vector2(_windowContentWidth, ySize), border: false);

        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(ImGui.GetStyle().FramePadding.X, 7f * ImGuiHelpers.GlobalScale)))
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(ImGui.GetStyle().ItemSpacing.X, 2f * ImGuiHelpers.GlobalScale)))
        {
            var grants = _pairRequestService.Temporary.TemporaryPairs;
            _pairGroupsUi.Draw(visibleUsers, onlineUsers, pausedUsers, offlineUsers, RequesterRows(grants));
            DrawPendingPairRequestsSection();
            DrawTemporaryPairsSection(grants.Where(g => g.Duration != TemporaryPairDuration.Hidden).ToList());
            DrawPairMenu(grants);
        }
        
        ImGui.EndChild();
    }

    private readonly Dictionary<string, DrawUserPair> _pairRowCache = new(StringComparer.Ordinal);

    private DrawUserPair GetPairRow(string prefix, Pair pair)
    {
        var id = prefix + pair.UserData.UID;
        if (!_pairRowCache.TryGetValue(id, out var row) || !ReferenceEquals(row.Pair, pair))
        {
            row = new DrawUserPair(id, pair, _uidDisplayHandler, _apiController, Mediator, _selectGroupForPairUi,
                _charaDataManager, _configService, _userSafetyStore, _rpNotesService, _dalamudUtilService);
            _pairRowCache[id] = row;
        }

        return row;
    }

    private void PrunePairRowCache(int activeUserCount)
    {
        if (_pairRowCache.Count > activeUserCount * 4 + 64)
            _pairRowCache.Clear();
    }

    private List<Pair> GetFilteredUsers()
    {
        return _pairManager.DirectPairs
            .Where(p => p.UserPair != null)
            .Where(MatchesFilter)
            .ToList();
    }

    private bool MatchesFilter(Pair pair)
        => _characterOrCommentFilter.IsNullOrEmpty()
            || pair.UserData.AliasOrUID.Contains(_characterOrCommentFilter, StringComparison.OrdinalIgnoreCase)
            || pair.GetNote()?.Contains(_characterOrCommentFilter, StringComparison.OrdinalIgnoreCase) == true
            || pair.PlayerName?.Contains(_characterOrCommentFilter, StringComparison.OrdinalIgnoreCase) == true;

    private static bool DrawCompactIconButton(FontAwesomeIcon icon, Vector2 size, string id)
    {
        var min = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton($"##compact-icon-{id}", size);
        var clicked = ImGui.IsItemClicked(ImGuiMouseButton.Left);
        var hovered = ImGui.IsItemHovered();
        var max = min + size;
        var scale = ImGuiHelpers.GlobalScale;
        var drawList = ImGui.GetWindowDrawList();

        var bg = hovered
            ? new Vector4(0.120f, 0.190f, 0.285f, 0.92f)
            : new Vector4(0.060f, 0.105f, 0.155f, 0.82f);
        var border = hovered ? SnowcloakColours.OnlineBlue : SnowcloakColours.CompactBorderSubtle;
        drawList.AddRectFilled(min, max, Colour.Vector4ToColour(bg), 5f * scale);
        drawList.AddRect(min, max, Colour.Vector4ToColour(border), 5f * scale, ImDrawFlags.None, 1f * scale);

        var iconText = icon.ToIconString();
        ImGui.PushFont(UiBuilder.IconFont);
        var iconSize = ImGui.CalcTextSize(iconText);
        drawList.AddText(min + (size - iconSize) * 0.5f, Colour.Vector4ToColour(Vector4.One), iconText);
        ImGui.PopFont();

        return clicked;
    }
}
