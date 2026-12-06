using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using Snowcloak.Configuration;
using Snowcloak.Services;
using Snowcloak.Services.Mediator;

namespace Snowcloak.UI;

internal sealed class ReleaseNotesWindow : WindowMediatorSubscriberBase, IStaticWindow
{
    private readonly SnowcloakConfigService _configService;
    private readonly IClientState _clientState;
    private readonly UiFontService _fontService;
    private readonly ReleaseNotesCatalog _catalog;
    private ReleaseNotesCatalog.Release? _selected;
    private Version? _renderedAnnouncement;
    private bool _offeredAnnouncement;
    private bool _resetScroll;

    public ReleaseNotesWindow(ILogger<ReleaseNotesWindow> logger, SnowMediator mediator,
        PerformanceCollectorService performanceCollectorService, SnowcloakConfigService configService,
        IClientState clientState, IDalamudPluginInterface pluginInterface, UiFontService fontService)
        : base(logger, mediator, "What's New###SnowcloakReleaseNotes", performanceCollectorService)
    {
        _configService = configService;
        _clientState = clientState;
        _fontService = fontService;
        _catalog = ReleaseNotesCatalog.Load(logger, pluginInterface.IsDev);

        Flags |= ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking;
        Size = new Vector2(560, 450);
        SizeCondition = ImGuiCond.FirstUseEver;
        SetScaledSizeConstraints(new Vector2(390, 260));
        RespectCloseHotkey = true;

        var config = configService.Current;
        if (config.LastAcknowledgedReleaseNotesVersion is null && !(config.AcceptedAgreement && config.InitialScanComplete))
        {
            var baseline = _catalog.CurrentAnnouncement?.Version ?? new Version(0, 0, 0);
            configService.Update(c => c.LastAcknowledgedReleaseNotesVersion = baseline);
        }

        Mediator.Subscribe<OpenReleaseNotesMessage>(this, _ =>
        {
            if (!IsOpen && _catalog.Releases.FirstOrDefault() is { } latest)
                Open(latest);
            if (IsOpen)
                BringToFront();
        });
    }

    public override void PreOpenCheck()
    {
        if (IsOpen || _offeredAnnouncement || _catalog.Announcement is not { } announcement)
            return;

        var config = _configService.Current;
        if (!config.ShowReleaseNotesAfterUpdates || announcement.Version <= config.LastAcknowledgedReleaseNotesVersion
            || !_clientState.IsLoggedIn || !config.HasValidSetup())
            return;

        _offeredAnnouncement = true;
        Open(announcement);
        BringToFront();
    }

    public override void OnClose()
    {
        if (_renderedAnnouncement is { } version && version > _configService.Current.LastAcknowledgedReleaseNotesVersion)
        {
            _configService.Update(c =>
            {
                if (c.LastAcknowledgedReleaseNotesVersion is not { } seen || version > seen)
                    c.LastAcknowledgedReleaseNotesVersion = version;
            });
        }

        _renderedAnnouncement = null;
    }

    private void Open(ReleaseNotesCatalog.Release release)
    {
        _selected = release;
        _resetScroll = true;
        IsOpen = true;
    }

    protected override void DrawInternal()
    {
        if (_selected is not { } selected)
            return;

        selected = DrawHeader(selected);
        ImGui.Separator();

        var footerHeight = ImGui.GetFrameHeight() + 2 * ImGui.GetStyle().ItemSpacing.Y + 1;
        using (var body = ImRaii.Child("##release-notes", new Vector2(0, -footerHeight), false))
        {
            if (body)
            {
                if (_resetScroll)
                {
                    ImGui.SetScrollY(0);
                    _resetScroll = false;
                }

                if (selected == _catalog.Announcement)
                    _renderedAnnouncement = selected.Version;

                foreach (var section in selected.Sections)
                {
                    _fontService.SettingsHeading(section.Heading);
                    foreach (var change in section.Changes)
                    {
                        ImGui.Bullet();
                        ImGui.SameLine();
                        ImGui.TextWrapped(change);
                    }
                }
            }
        }

        ImGui.Separator();
        var buttonWidth = 100 * ImGuiHelpers.GlobalScale;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - buttonWidth);
        if (ImGui.Button("Close", new Vector2(buttonWidth, 0)))
            IsOpen = false;
    }

    private ReleaseNotesCatalog.Release DrawHeader(ReleaseNotesCatalog.Release selected)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted($"Snowcloak {ReleaseLabel(selected)}");
        if (_catalog.Releases.Count < 2)
            return selected;

        var selectorWidth = 144 * ImGuiHelpers.GlobalScale;
        var selectorX = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - selectorWidth;
        ImGui.SameLine(selectorX);
        ImGui.SetNextItemWidth(selectorWidth);
        using var selector = ImRaii.Combo("##release-history", "Release history");
        if (!selector)
            return selected;

        foreach (var release in _catalog.Releases)
        {
            var isSelected = release == selected;
            if (ImGui.Selectable(ReleaseLabel(release), isSelected))
            {
                _selected = selected = release;
                _resetScroll = true;
            }

            if (isSelected)
                ImGui.SetItemDefaultFocus();
        }

        return selected;
    }

    private string ReleaseLabel(ReleaseNotesCatalog.Release release) => release.Version > _catalog.InstalledVersion
        ? $"{release.Version} (Preview)"
        : release.Version.ToString();
}
