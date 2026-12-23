using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using ElezenTools.UI;
using ElezenTools.UI.Mvu;
using Snowcloak.Configuration;
using Snowcloak.Services;
using Snowcloak.Services.Pairing;
using Snowcloak.API.Dto.User;
using Snowcloak.UI.PairingAvailability;

namespace Snowcloak.UI.Components;

internal sealed class FrostbrandPanel
{
    private readonly SnowcloakConfigService _configService;
    private readonly PairRequestService _requests;
    private readonly DalamudUtilService _dalamud;
    private readonly IDispatcher _dispatcher;
    private readonly FrostbrandEnableFlow _enableFlow = new();
    private readonly PairingAvailabilityView _nearby;
    private readonly FrostbrandFilterEditor _filterEditor;
    private bool _selectOpeningTab;
    private enum Tab { Nearby, Requests, Sent, Availability, Settings }
    private Tab _tab;
    private readonly string[] _labels = ["Nearby", "Requests", "Sent", "Availability", "Settings"];

    public FrostbrandPanel(SnowcloakConfigService configService, PairingFilterConfigService filterConfigService,
        DalamudUtilService dalamudUtilService, PairDisplayDecorationService guiHookService,
        PairRequestService requests, IDispatcher dispatcher, BbCodeRenderService bbCode)
    {
        _configService = configService;
        _requests = requests;
        _nearby = new(bbCode);
        _dalamud = dalamudUtilService;
        _dispatcher = dispatcher;
        _filterEditor = new FrostbrandFilterEditor(configService, filterConfigService,
            dalamudUtilService, guiHookService);
    }

    public void SelectOpeningTab() => _selectOpeningTab = true;

    public void Draw(AvailabilityViewState state)
    {
        var scale = ImGuiHelpers.GlobalScale;
        using var style = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(10, 8) * scale)
            .Push(ImGuiStyleVar.FramePadding, new Vector2(9, 5) * scale)
            .Push(ImGuiStyleVar.CellPadding, new Vector2(6, 4) * scale);
        _enableFlow.Draw(state, _dispatcher);
        if (state.PairingEnabled) DrawSnooze();
        if (_requests.VisibilityPending) ImGui.TextDisabled("Updating visibility...");
        if (_configService.Current.PairRequestFriendsOnly) ImGui.TextWrapped("Friends only is no longer available. Review filters before enabling.");

        var enabled = state.PairingEnabled && _requests.SnoozedUntil == null;
        var pending = state.PendingRequestCount;
        if (_selectOpeningTab)
        {
            _tab = pending > 0 ? Tab.Requests : enabled ? Tab.Nearby : Tab.Availability;
        }
        _selectOpeningTab = false;

        _labels[(int)Tab.Nearby] = $"Nearby ({state.VisibleCount})";
        _labels[(int)Tab.Requests] = pending > 0 ? $"Requests ({pending})" : "Requests";
        var sent = _requests.Inbox.Sent.Length;
        _labels[(int)Tab.Sent] = sent > 0 ? $"Sent ({sent})" : "Sent";
        var tabWidth = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X * (_labels.Length - 1)) / _labels.Length;
        var selected = (int)_tab;
        if (_labels.All(label => ImGui.CalcTextSize(label).X + 12 * scale <= tabWidth))
            selected = Array.IndexOf(_labels, ModernTabBar.Draw("frostbrand", _labels, _labels[selected]));
        else
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.Combo("##frostbrand-tabs", ref selected, _labels, _labels.Length);
        }
        _tab = (Tab)selected;

        using var bg = ImRaii.PushColor(ImGuiCol.ChildBg, SnowcloakColours.CompactPanel);
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(14, 12) * scale);
        using var content = ImRaii.Child($"##frostbrand-{_tab}", Vector2.Zero, true);
        if (!content) return;
        switch (_tab)
        {
            case Tab.Nearby:
                if (enabled) _nearby.Draw(state, _dispatcher);
                else ImGui.TextDisabled(state.PairingEnabled ? "Frostbrand is snoozed." : "Frostbrand is disabled.");
                break;
            case Tab.Requests:
                FrostbrandPendingRequestsView.Draw(state, _dispatcher);
                break;
            case Tab.Sent:
                DrawSent();
                break;
            case Tab.Availability:
                DrawAvailability();
                break;
            case Tab.Settings:
                _filterEditor.Draw();
                break;
        }
    }

    private static readonly FrostbrandIntent[] Interests = Enum.GetValues<FrostbrandIntent>()
        .Where(intent => intent != FrostbrandIntent.None).ToArray();

    private void DrawAvailability()
    {
        var config = _configService.Current;
        var wide = ImGui.GetContentRegionAvail().X >= 680 * ImGuiHelpers.GlobalScale;
        using var spacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(12, 9) * ImGuiHelpers.GlobalScale);
        using var table = ImRaii.Table("##availability-options", wide ? 2 : 1, ImGuiTableFlags.SizingStretchSame);
        if (!table) return;
        ImGui.TableNextColumn();
        FrostbrandPanelChrome.DrawSectionTitle(FontAwesomeIcon.Eye, "Visibility");
        DrawAudience("Visible to", config.FrostbrandVisibility, v => _configService.Update(c => c.FrostbrandVisibility = v));
        DrawAudience("Requests from", config.FrostbrandRequests, v => _configService.Update(c => c.FrostbrandRequests = v));
        var introductions = config.FrostbrandAllowIntroductions;
        if (ImGui.Checkbox("Allow introductions", ref introductions))
            _configService.Update(c => c.FrostbrandAllowIntroductions = introductions);

        ImGui.TableNextColumn();
        FrostbrandPanelChrome.DrawSectionTitle(FontAwesomeIcon.Search, "Looking for");
        using (var interests = ImRaii.Table("##interests", 2, ImGuiTableFlags.SizingStretchSame))
        {
            if (interests)
            {
                foreach (var intent in Interests)
                {
                    ImGui.TableNextColumn();
                    var selected = config.FrostbrandIntent.HasFlag(intent);
                    if (ImGui.Checkbox(intent.ToString(), ref selected))
                        _configService.Update(c => c.FrostbrandIntent = selected ? c.FrostbrandIntent | intent : c.FrostbrandIntent & ~intent);
                }
            }
        }
        var expiry = config.FrostbrandIntentUntil;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.55f);
        if (ImGui.BeginCombo("Duration", expiry == null ? "Until cleared" : Remaining(expiry.Value)))
        {
            if (ImGui.Selectable("Until cleared")) _configService.Update(c => c.FrostbrandIntentUntil = null);
            foreach (var minutes in new[] { 30, 60, 180 })
                if (ImGui.Selectable($"{minutes} min")) _configService.Update(c => c.FrostbrandIntentUntil = DateTimeOffset.UtcNow.AddMinutes(minutes));
            ImGui.EndCombo();
        }
    }

    private static string Remaining(DateTimeOffset until)
        => $"{Math.Max(0, Math.Ceiling((until - DateTimeOffset.UtcNow).TotalMinutes))} min left";

    private void DrawSnooze()
    {
        var until = _requests.SnoozedUntil;
        var icon = until == null ? FontAwesomeIcon.Clock : FontAwesomeIcon.Play;
        var label = until == null ? "Snooze" : "Resume";
        var width = ElezenImgui.GetIconButtonTextSize(icon, label);
        var end = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        var status = until == null ? "" : until == DateTimeOffset.MaxValue ? "Until logout" : Remaining(until.Value);
        var offset = width + (until == null ? 0 : ImGui.CalcTextSize(status).X + ImGui.GetStyle().ItemSpacing.X);
        if (ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X < ImGui.GetWindowPos().X + end - offset)
            ImGui.SameLine(end - offset);
        if (until != null)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(SnowcloakColours.CompactTextMuted, status);
            ImGui.SameLine();
            if (ElezenImgui.ShowIconButton(icon, label)) _requests.Snooze(null);
            return;
        }
        if (ElezenImgui.ShowIconButton(icon, label)) ImGui.OpenPopup("##snooze");
        if (!ImGui.BeginPopup("##snooze")) return;
        if (ImGui.MenuItem("15 minutes")) _requests.Snooze(DateTimeOffset.UtcNow.AddMinutes(15));
        if (ImGui.MenuItem("1 hour")) _requests.Snooze(DateTimeOffset.UtcNow.AddHours(1));
        if (ImGui.MenuItem("Until logout")) _requests.Snooze(DateTimeOffset.MaxValue);
        ImGui.EndPopup();
    }

    private static void DrawAudience(string label, FrostbrandAudience current, Action<FrostbrandAudience> change)
    {
        static string Name(FrostbrandAudience value) => value switch
        {
            FrostbrandAudience.PartyOrAlliance => "Party or alliance",
            FrostbrandAudience.Syncshells => "Shared syncshells",
            _ => value.ToString(),
        };
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.55f);
        if (!ImGui.BeginCombo(label, Name(current))) return;
        foreach (var value in Enum.GetValues<FrostbrandAudience>())
            if (ImGui.Selectable(Name(value), value == current)) change(value);
        ImGui.EndCombo();
    }

    private void DrawSent()
    {
        var inbox = _requests.Inbox;
        ModernSection.Header(FontAwesomeIcon.PaperPlane, "Sent requests");
        ImGui.SameLine(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - ElezenImgui.GetIconButtonSize(FontAwesomeIcon.Sync).X);
        if (ElezenImgui.IconButton(FontAwesomeIcon.Sync)) _requests.RefreshInbox();
        ElezenImgui.AttachTooltip("Refresh sent requests");
        if (inbox.Sent.Length == 0)
        {
            ImGui.TextDisabled("No sent requests.");
            return;
        }
        using var list = ImRaii.Table("##sent", 2, ImGuiTableFlags.RowBg);
        if (!list) return;
        ImGui.TableSetupColumn("Character", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed,
            ElezenImgui.GetIconButtonTextSize(FontAwesomeIcon.Undo, "Withdraw"));
        foreach (var request in inbox.Sent)
        {
            using var id = ImRaii.PushId(request.RequestId.ToString());
            var name = request.Ident == null ? null : _dalamud.FindPlayerByNameHash(request.Ident).Name;
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextWrapped(string.IsNullOrWhiteSpace(name) ? "Unknown character" : name);
            ImGui.TextColored(SnowcloakColours.CompactTextMuted, $"{request.RequestedAt.LocalDateTime:g}");
            ImGui.TableNextColumn();
            if (ElezenImgui.ShowIconButton(FontAwesomeIcon.Undo, "Withdraw"))
                _dispatcher.Dispatch(new WithdrawRequestIntent(request.RequestId));
        }
    }
}
