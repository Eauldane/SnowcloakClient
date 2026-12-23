using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using ElezenTools.UI;
using ElezenTools.UI.Mvu;
using Snowcloak.Core.Pairing;

namespace Snowcloak.UI.PairingAvailability;

internal sealed class FrostbrandPlayerMenu
{
    private const string Menu = "##frostbrand-player";
    private const string Composer = "Send with introduction###frostbrand-intro";
    private static readonly string[] Presets = ["GPose", "Roleplay", "Appearance sync", "Event"];
    private bool _open;
    private string _intro = string.Empty;

    public string? Target { get; private set; }

    public void Select(string ident)
    {
        Target = ident;
        _open = true;
    }

    public void Draw(IDispatcher dispatch, string? name, bool canRequest, bool introductions, AvailabilityRow? row = null)
    {
        if (Target is not { } ident) return;
        var scale = ImGuiHelpers.GlobalScale;
        using var colors = ImRaii.PushColor(ImGuiCol.PopupBg, Colour.WithAlpha(SnowcloakColours.CompactPanel, 1f))
            .Push(ImGuiCol.Border, SnowcloakColours.CompactBorderSubtle);
        using var style = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12, 10) * scale)
            .Push(ImGuiStyleVar.PopupBorderSize, 1f * scale)
            .Push(ImGuiStyleVar.ItemSpacing, new Vector2(8, 4) * scale);
        if (_open)
        {
            ImGui.OpenPopup(Menu);
            _open = false;
        }

        var compose = false;
        if (ImGui.BeginPopup(Menu))
        {
            if (name == null)
            {
                ImGui.CloseCurrentPopup();
                ImGui.EndPopup();
                Target = null;
                return;
            }
            var world = row?.HomeWorldName;
            var showWorld = !string.IsNullOrWhiteSpace(world) && !string.Equals(world, "-", StringComparison.Ordinal);
            var width = MathF.Max(ImGui.CalcTextSize("Send with introduction...").X + 52 * scale,
                ImGui.CalcTextSize(name).X + (showWorld ? ImGui.CalcTextSize(world!).X + 12 * scale : 0));
            ImGui.TextUnformatted(name);
            if (showWorld)
            {
                ImGui.SameLine();
                ImGui.TextColored(SnowcloakColours.CompactTextMuted, world!);
            }
            ModernSection.SoftSeparator();
            if (Item(FontAwesomeIcon.User, "View Snowcloak Profile", width))
                dispatch.Dispatch(new ViewProfileIntent(ident));
            if (row != null)
            {
                if (Item(FontAwesomeIcon.Search, "Examine", width))
                    dispatch.Dispatch(new ExaminePlayerIntent(ident, row.CharacterName));
                if (Item(FontAwesomeIcon.IdCard, "Adventurer Plate", width))
                    dispatch.Dispatch(new OpenAdventurerPlateIntent(ident, row.CharacterName));
            }
            if (canRequest)
            {
                ModernSection.SoftSeparator();
                if (Item(FontAwesomeIcon.UserPlus, "Send pair request", width))
                    dispatch.Dispatch(new SendPairRequestIntent(ident));
                if (introductions)
                    compose = Item(FontAwesomeIcon.CommentDots, "Send with introduction...", width);
            }
            if (row != null)
            {
                ModernSection.SoftSeparator();
                if (row.Profile is { User: not null, Revision: > 0 } profile && Item(FontAwesomeIcon.Flag, "Report", width))
                    dispatch.Dispatch(new ReportProfileIntent(profile.User, ident, profile.Revision));
                if (Item(FontAwesomeIcon.UserSlash, "Block all contact", width))
                    dispatch.Dispatch(new BlockUserIntent(ident, row.Profile?.User));
            }
            ImGui.EndPopup();
        }

        if (compose)
        {
            _intro = string.Empty;
            ImGui.OpenPopup(Composer);
        }
        if (ImGui.IsPopupOpen(Composer))
            DrawComposer(ident, name ?? "Player unavailable", name != null && canRequest && introductions, dispatch);
        else if (!ImGui.IsPopupOpen(Menu))
            Target = null;
    }

    internal static bool Item(FontAwesomeIcon icon, string label, float width)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var start = ImGui.GetCursorScreenPos();
        var height = ImGui.GetFrameHeight();
        var clicked = ImGui.Selectable("##" + label, false, ImGuiSelectableFlags.None, new Vector2(width, height));
        var draw = ImGui.GetWindowDrawList();
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            var glyph = icon.ToIconString();
            var center = start + new Vector2(13 * scale, height / 2);
            draw.AddText(center - ImGui.CalcTextSize(glyph) / 2, Colour.Vector4ToColour(SnowcloakColours.CompactTextMuted), glyph);
        }
        draw.AddText(start + new Vector2(34 * scale, (height - ImGui.GetTextLineHeight()) / 2), ImGui.GetColorU32(ImGuiCol.Text), label);
        return clicked;
    }

    private void DrawComposer(string ident, string name, bool available, IDispatcher dispatch)
    {
        ImGui.SetNextWindowSize(new Vector2(390 * ImGuiHelpers.GlobalScale, 0));
        if (!ImGui.BeginPopupModal(Composer, SnowcloakUi.PopupWindowFlags)) return;
        ModernSection.Header(FontAwesomeIcon.User, name);
        if (!available)
        {
            ImGui.TextDisabled("Introductions are no longer available.");
            if (ImGui.Button("Close")) ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##preset", "Choose a preset"))
        {
            foreach (var preset in Presets)
                if (ImGui.Selectable(preset)) _intro = preset;
            ImGui.EndCombo();
        }
        if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##intro", "Write an introduction", ref _intro, 561);
        ImGui.TextDisabled($"{_intro.Length} / 140");
        ModernSection.SoftSeparator();
        using (ImRaii.Disabled(string.IsNullOrWhiteSpace(_intro) || _intro.Length > 140 ||
            _intro.Any(char.IsControl) || _intro.Contains('\u2028') || _intro.Contains('\u2029')))
        {
            if (ElezenImgui.ShowIconButton(FontAwesomeIcon.PaperPlane, "Send pair request"))
            {
                dispatch.Dispatch(new SendPairRequestIntent(ident, _intro.Trim()));
                ImGui.CloseCurrentPopup();
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape)) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }
}
