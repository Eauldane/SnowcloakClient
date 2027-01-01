using System.Collections.Immutable;
using CharacterData = Snowcloak.API.Data.CharacterData;
using ObjectKind = Snowcloak.API.Data.Enum.ObjectKind;

namespace Snowcloak.PlayerData.Handlers;

public sealed class PairAppliedState
{
    private readonly object _modRecoverySync = new();
    private string? _modRecoveryReason;
    private int _modRecoveryGeneration;

    public CharacterData? CachedData { get; set; }
    public ImmutableDictionary<ObjectKind, string> UnsupportedAppearances { get; set; } = ImmutableDictionary<ObjectKind, string>.Empty;
    public Dictionary<ObjectKind, Guid?> CustomizeIds { get; } = [];
    public nint LastKnownPlayerAddress { get; set; } = nint.Zero;
    public nint LastPlayerScopedOptionalAddress { get; set; } = nint.Zero;
    public bool ForceApplyMods
    {
        get
        {
            lock (_modRecoverySync)
            {
                return _modRecoveryReason != null;
            }
        }
    }
    public string? PendingRedrawReason { get; set; }
    public bool HasPlayerScopedOptionalDataApplied { get; set; }

    public void RequireModRecovery(string reason)
    {
        lock (_modRecoverySync)
        {
            _modRecoveryReason = reason;
            _modRecoveryGeneration++;
        }
    }

    public (int Generation, string? Reason) CaptureModRecovery()
    {
        lock (_modRecoverySync)
        {
            return _modRecoveryReason == null ? default : (_modRecoveryGeneration, _modRecoveryReason);
        }
    }

    public bool CompleteModRecovery(int generation)
    {
        if (generation == 0)
        {
            return false;
        }

        lock (_modRecoverySync)
        {
            if (_modRecoveryReason != null && _modRecoveryGeneration == generation)
            {
                _modRecoveryReason = null;
                return true;
            }

            return false;
        }
    }
}
