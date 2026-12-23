using Snowcloak.API.Data.Enum;
using System.Globalization;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using ElezenTools.UI;
using Snowcloak.API.Data.Extensions;
using Snowcloak.Configuration;
using Snowcloak.UI.Handlers;
using Snowcloak.WebAPI;
using System.Numerics;

namespace Snowcloak.UI.Components;

public class PairGroupsUi
{
    private readonly ApiController _apiController;
    private readonly SnowcloakConfigService _snowcloakConfig;
    private readonly SelectPairForGroupUi _selectGroupForPairUi;
    private readonly TagHandler _tagHandler;

    public PairGroupsUi(SnowcloakConfigService snowcloakConfig, TagHandler tagHandler, ApiController apiController,
        SelectPairForGroupUi selectGroupForPairUi)
    {
        _snowcloakConfig = snowcloakConfig;
        _tagHandler = tagHandler;
        _apiController = apiController;
        _selectGroupForPairUi = selectGroupForPairUi;
    }

    public void Draw(List<DrawUserPair> visibleUsers, List<DrawUserPair> onlineUsers, List<DrawUserPair> pausedUsers, List<DrawUserPair> offlineUsers,
        IReadOnlyList<DrawPairBase> requesterRows)
    {
        var allUsers = visibleUsers.Concat(onlineUsers).Concat(pausedUsers).Concat(offlineUsers)
            .DistinctBy(static row => row.UID, StringComparer.Ordinal).ToList();
        if (!_snowcloakConfig.Current.ShowVisibleUsersSeparately)
            onlineUsers = onlineUsers.Concat(visibleUsers.Where(static row => row.IsOnline && row.UserPair!.OtherPermissions.IsPaired()
                && !row.UserPair.OwnPermissions.IsPaused() && !row.UserPair.OtherPermissions.IsPaused()))
                .DistinctBy(static row => row.UID, StringComparer.Ordinal).ToList();
        DrawUserPairs(_tagHandler.GetAllTagsSorted(), allUsers, visibleUsers, onlineUsers, pausedUsers, offlineUsers, requesterRows);
    }

    private void DrawButtons(string tag, List<DrawUserPair> availablePairsInThisTag)
    {
        var allArePaused = availablePairsInThisTag.All(pair => pair.UserPair!.OwnPermissions.IsPaused());
        var pauseButton = allArePaused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause;
        var flyoutMenuX = ElezenImgui.GetIconButtonSize(FontAwesomeIcon.Bars).X;
        var pauseButtonX = ElezenImgui.GetIconButtonSize(pauseButton).X;
        var windowX = ImGui.GetWindowContentRegionMin().X;
        var windowWidth = ElezenImgui.GetWindowContentRegionWidth();
        var spacingX = ImGui.GetStyle().ItemSpacing.X;

        var buttonPauseOffset = windowX + windowWidth - flyoutMenuX - spacingX - pauseButtonX;
        ImGui.SameLine(buttonPauseOffset);
        if (ElezenImgui.IconButton(pauseButton))
        {
            // If all of the currently visible pairs (after applying filters to the pairs)
            // are paused we display a resume button to resume all currently visible (after filters)
            // pairs. Otherwise, we just pause all the remaining pairs.
            if (allArePaused)
            {
                // If all are paused => resume all
                ResumeAllPairs(availablePairsInThisTag);
            }
            else
            {
                // otherwise pause all remaining
                PauseRemainingPairs(availablePairsInThisTag);
            }
        }
        if (allArePaused)
        {
            ElezenImgui.AttachTooltip(string.Format(CultureInfo.CurrentCulture, "Resume pairing with all pairs in {0}", tag));
        }
        else
        {
            ElezenImgui.AttachTooltip(string.Format(CultureInfo.CurrentCulture, "Pause pairing with all pairs in {0}", tag));
        }

        var buttonDeleteOffset = windowX + windowWidth - flyoutMenuX;
        ImGui.SameLine(buttonDeleteOffset);
        if (ElezenImgui.IconButton(FontAwesomeIcon.Bars))
        {
            ImGui.OpenPopup("Group Flyout Menu");
        }

        if (ImGui.BeginPopup("Group Flyout Menu"))
        {
            using (ImRaii.PushId($"buttons-{tag}")) DrawGroupMenu(tag);
            ImGui.EndPopup();
        }
    }

    private void DrawCategory(string tag, IEnumerable<DrawUserPair> onlineUsers, IEnumerable<DrawUserPair> pausedUsers, IEnumerable<DrawUserPair> allUsers, IEnumerable<DrawUserPair>? visibleUsers = null, IEnumerable<DrawPairBase>? extraRows = null)
    {
        IEnumerable<DrawUserPair> usersInThisTag;
        HashSet<string>? otherUidsTaggedWithTag = null;
        bool isSpecialTag = false;
        int visibleInThisTag = 0;

        if (tag is TagHandler.CustomPausedTag)
        {
            usersInThisTag = pausedUsers;
            isSpecialTag = true;
        }
        else if (tag is TagHandler.CustomOfflineTag or TagHandler.CustomOnlineTag or TagHandler.CustomVisibleTag or TagHandler.CustomUnpairedTag)
        {
            usersInThisTag = onlineUsers;
            isSpecialTag = true;
        }
        else
        {
            otherUidsTaggedWithTag = _tagHandler.GetOtherUidsForTag(tag);
            usersInThisTag = onlineUsers
                .Where(pair => otherUidsTaggedWithTag.Contains(pair.UID))
                .ToList();
            visibleInThisTag = visibleUsers?.Count(p => otherUidsTaggedWithTag.Contains(p.UID)) ?? 0;
        }

        var usersInThisTagList = usersInThisTag.Cast<DrawPairBase>().ToList();
        if (extraRows != null) usersInThisTagList.AddRange(extraRows);
        if (isSpecialTag && !usersInThisTagList.Any()) return;

        var isOpen = _tagHandler.IsTagOpen(tag);
        var scale = ImGuiHelpers.GlobalScale;
        var headerHeight = ImGui.GetTextLineHeightWithSpacing() + 6f * scale;
        var sectionMin = ImGui.GetCursorScreenPos();
        var taggedUsers = isSpecialTag ? [] : allUsers.Where(row => otherUidsTaggedWithTag!.Contains(row.UID)).ToList();
        var pausedInTag = isSpecialTag ? pausedUsers.Count() : taggedUsers.Count(row => row.UserPair!.OtherPermissions.IsPaired() && row.UserPair.OwnPermissions.IsPaused());
        var onlineInTag = isSpecialTag ? usersInThisTagList.Count : taggedUsers.Count(row => row.IsOnline
            && row.UserPair!.OtherPermissions.IsPaired() && !row.UserPair.OwnPermissions.IsPaused() && !row.UserPair.OtherPermissions.IsPaused());
        DrawName(tag, isSpecialTag, visibleInThisTag, onlineInTag, pausedInTag, isSpecialTag ? null : taggedUsers.Count, headerHeight);
        if (!isSpecialTag)
        {
            var restorePos = ImGui.GetCursorPos();
            ImGui.SetCursorScreenPos(sectionMin);
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 2f * scale);
            using (ImRaii.PushId($"group-{tag}-buttons")) DrawButtons(tag, taggedUsers);
            ImGui.SetCursorPos(restorePos);
        }

        if (isOpen)
        {
            ImGui.Indent(14f * scale);
            DrawPairs(usersInThisTagList);
            ImGui.Unindent(14f * scale);
        }

        var sectionMax = ImGui.GetCursorScreenPos() + new Vector2(ImGui.GetContentRegionAvail().X, 0f);
        ImGui.GetWindowDrawList().AddLine(
            sectionMin with { Y = sectionMax.Y },
            sectionMax,
            Colour.Vector4ToColour(new Vector4(SnowcloakColours.CompactBorderSubtle.X, SnowcloakColours.CompactBorderSubtle.Y, SnowcloakColours.CompactBorderSubtle.Z, 0.18f)),
            1f * scale);
    }

    private void DrawGroupMenu(string tag)
    {
        if (ElezenImgui.ShowIconButton(FontAwesomeIcon.Users, string.Format(CultureInfo.CurrentCulture, "Add people to {0}", tag)))
        {
            _selectGroupForPairUi.Open(tag);
        }
        ElezenImgui.AttachTooltip(string.Format(CultureInfo.CurrentCulture, "Add more users to Group {0}", tag));
        
        if (ElezenImgui.ShowIconButton(FontAwesomeIcon.Trash, string.Format(CultureInfo.CurrentCulture, "Delete {0}", tag)) && ElezenImgui.CtrlPressed())
        {
            _tagHandler.RemoveTag(tag);
        }
        ElezenImgui.AttachTooltip(string.Format(CultureInfo.CurrentCulture, "Delete Group {0} (Will not delete the pairs){1}Hold CTRL to delete", tag, Environment.NewLine));
    }

    private void DrawName(string tag, bool isSpecialTag, int visible, int online, int paused, int? total, float headerHeight)
    {
        string displayedName = tag switch
        {
            TagHandler.CustomUnpairedTag => "Unpaired",
            TagHandler.CustomOfflineTag => "Offline",
            TagHandler.CustomOnlineTag => _snowcloakConfig.Current.ShowOfflineUsersSeparately ? "Online" : "Contacts",
            TagHandler.CustomPausedTag => "Paused",
            TagHandler.CustomVisibleTag => "Visible",
            _ => tag
        };

        string resultFolderName = !isSpecialTag
            ? string.Format(CultureInfo.CurrentCulture, "{0} ({1}/{2}/{3}/{4} Pairs)", displayedName, visible, online, paused, total)
            : $"{displayedName} ({online} {(online == 1 ? "Pair" : "Pairs")})";
        var headerHovered = DrawSectionHeader(tag, resultFolderName, headerHeight);
        if (!isSpecialTag && headerHovered)
        {
            ImGui.BeginTooltip();
            ImGui.TextUnformatted(string.Format(CultureInfo.CurrentCulture, "Group {0}", tag));
            ImGui.Separator();
            ImGui.TextUnformatted(string.Format(CultureInfo.CurrentCulture, "{0} Pairs visible", visible));
            ImGui.TextUnformatted(string.Format(CultureInfo.CurrentCulture, "{0} Pairs online", online));
            ImGui.TextUnformatted(string.Format(CultureInfo.CurrentCulture, "{0} Pairs paused", paused));
            ImGui.TextUnformatted(string.Format(CultureInfo.CurrentCulture, "{0} Pairs total", total));
            ImGui.EndTooltip();
        }
    }

    internal bool DrawSectionHeader(string tag, string title)
    {
        DrawSectionHeader(tag, title, ImGui.GetTextLineHeightWithSpacing() + 6f * ImGuiHelpers.GlobalScale);
        return _tagHandler.IsTagOpen(tag);
    }

    private bool DrawSectionHeader(string tag, string title, float headerHeight)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var headerMin = ImGui.GetCursorScreenPos();
        var headerMax = headerMin + new Vector2(ImGui.GetContentRegionAvail().X, headerHeight);
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(headerMin, headerMax, Colour.Vector4ToColour(new Vector4(0.030f, 0.073f, 0.108f, 0.76f)), 0f);
        drawList.AddLine(headerMin with { Y = headerMax.Y }, headerMax, Colour.Vector4ToColour(new Vector4(SnowcloakColours.CompactBorderSubtle.X, SnowcloakColours.CompactBorderSubtle.Y, SnowcloakColours.CompactBorderSubtle.Z, 0.24f)), 1f * scale);
        ImGui.InvisibleButton($"##section-header-{tag}", new Vector2(ImGui.GetContentRegionAvail().X, headerHeight));
        var headerClicked = ImGui.IsItemClicked(ImGuiMouseButton.Left);
        var headerHovered = ImGui.IsItemHovered();
        ImGui.SetCursorScreenPos(headerMin + new Vector2(4f * scale, (headerHeight - ImGui.GetTextLineHeight()) * 0.5f));

        var icon = _tagHandler.IsTagOpen(tag) ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronRight;
        using (ImRaii.PushColor(ImGuiCol.Text, Vector4.One))
        {
            ElezenImgui.ShowIcon(icon);
        }
        ImGui.SameLine();
        ImGui.TextUnformatted(title);
        if (headerClicked)
        {
            ToggleTagOpen(tag);
        }

        ImGui.SetCursorScreenPos(new Vector2(headerMin.X, headerMax.Y));
        return headerHovered;
    }

    private static void DrawPairs(IEnumerable<DrawPairBase> availablePairsInThisCategory)
    {
        // These are all the OtherUIDs that are tagged with this tag
        UidDisplayHandler.RenderPairList(availablePairsInThisCategory);
        ImGuiHelpers.ScaledDummy(3);
    }

    private void DrawUserPairs(List<string> tagsWithPairsInThem, List<DrawUserPair> allUsers, IEnumerable<DrawUserPair> visibleUsers, IEnumerable<DrawUserPair> onlineUsers, IEnumerable<DrawUserPair> pausedUsers, IEnumerable<DrawUserPair> offlineUsers, IReadOnlyList<DrawPairBase> requesterRows)
    {
        var separate = _snowcloakConfig.Current.ShowVisibleUsersSeparately;
        var otherRows = requesterRows.Where(row => !separate || !row.Pair.IsVisible);
        if (separate)
        {
            using (ImRaii.PushId("$group-VisibleCustomTag")) DrawCategory(TagHandler.CustomVisibleTag, visibleUsers, [], allUsers, extraRows: requesterRows.Where(row => row.Pair.IsVisible));
        }

        var visibleUids = visibleUsers.Select(static row => row.UID).ToHashSet(StringComparer.Ordinal);
        var combinedUsers = _snowcloakConfig.Current.ShowVisibleUsersSeparately
            ? allUsers.Where(row => !visibleUids.Contains(row.UID)).ToList()
            : allUsers;
        foreach (var tag in tagsWithPairsInThem)
        {
            if (_snowcloakConfig.Current.ShowOfflineUsersSeparately)
            {
                using (ImRaii.PushId($"group-{tag}")) DrawCategory(tag, onlineUsers, pausedUsers, allUsers, visibleUsers);
            }
            else
            {
                using (ImRaii.PushId($"group-{tag}")) DrawCategory(tag, combinedUsers, pausedUsers, allUsers, visibleUsers);
            }
        }

        if (_snowcloakConfig.Current.ShowOfflineUsersSeparately)
        {
            using (ImRaii.PushId($"group-OnlineCustomTag")) DrawCategory(TagHandler.CustomOnlineTag,
                onlineUsers.Where(u => !_tagHandler.HasAnyTag(u.UID)).ToList(), [], allUsers, extraRows: otherRows);
            if (pausedUsers.Any()) using (ImRaii.PushId("group-PausedCustomTag")) DrawCategory(TagHandler.CustomPausedTag,
                Enumerable.Empty<DrawUserPair>(), pausedUsers, allUsers);
            using (ImRaii.PushId($"group-OfflineCustomTag")) DrawCategory(TagHandler.CustomOfflineTag,
                offlineUsers.Where(u => u.UserPair!.OtherPermissions.IsPaired()).ToList(), Enumerable.Empty<DrawUserPair>(), allUsers);
        }
        else
        {
            using (ImRaii.PushId($"group-OnlineCustomTag")) DrawCategory(TagHandler.CustomOnlineTag,
                combinedUsers.Where(u => u.UserPair!.OtherPermissions.IsPaired() && !_tagHandler.HasAnyTag(u.UID)).ToList(), [], allUsers, extraRows: otherRows);
        }

        using (ImRaii.PushId($"group-UnpairedCustomTag")) DrawCategory(TagHandler.CustomUnpairedTag,
            offlineUsers.Where(u => !u.UserPair!.OtherPermissions.IsPaired()).ToList(), Enumerable.Empty<DrawUserPair>(), allUsers);
    }


    private void PauseRemainingPairs(List<DrawUserPair> availablePairs)
    {
        foreach (var pairToPause in availablePairs.Where(pair => !pair.UserPair!.OwnPermissions.IsPaused()))
        {
            var perm = pairToPause.UserPair!.OwnPermissions;
            perm.SetPaused(paused: true);
            _ = _apiController.UserSetPairPermissions(new(new(pairToPause.UID), perm, UserPermissions.Paused));
        }
    }

    private void ResumeAllPairs(List<DrawUserPair> availablePairs)
    {
        foreach (var pairToPause in availablePairs)
        {
            var perm = pairToPause.UserPair!.OwnPermissions;
            perm.SetPaused(paused: false);
            _ = _apiController.UserSetPairPermissions(new(new(pairToPause.UID), perm, UserPermissions.Paused));
        }
    }

    private void ToggleTagOpen(string tag)
    {
        bool open = !_tagHandler.IsTagOpen(tag);
        _tagHandler.SetTagOpen(tag, open);
    }
}
