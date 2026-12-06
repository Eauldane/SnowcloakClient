using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using ElezenTools.UI;
using Snowcloak.API.CommonSync;
using Snowcloak.Interop.Ipc;
using System.Numerics;

namespace Snowcloak.UI.Components;

public sealed class PluginAvailabilityPanel
{
    private readonly record struct ProviderSetting(string Label, string Domain, string Legacy, Func<CommonSyncDomains, bool> IsAvailable);

    private static readonly ProviderSetting Appearance = new("Appearance", "appearance", "Glamourer", static domains => domains.AppearanceAvailable);
    private static readonly ProviderSetting Resource = new("Resource", "resources", "Penumbra", static domains => domains.ResourceAvailable);
    private static readonly ProviderSetting[] RequiredProviders = [Appearance, Resource];
    private static readonly ProviderSetting[] OptionalProviders =
    [
        new("Morphs", "morphs", "Customize+", static domains => domains.OptionalAvailable(SyncDomain.Morphs)),
        new("Title", "title", "Honorific", static domains => domains.OptionalAvailable(SyncDomain.Title)),
        new("Pet", "pet", "PetNicknames", static domains => domains.OptionalAvailable(SyncDomain.Pet)),
        new("Positionals", "positionals", "SimpleHeels", static domains => domains.OptionalAvailable(SyncDomain.Positionals)),
        new("Status displays", "status-displays", "Moodles", static domains => domains.OptionalAvailable(SyncDomain.StatusDisplays)),
        new("Gpose", "gpose", "Brio", static domains => domains.GposeTogetherAvailable),
    ];

    private readonly UiFontService _fontService;
    private readonly IpcManager _ipcManager;

    public PluginAvailabilityPanel(IpcManager ipcManager, UiFontService fontService)
    {
        ArgumentNullException.ThrowIfNull(ipcManager);
        ArgumentNullException.ThrowIfNull(fontService);

        _ipcManager = ipcManager;
        _fontService = fontService;
    }

    public void DrawSettings()
    {
        DrawProviderGroup("Required", RequiredProviders);
        DrawProviderGroup("Optional", OptionalProviders);
        var domains = _ipcManager.Domains;
        var enabled = domains.KtisisBrioInteropEnabled;
        if (ImGui.Checkbox("EXPERIMENTAL: Enable Ktisis and Brio interop", ref enabled))
            _ = domains.SetKtisisBrioInterop(enabled);
        ElezenImgui.AttachTooltip("Brio is well-supported for GPose Together, and some Ktisis functionality is available using Snowcloak as an intermediary. However, please note that Ktisis does not expose the full suite of integrations needed to work properly - you may run into issues and incomplete poses on the Ktisis side as Brio users make changes to the scene.");
    }

    private void DrawProviderGroup(string label, ProviderSetting[] providers)
    {
        _fontService.SettingsHeading(label);
        using var table = ImRaii.Table(label, 3, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoPadOuterX);
        if (!table) return;

        ImGui.TableSetupColumn("Domain", ImGuiTableColumnFlags.WidthStretch, 1f);
        ImGui.TableSetupColumn("Provider", ImGuiTableColumnFlags.WidthStretch, 1.15f);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("Unavailable").X + ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextDisabled("Type");
        ImGui.TableNextColumn();
        ImGui.TextDisabled("Provider");
        ImGui.TableNextColumn();
        ImGui.TextDisabled("Status");

        foreach (var provider in providers)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(provider.Label);

            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(-1f);
            DrawProvider(provider, showLabel: false);

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            var available = provider.IsAvailable(_ipcManager.Domains);
            using (ImRaii.PushFont(UiBuilder.IconFont))
                ImGui.TextColored(available ? SnowcloakColours.OnlineBlue : ImGuiColors.DalamudYellow,
                    (available ? FontAwesomeIcon.Check : FontAwesomeIcon.Minus).ToIconString());
            ImGui.SameLine();
            ImGui.TextColored(available ? SnowcloakColours.CompactTextMuted : ImGuiColors.DalamudYellow,
                available ? "Available" : "Unavailable");
        }
    }

    private void DrawProvider(ProviderSetting setting, bool showLabel)
    {
        var domains = _ipcManager.Domains;
        var configured = domains.ConfiguredProvider(setting.Domain);
        var providerName = setting.Domain == "gpose" && domains.UsesKtisisForGposeTogether
            ? "Ktisis (pose only)"
            : domains.ProviderName(setting.Domain, setting.Legacy);
        var preview = configured.Length == 0 ? $"Automatic ({providerName})" : providerName;
        var comboLabel = showLabel ? setting.Label : $"##{setting.Domain}";
        using var combo = ImRaii.Combo(comboLabel, preview);
        if (!combo) return;

        if (ImGui.Selectable("Automatic", configured.Length == 0))
            _ = domains.SelectProvider(setting.Domain, string.Empty);
        if (ImGui.Selectable(setting.Legacy, configured == CommonSyncProviderSelection.Legacy))
            _ = domains.SelectProvider(setting.Domain, CommonSyncProviderSelection.Legacy);
        foreach (var provider in domains.Coordinator.Providers.Where(p => setting.Domain == "gpose"
            ? p.Manifest.Domains.Any(d => d.Id == "gpose-pose") && p.Manifest.Domains.Any(d => d.Id == "gpose-world")
            : p.Manifest.Domains.Any(d => d.Id == setting.Domain)))
        {
            if (ImGui.Selectable(provider.Name + "##" + provider.Token, configured == provider.Manifest.IpcPrefix))
                _ = domains.SelectProvider(setting.Domain, provider.Manifest.IpcPrefix);
        }
    }

    public bool DrawIntro()
    {
        foreach (var provider in RequiredProviders)
            DrawProvider(provider, showLabel: true);
        foreach (var provider in OptionalProviders)
            DrawProvider(provider, showLabel: true);

        var domains = _ipcManager.Domains;
        var resourceAvailable = Resource.IsAvailable(domains);
        var appearanceAvailable = Appearance.IsAvailable(domains);
        using (_fontService.UidFont.Push())
            ImGui.TextColored(SnowcloakColours.OnlineBlue, "REQUIRED TYPES");

        if (ImGui.BeginTable("##requiredPlugins", 2,
                ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.PadOuterX))
        {
            ImGui.TableNextColumn();
            DrawRequiredPluginCard(Resource.Label, resourceAvailable, domains.ProviderName(Resource.Domain, Resource.Legacy));
            ImGui.TableNextColumn();
            DrawRequiredPluginCard(Appearance.Label, appearanceAvailable, domains.ProviderName(Appearance.Domain, Appearance.Legacy));
            ImGui.EndTable();
        }

        ImGuiHelpers.ScaledDummy(7);
        using (_fontService.UidFont.Push())
            ImGui.TextColored(ImGuiColors.DalamudGrey, "OPTIONAL COMPATIBILITY PLUGINS");
        ImGui.TextColored(SnowcloakColours.CompactTextMuted,
            "These plugins are commonly used and provide extra options to allow characters to be seen as intended. Installing them is highly recommended!");

        if (ImGui.BeginTable("##optionalPlugins", 3,
                ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.PadOuterX))
        {
            foreach (var provider in OptionalProviders)
                DrawOptionalPluginCell(provider.Label, provider.IsAvailable(domains));
            ImGui.EndTable();
        }

        var ready = resourceAvailable && appearanceAvailable;
        if (!ready)
        {
            ImGuiHelpers.ScaledDummy(4);
            CharaDataHubCard.Error("Select available Appearance and Resource providers.");
        }

        return ready;
    }

    private static void DrawRequiredPluginCard(string name, bool available, string? version)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var min = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.GetContentRegionAvail().X, 58f * scale);
        var max = min + size;
        var drawList = ImGui.GetWindowDrawList();
        var accent = available ? SnowcloakColours.OnlineBlue : ImGuiColors.DalamudRed;

        drawList.AddRectFilled(min, max, Colour.Vector4ToColour(SnowcloakColours.CompactPanelAlt), 4f * scale);
        drawList.AddRect(min, max, Colour.Vector4ToColour(SnowcloakColours.CompactBorderSubtle),
            4f * scale, ImDrawFlags.None, scale);
        drawList.AddLine(min, min with { Y = max.Y }, Colour.Vector4ToColour(accent), 2f * scale);

        ImGui.PushFont(UiBuilder.IconFont);
        var iconText = (available ? FontAwesomeIcon.CheckCircle : FontAwesomeIcon.TimesCircle).ToIconString();
        var iconSize = ImGui.CalcTextSize(iconText);
        drawList.AddText(new Vector2(min.X + 12f * scale, min.Y + (size.Y - iconSize.Y) * 0.5f),
            Colour.Vector4ToColour(accent), iconText);
        ImGui.PopFont();

        var textX = min.X + 12f * scale + iconSize.X + 10f * scale;
        drawList.AddText(new Vector2(textX, min.Y + 10f * scale), Colour.Vector4ToColour(Vector4.One), name);
        drawList.AddText(new Vector2(textX, min.Y + 31f * scale),
            Colour.Vector4ToColour(SnowcloakColours.CompactTextMuted),
            available
                ? $"Detected {version ?? "version unknown"}"
                : "Missing or outdated");
        ImGui.Dummy(size);
    }

    private static void DrawOptionalPluginCell(string name, bool available)
    {
        ImGui.TableNextColumn();
        ImGui.PushFont(UiBuilder.IconFont);
        ImGui.TextColored(available ? SnowcloakColours.OnlineBlue : SnowcloakColours.CompactTextMuted,
            (available ? FontAwesomeIcon.Check : FontAwesomeIcon.Minus).ToIconString());
        ImGui.PopFont();
        ImGui.SameLine();
        ImGui.TextColored(available ? Vector4.One : SnowcloakColours.CompactTextMuted, name);
    }
}
