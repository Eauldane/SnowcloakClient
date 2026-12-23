using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using ElezenTools.Data;
using ElezenTools.Data.Classes;
using ElezenTools.UI;
using Snowcloak.Configuration;
using Snowcloak.Configuration.Models;
using Snowcloak.Services;
using ElezenWorldData = ElezenTools.Data.Classes.WorldData;

namespace Snowcloak.UI.Components;

public sealed class FrostbrandFilterEditor
{
    private readonly SnowcloakConfigService _configService;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly PairingFilterConfigService _filterConfigService;
    private readonly PairDisplayDecorationService _guiHookService;
    private readonly IReadOnlyList<RaceTribeOptionData> _raceClanOptions;
    private string _homeworldFilterSearch = string.Empty;

    public FrostbrandFilterEditor(SnowcloakConfigService configService,
        PairingFilterConfigService filterConfigService,
        DalamudUtilService dalamudUtilService, PairDisplayDecorationService guiHookService)
    {
        _configService = configService;
        _filterConfigService = filterConfigService;
        _dalamudUtilService = dalamudUtilService;
        _guiHookService = guiHookService;
        _raceClanOptions = ElezenData.RaceTribes.GetOptions();
    }

    public void Draw()
    {
        var wide = ImGui.GetContentRegionAvail().X >= 760 * ImGuiHelpers.GlobalScale;
        using var columns = ImRaii.Table("##filter-columns", wide ? 2 : 1, ImGuiTableFlags.SizingStretchSame);
        if (!columns) return;
        ImGui.TableNextColumn();
        DrawFilterColumn();
        ImGui.TableNextColumn();
        DrawHighlightingSection();
        ModernSection.SoftSeparator();
        DrawHomeworldFilters();
    }

    private void DrawHighlightingSection()
    {
        FrostbrandPanelChrome.DrawSectionTitle(FontAwesomeIcon.Highlighter, "Highlighting");

        var pairRequestColor = _configService.Current.PairRequestNameColors;
        if (InputDtrColors("Highlight color", ref pairRequestColor))
        {
            _configService.Update(c => c.PairRequestNameColors = pairRequestColor);
            _guiHookService.RequestRedraw();
        }
        ElezenImgui.DrawHelpText("Highlights nearby Frostbrand players.");
        ImGui.SameLine();
        ImGui.TextColored(ConvertColorToVec4(pairRequestColor.Foreground), "Nameplate preview");
    }

    private void DrawFilterColumn()
    {
        FrostbrandPanelChrome.DrawSectionTitle(FontAwesomeIcon.Filter, "Pairing filters");
        var minimumLevel = _configService.Current.PairRequestMinimumLevel;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Minimum level");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(130 * ImGuiHelpers.GlobalScale);
        if (ImGui.InputInt("##FrostbrandMinLevel", ref minimumLevel))
        {
            minimumLevel = Math.Clamp(minimumLevel, 0, 100);
            _configService.Update(c => c.PairRequestMinimumLevel = minimumLevel);
        }
        ElezenImgui.DrawHelpText("Set to 0 to disable level-based filtering.");
        ModernSection.SoftSeparator();
        var scale = ImGuiHelpers.GlobalScale;
        const string title = "Excluded characters";
        ModernSection.Header(FontAwesomeIcon.UserSlash, title);
        ImGui.SameLine(ImGui.GetCursorPosX() + ElezenImgui.GetIconSize(FontAwesomeIcon.UserSlash).X
            + ImGui.CalcTextSize(title).X + 16 * scale);
        ElezenImgui.ShowIcon(FontAwesomeIcon.QuestionCircle, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        ElezenImgui.AttachTooltip("Uses the character’s in-game clan and gender before appearance changes.");
        using var header = ImRaii.PushColor(ImGuiCol.TableHeaderBg, SnowcloakColours.CompactPanelAlt);
        using var races = ImRaii.Table("##excluded-characters", 4, ImGuiTableFlags.RowBg);
        if (!races) return;
        ImGui.TableSetupColumn("Race", ImGuiTableColumnFlags.WidthStretch, 0.38f);
        ImGui.TableSetupColumn("Clan", ImGuiTableColumnFlags.WidthStretch, 0.62f);
        ImGui.TableSetupColumn("Male", ImGuiTableColumnFlags.WidthFixed, 42f * scale);
        ImGui.TableSetupColumn("Female", ImGuiTableColumnFlags.WidthFixed, 53f * scale);
        ImGui.TableHeadersRow();
        foreach (var race in _raceClanOptions)
        {
            var first = true;
            foreach (var clan in race.Tribes)
            {
                using var id = ImRaii.PushId($"{race.Id}-{clan.Id}");
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                if (first) ImGui.TextWrapped(race.Name);
                first = false;
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                ImGui.TextWrapped(clan.Name);
                for (byte gender = 0; gender < 2; gender++)
                {
                    ImGui.TableNextColumn();
                    var exclude = HasAutoRejectCombo(race.Id, clan.Id, gender);
                    if (ImGui.Checkbox(gender == 0 ? "##male" : "##female", ref exclude))
                        UpdateComboRejection(exclude, race.Id, clan.Id, gender);
                }
            }
        }
    }

    private void DrawHomeworldFilters()
    {
        FrostbrandPanelChrome.DrawSectionTitle(FontAwesomeIcon.GlobeEurope, "Excluded Home Worlds");

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##FrostbrandHomeworldSearch", "Search worlds or data centers", ref _homeworldFilterSearch, 64);

        var rejectedHomeworlds = _filterConfigService.Current.PairRequestRejectedHomeworlds;
        var filteredWorlds = _dalamudUtilService.WorldDetails
            .Where(kvp => string.IsNullOrWhiteSpace(_homeworldFilterSearch)
                          || kvp.Value.Name.Contains(_homeworldFilterSearch, StringComparison.OrdinalIgnoreCase)
                          || kvp.Value.DataCenterName.Contains(_homeworldFilterSearch, StringComparison.OrdinalIgnoreCase))
            .GroupBy(kvp => kvp.Value.DataCenterName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.Ordinal);

        using (var worlds = ImRaii.Child("##worlds", new Vector2(0, ImGui.GetFrameHeightWithSpacing() * 10), true))
        {
            if (worlds) DrawHomeworldGroups(filteredWorlds, rejectedHomeworlds);
        }
        DrawHomeworldSummary(rejectedHomeworlds);
    }

    private void DrawHomeworldGroups(IEnumerable<IGrouping<string, KeyValuePair<ushort, ElezenWorldData>>> filteredWorlds,
        HashSet<ushort> rejectedHomeworlds)
    {
        foreach (var group in filteredWorlds)
        {
            ImGuiHelpers.ScaledDummy(new Vector2(0, 2));
            ImGui.TextColored(SnowcloakColours.OnlineBlue, group.Key);

            if (!ImGui.BeginTable($"FrostbrandHomeworldGroup_{group.Key}", 2, ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.RowBg))
                continue;

            foreach (var (worldId, info) in group.OrderBy(kvp => kvp.Value.Name, StringComparer.Ordinal))
            {
                ImGui.TableNextColumn();
                var rejected = rejectedHomeworlds.Contains(worldId);
                if (ImGui.Checkbox($"{info.Name}##FrostbrandHomeworld_{worldId}", ref rejected))
                {
                    _filterConfigService.Update(_ =>
                    {
                        if (rejected)
                            rejectedHomeworlds.Add(worldId);
                        else
                            rejectedHomeworlds.Remove(worldId);
                    });
                }
            }

            ImGui.EndTable();
        }
    }

    private void DrawHomeworldSummary(HashSet<ushort> rejectedHomeworlds)
    {
        if (rejectedHomeworlds.Count == 0)
        {
            ImGui.TextDisabled("No excluded worlds.");
            return;
        }

        var filteredNames = rejectedHomeworlds
            .Select(id => _dalamudUtilService.WorldData.GetValueOrDefault(id, id.ToString(CultureInfo.InvariantCulture)))
            .OrderBy(name => name, StringComparer.Ordinal);
        ImGui.TextWrapped("Excluded worlds: " + string.Join(", ", filteredNames));
    }

    private bool HasAutoRejectCombo(byte race, byte clan, byte gender)
        => _filterConfigService.Current.AutoRejectCombos.Contains(new AutoRejectCombo(race, clan, gender));

    private void UpdateComboRejection(bool enabled, byte race, byte clan, byte gender)
    {
        var key = new AutoRejectCombo(race, clan, gender);
        _filterConfigService.Update(c =>
        {
            if (enabled)
                c.AutoRejectCombos.Add(key);
            else
                c.AutoRejectCombos.Remove(key);
        });
    }

    private static bool InputDtrColors(string label, ref ElezenStrings.Colour colors)
    {
        using var id = ImRaii.PushId(label);
        var innerSpacing = ImGui.GetStyle().ItemInnerSpacing.X;
        var foregroundColor = ConvertColor(colors.Foreground);
        var glowColor = ConvertColor(colors.Glow);

        var ret = ImGui.ColorEdit3("###foreground", ref foregroundColor, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel | ImGuiColorEditFlags.Uint8);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Foreground Color - Set to pure black (#000000) to use the default color");

        ImGui.SameLine(0.0f, innerSpacing);
        ret |= ImGui.ColorEdit3("###glow", ref glowColor, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel | ImGuiColorEditFlags.Uint8);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Glow Color - Set to pure black (#000000) to use the default color");

        ImGui.SameLine(0.0f, innerSpacing);
        ImGui.TextUnformatted(label);

        if (ret)
            colors = new ElezenStrings.Colour(ConvertBackColor(foregroundColor), ConvertBackColor(glowColor));

        return ret;

        static Vector3 ConvertColor(uint color)
            => unchecked(new((byte)color / 255.0f, (byte)(color >> 8) / 255.0f, (byte)(color >> 16) / 255.0f));

        static uint ConvertBackColor(Vector3 color)
            => byte.CreateSaturating(color.X * 255.0f) | ((uint)byte.CreateSaturating(color.Y * 255.0f) << 8) | ((uint)byte.CreateSaturating(color.Z * 255.0f) << 16);
    }

    private static Vector4 ConvertColorToVec4(uint color)
        => new(
            (byte)color / 255.0f,
            (byte)(color >> 8) / 255.0f,
            (byte)(color >> 16) / 255.0f,
            1.0f);
}
