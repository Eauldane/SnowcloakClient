using Snowcloak.API.Data.Extensions;
using Snowcloak.PlayerData.Pairs;

namespace Snowcloak.Services.Performance;

internal static class AppearancePriority
{
    public static CrowdPriorityTier GetTier(Pair pair, HashSet<uint> partyMemberIds)
    {
        if (pair.UserPair != null) return CrowdPriorityTier.DirectPair;
        if (partyMemberIds.Contains(pair.PlayerCharacterId)) return CrowdPriorityTier.PartyMember;
        if (pair.GroupPair.Keys.Any(group => string.Equals(group.OwnerUID, pair.UserData.UID, StringComparison.Ordinal)))
            return CrowdPriorityTier.SyncshellOwner;
        if (pair.GroupPair.Values.Any(groupPair => groupPair.GroupPairStatusInfo.IsModerator()))
            return CrowdPriorityTier.SyncshellModerator;
        if (pair.GroupPair.Values.Any(groupPair => groupPair.GroupPairStatusInfo.IsPinned()))
            return CrowdPriorityTier.PinnedSyncshellMember;
        return CrowdPriorityTier.SyncshellMember;
    }

    public static CrowdPriorityClassification Classify(Pair pair, HashSet<uint> partyMemberIds)
    {
        var tier = GetTier(pair, partyMemberIds);
        var label = tier switch
        {
            CrowdPriorityTier.DirectPair => "direct pair",
            CrowdPriorityTier.PartyMember => "party member",
            CrowdPriorityTier.SyncshellOwner => "syncshell owner",
            CrowdPriorityTier.SyncshellModerator => "syncshell moderator",
            CrowdPriorityTier.PinnedSyncshellMember => "pinned syncshell member",
            _ => "syncshell member"
        };
        return new(tier, label);
    }
}
