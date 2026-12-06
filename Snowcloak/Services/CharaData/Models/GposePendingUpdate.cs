namespace Snowcloak.Services.CharaData.Models;

internal sealed class GposePendingUpdate<T> where T : struct
{
    private readonly Lock _gate = new();
    private T? _value;
    private long _revision;
    private long _appliedRevision;
    private long _retryAfter;
    private bool _inFlight;

    public T? Value
    {
        get { lock (_gate) return _value; }
        set
        {
            lock (_gate)
            {
                _value = value;
                _revision++;
                _retryAfter = 0;
            }
        }
    }

    public bool IsPending
    {
        get { lock (_gate) return _value.HasValue && _revision != _appliedRevision; }
    }

    public void RequestApply()
    {
        lock (_gate)
        {
            if (_value.HasValue)
                _revision++;
            _retryAfter = 0;
        }
    }

    public bool TryBegin(out (T Value, long Revision) update)
    {
        lock (_gate)
        {
            update = default;
            if (_inFlight || !_value.HasValue || _revision == _appliedRevision || Environment.TickCount64 < _retryAfter)
                return false;

            _inFlight = true;
            update = (_value.Value, _revision);
            return true;
        }
    }

    public void Complete(long revision, bool applied)
    {
        lock (_gate)
        {
            if (applied)
                _appliedRevision = revision;
            else if (_revision == revision)
                _retryAfter = Environment.TickCount64 + 250;
            _inFlight = false;
        }
    }
}
