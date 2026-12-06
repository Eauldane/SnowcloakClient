using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Utility;
using ElezenTools.Core.Async;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Dto.Account;
using Snowcloak.Configuration.Models;
using Snowcloak.Services.ServerConfiguration;
using Snowcloak.WebAPI;
using Snowcloak.Core.PlayerData;

namespace Snowcloak.UI.Components.Account;

public sealed class CharacterKeyAssignmentFlow
{
    private readonly ILogger _logger;
    private readonly ServerRegistry _serverRegistry;
    private readonly ApiController _apiController;
    private readonly AsyncOp<RegisterReplyDto> _operation = new();

    private ServerStorage? _server;
    private string _serverUri = string.Empty;
    private string? _invalidSecretKey;
    private CharacterIdentity _character;
    private bool _removeInvalidSecretKey;
    private int? _invalidSecretKeyIdx;
    private string _successMessage = string.Empty;
    private string _failureLogMessage = "Registration failed";
    private string? _message;
    private bool _success;

    public CharacterKeyAssignmentFlow(ILogger logger, ServerRegistry serverRegistry, ApiController apiController)
    {
        _logger = logger;
        _serverRegistry = serverRegistry;
        _apiController = apiController;
    }

    public bool IsRunning => _operation.IsRunning;

    public void Begin(ServerStorage server, string playerName, uint worldId, bool removeInvalidSecretKey,
        int? invalidSecretKeyIdx, Func<CancellationToken, Task<RegisterReplyDto>> registrationFunc,
        string successMessage, string failureLogMessage)
    {
        _server = server;
        _serverUri = server.ServerUri;
        _character = _serverRegistry.GetCurrentCharacterIdentity();
        if (!_character.IsValid
            || !string.Equals(_character.Name, playerName, StringComparison.Ordinal)
            || _character.HomeWorldId != worldId)
            throw new InvalidOperationException("The character changed before key registration started.");
        _removeInvalidSecretKey = removeInvalidSecretKey;
        _invalidSecretKeyIdx = invalidSecretKeyIdx;
        _invalidSecretKey = invalidSecretKeyIdx.HasValue && server.SecretKeys.TryGetValue(invalidSecretKeyIdx.Value, out var invalidKey)
            ? invalidKey.Key : null;
        _successMessage = successMessage;
        _failureLogMessage = failureLogMessage;
        _message = null;
        _success = false;
        _ = _operation.Run(() => registrationFunc(CancellationToken.None));
    }

    public void DrawStatus()
    {
        ConsumeOperation();

        if (IsRunning)
        {
            ImGui.TextUnformatted("Waiting for the server...");
        }
        else if (!_message.IsNullOrEmpty())
        {
            if (!_success)
                ImGui.TextColored(ImGuiColors.DalamudYellow, _message);
            else
                ImGui.TextWrapped(_message);
        }
    }

    private void ConsumeOperation()
    {
        if (!_operation.IsCompleted)
            return;

        if (_operation.Faulted)
        {
            _logger.LogWarning("{msg}: {err}", _failureLogMessage, _operation.Error);
            _success = false;
            _message = "An unknown error occured. Please try again later.";
        }
        else
        {
            var reply = _operation.Result;
            if (reply is { Success: true } && _server != null)
            {
                try
                {
                    var serverIndex = Array.FindIndex(_serverRegistry.GetServerApiUrls(), uri => uri == _serverUri);
                    if (_server.ServerUri != _serverUri || _serverRegistry.GetCurrentCharacterIdentity() != _character
                        || serverIndex < 0 || !ReferenceEquals(_serverRegistry.GetServerByIndex(serverIndex), _server))
                        throw new InvalidOperationException("The service or character changed during registration.");
                    AssignRegisteredKeyToCurrentCharacter(_server, _character, reply, _removeInvalidSecretKey, _invalidSecretKeyIdx);
                    _serverRegistry.Save();
                    if (ReferenceEquals(_server, _serverRegistry.CurrentServer))
                        _ = _apiController.CreateConnections();
                    _success = true;
                    _message = _successMessage;
                }
                catch (InvalidOperationException)
                {
                    _success = false;
                    _message = "The new key was saved to its service. Check the character assignments and select the saved key.";
                }
            }
            else
            {
                _logger.LogWarning("{msg}: {err}", _failureLogMessage, reply?.ErrorMessage);
                _success = false;
                _message = reply?.ErrorMessage.IsNullOrEmpty() == false
                    ? reply.ErrorMessage
                    : "An unknown error occured. Please try again later.";
            }
        }

        _operation.Reset();
    }

    private void AssignRegisteredKeyToCurrentCharacter(ServerStorage server, CharacterIdentity character,
        RegisterReplyDto reply, bool removeInvalidSecretKey, int? invalidSecretKeyIdx)
    {
        var savedKey = server.SecretKeys.Single(item =>
            string.Equals(item.Value.Key.Trim(), reply.SecretKey?.Trim(), StringComparison.OrdinalIgnoreCase));
        var newSecretKeyIdx = savedKey.Key;
        _serverRegistry.AssignCharacterToSecretKey(server, character, newSecretKeyIdx, save: false);
        if (removeInvalidSecretKey && invalidSecretKeyIdx.HasValue && invalidSecretKeyIdx.Value != newSecretKeyIdx
            && server.SecretKeys.TryGetValue(invalidSecretKeyIdx.Value, out var invalidKey) && invalidKey.Key == _invalidSecretKey
            && !server.Authentications.Any(a => a.SecretKeyIdx == invalidSecretKeyIdx.Value))
        {
            server.SecretKeys.Remove(invalidSecretKeyIdx.Value);
        }
    }
}
