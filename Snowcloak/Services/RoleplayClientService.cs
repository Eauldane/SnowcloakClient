using Snowcloak.API.Events;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Data;
using Snowcloak.API.Data.Enum;
using Snowcloak.API.Dto.Group;
using Snowcloak.API.Dto.Roleplay;
using Snowcloak.API.Dto.User;
using Snowcloak.API.Dto.Venue;
using Snowcloak.Configuration;
using Snowcloak.PlayerData.Pairs;
using Snowcloak.Services.Chat;
using Snowcloak.Services.Mediator;
using Snowcloak.WebAPI;
using Snowcloak.Configuration.Models;

namespace Snowcloak.Services;

public sealed record RoleplayVenueEvent(VenueRegistryEntryDto Venue, VenueAdvertisementDto Advertisement);

public sealed class RoleplayClientService : DisposableMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly PairManager _pairManager;
    private readonly ChatRoomRegistry _rooms;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly SnowcloakConfigService _configService;
    private readonly Lock _sync = new();
    private int _generation;
    private int _peopleGeneration;
    private int _roomGeneration;
    private int _eventGeneration;
    private RpAvailabilityCardDto? _localAvailability;
    private RpAvailabilityCardDto? _ownAvailability;
    private RpCurrentHooksDto _currentHooks = new();
    private readonly List<RoomInviteReceivedDto> _pendingInvites = [];
    private readonly List<RpPingDto> _pendingPings = [];
    private RpProfileDirectoryQueryDto _lastPeopleQuery = new();
    private bool _allowNsfw;

    public RoleplayClientService(ILogger<RoleplayClientService> logger, SnowMediator mediator,
        ApiController apiController, PairManager pairManager, ChatRoomRegistry rooms,
        DalamudUtilService dalamudUtilService, SnowcloakConfigService configService) : base(logger, mediator)
    {
        _apiController = apiController;
        _pairManager = pairManager;
        _rooms = rooms;
        _dalamudUtilService = dalamudUtilService;
        _configService = configService;
        _allowNsfw = configService.Current.ProfilesAllowNsfw;
        _configService.ConfigChanged += OnConfigChanged;
        Mediator.Subscribe<ConnectedMessage>(this, message => _ = RefreshAsync());
        Mediator.Subscribe<DisconnectedMessage>(this, _ => Clear());
        Mediator.Subscribe<RpAvailabilityChangedMessage>(this, message => ApplyAvailability(message.Dto));
        Mediator.Subscribe<OpenRpSafetyChangedMessage>(this, message => ApplySafetyChange(message.State));
        Mediator.Subscribe<ClearCharacterProfileDataMessage>(this, message =>
            _ = RefreshCurrentHooksAfterProfileChangeAsync(message.Ident));
        Mediator.Subscribe<RpRoomUpdatedMessage>(this, message =>
        {
            _rooms.Upsert(message.Dto.Room);
            ApplyRoomUpdate(message.Dto.Room);
            Changed?.Invoke();
        });
        Mediator.Subscribe<RpRoomInviteReceivedMessage>(this, message =>
        {
            lock (_sync)
            {
                _pendingInvites.RemoveAll(invite => string.Equals(invite.Room.RoomId, message.Dto.Room.RoomId, StringComparison.Ordinal)
                    && string.Equals(invite.Inviter.UID, message.Dto.Inviter.UID, StringComparison.Ordinal));
                _pendingInvites.Add(message.Dto);
            }
            Changed?.Invoke();
        });
        Mediator.Subscribe<RpPingReceivedMessage>(this, message =>
        {
            lock (_sync)
            {
                _pendingPings.RemoveAll(ping => ping.IssuedAtUtc == message.Dto.IssuedAtUtc
                    && string.Equals(ping.FromUid, message.Dto.FromUid, StringComparison.Ordinal)
                    && string.Equals(ping.RefId, message.Dto.RefId, StringComparison.Ordinal));
                _pendingPings.Insert(0, message.Dto);
                if (_pendingPings.Count > 50) _pendingPings.RemoveRange(50, _pendingPings.Count - 50);
            }
            Mediator.Publish(new NotificationMessage(message.Dto.Subject ?? "Roleplay ping",
                $"{message.Dto.Message} (from {message.Dto.FromUid})",
                NotificationType.Info, TimeSpan.FromSeconds(8),
                string.Equals(message.Dto.RefKind, "scene-plan", StringComparison.Ordinal)
                    ? () => Mediator.Publish(new OpenRoleplayPlansMessage(message.Dto.RefId))
                    : null));
            if (string.Equals(message.Dto.RefKind, "scene-plan", StringComparison.Ordinal))
                _ = RefreshPlansAsync();
            Changed?.Invoke();
        });
    }

    public event Action? Changed;
    public bool IsBusy { get; private set; }
    public string Status { get; private set; } = string.Empty;
    public RpProfileDirectoryConsentDto Consent { get; private set; } = new();
    public RpAvailabilityCardDto? OwnAvailability => _ownAvailability?.ExpiresAtUtc > DateTimeOffset.UtcNow ? _ownAvailability : null;
    public RpCurrentHooksDto CurrentHooks
    {
        get
        {
            lock (_sync)
            {
                var now = DateTimeOffset.UtcNow;
                return _currentHooks with { Hooks = _currentHooks.Hooks.Where(hook => hook.ExpiresAtUtc > now).ToList() };
            }
        }
    }
    public RpProfileDirectoryListResponseDto People { get; private set; } = new();
    public RoomDirectoryListResponseDto Rooms { get; private set; } = new();
    public RpEventDirectoryListResponseDto PublicEvents { get; private set; } = new();
    public IReadOnlyList<RpEventDirectoryEntryDto> JoinedEvents { get; private set; } = [];
    public IReadOnlyList<RoleplayVenueEvent> VisibleVenueEvents { get; private set; } = [];
    public IReadOnlyDictionary<string, RpAvailabilityCardDto> VisibleCards { get; private set; } = new Dictionary<string, RpAvailabilityCardDto>(StringComparer.Ordinal);
    public IReadOnlyList<RoomInviteReceivedDto> PendingInvites
    {
        get
        {
            lock (_sync)
                return [.. _pendingInvites.Where(invite => AllowsAdult(invite.Room.Discovery?.ContentRating))];
        }
    }
    public IReadOnlyList<RoomScenePlanDto> ScenePlans { get; private set; } = [];
    public IReadOnlyList<RpPingDto> PendingPings
    {
        get { lock (_sync) return [.. _pendingPings]; }
    }

    internal async Task<RoleplayReminderSnapshot> FetchRemindersAsync(bool events, bool availability, bool hooks)
    {
        if (!_apiController.IsConnected) return new([], null, new());
        var publicTask = events ? _apiController.RpEventDirectoryList(new RpEventDirectoryQueryDto { StartsAfterUtc = DateTime.UtcNow })
            : Task.FromResult(new RpEventDirectoryListResponseDto());
        var joinedTask = events ? LoadJoinedEventsAsync() : Task.FromResult(new List<RpEventDirectoryEntryDto>());
        var availabilityTask = availability ? _apiController.RpAvailabilityGetOwn() : Task.FromResult<RpAvailabilityCardDto?>(null);
        var hooksTask = hooks ? _apiController.RpCurrentHooksGetOwn() : Task.FromResult(new RpCurrentHooksDto());
        await Task.WhenAll(publicTask, joinedTask, availabilityTask, hooksTask).ConfigureAwait(false);
        return new(FilterEvents(await publicTask.ConfigureAwait(false)).Entries
            .Concat((await joinedTask.ConfigureAwait(false)).Where(entry => AllowsAdult(entry.Event.ContentRating))).ToList(),
            await availabilityTask.ConfigureAwait(false), await hooksTask.ConfigureAwait(false));
    }

    public async Task RefreshAsync()
    {
        if (!_apiController.IsConnected)
        {
            Clear();
            Status = "The server is not currently connected.";
            Changed?.Invoke();
            return;
        }

        var generation = Interlocked.Increment(ref _generation);
        var peopleGeneration = Interlocked.Increment(ref _peopleGeneration);
        var roomGeneration = Interlocked.Increment(ref _roomGeneration);
        var eventGeneration = Interlocked.Increment(ref _eventGeneration);
        IsBusy = true;
        Status = string.Empty;
        Changed?.Invoke();
        var failures = new List<string>();
        async Task RefreshSectionAsync<T>(string section, Func<Task<T>> load, Action<T> apply)
        {
            try
            {
                var result = await load().ConfigureAwait(false);
                lock (_sync)
                {
                    if (generation == Volatile.Read(ref _generation))
                        apply(result);
                }
            }
            catch (Exception ex)
            {
                lock (_sync)
                {
                    if (generation == Volatile.Read(ref _generation))
                        failures.Add(section + ": " + ex.Message);
                }
            }
        }
        try
        {
            await Task.WhenAll(
                RefreshSectionAsync("Directory consent", _apiController.RpProfileDirectoryGetConsent, consent => Consent = consent),
                RefreshSectionAsync("Availability", _apiController.RpAvailabilityGetOwn, availability =>
                {
                    if (_localAvailability?.ExpiresAtUtc > DateTimeOffset.UtcNow)
                        _ownAvailability = _localAvailability;
                    else
                    {
                        _localAvailability = null;
                        _ownAvailability = availability;
                    }
                }),
                RefreshSectionAsync("Current hooks", _apiController.RpCurrentHooksGetOwn, hooks => _currentHooks = hooks),
                RefreshSectionAsync("People", () => _apiController.RpProfileDirectoryList(_lastPeopleQuery), people =>
                {
                    if (peopleGeneration != Volatile.Read(ref _peopleGeneration))
                        return;
                    People = FilterPeople(people);
                    VisibleCards = People.Entries
                        .Where(entry => entry.Availability != null && !string.IsNullOrWhiteSpace(entry.Profile.Ident))
                        .ToDictionary(entry => entry.Profile.Ident, entry => entry.Availability!, StringComparer.Ordinal);
                }),
                RefreshSectionAsync("Rooms", () => _apiController.RpRoomDirectoryList(new RoomDirectoryQueryDto()), rooms =>
                {
                    if (roomGeneration == Volatile.Read(ref _roomGeneration))
                        Rooms = FilterRooms(rooms);
                }),
                RefreshSectionAsync("Public events", () => _apiController.RpEventDirectoryList(new RpEventDirectoryQueryDto
                {
                    StartsAfterUtc = DateTime.UtcNow,
                }), events =>
                {
                    if (eventGeneration == Volatile.Read(ref _eventGeneration))
                        PublicEvents = FilterEvents(events);
                }),
                RefreshSectionAsync("Joined events", LoadJoinedEventsAsync,
                    events => JoinedEvents = events.Where(entry => AllowsAdult(entry.Event.ContentRating)).ToList()),
                RefreshSectionAsync("Venue events", () => _apiController.VenueRegistryList(new VenueRegistryListRequestDto(0, 50)
                {
                    IncludeAds = true,
                    IncludeUnlisted = false,
                }), venues => VisibleVenueEvents = venues.Registries
                    .SelectMany(venue => venue.Advertisements
                        .Where(ad => ad.IsActive && ad.StartsAt.HasValue && ad.EndsAt.GetValueOrDefault(ad.StartsAt.Value.AddHours(3)) >= DateTime.UtcNow)
                        .Select(ad => new RoleplayVenueEvent(venue, ad)))
                    .OrderBy(item => item.Advertisement.StartsAt)
                    .ToList()),
                RefreshSectionAsync("Scene plans", () => _apiController.RpRoomScenePlanList(new RoomScenePlanQueryDto { ForMe = true, Take = 100 }),
                    plans => ScenePlans = plans)).ConfigureAwait(false);
            lock (_sync)
            {
                if (generation == Volatile.Read(ref _generation))
                    Status = string.Join(Environment.NewLine, failures);
            }
        }
        finally
        {
            if (generation == Volatile.Read(ref _generation))
            {
                IsBusy = false;
                Changed?.Invoke();
                Mediator.Publish(new NameplateRedrawMessage());
            }
        }
    }

    public async Task SearchPeopleAsync(RpProfileDirectoryQueryDto query)
    {
        _lastPeopleQuery = query;
        var generation = Interlocked.Increment(ref _peopleGeneration);
        var people = await _apiController.RpProfileDirectoryList(query).ConfigureAwait(false);
        if (generation != Volatile.Read(ref _peopleGeneration))
            return;
        lock (_sync)
        {
            People = FilterPeople(people);
            var cards = new Dictionary<string, RpAvailabilityCardDto>(VisibleCards, StringComparer.Ordinal);
            foreach (var entry in People.Entries.Where(entry => entry.Availability != null && !string.IsNullOrWhiteSpace(entry.Profile.Ident)))
                cards[entry.Profile.Ident] = entry.Availability!;
            VisibleCards = cards;
        }
        Changed?.Invoke();
        Mediator.Publish(new NameplateRedrawMessage());
    }

    public async Task SearchRoomsAsync(RoomDirectoryQueryDto query)
    {
        var generation = Interlocked.Increment(ref _roomGeneration);
        var rooms = await _apiController.RpRoomDirectoryList(query).ConfigureAwait(false);
        if (generation != Volatile.Read(ref _roomGeneration))
            return;
        Rooms = FilterRooms(rooms);
        Changed?.Invoke();
        Mediator.Publish(new NameplateRedrawMessage());
    }

    public async Task SearchEventsAsync(RpEventDirectoryQueryDto query)
    {
        var generation = Interlocked.Increment(ref _eventGeneration);
        var events = await _apiController.RpEventDirectoryList(query).ConfigureAwait(false);
        if (generation != Volatile.Read(ref _eventGeneration))
            return;
        PublicEvents = FilterEvents(events);
        Changed?.Invoke();
    }

    public async Task SetConsentAsync(bool listed)
    {
        Consent = await _apiController.RpProfileDirectorySetConsent(new RpProfileDirectoryConsentDto { Listed = listed }).ConfigureAwait(false);
        Changed?.Invoke();
    }

    public async Task SetAvailabilityAsync(RpAvailabilityCardUpdateDto update)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (update.Audience == Snowcloak.API.Data.Enum.RpAvailabilityAudience.LocalOnly)
        {
            if (OwnAvailability is { Audience: not RpAvailabilityAudience.LocalOnly })
                await _apiController.RpAvailabilityClear().ConfigureAwait(false);
            _localAvailability = new RpAvailabilityCardDto
            {
                State = update.State,
                Themes = [.. update.Themes],
                Audience = update.Audience,
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(update.TtlMinutes),
                Paused = update.Paused,
                CurrentHook = CurrentHooks.Hooks.FirstOrDefault(hook => string.Equals(hook.HookId, update.CurrentHookId, StringComparison.Ordinal)),
            };
            _ownAvailability = _localAvailability;
            Changed?.Invoke();
            return;
        }
        _localAvailability = null;
        _ownAvailability = await _apiController.RpAvailabilitySet(update).ConfigureAwait(false);
        Changed?.Invoke();
    }

    public async Task ClearAvailabilityAsync()
    {
        if (OwnAvailability?.Audience != RpAvailabilityAudience.LocalOnly)
            await _apiController.RpAvailabilityClear().ConfigureAwait(false);
        _localAvailability = null;
        _ownAvailability = null;
        Changed?.Invoke();
    }

    public async Task SetCurrentHooksAsync(RpCurrentHooksUpdateDto update)
    {
        var hooks = await _apiController.RpCurrentHooksSet(update).ConfigureAwait(false);
        lock (_sync)
            _currentHooks = hooks;
        Changed?.Invoke();
    }

    public void DismissInvite(RoomInviteReceivedDto invite)
    {
        lock (_sync)
            _pendingInvites.Remove(invite);
        Changed?.Invoke();
    }

    public void DismissPing(RpPingDto ping)
    {
        lock (_sync) _pendingPings.Remove(ping);
        Changed?.Invoke();
    }

    public async Task RefreshPlansAsync()
    {
        if (!_apiController.IsConnected) return;
        ScenePlans = await _apiController.RpRoomScenePlanList(new RoomScenePlanQueryDto { ForMe = true, Take = 100 }).ConfigureAwait(false);
        Changed?.Invoke();
    }

    public async Task SaveScenePlanAsync(RoomScenePlanUpsertDto dto)
    {
        await _apiController.RpRoomScenePlanSave(dto).ConfigureAwait(false);
        await RefreshPlansAfterMutationAsync("Scene plan saved").ConfigureAwait(false);
    }

    public async Task RsvpScenePlanAsync(string planId, int status)
    {
        await _apiController.RpRoomScenePlanRsvp(new RoomScenePlanRsvpDto { Id = planId, Status = status }).ConfigureAwait(false);
        await RefreshPlansAfterMutationAsync("RSVP updated").ConfigureAwait(false);
    }

    public async Task RemoveScenePlanAsync(string planId)
    {
        await _apiController.RpRoomScenePlanRemove(new RoomScenePlanRemoveDto { Id = planId }).ConfigureAwait(false);
        await RefreshPlansAfterMutationAsync("Scene plan removed").ConfigureAwait(false);
    }

    private async Task RefreshPlansAfterMutationAsync(string subject)
    {
        try { await RefreshPlansAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Scene plan change committed but its list refresh failed");
            try { Mediator.Publish(new NotificationMessage(subject, "The change was saved, but refresh failed - please try it manually.", NotificationType.Warning)); }
            catch (Exception notificationError) { Logger.LogDebug(notificationError, "Scene plan refresh warning could not be displayed"); }
        }
    }

    public Task SendPingAsync(UserData target, string subject, string? message = null)
        => _apiController.RpSendPing(new RpPingRequestDto { TargetUid = target.UID, Subject = subject, Message = message ?? subject });

    private async Task RefreshCurrentHooksAfterProfileChangeAsync(string? ident)
    {
        if (string.IsNullOrWhiteSpace(ident))
            return;
        try
        {
            var ownIdent = await _dalamudUtilService.GetPlayerNameHashedAsync().ConfigureAwait(false);
            if (!string.Equals(ident, ownIdent, StringComparison.Ordinal))
                return;
            var hooks = await _apiController.RpCurrentHooksGetOwn().ConfigureAwait(false);
            lock (_sync)
                _currentHooks = hooks;
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to reconcile current RP hooks after a profile change");
        }
    }

    private async Task<List<RpEventDirectoryEntryDto>> LoadJoinedEventsAsync()
    {
        var fromUtc = DateTime.UtcNow;
        var toUtc = fromUtc.AddDays(90);
        var tasks = _pairManager.Groups.Values.Select(async group =>
        {
            var community = await _apiController.GroupGetCommunity(new GroupDto(group.Group)).ConfigureAwait(false);
            return community.Events.SelectMany(shellEvent => GroupEventSchedule.Expand(shellEvent, fromUtc, toUtc).Take(1)
                .Select(occurrence => new RpEventDirectoryEntryDto
                {
                    Group = group.Group,
                    Event = occurrence,
                }));
        }).ToArray();
        var events = await Task.WhenAll(tasks).ConfigureAwait(false);
        return events.SelectMany(entries => entries)
            .Where(entry => entry.Event.EndsAtUtc.GetValueOrDefault(entry.Event.StartsAtUtc.AddHours(1)) >= fromUtc)
            .OrderBy(entry => entry.Event.StartsAtUtc)
            .ToList();
    }

    private void ApplyAvailability(RpAvailabilityChangedDto dto)
    {
        lock (_sync)
        {
            var cards = new Dictionary<string, RpAvailabilityCardDto>(VisibleCards, StringComparer.Ordinal);
            if (dto.Card == null || !_allowNsfw && dto.Card.Themes.Contains(RpTheme.Mature))
                cards.Remove(dto.Ident);
            else
                cards[dto.Ident] = dto.Card;
            VisibleCards = cards;
        }
        Changed?.Invoke();
    }

    private void ApplySafetyChange(UserSafetyStateDto state)
    {
        var blockedUids = state.BlockedUsers.Select(block => block.User.UID).ToHashSet(StringComparer.Ordinal);
        lock (_sync)
        {
            var removedIdents = People.Entries
                .Where(entry => entry.Profile.User != null && blockedUids.Contains(entry.Profile.User.UID))
                .Select(entry => entry.Profile.Ident)
                .ToHashSet(StringComparer.Ordinal);
            People = People with
            {
                Entries = People.Entries.Where(entry => !removedIdents.Contains(entry.Profile.Ident)).ToList(),
                TotalCount = Math.Max(0, People.TotalCount - removedIdents.Count),
            };
            VisibleCards = VisibleCards
                .Where(entry => !removedIdents.Contains(entry.Key))
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        }
        Changed?.Invoke();
        Mediator.Publish(new NameplateRedrawMessage());
        _ = RefreshAsync();
    }

    private void Clear()
    {
        Interlocked.Increment(ref _generation);
        Interlocked.Increment(ref _peopleGeneration);
        Interlocked.Increment(ref _roomGeneration);
        Interlocked.Increment(ref _eventGeneration);
        lock (_sync)
        {
            Consent = new();
            _ownAvailability = null;
            _currentHooks = new();
            People = new();
            Rooms = new();
            PublicEvents = new();
            JoinedEvents = [];
            VisibleVenueEvents = [];
            VisibleCards = new Dictionary<string, RpAvailabilityCardDto>(StringComparer.Ordinal);
            ScenePlans = [];
            _pendingPings.Clear();
        }
        IsBusy = false;
        Status = string.Empty;
        Changed?.Invoke();
    }

    private void ApplyRoomUpdate(Snowcloak.API.Data.RoomData room)
    {
        lock (_sync)
        {
            var entries = Rooms.Entries.ToList();
            var index = entries.FindIndex(entry => string.Equals(entry.Room.RoomId, room.RoomId, StringComparison.Ordinal));
            if (room.Discovery?.IsListed == true && AllowsAdult(room.Discovery.ContentRating))
            {
                if (index >= 0)
                    entries[index] = entries[index] with { Room = room };
                else
                    entries.Add(new RoomDirectoryEntryDto { Room = room });
            }
            else if (index >= 0)
            {
                entries.RemoveAt(index);
            }
            var visible = room.Discovery?.IsListed == true && AllowsAdult(room.Discovery.ContentRating);
            Rooms = Rooms with { Entries = entries, TotalCount = Math.Max(entries.Count, Rooms.TotalCount + (index < 0 && visible ? 1 : index >= 0 && !visible ? -1 : 0)) };
        }
    }

    private bool AllowsAdult(ProfileContentRating? rating)
        => _allowNsfw || rating != ProfileContentRating.Adult;

    private RpProfileDirectoryListResponseDto FilterPeople(RpProfileDirectoryListResponseDto response)
    {
        if (_allowNsfw)
            return response;
        var entries = response.Entries.Where(entry => entry.Profile.ContentRating != ProfileContentRating.Adult).ToList();
        return response with
        {
            Entries = entries,
            TotalCount = Math.Max(0, response.TotalCount - (response.Entries.Count - entries.Count)),
        };
    }

    private RoomDirectoryListResponseDto FilterRooms(RoomDirectoryListResponseDto response)
    {
        if (_allowNsfw)
            return response;
        var entries = response.Entries.Where(entry => entry.Room.Discovery?.ContentRating != ProfileContentRating.Adult).ToList();
        return response with
        {
            Entries = entries,
            TotalCount = Math.Max(0, response.TotalCount - (response.Entries.Count - entries.Count)),
        };
    }

    private RpEventDirectoryListResponseDto FilterEvents(RpEventDirectoryListResponseDto response)
    {
        if (_allowNsfw)
            return response;
        var entries = response.Entries.Where(entry => entry.Event.ContentRating != ProfileContentRating.Adult).ToList();
        return response with
        {
            Entries = entries,
            TotalCount = Math.Max(0, response.TotalCount - (response.Entries.Count - entries.Count)),
        };
    }

    private void OnConfigChanged()
    {
        var allowNsfw = _configService.Current.ProfilesAllowNsfw;
        if (allowNsfw == _allowNsfw)
            return;
        _allowNsfw = allowNsfw;
        _ = RefreshAsync();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _configService.ConfigChanged -= OnConfigChanged;
        base.Dispose(disposing);
    }
}

internal sealed record RoleplayReminderSnapshot(IReadOnlyList<RpEventDirectoryEntryDto> Events, RpAvailabilityCardDto? Availability, RpCurrentHooksDto Hooks);
