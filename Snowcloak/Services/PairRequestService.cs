using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.Player;
using Microsoft.Extensions.DependencyInjection;
using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Dto.User;
using Snowcloak.Configuration;
using Snowcloak.API.Dto.CharaData;
using Snowcloak.API.Dto.Roleplay;
using Snowcloak.Configuration.Models;
using ElezenTools.Services;
using Snowcloak.Services.Mediator;
using Snowcloak.WebAPI;
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using System.Linq;
using System.IO;
using Snowcloak.Services.ServerConfiguration;
using System.Threading;
using Snowcloak.PlayerData.Pairs;
using Snowcloak.API.Data;
using Snowcloak.API.Data.Enum;
using Snowcloak.Services.Pairing;
using Snowcloak.Utils;
using System.Globalization;

namespace Snowcloak.Services;

public class PairRequestService : DisposableMediatorSubscriberBase, IAsyncDisposable
{
    private readonly ILogger<PairRequestService> _logger;
    private readonly BackgroundTaskTracker _backgroundTasks;
    private readonly SnowcloakConfigService _configService;
    private readonly PairingFilterConfigService _filterConfigService;
    private readonly Lazy<ApiController> _apiController;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly PairManager _pairManager;
    private readonly SnowProfileManager _snowProfileManager;
    private readonly ConcurrentDictionary<string, PairRequesterCharacterSnapshot> _requesterCharacterSnapshots = new(StringComparer.Ordinal);
    private readonly Lock _pendingRequestRowsLock = new();
    private readonly IContextMenu _contextMenu;
    private readonly NotesStore _notesStore;
    private readonly PairingAvailabilityStore _availabilityStore;
    private readonly AvailabilitySubscriptionClient _availabilitySubscription;
    private readonly NearbyPresenceScanner _nearbyPresenceScanner;
    private readonly PairRequestInbox _requestInbox;
    private readonly Lazy<UserSafetyStore> _safetyStore;
    private readonly Lazy<TemporaryPartyAppearanceService> _temporary;
    internal TemporaryPartyAppearanceService Temporary => _temporary.Value;
    private FrostbrandProfile? _advertisedProfile;
    private bool _advertised;
    private long _renewAt;
    private long _refreshInboxAt;
    private readonly SemaphoreSlim _inboxGate = new(1, 1);
    private volatile FrostbrandInboxDto _inbox = new([], []);
    private string? _snoozeUntilLogout;
    internal FrostbrandInboxDto Inbox => _inbox;
    internal DateTimeOffset? SnoozedUntil
    {
        get
        {
            if (_connectedUid is not { } uid) return null;
            if (_snoozeUntilLogout == uid) return DateTimeOffset.MaxValue;
            var until = _configService.Current.FrostbrandSnoozes.GetValueOrDefault(uid);
            return until > DateTimeOffset.UtcNow ? until : null;
        }
    }
    private volatile string? _connectedUid;
    private bool _allowAdult;
    public bool VisibilityPending { get; private set; }
    private int _disposed;

    public PairRequestService(ILogger<PairRequestService> logger, SnowcloakConfigService configService,
        PairingFilterConfigService filterConfigService,
        SnowMediator mediator, DalamudUtilService dalamudUtilService,
        IToastGui toastGui, IChatGui chatGui, IContextMenu contextMenu, IServiceProvider serviceProvider,
        NotesStore notesStore, PairManager pairManager, SnowProfileManager snowProfileManager)
        : base(logger, mediator)
    {
        _logger = logger;
        _backgroundTasks = new BackgroundTaskTracker(logger);
        _configService = configService;
        _filterConfigService = filterConfigService;
        _apiController = new Lazy<ApiController>(() => serviceProvider.GetRequiredService<ApiController>());
        _dalamudUtilService = dalamudUtilService;
        _contextMenu = contextMenu;
        _pairManager = pairManager;
        _snowProfileManager = snowProfileManager;
        _safetyStore = new Lazy<UserSafetyStore>(() => serviceProvider.GetRequiredService<UserSafetyStore>());
        _temporary = new Lazy<TemporaryPartyAppearanceService>(() => serviceProvider.GetRequiredService<TemporaryPartyAppearanceService>());
        _notesStore = notesStore;
        _availabilityStore = new PairingAvailabilityStore(logger, configService, snowProfileManager, mediator,
            _backgroundTasks, dalamudUtilService, CacheRequesterCharacterSnapshot);
        _availabilitySubscription = new AvailabilitySubscriptionClient(logger, _apiController);
        _requestInbox = new PairRequestInbox(logger, _backgroundTasks, _apiController, mediator, toastGui, chatGui,
            GetRequesterDisplay, CacheRequesterSnapshotForInbox, ApplyAutoNote);
        _nearbyPresenceScanner = new NearbyPresenceScanner(logger, configService, _apiController, dalamudUtilService,
            pairManager, _availabilityStore, _availabilitySubscription, SyncAdvertisingAsync);
        _allowAdult = _configService.Current.ProfilesAllowNsfw;
        _contextMenu.OnMenuOpened += ContextMenuOnMenuOpened;
        _configService.ConfigChanged += OnConfigSave;
        
        
        Mediator.Subscribe<DalamudLoginMessage>(this, OnPlayerLoggedIn);
        Mediator.Subscribe<DalamudLogoutMessage>(this, OnPlayerLoggedOut);
        Mediator.Subscribe<ZoneSwitchEndMessage>(this, OnZoneChanged);
        Mediator.Subscribe<ConnectedMessage>(this, OnConnected);
        Mediator.Subscribe<DisconnectedMessage>(this, _ => HandleDisconnect());
        Mediator.Subscribe<OpenRpSafetyChangedMessage>(this, message => _ = _backgroundTasks.Run(
            () => RefreshNearbyAvailabilityAsync(force: true), nameof(RefreshNearbyAvailabilityAsync)));
        Mediator.Subscribe<PairingRequestListChangedMessage>(this, OnPairingRequestListChanged);
        _ = _backgroundTasks.Run(_nearbyPresenceScanner.RunAsync, nameof(NearbyPresenceScanner.RunAsync));
        RefreshPendingRequestRows();
    }

    private void OnConnected(ConnectedMessage message)
    {
        _ = _backgroundTasks.Run(OnConnectedAsync, nameof(OnConnectedAsync));
    }
    
    
    public Task ResumePairingAvailabilitySubscriptionAsync(PairingAvailabilityResumeRequestDto resumeRequest)
    {
        ArgumentNullException.ThrowIfNull(resumeRequest);
        return _nearbyPresenceScanner.ResumeAsync(resumeRequest);
    }

    private void OnPlayerLoggedIn(DalamudLoginMessage message) => _ = _backgroundTasks.Run(OnPlayerLoggedInAsync, nameof(OnPlayerLoggedInAsync));
    private Task OnPlayerLoggedInAsync()
    {
        _nearbyPresenceScanner.ResetLocation();
        _requestInbox.Clear();
        return _nearbyPresenceScanner.RefreshWithRetriesAsync();
    }
    
    private void OnPlayerLoggedOut(DalamudLogoutMessage message) => _ = _backgroundTasks.Run(OnPlayerLoggedOutAsync, nameof(OnPlayerLoggedOutAsync));
    private async Task OnPlayerLoggedOutAsync()
    {
        _snoozeUntilLogout = null;
        await _availabilitySubscription.StopAsync().ConfigureAwait(false);
        _availabilityStore.SetAvailabilityChannelActive(false);
        _nearbyPresenceScanner.ClearNearbySnapshot();
        _requestInbox.Clear();
        _availabilityStore.Clear();
    }
    
    private void HandleDisconnect()
    {
        _connectedUid = null;
        _inbox = new([], []);
        _requestInbox.Clear();
        _nearbyPresenceScanner.ResetConnection();
        var unavailable = _availabilityStore.AvailableIdents.ToHashSet(StringComparer.Ordinal);

        if (unavailable.Count > 0)
            _availabilityStore.ApplyDelta(Array.Empty<string>(), unavailable, publishImmediately: true);
    }
    
    private void OnZoneChanged(ZoneSwitchEndMessage message) => _ = _backgroundTasks.Run(OnZoneChangedAsync, nameof(OnZoneChangedAsync));
    private Task OnZoneChangedAsync()
    {
        _nearbyPresenceScanner.ResetLocation();
        return _nearbyPresenceScanner.RefreshAsync(force: true);
    }


    private async Task OnConnectedAsync()
    {
        _nearbyPresenceScanner.ResetConnection();

        _connectedUid = null;
        await _nearbyPresenceScanner.RefreshWithRetriesAsync().ConfigureAwait(false);
    }
    
    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        base.Dispose(disposing);
        _contextMenu.OnMenuOpened -= ContextMenuOnMenuOpened;
        _configService.ConfigChanged -= OnConfigSave;
        
        CancelBackgroundWork();
        try
        {
            _availabilitySubscription.StopAsync().Wait(TimeSpan.FromSeconds(1));
            _backgroundTasks.StopSynchronously(Logger, TimeSpan.FromSeconds(2), nameof(PairRequestService));
        }
        catch (AggregateException ex)
        {
            Logger.LogTrace(ex, "Failed to stop pair request background tasks during synchronous disposal");
        }
        DisposeOwnedResources();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        base.Dispose(disposing: true);
        _contextMenu.OnMenuOpened -= ContextMenuOnMenuOpened;
        _configService.ConfigChanged -= OnConfigSave;

        CancelBackgroundWork();
        await _availabilitySubscription.StopAsync().ConfigureAwait(false);
        await _backgroundTasks.StopAsync().ConfigureAwait(false);
        DisposeOwnedResources();
        GC.SuppressFinalize(this);
    }

    public IReadOnlyCollection<string> AvailableIdents
        => _availabilityStore.AvailableIdents;
    
    internal PairingAvailabilityStore AvailabilityStore => _availabilityStore;
    public bool TryGetRpAvailability(string ident, out RpAvailabilityCardDto? card) => _availabilityStore.TryGetRpCard(ident, out card);

    public void RefreshAvailableProfileSummary(string ident)
        => _ = _availabilityStore.RefreshProfileSummaryAsync(ident);

    public IReadOnlyCollection<PairingRequestDto> PendingRequests
        => _requestInbox.GetPendingRequests();

    private void OnPairingRequestListChanged(PairingRequestListChangedMessage message)
        => RefreshPendingRequestRows();

    private void RefreshPendingRequestRows()
    {
        lock (_pendingRequestRowsLock)
        {
            var pending = _requestInbox.GetPendingRequests()
                .Where(request => !IsMalformed(request))
                .OrderBy(request => request.RequestedAt)
                .Select(BuildPendingRequestRow)
                .ToList();

            _availabilityStore.SetPendingRequests(pending);
        }
    }

    public PairRequesterCharacterSnapshot? GetRequesterCharacterSnapshot(PairingRequestDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);

        if (TryCacheRequesterCharacterSnapshot(dto.RequesterIdent, out var snapshot))
            return snapshot;

        return _requesterCharacterSnapshots.TryGetValue(dto.RequesterIdent, out snapshot)
            ? snapshot
            : null;
    }

    public void CacheRequesterCharacterSnapshot(string ident, string? name, uint homeWorldId, uint classJobId, short level, Sex sex, uint raceId, uint tribeId)
    {
        if (string.IsNullOrWhiteSpace(ident))
            return;

        _requesterCharacterSnapshots[ident] = new PairRequesterCharacterSnapshot(
            ident,
            string.IsNullOrWhiteSpace(name) ? null : name,
            homeWorldId is > 0 and <= ushort.MaxValue ? (ushort)homeWorldId : null,
            classJobId,
            level,
            sex,
            raceId,
            tribeId,
            DateTimeOffset.UtcNow);
    }
    
    public bool IsAvailabilityChannelActive => _availabilitySubscription.IsChannelActive;
    
    private void ContextMenuOnMenuOpened(IMenuOpenedArgs args)
    {
        if (!_configService.Current.EnableRightClickMenus) return;
        if (!_configService.Current.PairingSystemEnabled) return;
        if (args.MenuType == ContextMenuType.Inventory) return;
        if (!PlayerInteractionService.TryGetIdentFromMenuTarget(args, _dalamudUtilService, out var ident)) return;
        if (!_availabilityStore.CanRequest(ident)) return;

        var connectedPair = GetConnectedPairForIdent(ident);
        
        void Add(string name, Action<IMenuItemClickedArgs>? action)
        {
            args.AddMenuItem(new MenuItem
            {
                Name = name,
                PrefixChar = 'S',
                PrefixColor = 526,
                OnClicked = action
            });
        }

        if (connectedPair is { IsVisible: true, IsPaused: false } && connectedPair.HasAnyConnection())
        {
            if (connectedPair.UserPair == null)
                Add("Send Snowcloak Pair Request", _ => RunContextMenuAction(() => SendPairRequestAsync(ident), nameof(SendPairRequestAsync)));
            return;
        }

        Add("Send Snowcloak Pair Request", _ => RunContextMenuAction(() => SendPairRequestAsync(ident), nameof(SendPairRequestAsync)));
        Add("View Snowcloak Profile", _ => RunContextMenuAction(() => RequestProfileAsync(ident), nameof(RequestProfileAsync)));
    }

    private void RunContextMenuAction(Func<Task> action, string operationName)
    {
        _ = _backgroundTasks.Run(action, operationName);
    }

    private Pair? GetConnectedPairForIdent(string ident)
    {
        if (string.IsNullOrWhiteSpace(ident))
            return null;

        return _pairManager.GetOnlineUserPairs()
            .FirstOrDefault(pair => pair.HasAnyConnection()
                && (string.Equals(pair.Ident, ident, StringComparison.Ordinal)
                    || string.Equals(pair.GetPlayerNameHash(), ident, StringComparison.Ordinal)));
    }

    public Task RequestProfileAsync(string ident)
    {
        try
        {
            var connectedPair = GetConnectedPairForIdent(ident);
            if (connectedPair != null)
            {
                Mediator.Publish(new ProfileOpenStandaloneMessage(connectedPair.UserData, connectedPair, FallbackName: connectedPair.PlayerName));
                return Task.CompletedTask;
            }

            var nearbyPlayer = _dalamudUtilService.FindPlayerByNameHash(ident);
            var fallbackName = string.IsNullOrWhiteSpace(nearbyPlayer.Name) ? null : nearbyPlayer.Name;
            Mediator.Publish(new ProfileOpenStandaloneMessage(
                new UserData(string.Empty), RequestedVisibility: ProfileVisibility.Public, Ident: ident, FallbackName: fallbackName));
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to request profile for ident {Ident}", ident);
            Mediator.Publish(new NotificationMessage("Profile request failed", "Could not retrieve that profile right now.", NotificationType.Warning, TimeSpan.FromSeconds(5)));
            return Task.CompletedTask;
        }
    }

    private async Task<bool> SyncAdvertisingAsync()
    {
        var api = _apiController.Value;
        var uid = api.UID;
        if (!api.IsConnected || string.IsNullOrEmpty(uid)) return false;

        var config = _configService.Current;
        if (!string.Equals(_connectedUid, uid, StringComparison.Ordinal))
        {
            var optedIn = await api.UserGetPairingOptIn().ConfigureAwait(false);
            if (!api.IsConnected || !string.Equals(api.UID, uid, StringComparison.Ordinal)) return false;
            _connectedUid = uid;
            _refreshInboxAt = 0;
            VisibilityPending = false;
            var requested = config.FrostbrandPendingChanges.GetValueOrDefault(uid, optedIn);
            var enabled = requested && config.FrostbrandConsent.Contains(uid) && !config.PairRequestFriendsOnly;
            if (config.PairingSystemEnabled != enabled)
                _configService.Update(c => c.PairingSystemEnabled = enabled);
            _advertised = optedIn;
            _advertisedProfile = null;
            _availabilityStore.RefreshState();
        }

        if (Environment.TickCount64 >= _refreshInboxAt)
        {
            if (_refreshInboxAt == 0 || _inbox.Sent.Length != 0 || _availabilityStore.State.PendingRequestCount != 0)
                RefreshInbox();
            _refreshInboxAt = Environment.TickCount64 + 30_000;
        }
        if (config.FrostbrandIntentUntil <= DateTimeOffset.UtcNow)
            _configService.Update(c => { c.FrostbrandIntent = FrostbrandIntent.None; c.FrostbrandIntentUntil = null; });
        var advertise = config.PairingSystemEnabled;
        FrostbrandProfile? profile = null;
        if (advertise)
        {
            profile = await Service.RunOnFrameworkAsync(CaptureProfile).ConfigureAwait(false);
            if (profile == null || !api.IsConnected || !string.Equals(api.UID, uid, StringComparison.Ordinal) || !config.PairingSystemEnabled)
                return false;
        }
        if (!VisibilityPending && _advertised == advertise && (!advertise || (Environment.TickCount64 < _renewAt && SameProfile(profile!, _advertisedProfile)))
            && !config.FrostbrandPendingChanges.ContainsKey(uid))
            return false;

        VisibilityPending = true;
        await api.UserSetPairingOptIn(new PairingOptInDto(advertise) { Profile = profile }).ConfigureAwait(false);
        if (!api.IsConnected || !string.Equals(api.UID, uid, StringComparison.Ordinal) || !string.Equals(_connectedUid, uid, StringComparison.Ordinal)) return false;
        _advertised = advertise;
        _advertisedProfile = profile;
        _renewAt = Environment.TickCount64 + 600_000;
        if (config.PairingSystemEnabled != advertise) return true;
        if (config.FrostbrandPendingChanges.ContainsKey(uid))
            _configService.Update(c => c.FrostbrandPendingChanges.Remove(uid));
        VisibilityPending = false;
        if (!advertise || profile?.SnoozedUntil != null) ClearAvailability();
        _availabilityStore.RefreshState();
        return true;
    }

    private static bool SameProfile(FrostbrandProfile profile, FrostbrandProfile? previous)
        => previous != null && profile.Appearance == previous.Appearance && profile.HomeWorld == previous.HomeWorld
            && profile.Level == previous.Level && profile.MinimumLevel == previous.MinimumLevel && profile.Intent == previous.Intent
            && profile.Visibility == previous.Visibility && profile.Requests == previous.Requests
            && profile.IntentUntil == previous.IntentUntil && profile.SnoozedUntil == previous.SnoozedUntil
            && profile.RosterDigest == previous.RosterDigest && profile.AllowIntroductions == previous.AllowIntroductions
            && profile.AllowAdultProfiles == previous.AllowAdultProfiles
            && profile.ExcludedWorlds.SequenceEqual(previous.ExcludedWorlds)
            && profile.ExcludedAppearances.SequenceEqual(previous.ExcludedAppearances);

    private FrostbrandProfile? CaptureProfile()
    {
        var player = Service.PlayerState;
        if (!player.IsLoaded || player.HomeWorld.RowId == 0 || player.Level <= 0
            || player.Race.RowId == 0 || player.Tribe.RowId == 0 || player.Sex is not (Sex.Male or Sex.Female))
            return null;
        var filters = _filterConfigService.Current;
        var config = _configService.Current;
        var snoozed = SnoozedUntil;
        return new FrostbrandProfile
        {
            HomeWorld = checked((ushort)player.HomeWorld.RowId),
            Level = player.Level,
            Appearance = new((byte)player.Race.RowId, (byte)player.Tribe.RowId, player.Sex == Sex.Female ? (byte)1 : (byte)0),
            MinimumLevel = _configService.Current.PairRequestMinimumLevel,
            ExcludedWorlds = [.. filters.PairRequestRejectedHomeworlds],
            ExcludedAppearances = filters.AutoRejectCombos.Select(combo => new FrostbrandAppearance(combo.Race, combo.Clan, combo.Gender)).ToArray(),
            Intent = config.FrostbrandIntent,
            Visibility = config.FrostbrandVisibility,
            Requests = config.FrostbrandRequests,
            AllowIntroductions = config.FrostbrandAllowIntroductions,
            AllowAdultProfiles = config.ProfilesAllowNsfw,
            IntentUntil = config.FrostbrandIntentUntil,
            SnoozedUntil = snoozed,
            RosterDigest = snoozed == null ? Temporary.CaptureFrostbrandRosterDigest() : null,
        };
    }

    internal void Snooze(DateTimeOffset? until)
    {
        if (_connectedUid is not { } uid) return;
        _snoozeUntilLogout = until == DateTimeOffset.MaxValue ? uid : null;
        _configService.Update(c =>
        {
            if (until.HasValue && until != DateTimeOffset.MaxValue) c.FrostbrandSnoozes[uid] = until.Value;
            else c.FrostbrandSnoozes.Remove(uid);
        });
        if (until.HasValue) ClearAvailability();
        VisibilityPending = true;
        _ = _backgroundTasks.Run(() => RefreshNearbyAvailabilityAsync(true), nameof(Snooze));
    }

    internal void RefreshInbox() => _ = _backgroundTasks.Run(RefreshInboxAsync, nameof(RefreshInboxAsync));

    private async Task RefreshInboxAsync()
    {
        var uid = _connectedUid;
        if (uid == null) return;
        await _inboxGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (uid != _connectedUid) return;
            var prior = _requestInbox.GetPendingRequests();
            var snapshot = await _apiController.Value.UserGetFrostbrandInbox().ConfigureAwait(false);
            if (uid != _connectedUid) return;
            foreach (var request in prior)
                if (!snapshot.Incoming.Contains(request.RequestId)) _requestInbox.Remove(request.RequestId);
            _inbox = snapshot;
        }
        finally { _inboxGate.Release(); }
    }

    internal async Task WithdrawAsync(Guid requestId)
    {
        await _apiController.Value.UserWithdrawPairRequest(requestId).ConfigureAwait(false);
        await RefreshInboxAsync().ConfigureAwait(false);
    }

    public void SetPairingSystemEnabled(bool enabled)
    {
        var uid = _apiController.Value.UID;
        if (!_apiController.Value.IsConnected || string.IsNullOrEmpty(uid)) return;
        VisibilityPending = true;
        _configService.Update(c =>
        {
            if (enabled)
            {
                c.FrostbrandConsent.Add(uid);
                c.PairRequestFriendsOnly = false;
            }
            c.PairingSystemEnabled = enabled;
            c.FrostbrandPendingChanges[uid] = enabled;
        });
        if (!enabled) ClearAvailability();
        _availabilityStore.RefreshState();
        Mediator.Publish(new PairingAvailabilityChangedMessage());
        _ = _backgroundTasks.Run(() => RefreshNearbyAvailabilityAsync(force: true), nameof(SetPairingSystemEnabled));
    }

    public void UpdateAvailability(IEnumerable<PairingAvailabilityDto> available,
        IReadOnlyCollection<string>? authoritativeScope = null, bool publishImmediately = true)
        => _availabilityStore.UpdateFromProfiles(available, authoritativeScope,
            _nearbyPresenceScanner.GetLastNearbySnapshot(), _pairManager.DirectPairs, publishImmediately);

    public void ApplyAvailabilityDelta(IEnumerable<string> availableIdents,
        IReadOnlyCollection<string>? unavailableIdents = null, bool publishImmediately = true)
        => _availabilityStore.ApplyDelta(availableIdents, unavailableIdents, publishImmediately);

    public void ApplyAvailabilityDelta(IEnumerable<PairingAvailabilityDto> availableProfiles,
        IReadOnlyCollection<string>? unavailableIdents = null, bool publishImmediately = true)
        => _availabilityStore.ApplyProfileDelta(availableProfiles, unavailableIdents, publishImmediately);

    private void ClearAvailability()
        => _availabilityStore.Clear();

    public Task RefreshNearbyAvailabilityAsync(bool force = false)
        => _nearbyPresenceScanner.RefreshAsync(force);

    
    public async Task SendPairRequestAsync(string ident, RpIntroSnapshotDto? intro = null,
        PairingRequestSource source = PairingRequestSource.Standard)
    {
        if (!_configService.Current.PairingSystemEnabled)
        {
            if (source == PairingRequestSource.RoleplayDirectory)
                throw new InvalidOperationException("Enable Frostbrand before using the directory.");
            _logger.LogDebug("Pair request send ignored: pairing system disabled");
            return;
        }

        try
        {
            await _apiController.Value.UserSendPairRequest(new PairingRequestTargetDto(ident)
            {
                Intro = intro,
                Source = source,
            }).ConfigureAwait(false);
            RefreshInbox();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send pair request to {Ident}", ident);
            throw;
        }
    }

    public Task RespondAsync(PairingRequestDto request, bool accepted, string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _requestInbox.RespondAsync(request, accepted, reason);
    }

    public Task RespondAsync(Guid requestId, bool accepted, string? reason = null,
        Snowcloak.API.Dto.TemporaryAppearance.TemporaryPairDuration? duration = null)
        => _requestInbox.RespondAsync(requestId, accepted, reason, duration);

    public async Task BlockRequesterAsync(Guid requestId, string uid)
    {
        var request = _requestInbox.GetPendingRequests().FirstOrDefault(item => item.RequestId == requestId);
        await _safetyStore.Value.BlockAsync(uid, request?.RequesterIdent).ConfigureAwait(false);
        _requestInbox.Remove(requestId);
    }

    public async Task BlockUserAsync(string ident, UserData? knownUser = null)
    {
        var uid = knownUser?.UID;
        if (string.IsNullOrWhiteSpace(uid))
        {
            var profile = await _snowProfileManager.GetSnowProfileAsync(
                ident, ProfileVisibility.Public, forceRefresh: true).ConfigureAwait(false);
            uid = profile.User?.UID;
        }

        if (string.IsNullOrWhiteSpace(uid))
            throw new InvalidOperationException("Could not resolve this character's Snowcloak UID.");

        await _safetyStore.Value.BlockAsync(uid, ident).ConfigureAwait(false);
    }

    public void ReceiveRequest(PairingRequestDto dto)
        => _requestInbox.Receive(dto);

    public RequesterDisplay GetRequesterDisplay(PairingRequestDto dto, bool setNoteFromNearby = false)
    {
        ArgumentNullException.ThrowIfNull(dto);
        return TryResolveRequester(dto, setNoteFromNearby);
    }

    private PendingPairRequestRow BuildPendingRequestRow(PairingRequestDto dto)
    {
        var requesterData = dto.Requester ?? new UserData(string.Empty);
        var requester = GetRequesterDisplay(dto);
        string? worldName = null;
        var hasWorld = requester.WorldId.HasValue
                       && _dalamudUtilService.WorldData.TryGetValue(requester.WorldId.Value, out worldName);
        var hasIdentName = !string.IsNullOrWhiteSpace(requester.Name)
                           && !string.Equals(requester.Name, requesterData.UID, StringComparison.Ordinal);
        var requesterName = hasIdentName ? requester.Name : null;

        if (hasIdentName && hasWorld && !string.IsNullOrWhiteSpace(worldName))
        {
            requesterName += $" @ {worldName}";
        }

        var requesterUid = !string.IsNullOrWhiteSpace(requesterData.UID)
            ? requesterData.UID
            : dto.RequesterIdent;

        var note = !string.IsNullOrWhiteSpace(requesterUid)
            ? _notesStore.GetNoteForUid(requesterUid!)
            : null;

        var aliasOrUid = !string.IsNullOrWhiteSpace(requesterData.AliasOrUID)
            ? requesterData.AliasOrUID
            : !string.IsNullOrWhiteSpace(requesterUid)
                ? requesterUid
                : dto.RequestId.ToString();

        var displayName = !string.IsNullOrWhiteSpace(note)
            ? note!
            : requesterName ?? aliasOrUid;

        var showAlias = string.IsNullOrWhiteSpace(note)
                        && requesterName != null
                        && !string.Equals(aliasOrUid, displayName, StringComparison.Ordinal);

        var characterSnapshot = GetRequesterCharacterSnapshot(dto);
        var metadata = BuildMetadataText(characterSnapshot);
        if (dto.Source == PairingRequestSource.RoleplayDirectory)
            metadata = string.Join(Environment.NewLine, new[] { "RP directory", metadata }.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (_configService.Current.FrostbrandAllowIntroductions && dto.Intro != null && (_allowAdult || dto.Intro.ContentRating is { } rating && rating != ProfileContentRating.Adult))
            metadata = string.Join(Environment.NewLine, new[] { metadata, dto.Intro.Title, dto.Intro.Description }.Where(value => !string.IsNullOrWhiteSpace(value)));
        return new PendingPairRequestRow(dto.RequestId, dto.RequesterIdent, dto.RequestedAt, displayName, requesterUid, aliasOrUid, showAlias,
            characterSnapshot, metadata);
    }

    private static bool IsMalformed(PairingRequestDto dto)
    {
        var uid = dto.Requester?.UID;
        return string.IsNullOrWhiteSpace(dto.RequesterIdent) && string.IsNullOrWhiteSpace(uid);
    }

    private string BuildMetadataText(PairRequesterCharacterSnapshot? snapshot)
    {
        if (snapshot is not { } value)
            return string.Empty;

        var segments = new List<string>();
        if (value.Level > 0)
            segments.Add($"Lv. {value.Level}");

        var gender = GetGenderName(value.Sex);
        var race = GetRaceName(value.RaceId);
        var appearance = string.Join(" ", new[] { gender, race }.Where(part => !string.IsNullOrWhiteSpace(part)));
        if (!string.IsNullOrWhiteSpace(appearance))
            segments.Add(appearance);

        if (value.HomeWorldId.HasValue && _dalamudUtilService.WorldData.TryGetValue(value.HomeWorldId.Value, out var world))
            segments.Add(world);

        return string.Join("  |  ", segments);
    }

    private static string GetGenderName(Sex sex)
    {
        return sex switch
        {
            Sex.Male => "Male",
            Sex.Female => "Female",
            _ => string.Empty,
        };
    }

    private static string GetRaceName(uint raceId)
    {
        return raceId switch
        {
            1 => "Hyur",
            2 => "Elezen",
            3 => "Lalafell",
            4 => "Miqo'te",
            5 => "Roegadyn",
            6 => "Au Ra",
            7 => "Hrothgar",
            8 => "Viera",
            _ => string.Empty,
        };
    }
    
    public string GetRequesterDisplayName(PairingRequestDto dto, bool setNoteFromNearby = false)
    {
        return GetRequesterDisplay(dto, setNoteFromNearby).NameOrUid;
    }

    private RequesterDisplay TryResolveRequester(PairingRequestDto dto, bool setNoteFromNearby)
    {
        var pc = _dalamudUtilService.FindPlayerByNameHash(dto.RequesterIdent);
        if (pc.EntityId != 0 && pc.Address != IntPtr.Zero && !string.IsNullOrWhiteSpace(pc.Name))
        {
            CacheRequesterCharacterSnapshot(dto.RequesterIdent, pc.Name, pc.HomeWorldId, pc.ClassJobId, pc.Level, pc.Sex, pc.RaceId, pc.TribeId);
            var name = pc.Name;
            var world = (ushort?)pc.HomeWorldId;
            var requesterUid = string.IsNullOrWhiteSpace(dto.Requester.UID)
                ? dto.RequesterIdent
                : dto.Requester.UID;

            if (!string.IsNullOrWhiteSpace(requesterUid))
            {
                _notesStore.SetNameForUid(requesterUid!, name);
            }

            return new RequesterDisplay(name, world);
        }

        if (_requesterCharacterSnapshots.TryGetValue(dto.RequesterIdent, out var cached))
            return new RequesterDisplay(cached.Name, cached.HomeWorldId);

        var cachedUid = dto.Requester?.UID;
        if (!string.IsNullOrWhiteSpace(cachedUid))
        {
            var cachedName = _notesStore.GetNameForUid(cachedUid);
            if (!string.IsNullOrWhiteSpace(cachedName))
                return new RequesterDisplay(cachedName, null);
        }

        return new RequesterDisplay(null, null);
        
        
    }

    private bool TryCacheRequesterCharacterSnapshot(string ident, out PairRequesterCharacterSnapshot snapshot)
    {
        snapshot = default;
        if (string.IsNullOrWhiteSpace(ident))
            return false;

        var pc = _dalamudUtilService.FindPlayerByNameHash(ident);
        if (pc.EntityId == 0 || pc.Address == IntPtr.Zero)
            return _requesterCharacterSnapshots.TryGetValue(ident, out snapshot);

        CacheRequesterCharacterSnapshot(ident, pc.Name, pc.HomeWorldId, pc.ClassJobId, pc.Level, pc.Sex, pc.RaceId, pc.TribeId);
        return _requesterCharacterSnapshots.TryGetValue(ident, out snapshot);
    }

    private bool CacheRequesterSnapshotForInbox(string ident)
        => TryCacheRequesterCharacterSnapshot(ident, out _);

    private void OnConfigSave()
    {
        if (_allowAdult == _configService.Current.ProfilesAllowNsfw
            && _advertisedProfile?.AllowIntroductions == _configService.Current.FrostbrandAllowIntroductions) return;
        _allowAdult = _configService.Current.ProfilesAllowNsfw;
        RefreshPendingRequestRows();
    }

    private void ApplyAutoNote(PairingRequestDto request, string note)
    {
        if (string.IsNullOrWhiteSpace(note)) return;

        if (_notesStore.GetNoteForUid(request.Requester.UID) != null)
            return;

        _notesStore.SetNoteForUid(request.Requester.UID, note);
    }

    private void CancelBackgroundWork()
    {
        _backgroundTasks.StopAccepting();
        _nearbyPresenceScanner.Cancel();
        _availabilityStore.Cancel();
    }

    private void DisposeOwnedResources()
    {
        _inboxGate.Dispose();
        _nearbyPresenceScanner.Dispose();
        _availabilitySubscription.Dispose();
        _availabilityStore.Dispose();
    }
}

public readonly record struct RequesterDisplay(string? Name, ushort? WorldId)
{
    public string NameOrUid => Name ?? string.Empty;
}

public readonly record struct PairRequesterCharacterSnapshot(
    string Ident,
    string? Name,
    ushort? HomeWorldId,
    uint ClassJobId,
    short Level,
    Sex Sex,
    uint RaceId,
    uint TribeId,
    DateTimeOffset CapturedAt);
