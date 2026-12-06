using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using ElezenTools.UI;
using Snowcloak.Configuration;
using Snowcloak.Services;
using Snowcloak.Services.CharaData;
using Snowcloak.Services.CharaData.Models;
using Snowcloak.Services.ServerConfiguration;
using Snowcloak.UI.Components;
using Snowcloak.WebAPI;

namespace Snowcloak.UI;

internal sealed class CharaDataHubGposeTogetherTab
{
    private readonly CharaDataHubContext _ctx;
    private readonly CharaDataConfigService _configService;
    private readonly CharaDataManager _charaDataManager;
    private readonly GposeLobbySession _session;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly NotesStore _notesStore;
    private readonly ApiController _apiController;
    private string _joinLobbyId = string.Empty;
    internal bool PoseSyncAvailable => _session.PoseSyncAvailable;

    public CharaDataHubGposeTogetherTab(CharaDataHubContext ctx, CharaDataConfigService configService,
        CharaDataManager charaDataManager, GposeLobbySession session,
        DalamudUtilService dalamudUtilService, NotesStore notesStore,
        ApiController apiController)
    {
        _ctx = ctx;
        _configService = configService;
        _charaDataManager = charaDataManager;
        _session = session;
        _dalamudUtilService = dalamudUtilService;
        _notesStore = notesStore;
        _apiController = apiController;
    }

    public void Draw()
    {
        if (!_session.PoseSyncAvailable)
        {
            ImGuiHelpers.ScaledDummy(5);
            CharaDataHubCard.Error("Enable Brio or an available GPose provider to use GPose Together.");
            ImGuiHelpers.ScaledDummy(5);
        }
        else if (_session.UsesKtisis)
        {
            ImGuiHelpers.ScaledDummy(5);
            CharaDataHubCard.Warning("Enable posing in Ktisis and assign existing actors. Remember: Ktisis support is experimental!.");
            ImGuiHelpers.ScaledDummy(5);
        }

        if (!_apiController.IsConnected)
        {
            ImGuiHelpers.ScaledDummy(5);
            CharaDataHubCard.Error("GPose Together is unavailable while you are disconnected from the server.");
            ImGuiHelpers.ScaledDummy(5);
        }

        ModernSection.Header(FontAwesomeIcon.Users, "GPose Together");
        CharaDataHubWidgets.DrawHelpFoldout(_configService, "GPose together is a way to do multiplayer GPose sessions and collaborations." + (Environment.NewLine + Environment.NewLine)
            + "GPose Together supports Brio. With experimental Ktisis interop enabled, Ktisis can sync body and face poses when Brio is disabled or absent." + (Environment.NewLine + Environment.NewLine)
            + "To use GPose together you either create or join a GPose Together Lobby. After you and other people have joined, make sure that everyone is on the same map. "
            + "It is not required for you to be on the same server, DC or instance. Users that are on the same map will be drawn as moving purple wisps in the overworld, so you can easily find each other." + (Environment.NewLine + Environment.NewLine)
            + "Once you are close to each other you can initiate GPose. You must either assign or spawn characters for each of the lobby users. Their own poses and positions to their character will be automatically applied." + Environment.NewLine
            + "Pose and location data during GPose are updated approximately every few seconds." + (Environment.NewLine + Environment.NewLine));

        if (!string.IsNullOrEmpty(_session.LobbyError))
            CharaDataHubCard.Error(_session.LobbyError);

        if (!_apiController.IsConnected && !string.IsNullOrEmpty(_session.CurrentGPoseLobbyId))
        {
            using (ImRaii.Disabled(_session.IsLobbyOperationRunning || !ElezenImgui.CtrlPressed()))
            {
                if (ElezenImgui.ShowIconButton(FontAwesomeIcon.ArrowLeft, "Leave Lobby"))
                    _session.LeaveGPoseLobbyLocally();
            }
            ElezenImgui.AttachTooltip("Clear this lobby and actor assignments on this client." + ElezenImgui.TooltipSeparator + "Hold CTRL and click to leave.");
        }

        using var disabled = ImRaii.Disabled(!_apiController.IsConnected || _session.IsLobbyOperationRunning);

        SnowcloakUi.DistanceSeparator();
        ModernSection.Header(FontAwesomeIcon.DoorOpen, "Lobby Controls");
        if (_session.CanRetryLobbyOperation && !string.IsNullOrEmpty(_session.LobbyError)
            && ElezenImgui.ShowIconButton(FontAwesomeIcon.Redo, "Retry Lobby Request"))
            _session.RetryLobbyOperation();
        if (string.IsNullOrEmpty(_session.CurrentGPoseLobbyId))
        {
            using var providerDisabled = ImRaii.Disabled(!_session.PoseSyncAvailable);
            if (ElezenImgui.ShowIconButton(FontAwesomeIcon.Plus, "Create New GPose Together Lobby"))
            {
                _session.CreateNewLobby();
            }
            ImGuiHelpers.ScaledDummy(5);
            ImGui.SetNextItemWidth(250);
            ImGui.InputTextWithHint("##lobbyId", "GPose Lobby ID", ref _joinLobbyId, 30);
            using (ImRaii.Disabled(string.IsNullOrWhiteSpace(_joinLobbyId)))
            {
                if (ElezenImgui.ShowIconButton(FontAwesomeIcon.ArrowRight, "Join GPose Together Lobby"))
                {
                    _session.JoinGPoseLobby(_joinLobbyId);
                }
            }
            if (!string.IsNullOrEmpty(_session.LastGPoseLobbyId)
                && ElezenImgui.ShowIconButton(FontAwesomeIcon.LongArrowAltRight, string.Format("Rejoin Last Lobby {0}", _session.LastGPoseLobbyId)))
            {
                _session.JoinGPoseLobby(_session.LastGPoseLobbyId);
            }
            ImGuiHelpers.ScaledDummy(5);
            CharaDataHubCard.Info("Create or join a lobby to start a GPose Together session.");
        }
        else
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("GPose Lobby");
            ImGui.SameLine();
            ElezenImgui.ColouredWrappedText(_session.CurrentGPoseLobbyId, ImGuiColors.ParsedGreen);
            ImGui.SameLine();
            if (ElezenImgui.IconButton(FontAwesomeIcon.Clipboard))
            {
                ImGui.SetClipboardText(_session.CurrentGPoseLobbyId);
            }
            ElezenImgui.AttachTooltip("Copy Lobby ID to clipboard.");
            using (ImRaii.Disabled(!ElezenImgui.CtrlPressed()))
            {
                if (ElezenImgui.ShowIconButton(FontAwesomeIcon.ArrowLeft, "Leave GPose Lobby"))
                {
                    _session.LeaveGPoseLobby();
                }
            }
            ElezenImgui.AttachTooltip("Leave the current GPose lobby." + ElezenImgui.TooltipSeparator + "Hold CTRL and click to leave.");
        }

        // Sending data and assigning users only makes sense once you are in a lobby; rendering these
        // controls disabled (and an empty user list) outside a lobby just reads as broken UI.
        if (string.IsNullOrEmpty(_session.CurrentGPoseLobbyId))
            return;

        using var lobbyDisabled = ImRaii.Disabled(!_session.IsLobbyReady || !_session.PoseSyncAvailable);
        SnowcloakUi.DistanceSeparator();
        if (ElezenImgui.ShowIconButton(FontAwesomeIcon.ArrowUp, "Send Updated Character Data"))
        {
            _ = _session.PushCharacterDownloadDto();
        }
        ElezenImgui.AttachTooltip("This will send your current appearance, pose and world data to all users in the lobby.");
        if (!_dalamudUtilService.IsInGpose)
        {
            ImGuiHelpers.ScaledDummy(5);
            CharaDataHubCard.Warning("Assigning users to characters is only available in GPose.");
            ImGuiHelpers.ScaledDummy(5);
        }
        SnowcloakUi.DistanceSeparator();
        ImGui.TextUnformatted("Users In Lobby");
        var gposeCharas = _dalamudUtilService.GetGposeCharactersFromObjectTable();
        var self = _dalamudUtilService.GetPlayerCharacter();
        gposeCharas = gposeCharas.Where(c => c != null && !string.Equals(c.Name.TextValue, self.Name.TextValue, StringComparison.Ordinal)).ToList();

        using (ImRaii.Child("charaChild", new(0, 0), false, ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGuiHelpers.ScaledDummy(3);

            if (!_session.UsersInLobby.Any())
            {
                CharaDataHubCard.Info("No other users in the current GPose lobby yet. Share the Lobby ID above to invite people.");
            }
            else
            {
                foreach (var user in _session.UsersInLobby)
                {
                    DrawLobbyUser(user, gposeCharas);
                }
            }
        }
    }

    private void DrawLobbyUser(GposeLobbyUserData user,
        IEnumerable<Dalamud.Game.ClientState.Objects.Types.ICharacter?> gposeCharas)
    {
        using var id = ImRaii.PushId(user.UserData.UID);
        using var indent = ImRaii.PushIndent(5f);
        var sameMapAndServer = _session.IsOnSameMapAndServer(user);
        var width = ImGui.GetContentRegionAvail().X - 5;
        ElezenImgui.DrawGrouped(() =>
        {
            var availWidth = ImGui.GetContentRegionAvail().X;
            ImGui.AlignTextToFramePadding();
            var note = _notesStore.GetNoteForUid(user.UserData.UID);
            var userText = note == null ? user.UserData.AliasOrUID : $"{note} ({user.UserData.AliasOrUID})";
            ElezenImgui.ColouredText(userText, ImGuiColors.ParsedGreen);

            var buttonsize = ElezenImgui.GetIconButtonSize(FontAwesomeIcon.ArrowRight).X;
            var buttonsize2 = ElezenImgui.GetIconButtonSize(FontAwesomeIcon.Plus).X;
            ImGui.SameLine();
            ImGui.SetCursorPosX(availWidth - (buttonsize + buttonsize2 + ImGui.GetStyle().ItemSpacing.X));
            using (ImRaii.Disabled(!_dalamudUtilService.IsInGpose || user.CharaData == null || user.Address == nint.Zero
                || user.LastUpdatedCharaData <= user.LastAppliedCharaDataDate))
            {
                if (ElezenImgui.IconButton(FontAwesomeIcon.ArrowRight))
                {
                    _ = _session.ApplyCharaData(user);
                }
            }
            ElezenImgui.AttachTooltip("Apply newly received character data to selected actor." + ElezenImgui.TooltipSeparator + "Note: If the button is grayed out, the latest data has already been applied.");
            ImGui.SameLine();
            using (ImRaii.Disabled(!_dalamudUtilService.IsInGpose || user.CharaData == null || !_charaDataManager.GposeActorsAvailable))
            {
                if (ElezenImgui.IconButton(FontAwesomeIcon.Plus))
                {
                    _ = _session.SpawnAndApplyData(user);
                }
            }
            ElezenImgui.AttachTooltip("Spawn actor and apply character data. Public instance cannot be determined from location data.");


            using (ImRaii.Group())
            {
                ElezenImgui.ColouredText("Map Info", ImGuiColors.DalamudGrey);
                ImGui.SameLine();
                ElezenImgui.ShowIcon(FontAwesomeIcon.ExternalLinkSquareAlt, ImGuiColors.DalamudGrey);
            }
            ElezenImgui.AttachTooltip(user.WorldDataDescriptor + ElezenImgui.TooltipSeparator);

            ImGui.SameLine();
            ElezenImgui.ShowIcon(FontAwesomeIcon.Map, !sameMapAndServer.IsKnown ? ImGuiColors.DalamudGrey
                : sameMapAndServer.SameMap ? ImGuiColors.ParsedGreen : ImGuiColors.DalamudRed);
            var worldLocation = user.WorldLocation;
            if (ImGui.IsItemClicked(ImGuiMouseButton.Left) && worldLocation is { Map: { } map, Source: { } worldData })
                PlayerInteractionService.SetMarkerAndOpenMap(new(worldData.PositionX, worldData.PositionY, worldData.PositionZ), map);
            ElezenImgui.AttachTooltip(!sameMapAndServer.IsKnown ? "Waiting for location"
                : (sameMapAndServer.SameMap ? "Same map." : "Different map.") + ElezenImgui.TooltipSeparator
                    + (worldLocation.Map.HasValue ? "Click to open map." : "Map unavailable."));

            ImGui.SameLine();
            ElezenImgui.ShowIcon(FontAwesomeIcon.Globe, !sameMapAndServer.IsKnown ? ImGuiColors.DalamudGrey
                : sameMapAndServer.SameServer ? ImGuiColors.ParsedGreen : ImGuiColors.DalamudRed);
            ElezenImgui.AttachTooltip(!sameMapAndServer.IsKnown ? "Waiting for location"
                : sameMapAndServer.SameServer ? "Same server." : "Different server.");

            ImGui.SameLine();
            ElezenImgui.ShowIcon(FontAwesomeIcon.Running, !sameMapAndServer.IsKnown ? ImGuiColors.DalamudGrey
                : sameMapAndServer.SameLocation ? ImGuiColors.DalamudYellow : ImGuiColors.DalamudRed);
            ElezenImgui.AttachTooltip(!sameMapAndServer.IsKnown ? "Waiting for location"
                : (sameMapAndServer.SameLocation ? "Location details match." : "Location details differ.")
                    + ElezenImgui.TooltipSeparator + "Public instance is unknown. Assign an existing actor or spawn one manually.");

            using (ImRaii.Disabled(!_dalamudUtilService.IsInGpose))
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("Actor");
                ImGui.SameLine();
                ImGui.SetNextItemWidth(200);
                using (var combo = ImRaii.Combo("##character", string.IsNullOrEmpty(user.AssociatedCharaName) ? "No character assigned" : _ctx.CharaName(user.AssociatedCharaName)))
                {
                    if (combo)
                    {
                        foreach (var chara in gposeCharas)
                        {
                            if (chara == null) continue;

                            if (ImGui.Selectable(_ctx.CharaName(chara.Name.TextValue), chara.Address == user.Address))
                            {
                                user.AssociatedCharaName = chara.Name.TextValue;
                                user.Address = chara.Address;
                            }
                        }
                    }
                }
                ImGui.SameLine();
                using (ImRaii.Disabled(user.Address == nint.Zero && string.IsNullOrEmpty(user.AssociatedCharaName)))
                {
                    if (ElezenImgui.IconButton(FontAwesomeIcon.Trash))
                    {
                        user.AssociatedCharaName = string.Empty;
                        user.Address = nint.Zero;
                    }
                }
                ElezenImgui.AttachTooltip("Unassign Actor for this user");
                if (_dalamudUtilService.IsInGpose && user.Address == nint.Zero)
                {
                    ImGui.SameLine();
                    ElezenImgui.ShowIcon(FontAwesomeIcon.ExclamationTriangle, ImGuiColors.DalamudRed);
                    ElezenImgui.AttachTooltip("No valid character assigned for this user. Pose data will not be applied.");
                }
            }
        }, 5, width);
        ImGuiHelpers.ScaledDummy(5);
    }
}
