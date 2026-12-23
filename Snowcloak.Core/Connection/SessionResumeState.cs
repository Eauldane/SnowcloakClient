using Snowcloak.API.Dto.Session;

namespace Snowcloak.WebAPI.SignalR;

internal sealed class SessionResumeState
{
    private const int RecentCapacity = 256;
    private readonly SortedDictionary<long, Func<Task>> _buffer = [];
    private readonly Dictionary<long, Task> _inFlight = [];
    private readonly Queue<long> _recent = [];
    private readonly HashSet<long> _seen = [];
    private readonly Lock _lock = new();
    private bool _buffering;
    private long? _pendingSnapshotSequence;
    private long _snapshotSequence;
    private int _generation;

    public string SessionId { get; private set; } = string.Empty;
    public long LastSequence { get; private set; }

    public void BeginBuffering()
    {
        lock (_lock)
        {
            _generation++;
            _inFlight.Clear();
            _buffering = true;
        }
    }

    public void Establish(string sessionId)
    {
        lock (_lock)
        {
            if (string.Equals(SessionId, sessionId, StringComparison.Ordinal))
            {
                return;
            }

            ResetState(sessionId);
        }
    }

    public void BeginFullResync(string sessionId, long replayThrough)
    {
        lock (_lock)
        {
            ResetState(sessionId);
            _pendingSnapshotSequence = Math.Max(0, replayThrough);
        }
    }

    public long CaptureSnapshotBoundary()
    {
        lock (_lock) return Math.Max(LastSequence, _pendingSnapshotSequence ?? 0);
    }

    public void CommitFullResync(long through)
    {
        lock (_lock)
        {
            LastSequence = Math.Max(LastSequence, through);
            _pendingSnapshotSequence = null;
            _snapshotSequence = Math.Max(_snapshotSequence, through);
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            ResetState(string.Empty);
        }
    }

    public SessionResumeRequestDto CreateRequest()
    {
        lock (_lock)
        {
            return new SessionResumeRequestDto
            {
                SessionId = SessionId,
                LastSequence = LastSequence,
                RecentSequences = _recent.ToList(),
            };
        }
    }

    public Task RouteAsync(ISequencedSessionEvent payload, Func<Task> handler, bool coveredByPairSnapshot = true)
    {
        if (payload.SessionSequence <= 0)
        {
            return handler();
        }

        TaskCompletionSource completion;
        int generation;
        lock (_lock)
        {
            if ((coveredByPairSnapshot && payload.SessionSequence <= _snapshotSequence) || _seen.Contains(payload.SessionSequence))
            {
                return Task.CompletedTask;
            }

            if (_buffering)
            {
                _buffer.TryAdd(payload.SessionSequence, handler);
                return Task.CompletedTask;
            }

            if (_inFlight.TryGetValue(payload.SessionSequence, out Task? existing))
            {
                return existing;
            }

            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _inFlight[payload.SessionSequence] = completion.Task;
            generation = _generation;
        }

        _ = ExecuteAndRecordAsync(payload.SessionSequence, handler, generation, completion);
        return completion.Task;
    }

    public async Task CompleteAsync(SessionResumeResponseDto response, Func<SessionReplayEventDto, Task> replay)
    {
        int generation;
        lock (_lock) generation = _generation;
        foreach (var entry in response.Events.OrderBy(item => item.Sequence))
        {
            lock (_lock)
            {
                if (generation != _generation) throw new OperationCanceledException("Session changed during replay.");
                if (_seen.Contains(entry.Sequence) || (entry.Sequence <= _snapshotSequence
                    && entry.Kind is not SessionEventKind.RoomMemberJoined and not SessionEventKind.RoomMemberLeft))
                {
                    continue;
                }
            }

            await replay(entry).ConfigureAwait(false);
            lock (_lock)
            {
                if (generation != _generation) throw new OperationCanceledException("Session changed during replay.");
                if (!_seen.Contains(entry.Sequence))
                {
                    Record(entry.Sequence);
                }
            }
        }

        while (true)
        {
            KeyValuePair<long, Func<Task>> pending;
            lock (_lock)
            {
                if (generation != _generation) throw new OperationCanceledException("Session changed during replay.");
                if (_buffer.Count == 0)
                {
                    _buffering = false;
                    LastSequence = Math.Max(LastSequence, response.ReplayThrough);
                    return;
                }

                pending = _buffer.First();
                if (_seen.Contains(pending.Key))
                {
                    _buffer.Remove(pending.Key);
                    continue;
                }
            }

            await pending.Value().ConfigureAwait(false);
            lock (_lock)
            {
                if (generation != _generation) throw new OperationCanceledException("Session changed during replay.");
                if (!_seen.Contains(pending.Key))
                {
                    Record(pending.Key);
                }
                _buffer.Remove(pending.Key);
            }
        }
    }

    public void AbandonBuffer()
    {
        lock (_lock)
        {
            _buffer.Clear();
            _buffering = false;
        }
    }

    private async Task ExecuteAndRecordAsync(
        long sequence,
        Func<Task> handler,
        int generation,
        TaskCompletionSource completion)
    {
        try
        {
            await handler().ConfigureAwait(false);
            lock (_lock)
            {
                if (generation == _generation) _inFlight.Remove(sequence);
                if (generation == _generation && !_seen.Contains(sequence))
                {
                    Record(sequence);
                }
            }
            completion.SetResult();
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                if (generation == _generation) _inFlight.Remove(sequence);
            }
            completion.SetException(ex);
        }
    }

    private void ResetState(string sessionId)
    {
        _generation++;
        SessionId = sessionId;
        LastSequence = 0;
        _pendingSnapshotSequence = null;
        _snapshotSequence = 0;
        _buffer.Clear();
        _inFlight.Clear();
        _recent.Clear();
        _seen.Clear();
        _buffering = false;
    }

    private void Record(long sequence)
    {
        _seen.Add(sequence);
        _recent.Enqueue(sequence);
        LastSequence = Math.Max(LastSequence, sequence);
        while (_recent.Count > RecentCapacity)
        {
            _seen.Remove(_recent.Dequeue());
        }
    }
}
