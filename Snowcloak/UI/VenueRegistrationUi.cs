using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using ElezenTools.UI;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Data.Extensions;
using Snowcloak.API.Dto.Group;
using Snowcloak.API.Dto.Venue;
using Snowcloak.PlayerData.Pairs;
using Snowcloak.Services;
using Snowcloak.Services.Mediator;
using Snowcloak.Services.Venue;
using Snowcloak.Services.ServerConfiguration;
using Snowcloak.UI.Components;
using Snowcloak.Utils;
using Snowcloak.WebAPI;
using System.Numerics;

namespace Snowcloak.UI;

public sealed class VenueRegistrationUi : WindowMediatorSubscriberBase, IStaticWindow
{
    private readonly ApiController _apiController;
    private readonly BbCodeRenderService _bbCodeRenderService;
    private readonly UiFontService _fontService;
    private readonly PairManager _pairManager;
    private readonly new ILogger<VenueRegistrationUi> _logger;
    private readonly List<GroupFullInfoDto> _adminGroups = new();

    private VenueRegistrationContext? _context;
    private string _venueName = string.Empty;
    private string _venueDescription = string.Empty;
    private string _venueWebsite = string.Empty;
    private string _venueWebhookUrl = string.Empty;
    private string _venueHost = string.Empty;
    private string _syncshellAlias = string.Empty;
    private Vector3 _venueNameColour = Vector3.One;
    private string? _selectedGroupGid;
    private string? _statusMessage;
    private bool _isSubmitting;
    private bool _isEditingExistingVenue;
    private readonly ServerRegistry _serverRegistry;
    private Task<(VenueInfoResponseDto? Response, string? Error)>? _prefillTask;
    private Task<(VenueRegistrationResponseDto? Response, string? Error)>? _submitTask;
    private bool _prefillReady;
    private string _formUid = string.Empty;
    private string _formServer = string.Empty;

    public VenueRegistrationUi(ILogger<VenueRegistrationUi> logger, SnowMediator mediator, UiFontService fontService,
        BbCodeRenderService bbCodeRenderService,
        ApiController apiController, PairManager pairManager, ServerRegistry serverRegistry, PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "Snowcloak Venue Registration###SnowcloakVenueRegistration", performanceCollectorService)
    {
        _fontService = fontService;
        _bbCodeRenderService = bbCodeRenderService;
        _apiController = apiController;
        _pairManager = pairManager;
        _serverRegistry = serverRegistry;
        _logger = logger;

        SetScaledSizeConstraints(new Vector2(500, 400), new Vector2(1000, 1200));

        Mediator.Subscribe<OpenVenueRegistrationWindowMessage>(this, OnOpenRegistrationWindow);
    }
    
    private void OnOpenRegistrationWindow(OpenVenueRegistrationWindowMessage message)
    {
        _prefillTask = null;
        _submitTask = null;
        _prefillReady = false;

        _context = message.Context;
        _statusMessage = null;
        _isSubmitting = false;
        _isEditingExistingVenue = false;
        
        RefreshAdminGroups();
        BeginPrefillExistingVenue();

        IsOpen = true;
    }

    protected override void DrawInternal()
    {
        if (_context == null)
        {
            ElezenImgui.ColouredWrappedText("No pending venue registration. Use /venue to verify a placard first.",
                ImGuiColors.DalamudGrey);
            return;
        }

        RefreshAdminGroups();
        ConsumeOperations();

        _fontService.BigText("Plot details");
        ImGui.TextUnformatted(_context.Location.FriendlyName);
        ImGui.TextUnformatted(string.Format("Placard owner: {0}", _context.OwnerName ?? "Unknown"));
        ImGui.TextUnformatted(_context.AuthorisedByFreeCompany
            ? "Plot Type: Free Company"
            : "Plot Type: Personal ownership");
        if (_context.AuthorisedByFreeCompany)
        {
            ImGui.TextUnformatted(_context.FreeCompanyTag != null
                ? string.Format("Free Company tag: {0}", _context.FreeCompanyTag)
                : "Free Company tag: None detected");
        }

        ImGui.Separator();
        ImGui.BeginDisabled(!_prefillReady || _isSubmitting);
        _fontService.BigText("Select syncshell");

        if (_adminGroups.Count == 0)
        {
            ElezenImgui.ColouredWrappedText("You must own or moderate a syncshell to register a venue.", ImGuiColors.DalamudRed);
        }
        else
        {
            if (_isEditingExistingVenue)
                ElezenImgui.ColouredWrappedText("Syncshell association cannot be changed for an existing venue.", ImGuiColors.DalamudGrey);

            ImGui.BeginDisabled(_isEditingExistingVenue);
            var previousSelectedGroup = _selectedGroupGid;
            
            if (ImGui.BeginCombo("##VenueRegistrationShell", GetGroupLabel(_selectedGroupGid)))
            {
                foreach (var group in _adminGroups)
                {
                    var isSelected = string.Equals(_selectedGroupGid, group.Group.GID, StringComparison.Ordinal);
                    if (ImGui.Selectable(GetGroupLabel(group.Group.GID), isSelected))
                    {
                        _selectedGroupGid = group.Group.GID;
                    }

                    if (isSelected)
                        ImGui.SetItemDefaultFocus();
                }

                ImGui.EndCombo();
            }
            ElezenImgui.AttachTooltip( "Choose which syncshell will own this venue entry.");
            ImGui.EndDisabled();
            
            if (!string.Equals(previousSelectedGroup, _selectedGroupGid, StringComparison.Ordinal))
                _syncshellAlias = GetSyncshellAliasOrDefault(_selectedGroupGid);
        }
        ImGui.Separator();
        _fontService.BigText("Venue details");
        
        ImGui.InputText("Venue name", ref _venueName, 100);
        ElezenImgui.AttachTooltip("Required: this is the display name shown to visitors.");
        ImGui.InputText("Syncshell name", ref _syncshellAlias, 100);

        ElezenImgui.AttachTooltip("Optional: set how this syncshell should appear; the server applies it as the syncshell alias.");

        ImGui.ColorEdit3("Venue name colour", ref _venueNameColour,
            ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.Uint8);
        ElezenImgui.AttachTooltip("Leave as white to use the default syncshell colour, or pick a custom override for the venue name.");
        
        ImGui.InputText("Host / contact", ref _venueHost, 200);
        ElezenImgui.AttachTooltip("Optional: who should be listed as the venue host.");

        ImGui.InputText("Website", ref _venueWebsite, 200);
        ElezenImgui.AttachTooltip("Optional: external link for the venue.");
        
        ImGui.InputText("Discord webhook URL", ref _venueWebhookUrl, 2048);
        ElezenImgui.AttachTooltip("Optional: Discord webhook URL used to auto-post venue ads when they are published.");

        ImGui.TextUnformatted("Description");
        ImGui.InputTextMultiline("##VenueDescription", ref _venueDescription, 2000,
            ImGuiHelpers.ScaledVector2(-1, ImGuiHelpers.GlobalScale * 120));
        ElezenImgui.AttachTooltip("Optional: a short description shown on the venue listing.");
        
        ImGui.TextUnformatted("Preview (BBCode renderer)");
        if (ImGui.BeginChild("##VenueDescriptionPreview", ImGuiHelpers.ScaledVector2(-1, ImGuiHelpers.GlobalScale * 120), true))
        {
            _bbCodeRenderService.Render(_venueDescription, ImGui.GetContentRegionAvail().X);
        }
        ImGui.EndChild();
        ImGui.EndDisabled();

        ImGui.Separator();
        var canSubmit = _prefillReady && !_isSubmitting && _context != null && _adminGroups.Count > 0 && !string.IsNullOrWhiteSpace(_venueName)
                        && !string.IsNullOrWhiteSpace(_selectedGroupGid) && _apiController.IsConnected;

        if (!_apiController.IsConnected)
        {
            ElezenImgui.ColouredWrappedText("You must be connected to Snowcloak to submit a venue registration.",
                ImGuiColors.DalamudYellow);
        }

        if (_prefillTask != null)
            ImGui.TextUnformatted("Loading venue details...");
        else if (!_prefillReady && ImGui.Button("Retry"))
            BeginPrefillExistingVenue();

        if (_statusMessage != null)
        {
            ElezenImgui.ColouredWrappedText(_statusMessage, ImGuiColors.DalamudGrey);
        }

        ImGui.BeginDisabled(!canSubmit);
        if (ImGui.Button(_isSubmitting ? "Submitting..." : "Submit", ImGuiHelpers.ScaledVector2(200, 0)))
        {
            SubmitRegistration();
        }
        ImGui.EndDisabled();
    }

    private void RefreshAdminGroups()
    {
        _adminGroups.Clear();
        var uid = _apiController.UID;
        var previousSelectedGroup = _selectedGroupGid;
        
        foreach (var group in _pairManager.Groups.Values)
        {
            var isOwner = string.Equals(group.OwnerUID, uid, StringComparison.Ordinal);
            var isModerator = group.GroupUserInfo.IsModerator();

            if (isOwner || isModerator)
                _adminGroups.Add(group);
        }

        _adminGroups.Sort((a, b) => string.Compare(a.Group.AliasOrGID, b.Group.AliasOrGID, StringComparison.OrdinalIgnoreCase));

        if (_selectedGroupGid != null && !_adminGroups.Any(g => string.Equals(g.Group.GID, _selectedGroupGid, StringComparison.Ordinal)) && !_isEditingExistingVenue)
            _selectedGroupGid = _adminGroups.FirstOrDefault()?.Group.GID;
        
        
        if (!string.Equals(previousSelectedGroup, _selectedGroupGid, StringComparison.Ordinal))
            _syncshellAlias = GetSyncshellAliasOrDefault(_selectedGroupGid);
    }

    private string GetGroupLabel(string? gid)
    {
        if (gid == null)
            return "Select a syncshell";
        
        var group = _adminGroups.FirstOrDefault(g => string.Equals(g.Group.GID, gid, StringComparison.Ordinal));
        return group?.Group.AliasOrGID ?? gid;
    }

    private void SubmitRegistration()
    {
        if (!_prefillReady || _isSubmitting || !_apiController.IsConnected || _context == null
            || string.IsNullOrWhiteSpace(_selectedGroupGid) || string.IsNullOrWhiteSpace(_venueName) || !IsCurrentFormAccount())
            return;

        var context = _context;
        var location = new VenueLocationDto(context.Location.WorldId, context.Location.TerritoryId,
            context.Location.DivisionId, context.Location.WardId, context.Location.PlotId, context.Location.RoomId,
            context.Location.IsApartment);
        var request = new VenueRegistrationRequestDto(location, _selectedGroupGid, _venueName.Trim())
        {
            VenueDescription = TrimToNull(_venueDescription),
            VenueWebsite = TrimToNull(_venueWebsite),
            VenueWebhookUrl = TrimToNull(_venueWebhookUrl),
            VenueHost = TrimToNull(_venueHost),
            Alias = TrimToNull(_syncshellAlias),
            HexString = GetVenueNameColourHex(),
            IsFreeCompanyPlot = context.IsFreeCompanyPlot,
            FreeCompanyTag = context.FreeCompanyTag,
            OwnerName = context.OwnerName
        };
        _isSubmitting = true;
        _statusMessage = null;
        _submitTask = SubmitRegistrationAsync(request);
    }

    private async Task<(VenueRegistrationResponseDto? Response, string? Error)> SubmitRegistrationAsync(VenueRegistrationRequestDto request)
    {
        try { return (await _apiController.VenueRegister(request).ConfigureAwait(false), null); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to submit venue registration");
            return (null, "An error occurred while submitting the registration.");
        }
    }

    private static string? TrimToNull(string value)
    {
        var trimmed = value.Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }
    

    private string GetSyncshellAliasOrDefault(string? gid)
    {
        return _adminGroups.FirstOrDefault(g => string.Equals(g.Group.GID, gid, StringComparison.Ordinal))?.Group.AliasOrGID
               ?? string.Empty;
    }

    private string? GetVenueNameColourHex()
    {
        var hex = Colour.Vector3ToHex(_venueNameColour);
        return string.Equals(hex, "FFFFFF", StringComparison.Ordinal) ? null : hex;
    }

    private bool IsCurrentFormAccount()
        => string.Equals(_formUid, _apiController.UID, StringComparison.Ordinal)
            && string.Equals(_formServer, _serverRegistry.CurrentApiUrl, StringComparison.Ordinal);

    private void BeginPrefillExistingVenue()
    {
        _prefillReady = false;
        _prefillTask = null;
        _isEditingExistingVenue = false;
        _venueName = string.Empty;
        _venueHost = string.Empty;
        _venueDescription = string.Empty;
        _venueWebsite = string.Empty;
        _venueWebhookUrl = string.Empty;
        _venueNameColour = Vector3.One;
        _selectedGroupGid = _adminGroups.FirstOrDefault()?.Group.GID;
        _syncshellAlias = GetSyncshellAliasOrDefault(_selectedGroupGid);
        _statusMessage = null;
        _formUid = _apiController.UID;
        _formServer = _serverRegistry.CurrentApiUrl;
        if (_context == null || !_apiController.IsConnected)
        {
            _statusMessage = "Connect to Snowcloak to load venue details.";
            return;
        }

        var location = new VenueLocationDto(_context.Location.WorldId, _context.Location.TerritoryId,
            _context.Location.DivisionId, _context.Location.WardId, _context.Location.PlotId, _context.Location.RoomId,
            _context.Location.IsApartment);
        _prefillTask = LoadExistingVenueAsync(location);
    }

    private async Task<(VenueInfoResponseDto? Response, string? Error)> LoadExistingVenueAsync(VenueLocationDto location)
    {
        try { return (await _apiController.VenueGetInfoForPlot(new VenueInfoRequestDto(location)).ConfigureAwait(false), null); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to prefill existing venue info");
            return (null, "Could not load venue details. Retry to continue.");
        }
    }

    private void ConsumeOperations()
    {
        if (!IsCurrentFormAccount())
        {
            _prefillTask = null;
            _submitTask = null;
            _prefillReady = false;
            _isSubmitting = false;
            _statusMessage = "Connection changed. Reload venue details.";
            return;
        }

        if (_prefillTask is { IsCompleted: true } prefill)
        {
            _prefillTask = null;
            var (response, error) = prefill.GetAwaiter().GetResult();
            if (response == null || response.HasVenue && response.Venue == null)
            {
                _statusMessage = error ?? "Could not load venue details. Retry to continue.";
            }
            else
            {
                if (response.HasVenue && response.Venue is { } venue)
                {
                    _venueName = venue.VenueName ?? string.Empty;
                    _venueDescription = venue.VenueDescription ?? string.Empty;
                    _venueWebsite = venue.VenueWebsite ?? string.Empty;
                    _venueWebhookUrl = venue.VenueWebhookUrl ?? string.Empty;
                    _venueHost = venue.VenueHost ?? string.Empty;
                    _venueNameColour = Colour.HexToVector3OrDefault(venue.HexString, Vector3.One);
                    var existingGid = venue.JoinInfo.Group.GID;
                    _isEditingExistingVenue = _adminGroups.Any(g => string.Equals(g.Group.GID, existingGid, StringComparison.Ordinal));
                    if (_isEditingExistingVenue)
                        _selectedGroupGid = existingGid;
                    _syncshellAlias = _isEditingExistingVenue ? venue.JoinInfo.Group.AliasOrGID : GetSyncshellAliasOrDefault(_selectedGroupGid);
                }
                else
                {
                    _isEditingExistingVenue = false;
                    ApplyOwnerDefaults();
                }
                _prefillReady = true;
                _statusMessage = null;
            }
        }

        if (_submitTask is { IsCompleted: true } submit)
        {
            _submitTask = null;
            _isSubmitting = false;
            var (response, error) = submit.GetAwaiter().GetResult();
            _statusMessage = response == null ? error : response.Success
                ? response.WasUpdate ? "Venue registration updated." : "Venue registration submitted."
                : response.ErrorMessage ?? "Registration failed.";
        }
    }

    private void ApplyOwnerDefaults()
    {
        if (_context == null)
            return;

        if (string.IsNullOrWhiteSpace(_venueName))
            _venueName = _context.OwnerName ?? string.Empty;

        if (string.IsNullOrWhiteSpace(_venueHost) && !string.IsNullOrWhiteSpace(_context.OwnerName))
            _venueHost = _context.OwnerName!;
    }
}
