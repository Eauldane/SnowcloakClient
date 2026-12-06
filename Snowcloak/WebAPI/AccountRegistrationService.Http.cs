using Microsoft.Extensions.Logging;
using Snowcloak.API.Dto;
using Snowcloak.API.Dto.Account;
using Snowcloak.API.Routes;
using Snowcloak.Configuration.Models;
using Snowcloak.Services.ServerConfiguration;
using Snowcloak.Utils;
using Snowcloak.WebAPI.SignalR;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Snowcloak.WebAPI;

public sealed partial class AccountRegistrationService
{
    private static readonly Action<ILogger, Exception?> LogAccountKeyTokenFallback =
        LoggerMessage.Define(LogLevel.Debug, new EventId(1, nameof(LogAccountKeyTokenFallback)),
            "Unable to authorise account request with the current character key; trying saved account keys");
    private async Task<HttpRequestMessage> CreateAuthorizedRequest(HttpMethod method, Uri uri, CancellationToken token)
    {
        var server = _serverManager.CurrentServer;
        var serviceUri = server.ServerUri;
        var jwt = await _tokenProvider.GetAuthToken(token).ConfigureAwait(false);
        EnsureCurrentService(server, serviceUri);
        if (string.IsNullOrWhiteSpace(jwt))
        {
            throw new InvalidOperationException("No authentication token available.");
        }

        return CreateBearerRequest(method, uri, jwt);
    }

    private void EnsureCurrentService(ServerStorage server, string serviceUri)
    {
        if (!ReferenceEquals(server, _serverManager.CurrentServer)
            || !string.Equals(server.ServerUri, serviceUri, StringComparison.Ordinal))
            throw new InvalidOperationException("The selected service changed during account setup. Change it back to continue.");
    }

    private async Task<HttpRequestMessage> CreateAccountAuthorizedRequest(HttpMethod method, Uri uri, CancellationToken token)
    {
        var server = _serverManager.CurrentServer;
        var serviceUri = server.ServerUri;
        try
        {
            return await CreateAuthorizedRequest(method, uri, token).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            EnsureCurrentService(server, serviceUri);
            LogAccountKeyTokenFallback(_logger, ex);
        }

        var jwt = await GetTokenForAnyLocalSecretKeyAsync(token).ConfigureAwait(false);
        EnsureCurrentService(server, serviceUri);
        if (string.IsNullOrWhiteSpace(jwt))
        {
            throw new InvalidOperationException("No saved account-linked secret key could authorize the request.");
        }

        return CreateBearerRequest(method, uri, jwt);
    }

    private async Task<string?> GetTokenForAnyLocalSecretKeyAsync(CancellationToken token)
    {
        var server = _serverManager.CurrentServer;
        var serviceUri = server.ServerUri;
        var charaIdent = await _dalamudUtilService.GetPlayerNameHashedAsync().ConfigureAwait(false);
        EnsureCurrentService(server, serviceUri);
        if (string.IsNullOrWhiteSpace(charaIdent))
        {
            return null;
        }

        var tokenUri = SnowAuth.AuthV2FullPath(GetApiBaseUri());
        foreach (var secretKey in GetLocalSecretKeys(server))
        {
            using var content = new FormUrlEncodedContent([
                new("auth", secretKey.GetHash256()),
                new("charaIdent", charaIdent)
            ]);
            using var response = await _httpClient.PostAsync(tokenUri, content, token).ConfigureAwait(false);
            EnsureCurrentService(server, serviceUri);
            if (!response.IsSuccessStatusCode)
            {
                continue;
            }

            var payload = await response.Content.ReadFromJsonAsync<AuthReplyDto>(cancellationToken: token).ConfigureAwait(false);
            EnsureCurrentService(server, serviceUri);
            var authToken = string.IsNullOrWhiteSpace(payload?.AccessTokens.AuthToken) ? payload?.Token : payload.AccessTokens.AuthToken;
            if (!string.IsNullOrWhiteSpace(authToken)
                && IsExpectedAccountToken(authToken, server.UserAccountId))
            {
                return authToken;
            }
        }

        return null;
    }

    private static bool IsExpectedAccountToken(string jwt, Guid? expectedAccountId)
    {
        try
        {
            var token = new JwtSecurityTokenHandler().ReadJwtToken(jwt);
            var accountIdClaim = token.Claims.SingleOrDefault(c => string.Equals(c.Type, "user_account_id", StringComparison.Ordinal))?.Value;
            return Guid.TryParse(accountIdClaim, out var accountId)
                   && (!expectedAccountId.HasValue || accountId == expectedAccountId.Value);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static HttpRequestMessage CreateBearerRequest(HttpMethod method, Uri uri, string jwt)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        return request;
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken token)
    {
        var responseText = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        responseText = responseText.Trim().Trim('"');
        return string.IsNullOrWhiteSpace(responseText)
            ? $"Request failed ({(int)response.StatusCode})."
            : responseText;
    }

    private Uri GetApiBaseUri()
        => ServiceAddress.ToHttpUri(_serverManager.CurrentApiUrl);
}
