using Snowcloak.Configuration.Models;
using Snowcloak.API.Dto.User;
using Microsoft.Extensions.Logging;
using Snowcloak.Services.Mediator;
using Snowcloak.WebAPI;
using Snowcloak.PlayerData.Pairs;
using Snowcloak.Services.ServerConfiguration;

namespace Snowcloak.Services;

public sealed class UserSafetyStore : DisposableMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly PairManager _pairs;
    private readonly ObjectTableCache _objects;
    private readonly NotesStore _notes;
    private readonly Lock _sync = new();
    private Task? _loadTask;
    private int _generation;
    private bool _loadFailed;

    public UserSafetyStore(ILogger<UserSafetyStore> logger, ApiController apiController, SnowMediator mediator,
        PairManager pairs, ObjectTableCache objects, NotesStore notes)
        : base(logger, mediator)
    {
        _apiController = apiController;
        _pairs = pairs;
        _objects = objects;
        _notes = notes;
        Mediator.Subscribe<ConnectedMessage>(this, _ => Reload());
        Mediator.Subscribe<DisconnectedMessage>(this, _ => Reset());
        Mediator.Subscribe<ConnectionLostMessage>(this, _ => Reset());
    }

    public UserSafetyStateDto State { get; private set; } = new(false, null, []);
    public bool IsAvailable => _apiController.IsConnected;
    public string Status { get; private set; } = string.Empty;
    public bool IsBusy { get; private set; }
    public bool HasError => _loadFailed;

    public void EnsureLoaded()
        => _ = GetOrStartLoad();

    public void Refresh() => _ = RefreshAsync();

    public Task RefreshAsync()
    {
        Reset();
        return GetOrStartLoad();
    }

    public void Block(string uid, string? ident = null)
        => _ = ObserveAsync(() => BlockAsync(uid, ident));

    public Task BlockAsync(string uid, string? ident = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uid);
        ResolveBlockNote(uid.Trim().ToUpperInvariant(), ident);
        return StartAsync(() => _apiController.UserBlock(new UserBlockRequestDto(uid)), $"Blocked {uid.Trim().ToUpperInvariant()}.");
    }

    public string ResolveBlockNote(string uid, string? ident = null)
    {
        var note = _notes.GetNoteForUid(uid);
        if (!string.IsNullOrWhiteSpace(note)) return note;

        ident ??= _pairs.GetOnlineUserPairs().FirstOrDefault(pair => pair.UserData.UID == uid)?.GetPlayerNameHash();
        if (!string.IsNullOrEmpty(ident) && _objects.PlayerCharactersSnapshot.TryGetValue(ident, out var player)
            && player.EntityId != 0 && player.Address != IntPtr.Zero && !string.IsNullOrWhiteSpace(player.Name))
        {
            _notes.SetNoteForUid(uid, player.Name);
            return player.Name;
        }
        return uid;
    }

    public void Unblock(string uid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uid);
        Start(() => _apiController.UserUnblock(new UserBlockRequestDto(uid)), $"Unblocked {uid.Trim().ToUpperInvariant()}.");
    }

    private void Start(Func<Task<UserSafetyStateDto>> operation, string success)
        => _ = ObserveAsync(() => StartAsync(operation, success));

    private Task StartAsync(Func<Task<UserSafetyStateDto>> operation, string success)
    {
        lock (_sync)
        {
            if (IsBusy) throw new InvalidOperationException("Another safety action is pending. Retry shortly.");
            return _loadTask = RunAsync(operation, success, _generation, propagateFailure: true);
        }
    }

    private async Task RunAsync(Func<Task<UserSafetyStateDto>> operation, string success, int generation, bool propagateFailure = false)
    {
        IsBusy = true;
        _loadFailed = false;
        Status = string.Empty;
        try
        {
            var state = await operation().ConfigureAwait(false);
            lock (_sync)
            {
                if (generation != _generation)
                {
                    if (propagateFailure) throw new OperationCanceledException("Safety state changed. Retry the action.");
                    return;
                }
                State = state;
                Status = success;
            }
            Mediator.Publish(new ClearCharacterProfileDataMessage());
            Mediator.Publish(new OpenRpSafetyChangedMessage(state));
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (generation == _generation)
                {
                    Status = ex.Message;
                    _loadFailed = true;
                    _loadTask = null;
                }
            }
            Mediator.Publish(new NotificationMessage("Safety action failed", ex.Message, NotificationType.Error));
            if (propagateFailure) throw;
        }
        finally
        {
            lock (_sync)
            {
                if (generation == _generation)
                {
                    IsBusy = false;
                }
            }
        }
    }

    private static async Task ObserveAsync(Func<Task> action)
    {
        try { await action().ConfigureAwait(false); }
        catch { }
    }

    private void Reload()
    {
        Reset();
        EnsureLoaded();
    }

    private Task GetOrStartLoad()
    {
        lock (_sync)
        {
            if (!IsAvailable)
            {
                _loadTask = null;
                return Task.CompletedTask;
            }

            if (_loadFailed && _loadTask?.IsCompleted == true) _loadTask = null;
            return _loadTask ??= RunAsync(_apiController.UserSafetyGet, string.Empty, _generation);
        }
    }

    private void Reset()
    {
        lock (_sync)
        {
            _generation++;
            _loadTask = null;
            State = new UserSafetyStateDto(false, null, []);
            Status = string.Empty;
            IsBusy = false;
        }
    }
}
