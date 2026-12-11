using Snowcloak.API.Data;
using Snowcloak.PlayerData.Data;
using CharacterData = Snowcloak.API.Data.CharacterData;

namespace Snowcloak.PlayerData.Services;

internal sealed class CharacterDataPublicationQueue : IDisposable
{
    internal sealed record Publication(CharacterData Data, IReadOnlyDictionary<string, string> SourcePathsByHash,
        List<UserData> Recipients, long Revision);

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _changed = new(0, 1);
    private readonly Func<bool> _isConnected;
    private readonly Func<Publication, CancellationToken, Task<bool>> _publish;
    private Publication? _pending;
    private long _revision;

    public CharacterDataPublicationQueue(Func<bool> isConnected, Func<Publication, CancellationToken, Task<bool>> publish)
    {
        _isConnected = isConnected;
        _publish = publish;
    }

    public void Queue(CharacterData data, IReadOnlyDictionary<string, string> sourcePathsByHash, List<UserData> recipients)
    {
        lock (_gate)
        {
            var pendingRecipients = (_pending?.Recipients ?? []).Concat(recipients)
                .DistinctBy(user => user.UID, StringComparer.Ordinal).ToList();
            _pending = new(data.Clone(), new Dictionary<string, string>(sourcePathsByHash, StringComparer.Ordinal),
                pendingRecipients, ++_revision);
            if (_changed.CurrentCount == 0) _changed.Release();
        }
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            await _changed.WaitAsync(cancellationToken).ConfigureAwait(false);
            var failures = 0;
            while (_isConnected())
            {
                cancellationToken.ThrowIfCancellationRequested();
                Publication? publication;
                lock (_gate) publication = _pending;
                if (publication == null) break;

                var succeeded = await _publish(publication, cancellationToken).ConfigureAwait(false);
                bool superseded;
                lock (_gate)
                {
                    superseded = _pending?.Revision != publication.Revision;
                    if (succeeded && !superseded) _pending = null;
                    if (_pending == null) break;
                }

                if (succeeded || superseded)
                {
                    failures = 0;
                    continue;
                }

                var delay = TimeSpan.FromSeconds(++failures switch { 1 => 2, 2 => 5, 3 => 10, _ => 30 });
                await _changed.WaitAsync(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public void RefreshSources(string dataHash, IReadOnlyDictionary<string, string> sourcePathsByHash)
    {
        lock (_gate)
        {
            if (_pending == null || !string.Equals(_pending.Data.DataHash.Value, dataHash, StringComparison.Ordinal)) return;
            if (_pending.SourcePathsByHash.Count == sourcePathsByHash.Count
                && sourcePathsByHash.All(pair => _pending.SourcePathsByHash.TryGetValue(pair.Key, out var path)
                    && string.Equals(path, pair.Value, StringComparison.OrdinalIgnoreCase))) return;
            _pending = _pending with { SourcePathsByHash = new Dictionary<string, string>(sourcePathsByHash, StringComparer.Ordinal), Revision = ++_revision };
            if (_changed.CurrentCount == 0) _changed.Release();
        }
    }

    public void Dispose() => _changed.Dispose();
}
