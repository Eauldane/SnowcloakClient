using Snowcloak.API.Dto.Account;
using Snowcloak.API.Protocol;
using System.Net.Http.Json;

namespace Snowcloak.WebAPI;

public sealed partial class AccountRegistrationService
{
    public async Task<AccountOperationResult> LoginWithPassword(string username, string password, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(username);
        ArgumentNullException.ThrowIfNull(password);

        var server = _serverManager.CurrentServer;
        var serviceUri = server.ServerUri;
        var character = await _dalamudUtilService.GetCurrentCharacterIdentityAsync().ConfigureAwait(false);
        EnsureCurrentService(server, serviceUri);
        if (!character.IsValid)
        {
            return new AccountOperationResult
            {
                Success = false,
                ErrorMessage = "Unable to identify the current character."
            };
        }

        var payload = new PasswordLoginRequestDto
        {
            Username = username.Trim(),
            Password = password,
            CharaIdent = CharacterIdentityProtocol.FromContentId(character.ContentId)
        };

        using var response = await _httpClient.PostAsJsonAsync(new Uri(GetApiBaseUri(), PasswordLoginRoute), payload, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return new AccountOperationResult
            {
                Success = false,
                ErrorMessage = await ReadErrorAsync(response, token).ConfigureAwait(false)
            };
        }

        var account = await response.Content.ReadFromJsonAsync<AccountAuthReplyDto>(cancellationToken: token).ConfigureAwait(false);
        if (account == null || !account.Success)
        {
            return new AccountOperationResult
            {
                Success = false,
                ErrorMessage = account?.ErrorMessage ?? "Server returned an invalid account login response."
            };
        }

        EnsureCurrentService(server, serviceUri);
        var imported = StoreAccountSecretKeys(server, account.SecretKeys, account.Uid, character);
        MarkCurrentServerAccountLinked(account.UserAccountId);
        return new AccountOperationResult
        {
            Success = true,
            Uid = account.Uid,
            UserAccountId = account.UserAccountId,
            SecretKeyCount = imported.SecretKeyCount,
            NewSecretKeyCount = imported.NewSecretKeyCount
        };
    }

    public async Task<AccountOperationResult> AttachPasswordToCurrentAccount(string username, string password, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(username);
        ArgumentNullException.ThrowIfNull(password);
        var server = _serverManager.CurrentServer;
        var serviceUri = server.ServerUri;

        using var request = await CreateAuthorizedRequest(HttpMethod.Post, new Uri(GetApiBaseUri(), AccountPasswordRoute), token).ConfigureAwait(false);
        request.Content = JsonContent.Create(new AttachPasswordRequestDto
        {
            Username = username.Trim(),
            Password = password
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

        var account = await response.Content.ReadFromJsonAsync<AccountAuthReplyDto>(cancellationToken: token).ConfigureAwait(false);
        if (account == null || !account.Success)
        {
            return new AccountOperationResult
            {
                Success = false,
                ErrorMessage = account?.ErrorMessage ?? "Server returned an invalid account setup response."
            };
        }

        EnsureCurrentService(server, serviceUri);
        var imported = StoreAccountSecretKeys(server, account.SecretKeys, account.Uid);
        MarkCurrentServerAccountLinked(account.UserAccountId);

        return new AccountOperationResult
        {
            Success = true,
            Uid = account.Uid,
            UserAccountId = account.UserAccountId,
            SecretKeyCount = imported.SecretKeyCount,
            NewSecretKeyCount = imported.NewSecretKeyCount
        };
    }

    public async Task<AccountOperationResult> CreateAccountUid(CancellationToken token)
    {
        var server = _serverManager.CurrentServer;
        var serviceUri = server.ServerUri;
        var character = await _dalamudUtilService.GetCurrentCharacterIdentityAsync().ConfigureAwait(false);
        EnsureCurrentService(server, serviceUri);
        using var request = await CreateAccountAuthorizedRequest(HttpMethod.Post, new Uri(GetApiBaseUri(), AccountUidRoute), token).ConfigureAwait(false);
        using var response = await _httpClient.SendAsync(request, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return new AccountOperationResult
            {
                Success = false,
                ErrorMessage = await ReadErrorAsync(response, token).ConfigureAwait(false)
            };
        }

        var account = await response.Content.ReadFromJsonAsync<AccountUidReplyDto>(cancellationToken: token).ConfigureAwait(false);
        if (account == null || !account.Success)
        {
            return new AccountOperationResult
            {
                Success = false,
                ErrorMessage = account?.ErrorMessage ?? "Server returned an invalid account UID response."
            };
        }

        EnsureCurrentService(server, serviceUri);
        var imported = StoreAccountSecretKeys(server, account.SecretKeys, account.Uid, character);
        MarkCurrentServerAccountLinked(account.UserAccountId);
        return new AccountOperationResult
        {
            Success = true,
            Uid = account.Uid,
            UserAccountId = account.UserAccountId,
            SecretKeyCount = imported.SecretKeyCount,
            NewSecretKeyCount = imported.NewSecretKeyCount
        };
    }
}
