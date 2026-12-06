using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using ElezenTools.UI;
using Snowcloak.API.Data;
using Microsoft.Extensions.Logging;
using Snowcloak.FileCache;
using Snowcloak.Interop.Ipc;
using Snowcloak.Configuration;
using Snowcloak.PlayerData.Handlers;
using Snowcloak.PlayerData.Pairs;
using Snowcloak.Services;
using Snowcloak.Services.Mediator;
using Snowcloak.Services.ServerConfiguration;
using Snowcloak.UI.Components;
using Snowcloak.UI.Components.Account;
using Snowcloak.WebAPI;
using Snowcloak.WebAPI.SignalR.Utils;
using System.Numerics;

namespace Snowcloak.UI;

public partial class SettingsUi : WindowMediatorSubscriberBase, IStaticWindow
{
    private enum SettingsTab
    {
        General,
        Interface,
        Notifications,
        Chat,
        Blocking,
        PluginIntegrations,
        Performance,
        Storage,
        Transfers,
        Service,
        Advanced
    }

    private SettingsTab _selectedTab = SettingsTab.General;
    private bool _openIpcPermissions;

    private readonly ApiController _apiController;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly AccountRegistrationService _registerService;
    private readonly ServerRegistry _serverConfigurationManager;
    private readonly AdvancedSettingsPanel _advancedSettingsPanel;
    private readonly GeneralSettingsPanel _generalSettingsPanel;
    private readonly InterfaceSettingsPanel _interfaceSettingsPanel;
    private readonly BlockingSettingsPanel _blockingSettingsPanel;
    private readonly NotificationSettingsPanel _notificationSettingsPanel;
    private readonly ChatSettingsPanel _chatSettingsPanel;
    private readonly PluginIntegrationsSettingsPanel _pluginIntegrationsSettingsPanel;
    private readonly PerformanceSettingsPanel _performanceSettingsPanel;
    private readonly PluginAvailabilityPanel _pluginAvailabilityPanel;
    private readonly ServiceSelectionPanel _serviceSelectionPanel;
    private readonly StorageSettingsPanel _storageSettingsPanel;
    private readonly TransferSettingsPanel _transferSettingsPanel;
    private readonly TransferOverlayUiState _transferOverlayState;
    private readonly UiFontService _fontService;
    private Task? _deleteUidTask;
    private int? _deleteUidSecretKeyIndex;
    private string _deleteUidError = string.Empty;
    private bool _wasOpen;

    private readonly PasswordAccountFlow _accountMigrationFlow = new();
    private readonly SecretKeyBackupFlow _secretKeyBackupFlow;
    private readonly CharacterKeyAssignmentFlow _characterKeyAssignmentFlow;
    private readonly AccountUidGenerationFlow _accountUidGenerationFlow;
    private readonly AccountUidGenerationFlow _addKeyAccountUidFlow;
    private readonly StandaloneKeyRegistrationFlow _standaloneKeyFlow;

    public SettingsUi(ILogger<SettingsUi> logger,
        UiFontService fontService, AdvancedSettingsPanel advancedSettingsPanel,
        GeneralSettingsPanel generalSettingsPanel, InterfaceSettingsPanel interfaceSettingsPanel, BlockingSettingsPanel blockingSettingsPanel,
        NotificationSettingsPanel notificationSettingsPanel, ChatSettingsPanel chatSettingsPanel,
        PluginIntegrationsSettingsPanel pluginIntegrationsSettingsPanel, PerformanceSettingsPanel performanceSettingsPanel,
        PluginAvailabilityPanel pluginAvailabilityPanel, StorageSettingsPanel storageSettingsPanel,
        ServiceSelectionPanel serviceSelectionPanel, TransferSettingsPanel transferSettingsPanel,
        TransferOverlayUiState transferOverlayState, FileDialogManager fileDialogManager,
        ServerRegistry serverConfigurationManager,
        SecretKeyBackupService secretKeyBackupService,
        SnowMediator mediator, PerformanceCollectorService performanceCollector,
        ApiController apiController,
        DalamudUtilService dalamudUtilService, AccountRegistrationService registerService)
        : base(logger, mediator, "Snowcloak Settings", performanceCollector)
    {
        _serverConfigurationManager = serverConfigurationManager;
        _apiController = apiController;
        _dalamudUtilService = dalamudUtilService;
        _registerService = registerService;
        _fontService = fontService;
        _advancedSettingsPanel = advancedSettingsPanel;
        _generalSettingsPanel = generalSettingsPanel;
        _interfaceSettingsPanel = interfaceSettingsPanel;
        _blockingSettingsPanel = blockingSettingsPanel;
        _notificationSettingsPanel = notificationSettingsPanel;
        _chatSettingsPanel = chatSettingsPanel;
        _pluginIntegrationsSettingsPanel = pluginIntegrationsSettingsPanel;
        _performanceSettingsPanel = performanceSettingsPanel;
        _pluginAvailabilityPanel = pluginAvailabilityPanel;
        _storageSettingsPanel = storageSettingsPanel;
        _serviceSelectionPanel = serviceSelectionPanel;
        _transferSettingsPanel = transferSettingsPanel;
        _transferOverlayState = transferOverlayState;
        _secretKeyBackupFlow = new SecretKeyBackupFlow(logger, secretKeyBackupService, fileDialogManager);
        _characterKeyAssignmentFlow = new CharacterKeyAssignmentFlow(logger, serverConfigurationManager, apiController);
        _accountUidGenerationFlow = new AccountUidGenerationFlow(logger, registerService, apiController);
        _addKeyAccountUidFlow = new AccountUidGenerationFlow(logger, registerService, apiController);
        _standaloneKeyFlow = new StandaloneKeyRegistrationFlow(logger);
        AllowClickthrough = false;
        AllowPinning = false;

        SetScaledSizeConstraints(new Vector2(780, 520), new Vector2(1100, 2000));
        Size = new Vector2(820, 640);
        SizeCondition = ImGuiCond.FirstUseEver;

        Mediator.Subscribe<OpenSettingsUiMessage>(this, (_) => Toggle());
        Mediator.Subscribe<OpenChatSettingsMessage>(this, (_) =>
        {
            _selectedTab = SettingsTab.Chat;
            IsOpen = true;
        });
        Mediator.Subscribe<OpenPluginIntegrationsSettingsMessage>(this, (_) =>
        {
            _selectedTab = SettingsTab.PluginIntegrations;
            _openIpcPermissions = true;
            IsOpen = true;
        });
        Mediator.Subscribe<SwitchToIntroUiMessage>(this, (_) => IsOpen = false);
        Mediator.Subscribe<CutsceneStartMessage>(this, (_) => GposeStart());
        Mediator.Subscribe<CutsceneEndMessage>(this, (_) => GposeEnd());
        Mediator.Subscribe<CharacterDataCreatedMessage>(this, (msg) => LastCreatedCharacterData = msg.CharacterData);
    }


    private CharacterData? LastCreatedCharacterData { get; set; }
    private ApiController ApiController => _apiController;

    protected override void DrawInternal()
    {
        SnowcloakUi.AccentColor = ElezenColours.SnowcloakBlue;
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() - ImGui.GetStyle().WindowPadding.Y - 1f * ImGuiHelpers.GlobalScale + ImGui.GetStyle().ItemSpacing.Y);

        DrawSettingsSidebar();
        ImGui.SameLine(0f, 8f * ImGuiHelpers.GlobalScale);
        DrawSettingsMainContent();
    }

    public override void OnClose()
    {
        _transferOverlayState.EditTrackerPosition = false;

        base.OnClose();
    }

    private void DrawSettingsMainContent()
    {
        using var childBg = ImRaii.PushColor(ImGuiCol.ChildBg, SnowcloakColours.CompactBg);
        using var contentPadding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(16f, 12f) * ImGuiHelpers.GlobalScale);
        using (ImRaii.Child("SettingsContent", new Vector2(-1, -1), false))
        {
            using var itemSpacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(ImGui.GetStyle().ItemSpacing.X, 7f * ImGuiHelpers.GlobalScale));
            using var framePadding = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(10f, 5f) * ImGuiHelpers.GlobalScale);
            using var frameBorder = ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, 1f);
            using var rounding = ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, 4f * ImGuiHelpers.GlobalScale);
            using var buttons = ImRaii.PushColor(ImGuiCol.Button, SnowcloakColours.CompactPanelAlt);
            using var borders = ImRaii.PushColor(ImGuiCol.Border, SnowcloakColours.CompactBorderSubtle);

            _fontService.BigText(_selectedTab switch
            {
                SettingsTab.PluginIntegrations => "Plugin Integrations",
                SettingsTab.Service => "Service Settings",
                _ => _selectedTab.ToString(),
            });

            switch (_selectedTab)
            {
                case SettingsTab.General:
                    _generalSettingsPanel.Draw();
                    break;
                case SettingsTab.Interface:
                    _interfaceSettingsPanel.Draw();
                    break;
                case SettingsTab.Notifications:
                    _notificationSettingsPanel.Draw();
                    break;
                case SettingsTab.Chat:
                    _chatSettingsPanel.Draw();
                    break;
                case SettingsTab.Blocking:
                    _blockingSettingsPanel.Draw();
                    break;
                case SettingsTab.PluginIntegrations:
                    DrawPluginIntegrations();
                    break;
                case SettingsTab.Performance:
                    _performanceSettingsPanel.Draw();
                    break;
                case SettingsTab.Storage:
                    _storageSettingsPanel.Draw();
                    break;
                case SettingsTab.Transfers:
                    _transferSettingsPanel.Draw();
                    break;
                case SettingsTab.Service:
                    using (ImRaii.Disabled(_standaloneKeyFlow.IsRunning))
                    {
                        DrawServerConfiguration();
                    }
                    break;
                case SettingsTab.Advanced:
                    _advancedSettingsPanel.Draw(LastCreatedCharacterData);
                    break;
            }
        }
    }

    private void DrawPluginIntegrations()
    {
        using var tabs = ImRaii.TabBar("PluginIntegrationTabs");
        if (!tabs) return;

        using (var providersTab = ImRaii.TabItem("Sync Providers"))
        {
            if (providersTab)
                _pluginAvailabilityPanel.DrawSettings();
        }

        var permissionsFlags = _openIpcPermissions ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
        using var permissionsTab = ImRaii.TabItem("IPC Permissions", permissionsFlags);
        if (permissionsTab)
        {
            if (_openIpcPermissions)
            {
                ImGui.SetScrollY(0);
                _openIpcPermissions = false;
            }
            _pluginIntegrationsSettingsPanel.Draw();
        }
    }

    private void GposeEnd()
    {
        IsOpen = _wasOpen;
    }

    private void GposeStart()
    {
        _wasOpen = IsOpen;
        IsOpen = false;
    }

}
