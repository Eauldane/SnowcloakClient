using Snowcloak.API.Data;
using Snowcloak.API.Data.Enum;
using Snowcloak.API.Dto.User;
using Snowcloak.API.Protocol;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using Snowcloak.Services.Mediator;
using System.Globalization;
using System.Text;

namespace Snowcloak.WebAPI;

public partial class ApiController
{

    public async Task<bool> PushCharacterData(CharacterData data, List<UserData> visibleCharacters, CancellationToken cancellationToken = default)
    {
        if (!IsConnected) return false;

        try
        {
            Logger.LogDebug("Pushing Character data {hash} to {visible}", data.DataHash, string.Join(", ", visibleCharacters.Select(v => v.AliasOrUID)));
            return await PushCharacterDataInternal(data, [.. visibleCharacters], cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Logger.LogDebug("Upload operation was cancelled");
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during upload of files");
        }
        return false;
    }

    public async Task UserAddPair(UserDto user)
    {
        if (!IsConnected) return;
        await _snowHub!.SendAsync(nameof(UserAddPair), user).ConfigureAwait(false);
    }

    public async Task UserDelete()
    {
        CheckConnection();
        await _snowHub!.InvokeAsync(nameof(UserDelete)).ConfigureAwait(false);
        await StopConnection(SignalR.Utils.ServerState.NoSecretKey).ConfigureAwait(false);
    }
    
    public async Task<List<OnlineUserIdentDto>> UserGetPairsInRange(List<string> idents)
    {
        if (!IsConnected) return [];
        return await _snowHub!.InvokeAsync<List<OnlineUserIdentDto>>(nameof(UserGetPairsInRange), idents)
            .ConfigureAwait(false);
    }
    
    public async Task<List<OnlineUserIdentDto>> UserGetOnlinePairs()
    {
        return await _snowHub!.InvokeAsync<List<OnlineUserIdentDto>>(nameof(UserGetOnlinePairs)).ConfigureAwait(false);
    }

    public async Task<List<UserPairDto>> UserGetPairedClients()
    {
        return await _snowHub!.InvokeAsync<List<UserPairDto>>(nameof(UserGetPairedClients)).ConfigureAwait(false);
    }

    public async Task<CharacterProfileDto> CharacterProfileGet(CharacterProfileRequestDto dto)
    {
        if (!IsConnected)
        {
            return new CharacterProfileDto
            {
                Ident = dto.Ident,
                Visibility = dto.Visibility ?? ProfileVisibility.Public,
                DisabledReason = "Not connected.",
            };
        }

        return await _snowHub!.InvokeAsync<CharacterProfileDto>(nameof(CharacterProfileGet), dto).ConfigureAwait(false);
    }

    public async Task<CharacterProfileDto> CharacterProfileGetOwn(ProfileVisibility visibility)
    {
        if (!IsConnected)
        {
            return new CharacterProfileDto
            {
                Visibility = visibility,
                IsOwnProfile = true,
                DisabledReason = "Not connected.",
            };
        }

        return await _snowHub!.InvokeAsync<CharacterProfileDto>(nameof(CharacterProfileGetOwn), visibility).ConfigureAwait(false);
    }

    public async Task<CharacterProfileDto> CharacterProfileSet(CharacterProfileUpdateDto dto)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<CharacterProfileDto>(nameof(CharacterProfileSet), dto).ConfigureAwait(false);
    }

    public async Task CharacterProfileDelete()
    {
        CheckConnection();
        await _snowHub!.InvokeAsync(nameof(CharacterProfileDelete)).ConfigureAwait(false);
    }

    public async Task CharacterProfileReport(CharacterProfileReportDto dto)
    {
        CheckConnection();
        await _snowHub!.InvokeAsync(nameof(CharacterProfileReport), dto).ConfigureAwait(false);
    }

    public async Task<UserSafetyStateDto> UserSafetyGet()
    {
        return await _snowHub!.InvokeAsync<UserSafetyStateDto>(nameof(UserSafetyGet)).ConfigureAwait(false);
    }
    
    public async Task<UserSafetyStateDto> UserSafetySetAdultContent(AdultContentOptInDto dto)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<UserSafetyStateDto>(nameof(UserSafetySetAdultContent), dto).ConfigureAwait(false);
    }

    public async Task<UserSafetyStateDto> UserBlock(UserBlockRequestDto dto)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<UserSafetyStateDto>(nameof(UserBlock), dto).ConfigureAwait(false);
    }

    public async Task<UserSafetyStateDto> UserUnblock(UserBlockRequestDto dto)
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<UserSafetyStateDto>(nameof(UserUnblock), dto).ConfigureAwait(false);
    }
    
    
    public async Task UserSendApplicationReceipt(PairApplicationReceiptRequestDto dto)
    {
        if (!IsConnected) return;
        await _snowHub!.InvokeAsync(nameof(UserSendApplicationReceipt), dto).ConfigureAwait(false);
    }

    private async Task SendApplicationReceipt(PairApplicationCompletedMessage message)
    {
        if (!IsConnected)
        {
            return;
        }

        var receipt = new PairApplicationReceiptRequestDto(new UserData(message.UID), message.CharacterData.DataHash.Value, PairApplicationReceiptStatus.Applied);
        await UserSendApplicationReceipt(receipt).ConfigureAwait(false);
    }

    public async Task UserRemovePair(UserDto userDto)
    {
        if (!IsConnected) return;
        await _snowHub!.SendAsync(nameof(UserRemovePair), userDto).ConfigureAwait(false);
    }

    public async Task UserSetPairPermissions(UserPermissionsDto userPermissions)
    {
        await _snowHub!.InvokeAsync(nameof(UserSetPairPermissions), userPermissions).ConfigureAwait(false);
    }

    public async Task<bool> UserSetVanityId(UserVanityIdDto dto)
    {
        var hub = _snowHub;
        var token = _connectionLifecycle.ConnectionToken;
        if (!IsConnected || hub == null || token.IsCancellationRequested) return false;
        var uid = UID;
        var connectionId = hub.ConnectionId;
        var updated = await hub.InvokeAsync<bool>(nameof(UserSetVanityId), dto, token).ConfigureAwait(false);
        var connectionDto = _connectionContext.Dto;
        if (!IsConnected || token.IsCancellationRequested || !ReferenceEquals(hub, _snowHub)
            || !string.Equals(connectionId, hub.ConnectionId, StringComparison.Ordinal)
            || !string.Equals(uid, UID, StringComparison.Ordinal)) return false;
        if (!updated || connectionDto == null)
        {
            return updated;
        }

        var currentUser = connectionDto.User;
        var updatedUser = currentUser with
        {
            Alias = string.IsNullOrWhiteSpace(dto.VanityId) ? null : dto.VanityId.Trim(),
            HexString = dto.HexString == null ? currentUser.HexString : NormalizeVanityColour(dto.HexString),
            GlowHexString = dto.GlowHexString == null ? currentUser.GlowHexString : NormalizeVanityColour(dto.GlowHexString),
            SuppressedVanityColours = dto.SuppressedVanityColours ?? currentUser.SuppressedVanityColours,
        };

        var aliasChanged = !string.Equals(currentUser.Alias, updatedUser.Alias, StringComparison.Ordinal);
        var colorChanged = !string.Equals(currentUser.HexString, updatedUser.HexString, StringComparison.Ordinal);
        var glowChanged = !string.Equals(currentUser.GlowHexString, updatedUser.GlowHexString, StringComparison.Ordinal);
        var nameplateSettingChanged = (currentUser.SuppressedVanityColours ^ updatedUser.SuppressedVanityColours)
            .HasFlag(VanityColourSuppression.Nameplates);
        if (!aliasChanged && !colorChanged && !glowChanged
            && currentUser.SuppressedVanityColours == updatedUser.SuppressedVanityColours)
        {
            return updated;
        }

        _connectionContext = _connectionContext.WithUser(updatedUser);
        Mediator.Publish(new ClearProfileDataMessage(updatedUser));
        if (colorChanged || glowChanged || nameplateSettingChanged)
        {
            Mediator.Publish(new NameplateRedrawMessage(Force: true));
        }

        return updated;
    }

    private static string? NormalizeVanityColour(string value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim().TrimStart('#').ToUpperInvariant();

    public async Task UserSetPairingOptIn(PairingOptInDto dto)
    {
        CheckConnection();
        await _snowHub!.InvokeAsync(nameof(UserSetPairingOptIn), dto, _connectionLifecycle.ConnectionToken).ConfigureAwait(false);
    }

    public async Task<bool> UserGetPairingOptIn()
    {
        CheckConnection();
        return await _snowHub!.InvokeAsync<bool>(nameof(UserGetPairingOptIn), _connectionLifecycle.ConnectionToken).ConfigureAwait(false);
    }
    
    public async Task UserQueryPairingAvailability(PairingAvailabilityQueryDto query)
    {
        Logger.LogDebug("Querying pairing availability for {count} nearby idents: {idents}",
            query.NearbyIdents?.Count ?? 0,
            string.Join(", ", query.NearbyIdents ?? Array.Empty<string>()));

        if (!IsConnected) return;
        await _snowHub!.InvokeAsync(nameof(UserQueryPairingAvailability), query).ConfigureAwait(false);
    }

    public async Task<bool> UserSubscribePairingAvailability(PairingAvailabilitySubscriptionDto request)
    {
        Logger.LogDebug("Updating pairing availability subscription for world {world} territory {territory}: +{added}/-{removed}",
            request.WorldId,
            request.TerritoryId,
            request.AddedNearbyIdents?.Count ?? 0,
            request.RemovedNearbyIdents?.Count ?? 0);

        if (!IsConnected) return false;
        return await _snowHub!.InvokeAsync<bool>(nameof(UserSubscribePairingAvailability), request).ConfigureAwait(false);
    }

    public async Task UserUnsubscribePairingAvailability()
    {
        if (!IsConnected) return;
        await _snowHub!.InvokeAsync(nameof(UserUnsubscribePairingAvailability)).ConfigureAwait(false);
    }

    public Task<FrostbrandInboxDto> UserGetFrostbrandInbox()
    {
        CheckConnection();
        return _snowHub!.InvokeAsync<FrostbrandInboxDto>(nameof(UserGetFrostbrandInbox), _connectionLifecycle.ConnectionToken);
    }

    public Task UserWithdrawPairRequest(Guid requestId)
    {
        CheckConnection();
        return _snowHub!.InvokeAsync(nameof(UserWithdrawPairRequest), requestId, _connectionLifecycle.ConnectionToken);
    }

    public async Task UserSendPairRequest(PairingRequestTargetDto dto)
    {
        CheckConnection();
        await _snowHub!.InvokeAsync(nameof(UserSendPairRequest), dto, _connectionLifecycle.ConnectionToken).ConfigureAwait(false);
    }

    public async Task UserRespondToPairRequest(PairingRequestDecisionDto dto)
        => await UserDecidePairRequest(dto).ConfigureAwait(false);

    public async Task<PairingDecisionResult> UserDecidePairRequest(PairingRequestDecisionDto dto)
    {
        if (!IsConnected) return PairingDecisionResult.Undelivered;
        var result = await _snowHub!.InvokeAsync<PairingDecisionResult>(nameof(UserDecidePairRequest), dto).ConfigureAwait(false);
        if (result == PairingDecisionResult.Accepted)
            await ReconcileConnectionState().ConfigureAwait(false);
        return result;
    }

    private async Task<bool> PushCharacterDataInternal(CharacterData character, List<UserData> visibleCharacters, CancellationToken cancellationToken)
    {
        if (Logger.IsEnabled(LogLevel.Information))
        {
            Logger.LogInformation("Pushing character data for {Hash} to {Characters}", character.DataHash.Value, string.Join(", ", visibleCharacters.Select(c => c.AliasOrUID)));
        }

        if (Logger.IsEnabled(LogLevel.Debug))
        {
            StringBuilder sb = new();
            foreach (var kvp in character.FileReplacements.ToList())
            {
                sb.Append("FileReplacements for ").Append(kvp.Key).Append(": ").Append(kvp.Value.Count.ToString(CultureInfo.InvariantCulture)).AppendLine();
            }
            foreach (var item in character.GlamourerData)
            {
                sb.Append("GlamourerData for ").Append(item.Key).Append(": ").Append(!string.IsNullOrEmpty(item.Value)).AppendLine();
            }
            Logger.LogDebug("Chara data contained: {NewLine} {Data}", Environment.NewLine, sb.ToString());
        }

        return await PushManifestInternal(character, visibleCharacters, cancellationToken).ConfigureAwait(false);
    }
}
