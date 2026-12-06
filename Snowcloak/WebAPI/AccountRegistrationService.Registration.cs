using Snowcloak.API.Dto.Account;
using Snowcloak.API.Routes;
using Snowcloak.Configuration.Models;
using Snowcloak.Services.ServerConfiguration;
using Snowcloak.Utils;
using System.Net.Http.Json;

namespace Snowcloak.WebAPI;

public sealed partial class AccountRegistrationService
{
    private readonly Dictionary<string, RegisterReplyDto> _pendingPasswordAccountRegistrations = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _registrationLock = new(1, 1);

    public Task<RegisterReplyDto> RegisterAccount(CancellationToken token)
        => RegisterAccount(_serverManager.CurrentServer, token);

    public async Task<RegisterReplyDto> RegisterAccount(ServerStorage server, CancellationToken token)
    {
        var serviceUri = server.ServerUri;
        var serviceName = server.ServerName;
        var postUri = SnowAuth.AuthRegisterV2FullPath(ServiceAddress.ToHttpUri(serviceUri));
        await _registrationLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var secretKey = _serverManager.GetPendingRegistration(serviceUri) ?? GenerateSecretKey();
            if (!IsValidSecretKey(secretKey))
                throw new InvalidDataException("The pending registration key is invalid.");
            _serverManager.SavePendingRegistration(serviceUri, secretKey);
            var hashedSecretKey = secretKey.GetHash256();

            using var content = new FormUrlEncodedContent([
                new("hashedSecretKey", hashedSecretKey)
            ]);
            using var result = await _httpClient.PostAsync(postUri, content, token).ConfigureAwait(false);
            if (!result.IsSuccessStatusCode)
            {
                return new RegisterReplyDto
                {
                    Success = false,
                    ErrorMessage = await ReadErrorAsync(result, token).ConfigureAwait(false)
                        + " Registration hit an error partway through - please retry."
                };
            }

            var response = await result.Content.ReadFromJsonAsync<RegisterReplyV2Dto>(token).ConfigureAwait(false)
                ?? throw new System.Text.Json.JsonException("Missing registration response.");
            if (response.Success && string.IsNullOrWhiteSpace(response.UID))
                throw new System.Text.Json.JsonException("Missing registered UID.");

            var reply = new RegisterReplyDto
            {
                Success = response.Success,
                ErrorMessage = response.Success ? response.ErrorMessage
                    : response.ErrorMessage + " Registration hit an error partway through - please retry.",
                UID = response.UID,
                SecretKey = secretKey
            };
            if (reply.Success)
            {
                var serverIndex = Array.FindIndex(_serverManager.GetServerApiUrls(), uri =>
                    ServiceAddress.Equivalent(uri, serviceUri));
                var destination = serverIndex >= 0 ? _serverManager.GetServerByIndex(serverIndex)
                    : new ServerStorage { ServerUri = serviceUri, ServerName = serviceName };
                StoreRegisteredSecretKey(destination, reply);
                if (serverIndex < 0)
                    _serverManager.AddServer(destination);
                _serverManager.CompleteRegistration(serviceUri);
            }
            return reply;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            return new RegisterReplyDto
            {
                Success = false,
                ErrorMessage = "Registration hit an error partway through - please retry"
            };
        }
        finally
        {
            _registrationLock.Release();
        }
    }

    public async Task<AccountOperationResult> CreateAccountWithPassword(string username, string password, CancellationToken token,
        Action<string>? reportProgress = null)
    {
        var server = _serverManager.CurrentServer;
        var service = server.ServerUri;
        var registrationService = ServiceAddress.Normalize(service);
        var character = await _dalamudUtilService.GetCurrentCharacterIdentityAsync().ConfigureAwait(false);
        EnsureCurrentService(server, service);
        if (!character.IsValid)
            return new AccountOperationResult { Success = false, ErrorMessage = "Unable to identify the current character." };
        if (!_pendingPasswordAccountRegistrations.TryGetValue(registrationService, out var register))
        {
            reportProgress?.Invoke("Registering a character key...");
            register = await RegisterAccount(server, token).ConfigureAwait(false);
            if (!register.Success)
            {
                return new AccountOperationResult
                {
                    Success = false,
                    ErrorMessage = string.IsNullOrWhiteSpace(register.ErrorMessage)
                        ? "Secret-key registration failed."
                        : register.ErrorMessage
                };
            }

            _pendingPasswordAccountRegistrations[registrationService] = register;
        }

        reportProgress?.Invoke("Character key registered. Creating your user account...");
        AccountOperationResult result;
        var standaloneKeyAssigned = false;
        try
        {
            EnsureCurrentService(server, service);
            if (character != await _dalamudUtilService.GetCurrentCharacterIdentityAsync().ConfigureAwait(false))
                throw new InvalidOperationException("The character changed during account setup.");
            EnsureCurrentService(server, service);
            var keyIndex = StoreRegisteredSecretKey(server, register);
            _serverManager.AssignCharacterToSecretKey(server, character, keyIndex);
            standaloneKeyAssigned = true;
            result = await AttachPasswordToCurrentAccount(username, password, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or System.Text.Json.JsonException)
        {
            result = new AccountOperationResult { Success = false, ErrorMessage = ex.Message };
        }
        if (!result.Success)
        {
            result.StandaloneKeyReady = true;
            result.StandaloneKeyAssigned = standaloneKeyAssigned;
            result.Uid = register.UID ?? string.Empty;
            result.SecretKeyCount = 1;
            result.NewSecretKeyCount = 1;
            result.ErrorMessage = "Secret-key registration succeeded, but password account setup failed: " + result.ErrorMessage;
            return result;
        }

        _pendingPasswordAccountRegistrations.Remove(registrationService);
        return result;
    }

}
