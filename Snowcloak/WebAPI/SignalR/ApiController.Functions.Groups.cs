using Snowcloak.API.Data;
using Snowcloak.API.Dto.Group;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using Snowcloak.Configuration.Models;
using Snowcloak.Services.Mediator;
using Snowcloak.WebAPI.SignalR.Utils;

namespace Snowcloak.WebAPI;

public partial class ApiController
{
    public async Task GroupBanUser(GroupPairDto dto, string reason)
    {
        CheckConnection();
        await _snowHub!.InvokeAsync(nameof(GroupBanUser), dto, reason).ConfigureAwait(false);
    }

    public async Task GroupChangeGroupPermissionState(GroupPermissionDto dto)
    {
        CheckConnection();
        await _snowHub!.InvokeAsync(nameof(GroupChangeGroupPermissionState), dto).ConfigureAwait(false);
    }

    public Task GroupChangeIndividualPermissionState(GroupPairUserPermissionDto dto)
    {
        CheckConnection();
        return _snowHub!.InvokeAsync(nameof(GroupChangeIndividualPermissionState), dto);
    }

    public async Task<GroupAliasResponseDto> GroupChangeAlias(GroupAliasDto dto)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<GroupAliasResponseDto>(nameof(GroupChangeAlias), dto).ConfigureAwait(false);
    }

    public async Task GroupChangeOwnership(GroupPairDto groupPair)
    {
        CheckConnection();
        await _snowHub!.SendAsync(nameof(GroupChangeOwnership), groupPair).ConfigureAwait(false);
    }

    public async Task<bool> GroupChangePassword(GroupPasswordDto groupPassword)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<bool>(nameof(GroupChangePassword), groupPassword).ConfigureAwait(false);
    }

    public async Task GroupClear(GroupDto group)
    {
        CheckConnection();
        await _snowHub!.InvokeAsync(nameof(GroupClear), group).ConfigureAwait(false);
    }

    public async Task<GroupPasswordDto> GroupCreate()
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<GroupPasswordDto>(nameof(GroupCreate)).ConfigureAwait(false);
    }

    public async Task<List<string>> GroupCreateTempInvite(GroupDto group, int amount)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<List<string>>(nameof(GroupCreateTempInvite), group, amount).ConfigureAwait(false);
    }

    public async Task GroupDelete(GroupDto group)
    {
        CheckConnection();
        await _snowHub!.SendAsync(nameof(GroupDelete), group).ConfigureAwait(false);
    }

    public async Task<GroupAuditPageDto> GroupGetAuditLog(GroupAuditQueryDto query)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<GroupAuditPageDto>(nameof(GroupGetAuditLog), query).ConfigureAwait(false);
    }

    public async Task<GroupCommunityDto> GroupGetCommunity(GroupDto group)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<GroupCommunityDto>(nameof(GroupGetCommunity), group).ConfigureAwait(false);
    }

    public async Task<GroupCommunityDto> GroupSetMotd(GroupMotdUpdateDto dto)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<GroupCommunityDto>(nameof(GroupSetMotd), dto).ConfigureAwait(false);
    }

    public async Task<GroupCommunityDto> GroupUpsertEvent(GroupEventUpsertDto dto)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<GroupCommunityDto>(nameof(GroupUpsertEvent), dto).ConfigureAwait(false);
    }

    public async Task<GroupCommunityDto> GroupDeleteEvent(GroupEventDeleteDto dto)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<GroupCommunityDto>(nameof(GroupDeleteEvent), dto).ConfigureAwait(false);
    }

    public async Task<GroupDirectoryListResponseDto> GroupDirectoryList(GroupDirectoryQueryDto query)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<GroupDirectoryListResponseDto>(nameof(GroupDirectoryList), query).ConfigureAwait(false);
    }

    public async Task<GroupDirectoryListingDto> GroupDirectoryGetOwn(GroupDto group)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<GroupDirectoryListingDto>(nameof(GroupDirectoryGetOwn), group).ConfigureAwait(false);
    }

    public async Task<GroupDirectoryListingDto> GroupDirectorySetListing(GroupDirectoryListingDto listing)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<GroupDirectoryListingDto>(nameof(GroupDirectorySetListing), listing).ConfigureAwait(false);
    }

    public Task<string?> GroupDirectoryJoinWithReason(GroupDto group)
        => JoinSyncshellAsync(nameof(GroupDirectoryJoinWithReason), nameof(GroupDirectoryJoin), group);

    public async Task<bool> GroupDirectoryJoin(GroupDto group)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<bool>(nameof(GroupDirectoryJoin), group).ConfigureAwait(false);
    }

    public async Task<List<BannedGroupUserDto>> GroupGetBannedUsers(GroupDto group)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<List<BannedGroupUserDto>>(nameof(GroupGetBannedUsers), group).ConfigureAwait(false);
    }

    public Task<string?> GroupJoinWithReason(GroupPasswordDto passwordedGroup)
        => JoinSyncshellAsync(nameof(GroupJoinWithReason), nameof(GroupJoin), passwordedGroup);

    public async Task<bool> GroupJoin(GroupPasswordDto passwordedGroup)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<bool>(nameof(GroupJoin), passwordedGroup).ConfigureAwait(false);
    }

    private async Task<string?> JoinSyncshellAsync(string methodName, string legacyMethodName, GroupDto group)
    {
        try
        {
            CheckConnection();
            var hub = _snowHub!;
            try
            {
                return await hub.InvokeAsync<string?>(methodName, group).ConfigureAwait(false);
            }
            catch (HubException ex) when (string.Equals(ex.Message,
                $"Failed to invoke '{methodName}' due to an error on the server. HubException: Method does not exist.", StringComparison.Ordinal))
            {
                return await hub.InvokeAsync<bool>(legacyMethodName, group).ConfigureAwait(false)
                    ? null
                    : "This server rejected the join without providing a reason.";
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Unable to confirm syncshell join via {Method}", methodName);
            return "Could not confirm the join. Check your syncshell list before retrying.";
        }
    }
    
    public async Task GroupLeave(GroupDto group)
    {
        CheckConnection();
        await _snowHub!.InvokeAsync(nameof(GroupLeave), group).ConfigureAwait(false);
    }

    public async Task GroupRemoveUser(GroupPairDto groupPair)
    {
        CheckConnection();
        await _snowHub!.SendAsync(nameof(GroupRemoveUser), groupPair).ConfigureAwait(false);
    }

    public async Task<bool> GroupSetMemberLabels(GroupMemberLabelsDto groupPair)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<bool>(nameof(GroupSetMemberLabels), groupPair).ConfigureAwait(false);
    }

    public async Task GroupSetUserInfo(GroupPairUserInfoDto groupPair)
    {
        CheckConnection();
        await _snowHub!.InvokeAsync(nameof(GroupSetUserInfo), groupPair).ConfigureAwait(false);
    }

    public async Task<int> GroupPrune(GroupDto group, int days, bool execute)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<int>(nameof(GroupPrune), group, days, execute).ConfigureAwait(false);
    }

    public async Task<List<GroupFullInfoDto>> GroupsGetAll()
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<List<GroupFullInfoDto>>(nameof(GroupsGetAll)).ConfigureAwait(false);
    }

    public async Task<List<GroupPairFullInfoDto>> GroupsGetUsersInGroup(GroupDto group)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<List<GroupPairFullInfoDto>>(nameof(GroupsGetUsersInGroup), group).ConfigureAwait(false);
    }

    public async Task GroupUnbanUser(GroupPairDto groupPair)
    {
        CheckConnection();
        await _snowHub!.InvokeAsync(nameof(GroupUnbanUser), groupPair).ConfigureAwait(false);
    }

    private void CheckConnection()
    {
        if (ServerState is not ServerState.Connected) throw new InvalidDataException("Not connected");
    }
}
