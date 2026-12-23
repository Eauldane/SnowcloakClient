using System.Globalization;
using System.Numerics;
using Dalamud.Game.Player;
using ElezenTools.Data;
using ElezenTools.Services;
using ElezenTools.UI.Mvu;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Data.Enum;
using Snowcloak.API.Dto.User;
using Snowcloak.API.Dto.Roleplay;
using Snowcloak.Configuration;
using Snowcloak.Configuration.Configurations;
using ElezenTools.Core.Async;
using Snowcloak.Core.Pairing;
using Snowcloak.PlayerData.Pairs;
using Snowcloak.Services.Mediator;
using Snowcloak.Utils;
using ElezenPlayerCharacterData = ElezenTools.Data.Classes.PlayerCharacterData;

namespace Snowcloak.Services.Pairing;

internal delegate void CacheCharacterSnapshot(string ident, string? name, uint homeWorldId,
    uint classJobId, short level, Sex sex, uint raceId, uint tribeId);

internal sealed class PairingAvailabilityStore : Store<AvailabilityViewState>, IDisposable
{
    private static readonly Action<ILogger, Exception?> LogAvailabilityStateRefreshCancelled =
        LoggerMessage.Define(LogLevel.Trace, new EventId(2, nameof(LogAvailabilityStateRefreshCancelled)),
            "Availability state refresh cancelled");
    private static readonly Vector4 MutedGrey = new(0.7f, 0.7f, 0.7f, 1f);

    private readonly ILogger _logger;
    private readonly SnowcloakConfigService _configService;
    private readonly SnowProfileManager _profileManager;
    private readonly SnowMediator _mediator;
    private readonly BackgroundTaskTracker _backgroundTasks;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly CacheCharacterSnapshot _cacheSnapshot;
    private readonly Dictionary<string, PairingAvailabilityDto> _offers = new(StringComparer.Ordinal);
    private readonly PairingAvailabilitySet _availability = new();
    private readonly Lock _availabilityLock = new();
    private readonly Dictionary<string, RpAvailabilityCardDto> _rpCards = new(StringComparer.Ordinal);
    private readonly Lock _pendingLock = new();
    private readonly SingleFlightCts _stateRefresh = new();
    private List<PendingPairRequestRow> _pendingRequests = [];
    private string _localPlayerIdent = string.Empty;
    private bool _availabilityChannelActive;
    private bool _locked;
    private bool _allowNsfw;
    private sealed record CandidateSnapshot(IReadOnlyList<AvailabilityRow> Rows);
    private CandidateSnapshot? _lockedCandidates;
    private int _disposed;

    public PairingAvailabilityStore(ILogger logger, SnowcloakConfigService configService,
        SnowProfileManager profileManager, SnowMediator mediator, BackgroundTaskTracker backgroundTasks,
        DalamudUtilService dalamudUtil, CacheCharacterSnapshot cacheSnapshot)
        : base(AvailabilityViewState.Empty)
    {
        _logger = logger;
        _configService = configService;
        _profileManager = profileManager;
        _mediator = mediator;
        _backgroundTasks = backgroundTasks;
        _dalamudUtil = dalamudUtil;
        _cacheSnapshot = cacheSnapshot;
        _allowNsfw = configService.Current.ProfilesAllowNsfw;
        _configService.ConfigChanged += OnConfigChanged;
    }

    public IReadOnlyCollection<string> AvailableIdents
    {
        get
        {
            lock (_availabilityLock)
            {
                return _availability.ToSnapshot();
            }
        }
    }

    public void SetLocalPlayerIdent(string ident)
    {
        var normalized = string.IsNullOrWhiteSpace(ident) ? string.Empty : ident;
        if (string.Equals(_localPlayerIdent, normalized, StringComparison.Ordinal))
            return;

        _localPlayerIdent = normalized;
        RequestStateRefresh();
    }

    public PairingAvailabilityDto? RequestOffer(string ident)
    {
        lock (_availabilityLock)
            return _availability.Contains(ident) && _offers.GetValueOrDefault(ident) is { CanRequest: true } offer ? offer : null;
    }

    public bool CanRequest(string ident) => RequestOffer(ident) != null;

    public bool Contains(string ident)
    {
        lock (_availabilityLock)
        {
            return _availability.Contains(ident);
        }
    }

    public bool TryGetRpCard(string ident, out RpAvailabilityCardDto? card)
    {
        lock (_availabilityLock)
            return _rpCards.TryGetValue(ident, out card);
    }

    public void UpdateFromProfiles(IEnumerable<PairingAvailabilityDto> available,
        IReadOnlyCollection<string>? authoritativeScope, IReadOnlyCollection<string> nearbySnapshot,
        IEnumerable<Pair> directPairs, bool publishImmediately)
    {
        var entries = available?.ToList() ?? [];
        _profileManager.UpdateSummaries(entries);
        lock (_availabilityLock)
        {
            foreach (var entry in entries)
            {
                _offers[entry.Ident] = entry;
                if (entry.RpCard == null) _rpCards.Remove(entry.Ident); else _rpCards[entry.Ident] = entry.RpCard;
            }
        }
        var incoming = entries.Select(dto => dto.Ident)
            .Where(ident => !string.IsNullOrWhiteSpace(ident))
            .ToHashSet(StringComparer.Ordinal);

        if (!string.IsNullOrEmpty(_localPlayerIdent))
            incoming.Remove(_localPlayerIdent);

        incoming.ExceptWith(directPairs
            .Where(pair => !string.IsNullOrEmpty(pair.GetPlayerNameHash()))
            .Select(pair => pair.Ident)
            .Where(ident => !string.IsNullOrEmpty(ident)));

        if (nearbySnapshot.Count > 0)
            incoming.IntersectWith(nearbySnapshot);

        var unavailable = authoritativeScope != null
            ? authoritativeScope.Where(ident => !incoming.Contains(ident))
                .ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        ApplyDelta(incoming, unavailable, publishImmediately);
        if (entries.Count > 0)
            RequestStateRefresh(publishImmediately);
    }

    public void ApplyProfileDelta(IEnumerable<PairingAvailabilityDto> availableProfiles,
        IReadOnlyCollection<string>? unavailableIdents, bool publishImmediately)
    {
        var profiles = availableProfiles?.ToList() ?? [];
        _profileManager.UpdateSummaries(profiles);
        lock (_availabilityLock)
        {
            foreach (var profile in profiles)
            {
                _offers[profile.Ident] = profile;
                if (profile.RpCard == null) _rpCards.Remove(profile.Ident); else _rpCards[profile.Ident] = profile.RpCard;
            }
        }
        ApplyDelta(profiles.Select(profile => profile.Ident), unavailableIdents, publishImmediately);
        if (profiles.Count > 0)
            RequestStateRefresh(publishImmediately);
    }

    public void ApplyDelta(IEnumerable<string>? availableIdents,
        IEnumerable<string>? unavailableIdents = null, bool publishImmediately = true)
    {
        if (!_configService.Current.PairingSystemEnabled)
        {
            Clear(publishImmediately);
            return;
        }

        var removals = unavailableIdents?
            .Where(ident => !string.IsNullOrWhiteSpace(ident))
            .ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);

        foreach (var ident in removals)
        {
            _profileManager.ClearSummary(ident);
        }

        bool changed;
        lock (_availabilityLock)
        {
            foreach (var ident in removals)
            {
                _rpCards.Remove(ident);
                _offers.Remove(ident);
            }
            changed = _availability.ApplyDelta(availableIdents, removals, _localPlayerIdent);
        }

        if (!changed)
            return;

        RequestStateRefresh(publishImmediately);
    }

    public void Clear(bool publishImmediately = true)
    {
        bool changed;
        lock (_availabilityLock)
        {
            changed = _availability.Clear();
            changed |= _rpCards.Count > 0;
            _rpCards.Clear();
            _offers.Clear();
        }

        if (changed)
            RequestStateRefresh(publishImmediately);
    }

    public Task RefreshProfileSummaryAsync(string ident)
    {
        if (string.IsNullOrWhiteSpace(ident))
            return Task.CompletedTask;

        if (!Contains(ident))
            return Task.CompletedTask;

        return _backgroundTasks.Run(async () =>
        {
            await _profileManager.RefreshSummaryAsync(ident).ConfigureAwait(false);
            RequestStateRefresh(publishImmediately: true);
        }, nameof(RefreshProfileSummaryAsync));
    }

    public void SetLocked(bool locked)
    {
        if (_locked == locked)
            return;

        _locked = locked;
        if (!locked)
            _lockedCandidates = null;

        RequestStateRefresh(captureLock: locked);
    }

    public void RecaptureLockIfLocked()
    {
        if (!_locked)
            return;

        RequestStateRefresh(captureLock: true);
    }

    public void SetSearchQuery(string? query) => UpdateFilterConfig(c => c.FrostbrandProfileSearch = query ?? string.Empty);

    public void SetTagQuery(string? query) => UpdateFilterConfig(c => c.FrostbrandRequiredTag = query ?? string.Empty);

    public void SetOnlyWithProfiles(bool value) => UpdateFilterConfig(c => c.FrostbrandOnlyWithProfiles = value);

    public void SetUseProfileCards(bool value) => UpdateFilterConfig(c => c.FrostbrandUseProfileCards = value);

    public void SetPendingRequests(IReadOnlyList<PendingPairRequestRow> pendingRequests)
    {
        ArgumentNullException.ThrowIfNull(pendingRequests);

        lock (_pendingLock)
        {
            if (_pendingRequests.SequenceEqual(pendingRequests))
                return;

            _pendingRequests = [.. pendingRequests];
        }

        RequestStateRefresh(publishImmediately: true);
    }

    public void SetAvailabilityChannelActive(bool active)
    {
        lock (_pendingLock)
        {
            if (_availabilityChannelActive == active)
                return;

            _availabilityChannelActive = active;
        }

        RequestStateRefresh();
    }

    private void UpdateFilterConfig(Action<SnowcloakConfig> mutate)
    {
        _configService.Update(mutate);
        RequestStateRefresh();
    }

    public void RefreshState() => RequestStateRefresh();

    private void RequestStateRefresh(bool publishImmediately = false, bool captureLock = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var scope = _stateRefresh.Begin();
        _ = _backgroundTasks.Run(async () =>
        {
            using (scope)
            {
                try
                {
                    var state = await BuildStateAsync(captureLock, scope.Token).ConfigureAwait(false);
                    if (scope.Token.IsCancellationRequested)
                        return;

                    SetState(state);
                    if (publishImmediately)
                        _mediator.Publish(new PairingAvailabilityChangedMessage());
                }
                catch (OperationCanceledException) when (scope.Token.IsCancellationRequested)
                {
                    LogAvailabilityStateRefreshCancelled(_logger, null);
                }
            }
        }, nameof(RequestStateRefresh));
    }

    private async Task<AvailabilityViewState> BuildStateAsync(bool captureLock, CancellationToken token)
    {
        var candidates = _locked && _lockedCandidates != null && !captureLock
            ? _lockedCandidates
            : await Service.RunOnFrameworkAsync(BuildCandidates).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (_locked && (captureLock || _lockedCandidates == null)) _lockedCandidates = candidates;
        return BuildViewState(_locked && _lockedCandidates != null ? _lockedCandidates : candidates);
    }

    private CandidateSnapshot BuildCandidates()
    {
        var snapshot = AvailableIdents;
        var rows = new List<AvailabilityRow>(snapshot.Count);
        foreach (var ident in snapshot)
        {
            var pc = _dalamudUtil.FindPlayerByNameHash(ident);
            if (pc.EntityId == 0 || pc.Address == IntPtr.Zero) continue;
            _cacheSnapshot(ident, pc.Name, pc.HomeWorldId, pc.ClassJobId, pc.Level, pc.Sex, pc.RaceId, pc.TribeId);
            var actor = Service.ObjectTable.SearchById(pc.GameObjectId);
            if (actor == null || actor.Address != pc.Address) continue;
            var distance = Service.ObjectTable.LocalPlayer is { } local
                ? Vector3.Distance(local.Position, actor.Position) : float.PositiveInfinity;
            rows.Add(BuildRow(ident, pc) with { Distance = distance });
        }
        rows.Sort(static (left, right) => string.CompareOrdinal(left.CharacterName, right.CharacterName));
        return new CandidateSnapshot(rows);
    }

    private AvailabilityViewState BuildViewState(CandidateSnapshot candidates)
    {
        var pending = GetPendingSnapshot();
        var config = _configService.Current;
        var viewerTags = GetViewerProfileTags();
        var rows = new List<AvailabilityRow>(candidates.Rows.Count);
        foreach (var candidate in candidates.Rows)
        {
            PairingAvailabilityDto? offer;
            lock (_availabilityLock)
            {
                if (!_availability.Contains(candidate.Ident)) continue;
                offer = _offers.GetValueOrDefault(candidate.Ident);
            }
            var profile = _profileManager.GetSummary(candidate.Ident);
            var card = GetVisibleRpCard(candidate.Ident);
            if (!config.ProfilesAllowNsfw && (profile?.ContentRating == ProfileContentRating.Adult
                || card?.Themes.Contains(RpTheme.Mature) == true)) continue;
            rows.Add(candidate with
            {
                Profile = profile,
                RpCard = card,
                DisplayName = string.IsNullOrWhiteSpace(profile?.CharacterName) ? candidate.CharacterName : profile.CharacterName,
                Status = string.IsNullOrWhiteSpace(profile?.RpStatus) ? "Open to pairing" : profile.RpStatus,
                Intent = offer?.IntentUntil <= DateTimeOffset.UtcNow ? FrostbrandIntent.None : offer?.Intent ?? FrostbrandIntent.None,
                CanRequest = offer?.CanRequest == true,
                AllowIntroductions = offer?.AllowIntroductions == true,
                VisibleTags = ProfileTagUtilities.GetVisibleTagsForViewer(profile?.Tags, viewerTags),
            });
        }
        var visible = AvailabilityFilter.Apply(rows, config.FrostbrandOnlyWithProfiles,
            config.FrostbrandProfileSearch, config.FrostbrandRequiredTag);
        return new AvailabilityViewState(visible, rows.Count, _locked,
            config.PairingSystemEnabled, pending.ChannelActive, config.FrostbrandUseProfileCards,
            config.FrostbrandOnlyWithProfiles, config.FrostbrandProfileSearch ?? string.Empty,
            config.FrostbrandRequiredTag ?? string.Empty, pending.Requests, config.FrostbrandIntent);
    }

    private (IReadOnlyList<PendingPairRequestRow> Requests, bool ChannelActive) GetPendingSnapshot()
    {
        lock (_pendingLock)
        {
            return ([.. _pendingRequests], _availabilityChannelActive);
        }
    }

    private AvailabilityRow BuildRow(string ident, ElezenPlayerCharacterData pc)
    {
        var characterName = string.IsNullOrWhiteSpace(pc.Name) ? "Unnamed character" : pc.Name;
        var homeWorldId = pc.HomeWorldId is > 0 and <= ushort.MaxValue ? (ushort?)pc.HomeWorldId : null;

        return new AvailabilityRow(
            Ident: ident,
            DisplayName: characterName,
            CharacterName: characterName,
            Status: "Open to pairing",
            GenderText: GenderText(pc.Sex),
            TribeName: ResolveTribeName(pc.TribeId),
            RaceName: RaceName(pc.TribeId),
            ClassName: ClassName(pc.ClassJobId),
            ClassColor: ElezenData.Jobs.GetById(pc.ClassJobId)?.ClassColour ?? MutedGrey,
            Level: pc.Level,
            LevelText: pc.Level > 0 ? pc.Level.ToString(CultureInfo.InvariantCulture) : "-",
            HomeWorldId: homeWorldId,
            HomeWorldName: ResolveWorldName(homeWorldId),
            Profile: null,
            VisibleTags: [],
            RpCard: null);
    }

    private RpAvailabilityCardDto? GetVisibleRpCard(string ident)
    {
        lock (_availabilityLock)
            return _rpCards.TryGetValue(ident, out var card) && !card.Paused && card.ExpiresAtUtc > DateTimeOffset.UtcNow
                ? card
                : null;
    }

    private IReadOnlyList<UserProfileTagDto> GetViewerProfileTags()
    {
        var ownProfile = _profileManager.GetOwnProfile(ProfileVisibility.Private);
        return ownProfile.Revision > 0 ? ownProfile.Tags : [];
    }

    private string ResolveWorldName(ushort? homeWorldId)
        => homeWorldId.HasValue && _dalamudUtil.WorldData.TryGetValue(homeWorldId.Value, out var world)
            ? world
            : "-";

    private string ResolveTribeName(uint tribeId)
        => tribeId is > 0 and <= byte.MaxValue && _dalamudUtil.TribeNames.TryGetValue((byte)tribeId, out var tribe)
            ? tribe
            : "-";

    private static string GenderText(Sex sex) => sex switch
    {
        Sex.Male => "Male",
        Sex.Female => "Female",
        _ => "-",
    };

    private static string RaceName(uint tribeId) => tribeId switch
    {
        1 or 2 => "Hyur",
        3 or 4 => "Elezen",
        5 or 6 => "Lalafell",
        7 or 8 => "Miqo'te",
        9 or 10 => "Roegadyn",
        11 or 12 => "Au Ra",
        13 or 14 => "Hrothgar",
        15 or 16 => "Viera",
        _ => "-",
    };

    private static string ClassName(uint classJobId) => classJobId switch
    {
        1 => "GLA", 2 => "PGL", 3 => "MRD", 4 => "LNC", 5 => "ARC", 6 => "CNJ", 7 => "THM",
        8 => "CRP", 9 => "BSM", 10 => "ARM", 11 => "GSM", 12 => "LTW", 13 => "WVR", 14 => "ALC",
        15 => "CUL", 16 => "MIN", 17 => "BTN", 18 => "FSH", 19 => "PLD", 20 => "MNK", 21 => "WAR",
        22 => "DRG", 23 => "BRD", 24 => "WHM", 25 => "BLM", 26 => "ACN", 27 => "SMN", 28 => "SCH",
        29 => "ROG", 30 => "NIN", 31 => "MCH", 32 => "DRK", 33 => "AST", 34 => "SAM", 35 => "RDM",
        36 => "BLU", 37 => "GNB", 38 => "DNC", 39 => "RPR", 40 => "SGE", 41 => "VPR", 42 => "PCT",
        43 => "BST",
        _ => "-",
    };

    public void Cancel() => _stateRefresh.Cancel();

    private void OnConfigChanged()
    {
        var allowNsfw = _configService.Current.ProfilesAllowNsfw;
        if (allowNsfw == _allowNsfw)
            return;
        _allowNsfw = allowNsfw;
        RequestStateRefresh(publishImmediately: true);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _configService.ConfigChanged -= OnConfigChanged;
        _stateRefresh.Dispose();
    }
}
