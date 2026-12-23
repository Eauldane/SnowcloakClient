using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using ElezenTools.UI;
using ElezenTools.UI.Mvu;
using Snowcloak.API.Dto.User;
using Snowcloak.API.Dto.Roleplay;
using Snowcloak.API.Data.Enum;
using Snowcloak.Core.Pairing;
using Snowcloak.Services.Pairing;
using Snowcloak.UI.Components;

namespace Snowcloak.UI.PairingAvailability;

public sealed class PairingAvailabilityView : IView<AvailabilityViewState>
{
    private const double HookCycleSeconds = 5.0;
    private const double HookFadeSeconds = 0.75;
    private int _sort;
    private int _lastSort;
    private AvailabilityViewState? _source;
    private AvailabilityViewState? _sorted;
    private static readonly string[] SortOptions = ["Name", "Distance", "Shared interests", "Availability"];
    private readonly FrostbrandPlayerMenu _menu = new();
    private readonly BbCodeRenderService _bbCodeRenderService;

    public PairingAvailabilityView(BbCodeRenderService bbCodeRenderService)
    {
        _bbCodeRenderService = bbCodeRenderService;
    }

    public void Draw(AvailabilityViewState state, IDispatcher dispatch)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(dispatch);

        DrawProfileFilterControls(state, dispatch);
        if (!ReferenceEquals(state, _source) || _sort != _lastSort)
        {
            _source = state;
            _lastSort = _sort;
            _sorted = state with
            {
                VisibleRows = _sort switch
                {
                    1 => state.VisibleRows.OrderBy(r => r.Distance).ToArray(),
                    2 => state.VisibleRows.OrderByDescending(r => BitOperations.PopCount((uint)(r.Intent & state.Intent))).ToArray(),
                    3 => state.VisibleRows.OrderByDescending(r => r.CanRequest).ThenByDescending(r => r.RpCard != null)
                        .ThenByDescending(r => r.Intent != FrostbrandIntent.None).ToArray(),
                    _ => state.VisibleRows,
                }
            };
        }
        state = _sorted!;

        if (state.VisibleCount == 0)
            ImGui.TextDisabled(state.TotalCount == 0 ? "No nearby players available." : "No matching players.");
        else if (state.UseProfileCards || ImGui.GetContentRegionAvail().X < 740f * ImGuiHelpers.GlobalScale)
            DrawPlayerCards(state);
        else
            DrawPlayerTable(state);

        if (_menu.Target is { } target)
        {
            var row = state.VisibleRows.FirstOrDefault(r => string.Equals(r.Ident, target, StringComparison.Ordinal));
            _menu.Draw(dispatch, row?.DisplayName, row?.CanRequest == true,
                row?.AllowIntroductions == true, row);
        }
    }

    private void DrawPlayerTable(AvailabilityViewState state)
    {
        var scale = ImGuiHelpers.GlobalScale;
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(6, 7) * scale);
        using var colors = ImRaii.PushColor(ImGuiCol.TableHeaderBg, SnowcloakColours.CompactPanelAlt)
            .Push(ImGuiCol.TableRowBgAlt, Colour.WithAlpha(SnowcloakColours.CompactBorderSubtle, 0.14f));
        using var table = ImRaii.Table("##frostbrand-nearby-v2", 11,
            ImGuiTableFlags.NoBordersInBodyUntilResize | ImGuiTableFlags.ScrollY | ImGuiTableFlags.RowBg | ImGuiTableFlags.Hideable |
            ImGuiTableFlags.Reorderable | ImGuiTableFlags.Resizable, ImGui.GetContentRegionAvail());
        if (!table) return;

        const ImGuiTableColumnFlags optional = ImGuiTableColumnFlags.DefaultHide;
        ImGui.TableSetupColumn("Character", ImGuiTableColumnFlags.WidthStretch | ImGuiTableColumnFlags.NoHide, 0.38f);
        ImGui.TableSetupColumn("Home World", ImGuiTableColumnFlags.WidthFixed, 90f * scale);
        ImGui.TableSetupColumn("Class", ImGuiTableColumnFlags.WidthFixed, 42f * scale);
        ImGui.TableSetupColumn("Distance", ImGuiTableColumnFlags.WidthFixed, 62f * scale);
        ImGui.TableSetupColumn("Game Gender", ImGuiTableColumnFlags.WidthFixed, 90f * scale);
        ImGui.TableSetupColumn("Pronouns", ImGuiTableColumnFlags.WidthFixed, 76f * scale);
        ImGui.TableSetupColumn("Looking for", ImGuiTableColumnFlags.WidthStretch, 0.32f);
        ImGui.TableSetupColumn("Tagline", ImGuiTableColumnFlags.WidthStretch, 0.30f);
        ImGui.TableSetupColumn("Tribe", optional);
        ImGui.TableSetupColumn("Level", optional);
        ImGui.TableSetupColumn("Approach", optional);
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableHeadersRow();
        foreach (var row in state.VisibleRows)
            DrawPlayer(row);
    }

    private void DrawProfileFilterControls(AvailabilityViewState state, IDispatcher dispatch)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var width = ImGui.GetContentRegionAvail().X;
        var gap = ImGui.GetStyle().ItemSpacing.X;
        var search = state.SearchQuery;
        var tag = state.TagQuery;
        var sortWidth = 176f * scale;
        var tagWidth = MathF.Min(174f * scale, width * 0.34f);
        var cards = state.UseProfileCards;
        var profiles = state.OnlyWithProfiles;
        var viewIcon = cards ? FontAwesomeIcon.List : FontAwesomeIcon.AddressCard;
        var viewWidth = ElezenImgui.GetIconButtonSize(viewIcon).X;
        var optionsWidth = sortWidth + ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X
            + ImGui.CalcTextSize("Only with profiles").X + viewWidth + 3 * gap;
        var wide = width >= tagWidth + gap + optionsWidth + 210 * scale;
        ImGui.SetNextItemWidth(width - tagWidth - gap - (wide ? optionsWidth : 0));
        if (ImGui.InputTextWithHint("##query", "Search players, worlds or interests", ref search, 160))
            dispatch.Dispatch(new SetSearchQueryIntent(search));
        ImGui.SameLine();
        ImGui.SetNextItemWidth(tagWidth);
        if (ImGui.InputTextWithHint("##tag", "Filter by tag", ref tag, 80))
            dispatch.Dispatch(new SetTagQueryIntent(tag));
        if (wide) ImGui.SameLine();
        ImGui.SetNextItemWidth(MathF.Min(sortWidth, width - viewWidth - gap));
        if (ImGui.BeginCombo("##sort", $"Sort by {SortOptions[_sort].ToLowerInvariant()}"))
        {
            for (var i = 0; i < SortOptions.Length; i++)
                if (ImGui.Selectable(SortOptions[i], i == _sort)) _sort = i;
            ImGui.EndCombo();
        }
        if (width >= optionsWidth) ImGui.SameLine();
        if (ImGui.Checkbox("Only with profiles", ref profiles)) dispatch.Dispatch(new SetOnlyWithProfilesIntent(profiles));
        ImGui.SameLine();
        if (ElezenImgui.IconButton(viewIcon)) dispatch.Dispatch(new SetUseProfileCardsIntent(!cards));
        ElezenImgui.AttachTooltip(cards ? "Show list" : "Show profile cards");
    }

    private void DrawPlayerCards(AvailabilityViewState state)
    {
        using var background = ImRaii.PushColor(ImGuiCol.ChildBg, Vector4.Zero);
        using var child = ImRaii.Child("##frostbrand-cards", Vector2.Zero, false);
        if (!child) return;

        foreach (var row in state.VisibleRows)
        {
            using var id = ImRaii.PushId(row.Ident);
            ImGui.BeginGroup();
            DrawCompactText(row.DisplayName);
            if (ImGui.GetContentRegionAvail().X > ImGui.CalcTextSize(row.HomeWorldName).X + ImGui.GetItemRectSize().X + 12 * ImGuiHelpers.GlobalScale)
                ImGui.SameLine();
            ImGui.TextColored(SnowcloakColours.CompactTextMuted, row.HomeWorldName);
            var distance = float.IsFinite(row.Distance) ? $"  ·  {row.Distance:0}y" : string.Empty;
            ImGui.TextColored(row.ClassColor, $"{row.ClassName} {row.LevelText}{distance}");
            ImGui.TextColored(SnowcloakColours.CompactTextMuted, $"{row.GenderText}  ·  {row.TribeName}");
            DrawCardLabelValue("Pronouns", row.Profile?.Pronouns);
            DrawInterests(row, state.UseProfileCards);
            if (state.UseProfileCards)
            {
                if (!string.IsNullOrWhiteSpace(row.Profile?.Tagline)) DrawCompactText(row.Profile.Tagline);
                DrawCardLabelValue("Approach", row.Profile?.Approachability);
                var rpCard = GetActiveRpCard(row);
                DrawRpAvailability(rpCard);
                if (rpCard?.CurrentHook == null) DrawRotatingHook(row);
                DrawCardTags(row.VisibleTags);
            }
            ImGui.Dummy(new Vector2(ImGui.GetContentRegionAvail().X, 0));
            ImGui.EndGroup();
            if (ImGui.IsItemHovered())
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                if (ImGui.IsMouseClicked(ImGuiMouseButton.Right) ||
                    (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && !ImGui.IsAnyItemActive()))
                    _menu.Select(row.Ident);
            }
            ModernSection.SoftSeparator();
        }
    }

    private void DrawCompactText(string text)
        => _bbCodeRenderService.Render(text, ImGui.GetContentRegionAvail().X, ProfileBbCodeRenderOptions.Compact);

    private void DrawCardLabelValue(string label, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        ImGui.TextColored(ImGuiColors.DalamudGrey, label);
        ImGui.SameLine();
        DrawCompactText(value);
    }

    private void DrawRotatingHook(AvailabilityRow row)
    {
        var hooks = row.Profile?.Hooks
            .Where(hook => !string.IsNullOrWhiteSpace(hook.Title) || !string.IsNullOrWhiteSpace(hook.Description))
            .ToList();
        if (hooks == null || hooks.Count == 0)
            return;

        var (hook, alpha, index) = SelectDisplayedHook(row.Ident, hooks);
        ImGui.Spacing();
        ImGui.TextColored(Colour.WithAlpha(ImGuiColors.DalamudGrey, alpha), hooks.Count == 1 ? "RP Hook:" : $"RP Hook {index + 1}/{hooks.Count}:");
        using (ImRaii.PushColor(ImGuiCol.Text, Colour.WithAlpha(ImGuiColors.HealerGreen, alpha)))
        {
            DrawCompactText(string.IsNullOrWhiteSpace(hook.Title) ? "Hook" : hook.Title);
        }

        if (!string.IsNullOrWhiteSpace(hook.Description))
        {
            using (ImRaii.PushColor(ImGuiCol.Text, Colour.WithAlpha(ImGuiColors.DalamudWhite, alpha)))
            {
                DrawCompactText(hook.Description);
            }
        }
    }

    private void DrawRpAvailability(RpAvailabilityCardDto? card)
    {
        if (card == null)
            return;
        ImGui.Spacing();
        ImGui.TextColored(ImGuiColors.HealerGreen, "RP: " + RpAvailabilityLabel(card.State));
        if (card.Themes.Count > 0)
        {
            ImGui.SameLine();
            ImGui.TextColored(ImGuiColors.DalamudGrey, string.Join(" - ", card.Themes.Select(RpThemeLabel)));
        }
        if (card.CurrentHook != null)
        {
            ImGui.TextColored(ImGuiColors.DalamudGrey, "Current hook:");
            ImGui.SameLine();
            DrawCompactText(card.CurrentHook.Title);
            if (!string.IsNullOrWhiteSpace(card.CurrentHook.Description))
                DrawCompactText(card.CurrentHook.Description);
        }
    }

    private static (CharacterProfileHookDto Hook, float Alpha, int Index) SelectDisplayedHook(string ident, List<CharacterProfileHookDto> hooks)
    {
        if (hooks.Count == 1)
            return (hooks[0], 1f, 0);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        var offset = GetStablePhaseOffset(ident);
        var cyclePosition = (now + offset) % (hooks.Count * HookCycleSeconds);
        var index = (int)(cyclePosition / HookCycleSeconds);
        var localPosition = cyclePosition - index * HookCycleSeconds;
        var fadeIn = localPosition / HookFadeSeconds;
        var fadeOut = (HookCycleSeconds - localPosition) / HookFadeSeconds;
        var alpha = (float)Math.Clamp(Math.Min(fadeIn, fadeOut), 0.08, 1.0);
        return (hooks[index], alpha, index);
    }

    private static double GetStablePhaseOffset(string value)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var character in value)
                hash = (hash ^ character) * 16777619u;
            return hash % 1000 / 1000.0 * HookCycleSeconds;
        }
    }

    private static void DrawCardTags(IReadOnlyList<UserProfileTagDto> tags)
    {
        if (tags.Count == 0)
            return;

        var visibleTags = tags.Take(6).Select(tag => $"{ProfileTagChipRenderer.GetTypeLabel(tag.Type)}: {tag.Value}");
        ImGui.TextColored(ImGuiColors.DalamudGrey, "Tags:");
        ImGui.SameLine();
        ImGui.TextWrapped(string.Join("   ", visibleTags));
    }

    private void DrawPlayer(AvailabilityRow row)
    {
        using var id = ImRaii.PushId(row.Ident);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        var start = ImGui.GetCursorScreenPos();
        if (ImGui.Selectable("##player", string.Equals(_menu.Target, row.Ident, StringComparison.Ordinal), ImGuiSelectableFlags.SpanAllColumns,
            new Vector2(0, ImGui.GetTextLineHeight())) || ImGui.IsItemClicked(ImGuiMouseButton.Right))
            _menu.Select(row.Ident);
        if (ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        ImGui.SetCursorScreenPos(start);
        DrawCompactText(row.DisplayName);
        if (ImGui.TableNextColumn()) ImGui.TextUnformatted(row.HomeWorldName);
        if (ImGui.TableNextColumn()) ImGui.TextColored(row.ClassColor, row.ClassName);
        if (ImGui.TableNextColumn() && float.IsFinite(row.Distance)) ImGui.TextUnformatted($"{row.Distance:0}y");
        if (ImGui.TableNextColumn()) ImGui.TextUnformatted(row.GenderText);
        if (ImGui.TableNextColumn()) DrawProfileCell(row.Profile?.Pronouns);
        if (ImGui.TableNextColumn()) DrawInterests(row, false);
        if (ImGui.TableNextColumn()) DrawProfileCell(row.Profile?.Tagline);
        if (ImGui.TableNextColumn()) ImGui.TextUnformatted(row.TribeName);
        if (ImGui.TableNextColumn()) ImGui.TextUnformatted(row.LevelText);
        if (ImGui.TableNextColumn()) DrawProfileCell(row.Profile?.Approachability);
    }

    private void DrawProfileCell(string? text)
    {
        if (!string.IsNullOrWhiteSpace(text)) DrawCompactText(text);
    }

    private static RpAvailabilityCardDto? GetActiveRpCard(AvailabilityRow row)
        => row.RpCard is { Paused: false } card && card.ExpiresAtUtc > DateTimeOffset.UtcNow ? card : null;

    private static void DrawInterests(AvailabilityRow row, bool showFullRpCard)
    {
        if (row.Intent != FrostbrandIntent.None)
        {
            using var color = ImRaii.PushColor(ImGuiCol.Text, SnowcloakColours.OnlineBlue);
            ImGui.TextWrapped(row.Intent.ToString());
        }
        else if (string.IsNullOrWhiteSpace(row.Profile?.RpStatus))
        {
            ImGui.TextColored(SnowcloakColours.CompactTextMuted, row.Status);
        }

        var rp = GetActiveRpCard(row);
        if (rp != null && showFullRpCard) return;
        var rpStatus = rp == null ? row.Profile?.RpStatus : RpAvailabilityLabel(rp.State);
        if (!string.IsNullOrWhiteSpace(rpStatus))
        {
            using var muted = ImRaii.PushColor(ImGuiCol.Text, SnowcloakColours.CompactTextMuted);
            ImGui.TextWrapped($"RP · {rpStatus}");
        }
    }

    private static string RpAvailabilityLabel(RpAvailabilityState state) => state switch
    {
        RpAvailabilityState.OpenToWalkUps => "Walk-ups",
        RpAvailabilityState.SeekingHooks => "Seeking hooks",
        RpAvailabilityState.InScene => "In scene",
        RpAvailabilityState.OutOfCharacter => "OOC",
        RpAvailabilityState.Away => "AFK",
        _ => "Closed",
    };

    private static string RpThemeLabel(RpTheme theme) => theme switch
    {
        RpTheme.SliceOfLife => "Slice of life",
        RpTheme.LoreHeavy => "Lore-heavy",
        _ => theme.ToString(),
    };

}
