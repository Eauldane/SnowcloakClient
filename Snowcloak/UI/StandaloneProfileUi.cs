using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility.Raii;
using ElezenTools.UI;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Data;
using Snowcloak.API.Data.Enum;
using Snowcloak.API.Dto.User;
using Snowcloak.Interop.Ipc;
using Snowcloak.PlayerData.Pairs;
using Snowcloak.Services;
using Snowcloak.Services.Mediator;
using Snowcloak.UI.Components;
using Snowcloak.WebAPI;
using Snowcloak.WebAPI.Files;
using System.Globalization;
using System.Numerics;

namespace Snowcloak.UI;

public sealed class StandaloneProfileUi : WindowMediatorSubscriberBase
{
    private static readonly TimeSpan LocalMoodlesRefreshInterval = TimeSpan.FromSeconds(2);
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly string _fallbackName;
    private readonly string _ident;
    private readonly IpcManager _ipcManager;
    private readonly Lock _moodlesLock = new();
    private readonly ProfileVisibility? _requestedVisibility;
    private readonly SnowProfileManager _snowProfileManager;
    private readonly UserSafetyStore _userSafetyStore;
    private readonly TextureService _textureService;
    private readonly ImageTransferService _imageTransferService;
    private readonly ProfileViewComponent _profileView;
    private readonly Snowcloak.Configuration.SnowcloakConfigService _profileConfig;
    private Task<SnowProfileData>? _profileFetch;
    private IDisposable? _profileWindowStyle;
    private bool _profilePaddingPushed;
    private readonly string _windowIdSuffix;
    private DateTime _lastLocalMoodlesRefreshUtc = DateTime.MinValue;
    private byte[] _lastHeaderImage = [];
    private byte[] _lastProfilePicture = [];
    private string _localMoodlesData = string.Empty;
    private Task? _localMoodlesRefreshTask;
    private IDalamudTextureWrap? _headerTextureWrap;
    private IDalamudTextureWrap? _textureWrap;

    public StandaloneProfileUi(ILogger<StandaloneProfileUi> logger, SnowMediator mediator, UiFontService fontService,
        BbCodeRenderService bbCodeRenderService, TextureService textureService,
        Snowcloak.Configuration.SnowcloakConfigService configService,
        SnowProfileManager snowProfileManager, ImageTransferService imageTransferService, Pair? pair, UserData userData, ProfileVisibility? requestedVisibility,
        string? ident, string? fallbackName, DalamudUtilService dalamudUtilService,
        IpcManager ipcManager, UserSafetyStore userSafetyStore, PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator,
            BuildWindowName(ResolveFallbackName(userData, fallbackName, pair), ident ?? pair?.Ident ?? userData.UID, requestedVisibility),
            performanceCollectorService)
    {
        _textureService = textureService;
        _profileConfig = configService;
        _imageTransferService = imageTransferService;
        _profileView = new ProfileViewComponent(fontService, bbCodeRenderService, textureService, configService);
        Mediator.Subscribe<ClearCharacterProfileDataMessage>(this, message =>
        {
            if (IsOpen && (string.IsNullOrEmpty(message.Ident) || message.Ident == _ident)) FetchLatestProfile();
        });
        _snowProfileManager = snowProfileManager;
        _userSafetyStore = userSafetyStore;
        _dalamudUtilService = dalamudUtilService;
        _ipcManager = ipcManager;
        _fallbackName = ResolveFallbackName(userData, fallbackName, pair);
        Pair = pair;
        UserData = userData;
        _requestedVisibility = requestedVisibility;
        _ident = ident ?? pair?.Ident ?? string.Empty;
        _windowIdSuffix = BuildWindowIdSuffix(ident ?? pair?.Ident ?? userData.UID, requestedVisibility);
        Size = new Vector2(680f, 820f);
        SizeCondition = ImGuiCond.Appearing;
        SetScaledSizeConstraints(new Vector2(560f, 500f), new Vector2(900f, 2000f));
        IsOpen = true;
        Mediator.Subscribe<MoodlesMessage>(this, OnMoodlesChanged);
    }

    public string Ident => _ident;
    public Pair? Pair { get; }
    public UserData UserData { get; }
    public ProfileVisibility? RequestedVisibility => _requestedVisibility;

    protected override void DrawInternal()
    {
        try
        {
            if (_profileFetch == null) FetchLatestProfile();
            var fetch = _profileFetch;
            if (fetch is not { IsCompleted: true })
            {
                _profileView.HideWebRenderer(); ImGui.TextUnformatted("Loading profile..."); return;
            }
            if (!fetch.IsCompletedSuccessfully)
            {
                _ = fetch.Exception;
                _profileView.HideWebRenderer(); ImGui.TextWrapped("Could not fetch the latest profile.");
                if (ImGui.Button("Retry profile fetch")) FetchLatestProfile();
                return;
            }
            var profile = fetch.Result;
            RefreshHeaderTexture(ResolveImageBytes(profile.Document.HeaderImageHash));
            RefreshTexture(ResolveImageBytes(profile.Document.ProfilePictureHash));
            DrawProfile(profile);
            if (profile.Revision <= 0 && ImGui.Button("Refresh profile")) FetchLatestProfile();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not draw standalone RP profile");
        }
    }

    private void DrawProfile(SnowProfileData profile)
    {
        UpdateWindowTitle(profile);
        var viewerPrivateDocument = _snowProfileManager.GetOwnProfile(ProfileVisibility.Private) is { Revision: > 0 } ownProfile
                ? ownProfile.Document
                : null;
        _profileView.DrawStandalone(new ProfileViewRequest(
            profile,
            _fallbackName,
            _headerTextureWrap,
            _textureWrap,
            GetVisibleTagsForViewer(profile),
            GetMoodlesData(profile),
            "standalone-profile:" + profile.Ident,
            DrawReportButton: () => DrawSafetyActions(profile),
            DrawPairingDetails: DrawPairingDetails,
            ViewerPrivateDocument: viewerPrivateDocument,
            GetAssetTexture: hash => _imageTransferService.TryGetImage(hash, out var bytes) ? _textureService.GetProfileImage(hash, bytes) : null,
            RetryOwnProfile: () => _ = _snowProfileManager.GetOwnProfileAsync(ProfileVisibility.Private, forceRefresh: true),
            GetAssetBytes: hash => _imageTransferService.TryGetImage(hash, out var bytes) ? bytes : null));
    }

    private void DrawSafetyActions(SnowProfileData profile)
    {
        var reportedUser = profile.User ?? (!string.IsNullOrWhiteSpace(UserData.UID) ? UserData : null);
        var canAct = reportedUser != null && !profile.IsOwnProfile;
        if (canAct && Pair?.IsMutualDirectPair == true && Pair.UserData.UID == reportedUser!.UID
            && profile.Revision > 0 && !profile.Disabled && ElezenImgui.ShowIconButton(FontAwesomeIcon.StickyNote, "Open IC journal"))
        {
            Mediator.Publish(new OpenRpNotesMessage(reportedUser!.UID, reportedUser.AliasOrUID,
                profile.Ident, profile.Document.CharacterName));
        }
        ImGui.BeginDisabled(!canAct);
        if (ElezenImgui.ShowIconButton(FontAwesomeIcon.ExclamationTriangle, "Report this user") && reportedUser != null)
            Mediator.Publish(new OpenReportPopupMessage(reportedUser, profile.Ident, profile.Visibility, profile.Revision,
                profile.Revision <= 0
                    ? ProfileReportSurface.User
                    : Pair == null ? ProfileReportSurface.PairingAvailability : ProfileReportSurface.Profile));
        ImGui.EndDisabled();

        ImGui.SameLine();
        using (ImRaii.Disabled(!canAct || !_userSafetyStore.IsAvailable || _userSafetyStore.IsBusy))
        {
            if (ElezenImgui.ShowIconButton(FontAwesomeIcon.UserSlash, "Block all contact with this user") && reportedUser != null)
                _userSafetyStore.Block(reportedUser.UID, profile.Ident);
        }
        ElezenImgui.AttachTooltip("Blocks direct contact and discovery. Shared syncshell appearance remains visible.");
    }

    private IReadOnlyList<UserProfileTagDto> GetVisibleTagsForViewer(SnowProfileData profile)
    {
        if (profile.IsOwnProfile)
            return ProfileTagUtilities.NormalizeForStorage(profile.Tags);

        var ownProfile = _snowProfileManager.GetOwnProfile(ProfileVisibility.Private);
        var viewerTags = ownProfile.Revision > 0 ? ownProfile.Tags : [];
        return ProfileTagUtilities.GetVisibleTagsForViewer(profile.Tags, viewerTags);
    }

    private string GetMoodlesData(SnowProfileData profile)
    {
        if (!CanShowMoodles())
            return string.Empty;

        var pairMoodles = Pair?.LastReceivedCharacterData?.MoodlesData;
        if (!string.IsNullOrWhiteSpace(pairMoodles))
            return pairMoodles;

        QueueLocalMoodlesRefresh(profile.Ident, force: false);

        lock (_moodlesLock)
        {
            return _localMoodlesData;
        }
    }

    private void OnMoodlesChanged(MoodlesMessage message)
    {
        if (!CanShowMoodles() || message.Address == IntPtr.Zero)
            return;

        var player = _dalamudUtilService.FindPlayerByNameHash(_ident);
        if (player.Address == message.Address)
            QueueLocalMoodlesRefresh(_ident, force: true);
    }

    private bool CanShowMoodles()
        => Pair?.HasAnyConnection() == true;

    private void QueueLocalMoodlesRefresh(string ident, bool force)
    {
        if (string.IsNullOrWhiteSpace(ident) || !_ipcManager.Domains.OptionalAvailable(Snowcloak.API.CommonSync.SyncDomain.StatusDisplays) || !CanShowMoodles())
        {
            SetLocalMoodlesData(string.Empty);
            return;
        }

        lock (_moodlesLock)
        {
            if (_localMoodlesRefreshTask is { IsCompleted: false })
                return;

            if (!force && DateTime.UtcNow - _lastLocalMoodlesRefreshUtc < LocalMoodlesRefreshInterval)
                return;

            _lastLocalMoodlesRefreshUtc = DateTime.UtcNow;
            _localMoodlesRefreshTask = Task.Run(() => RefreshLocalMoodlesAsync(ident));
        }
    }

    private async Task RefreshLocalMoodlesAsync(string ident)
    {
        try
        {
            var player = _dalamudUtilService.FindPlayerByNameHash(ident);
            if (player.EntityId == 0 || player.Address == IntPtr.Zero)
            {
                SetLocalMoodlesData(string.Empty);
                return;
            }

            SetLocalMoodlesData(await _ipcManager.Domains.CaptureStatusDisplaysAsync(player.Address).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "Could not refresh local Moodles for profile {ident}", ident);
            SetLocalMoodlesData(string.Empty);
        }
    }

    private void SetLocalMoodlesData(string moodlesData)
    {
        lock (_moodlesLock)
        {
            _localMoodlesData = moodlesData;
        }
    }

    private void DrawPairingDetails()
    {
        if (Pair == null || !Pair.HasAnyConnection() || !ImGui.CollapsingHeader("Pairing details")) return;
        var status = Pair.IsVisible ? "Visible" : Pair.IsOnline ? "Online" : "Offline";
        ImGui.TextColored(Pair.IsVisible || Pair.IsOnline ? ImGuiColors.HealerGreen : ImGuiColors.DalamudGrey, status);
        if (Pair.IsVisible)
        {
            ImGui.SameLine();
            ImGui.TextUnformatted($"({Pair.PlayerName})");
        }
        if (Pair.UserPair != null)
            ImGui.TextUnformatted("Directly paired");
        if (Pair.GroupPair.Any())
            ImGui.TextUnformatted($"Shared Syncshells: {Pair.GroupPair.Count}");
    }

    private void RefreshTexture(byte[] bytes)
    {
        if (_textureWrap != null && bytes.SequenceEqual(_lastProfilePicture)) return;
        _textureWrap?.Dispose();
        _lastProfilePicture = bytes;
        _textureWrap = bytes.Length == 0 ? null : _textureService.LoadImage(bytes);
    }

    private void RefreshHeaderTexture(byte[] bytes)
    {
        if (_headerTextureWrap != null && bytes.SequenceEqual(_lastHeaderImage)) return;
        _headerTextureWrap?.Dispose();
        _lastHeaderImage = bytes;
        _headerTextureWrap = bytes.Length == 0 ? null : _textureService.LoadImage(bytes);
    }

    public override void OnClose()
    {
        _profileFetch = null;
        _profileView.ResetReaderView();
        _profileView.HideWebRenderer();
        Mediator.Publish(new RemoveWindowMessage(this));
    }

    public override void OnOpen()
    {
        base.OnOpen(); _profileView.ResetReaderView(); FetchLatestProfile();
    }

    private void FetchLatestProfile()
    {
        _profileFetch = string.IsNullOrWhiteSpace(_ident)
            ? Task.FromResult(_snowProfileManager.GetSnowProfile(_ident, _requestedVisibility))
            : _snowProfileManager.GetSnowProfileAsync(_ident, _requestedVisibility, forceRefresh: true);
        _ = Snowcloak.Core.Profiles.ProfileOperationTask.ObserveAsync(_profileFetch);
    }

    private ProfileThemeDto? VisibleWindowTheme()
    {
        var fetch = _profileFetch;
        if (_profileConfig.Current.ProfileReaderHighContrast || fetch is not { IsCompletedSuccessfully: true }) return null;
        var profile = fetch.Result;
        if (profile.Disabled || profile.Revision <= 0) return null;
        if (!profile.IsOwnProfile && profile.IsNSFW && !_profileConfig.Current.ProfilesAllowNsfw) return null;
        return profile.Document.Builder?.Theme is { CustomWindowColours: true } theme ? theme : null;
    }

    public override void PreDraw()
    {
        base.PreDraw();
        if (_profileFetch is { IsCompletedSuccessfully: true } fetch && !_profileView.UsesClassicView(fetch.Result.Document.Builder))
        {
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            _profilePaddingPushed = true;
        }
        if (VisibleWindowTheme() is { } theme) _profileWindowStyle = new ProfileWindowColours(theme);
    }
    public override void PostDraw()
    {
        try
        {
            _profileWindowStyle?.Dispose(); _profileWindowStyle = null;
            if (_profilePaddingPushed) { ImGui.PopStyleVar(); _profilePaddingPushed = false; }
        }
        finally { base.PostDraw(); }
    }
    protected override IDisposable? PushWindowContentStyle()
        => VisibleWindowTheme() is { } theme ? new ProfileWindowColours(theme) : null;

    protected override void Dispose(bool disposing)
    {
        _profileView.DisposeWebRenderer();
        _headerTextureWrap?.Dispose();
        _textureWrap?.Dispose();
        base.Dispose(disposing);
    }

    private byte[] ResolveImageBytes(string? hash)
        => _imageTransferService.TryGetImage(hash, out var bytes) ? bytes : [];

    private static string ResolveFallbackName(UserData userData, string? fallbackName, Pair? pair)
    {
        if (!string.IsNullOrWhiteSpace(fallbackName))
            return fallbackName;
        if (pair != null && pair.UserPair == null)
            return pair.IsVisible && !string.IsNullOrWhiteSpace(pair.PlayerName) ? pair.PlayerName : "Unknown character";
        if (pair?.HasAnyConnection() != true)
            return "Unknown character";
        if (!string.IsNullOrWhiteSpace(pair.PlayerName))
            return pair.PlayerName;
        return string.IsNullOrWhiteSpace(userData.AliasOrUID) ? "Unnamed character" : userData.AliasOrUID;
    }

    private void UpdateWindowTitle(SnowProfileData profile)
    {
        var displayName = profile.Revision > 0 && !string.IsNullOrWhiteSpace(profile.Document.CharacterName)
            ? profile.Document.CharacterName
            : _fallbackName;
        WindowName = BuildWindowName(displayName, _windowIdSuffix);
    }

    private static string BuildWindowName(string displayName, string idSuffix)
        => IsPlaceholderTitle(displayName)
            ? "RP Profile" + idSuffix
            : string.Format(CultureInfo.InvariantCulture, "RP Profile: {0}", displayName) + idSuffix;

    private static string BuildWindowName(string displayName, string ident, ProfileVisibility? requestedVisibility)
        => BuildWindowName(displayName, BuildWindowIdSuffix(ident, requestedVisibility));

    private static string BuildWindowIdSuffix(string ident, ProfileVisibility? requestedVisibility)
        => "##SnowcloakSyncStandaloneProfileUI" + ident + requestedVisibility;

    private static bool IsPlaceholderTitle(string? value)
        => string.IsNullOrWhiteSpace(value)
           || string.Equals(value, "Loading RP profile...", StringComparison.OrdinalIgnoreCase)
           || string.Equals(value, "Loading RP Profile", StringComparison.OrdinalIgnoreCase)
           || string.Equals(value, "Unnamed character", StringComparison.OrdinalIgnoreCase);
}
