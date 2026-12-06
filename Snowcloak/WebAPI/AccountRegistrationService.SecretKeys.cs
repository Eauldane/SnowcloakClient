using Snowcloak.API.Dto.Account;
using Snowcloak.Configuration.Models;
using Snowcloak.Core.Accounts;
using Snowcloak.Core.PlayerData;
using System.Globalization;
using System.Net.Http.Json;

namespace Snowcloak.WebAPI;

public sealed partial class AccountRegistrationService
{
    public async Task<AccountOperationResult> LinkLocalSecretKey(string secretKey, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(secretKey);

        var normalizedSecretKey = NormalizeSecretKey(secretKey);
        if (!IsValidSecretKey(normalizedSecretKey))
        {
            return new AccountOperationResult
            {
                Success = false,
                ErrorMessage = "The selected secret key is not a valid hexadecimal key."
            };
        }

        using var request = await CreateAccountAuthorizedRequest(HttpMethod.Post, new Uri(GetApiBaseUri(), AccountKeyLinkRoute), token).ConfigureAwait(false);
        request.Content = JsonContent.Create(new LinkAccountKeyRequestDto
        {
            SecretKey = normalizedSecretKey
        });

        using var response = await _httpClient.SendAsync(request, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return new AccountOperationResult
            {
                Success = false,
                ErrorMessage = await ReadErrorAsync(response, token).ConfigureAwait(false)
            };
        }

        var payload = await response.Content.ReadFromJsonAsync<LinkAccountKeyReplyDto>(cancellationToken: token).ConfigureAwait(false);
        if (payload?.Success != true)
        {
            return new AccountOperationResult
            {
                Success = false,
                ErrorMessage = payload?.ErrorMessage ?? "Server returned an invalid secret key link response."
            };
        }

        MarkCurrentServerAccountLinked(payload.UserAccountId);
        return new AccountOperationResult
        {
            Success = true,
            Uid = payload.Uid,
            UserAccountId = payload.UserAccountId,
            SecretKeyCount = 1
        };
    }

    private void MarkCurrentServerAccountLinked(Guid? userAccountId)
    {
        var currentServer = _serverManager.CurrentServer;
        if (currentServer.AccountLinked && currentServer.UserAccountId == userAccountId)
        {
            return;
        }

        currentServer.AccountLinked = true;
        currentServer.UserAccountId = userAccountId;
        _serverManager.Save();
    }

    private int StoreRegisteredSecretKey(ServerStorage server, RegisterReplyDto reply)
    {
        if (string.IsNullOrWhiteSpace(reply.SecretKey))
        {
            throw new InvalidOperationException("Registration returned no secret key.");
        }

        var key = NormalizeSecretKey(reply.SecretKey);
        if (!IsValidSecretKey(key))
        {
            throw new InvalidOperationException("Registration returned an invalid secret key.");
        }

        var keyIdx = FindSecretKeyIndex(server, key);
        if (keyIdx == null)
        {
            keyIdx = GetNextSecretKeyIndex(server);
            server.SecretKeys.Add(keyIdx.Value, new SecretKey
            {
                FriendlyName = string.Format(CultureInfo.InvariantCulture, "{0} (registered {1:yyyy-MM-dd})", reply.UID, DateTime.Now),
                Key = key
            });
            _serverManager.Save();
        }
        return keyIdx.Value;
    }

    private AccountSecretKeyImportResult StoreAccountSecretKeys(ServerStorage server, IEnumerable<AccountSecretKeyDto> keys,
        string? preferredUid, CharacterIdentity? character = null)
    {
        var normalizedPreferredUid = string.IsNullOrWhiteSpace(preferredUid) ? string.Empty : preferredUid.Trim().ToUpperInvariant();
        int? assignmentKeyIdx = null;
        var assignmentRank = int.MinValue;
        var assignmentLastActivityUtc = DateTimeOffset.MinValue;
        var newKeyCount = 0;
        var totalKeyCount = 0;

        foreach (var accountKey in keys)
        {
            var secretKey = NormalizeSecretKey(accountKey.SecretKey);
            if (!IsValidSecretKey(secretKey))
            {
                continue;
            }

            totalKeyCount++;
            var keyIdx = FindSecretKeyIndex(server, secretKey);
            if (keyIdx == null)
            {
                keyIdx = GetNextSecretKeyIndex(server);
                server.SecretKeys.Add(keyIdx.Value, new SecretKey
                {
                    FriendlyName = BuildAccountSecretKeyName(accountKey),
                    Key = secretKey
                });
                newKeyCount++;
            }

            var candidateRank = AccountSecretKeySelectionPolicy.GetAssignmentRank(accountKey, normalizedPreferredUid);
            var candidateLastActivityUtc = AccountSecretKeySelectionPolicy.GetActivityTime(accountKey);
            if (candidateRank > assignmentRank
                || (candidateRank == assignmentRank && candidateLastActivityUtc > assignmentLastActivityUtc))
            {
                assignmentKeyIdx = keyIdx.Value;
                assignmentRank = candidateRank;
                assignmentLastActivityUtc = candidateLastActivityUtc;
            }
        }

        if (newKeyCount > 0)
            _serverManager.Save();

        if (character.HasValue && assignmentKeyIdx.HasValue)
        {
            _serverManager.AssignCharacterToSecretKey(server, character.Value, assignmentKeyIdx.Value, save: false);
        }

        if (character.HasValue && assignmentKeyIdx.HasValue)
        {
            _serverManager.Save();
        }

        return new AccountSecretKeyImportResult(totalKeyCount, newKeyCount);
    }

    private static string[] GetLocalSecretKeys(ServerStorage server)
    {
        return server.SecretKeys.Values
            .Select(key => NormalizeSecretKey(key.Key))
            .Where(IsValidSecretKey)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static int? FindSecretKeyIndex(ServerStorage server, string secretKey)
    {
        foreach (var item in server.SecretKeys)
        {
            if (string.Equals(NormalizeSecretKey(item.Value.Key), secretKey, StringComparison.Ordinal))
            {
                return item.Key;
            }
        }

        return null;
    }

    private static int GetNextSecretKeyIndex(ServerStorage server)
    {
        var index = 0;
        while (server.SecretKeys.ContainsKey(index))
            index = checked(index + 1);
        return index;
    }

    private static string BuildAccountSecretKeyName(AccountSecretKeyDto key)
    {
        var uid = string.IsNullOrWhiteSpace(key.Uid) ? "Account" : key.Uid.Trim().ToUpperInvariant();
        var source = string.Equals(key.Source, "uploaded", StringComparison.OrdinalIgnoreCase) ? "linked" : "generated";
        return string.Format(CultureInfo.InvariantCulture, "{0} account {1} key ({2:yyyy-MM-dd})", uid, source, key.CreatedAtUtc.LocalDateTime);
    }

    private static string NormalizeSecretKey(string secretKey)
    {
        return secretKey.Trim().ToUpperInvariant();
    }

    private static bool IsValidSecretKey(string secretKey)
    {
        return secretKey.Length == 64 && secretKey.All(char.IsAsciiHexDigit);
    }

    private sealed record AccountSecretKeyImportResult(int SecretKeyCount, int NewSecretKeyCount);
}
