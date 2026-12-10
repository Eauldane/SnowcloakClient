using Dalamud.Game.Chat;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Plugin.Services;
using ElezenTools.Services;
using ElezenTools.UI;
using Snowcloak.API.Data;
using Snowcloak.Configuration;
using Snowcloak.PlayerData.Pairs;
using Snowcloak.Utils;
using Snowcloak.WebAPI;

namespace Snowcloak.Services;

public sealed class GameChatVanityColourService : IDisposable
{
    private readonly ApiController _apiController;
    private readonly IChatGui _chatGui;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly PairManager _pairManager;
    private readonly SnowcloakConfigService _snowcloakConfig;

    public GameChatVanityColourService(IChatGui chatGui, DalamudUtilService dalamudUtil,
        PairManager pairManager, ApiController apiController, SnowcloakConfigService snowcloakConfig)
    {
        _chatGui = chatGui;
        _dalamudUtil = dalamudUtil;
        _pairManager = pairManager;
        _apiController = apiController;
        _snowcloakConfig = snowcloakConfig;
        _chatGui.ChatMessage += HandleIncomingGameChatMessage;
    }

    public void Dispose()
    {
        _chatGui.ChatMessage -= HandleIncomingGameChatMessage;
    }

    private void HandleIncomingGameChatMessage(IHandleableChatMessage chatMessage)
    {
        if (chatMessage.IsHandled || !_snowcloakConfig.Current.ApplyVanityColoursToGameChat)
        {
            return;
        }

        if (chatMessage is not IMutableChatMessage mutableChatMessage)
        {
            return;
        }

        var sender = ResolveGameChatSender(chatMessage.Sender);
        if (sender == null || sender.SuppressedVanityColours.HasFlag(VanityColourSuppression.GameChat)
            || !ElezenStrings.TryBuildColours(sender.DisplayColour, sender.DisplayGlowColour, out var colours))
        {
            return;
        }

        var colouredSender = BuildVanityColouredSender(chatMessage.Sender, colours);
        if (colouredSender != null)
        {
            mutableChatMessage.Sender = colouredSender;
        }
    }

    private UserData? ResolveGameChatSender(SeString sender)
    {
        var players = sender.Payloads.OfType<PlayerPayload>()
            .DistinctBy(player => (player.PlayerName, player.World.RowId)).ToArray();
        var local = _dalamudUtil.GetCurrentCharacterIdentity();
        var pairs = _pairManager.GetOnlineUserPairs();

        if (players.Length != 0)
        {
            if (players.Length != 1)
                return null;

            var player = players[0];
            if (local.IsValid && player.World.RowId == local.HomeWorldId
                && string.Equals(player.PlayerName, local.Name, StringComparison.Ordinal))
            {
                return _apiController.CurrentUser;
            }

            if (string.IsNullOrWhiteSpace(player.PlayerName) || player.World.RowId == 0
                || !_dalamudUtil.TryGetIdentByNameWorld(player.PlayerName, player.World.RowId, out var ident))
            {
                return null;
            }

            var matchesByIdent = pairs.Where(pair => string.Equals(pair.Ident, ident, StringComparison.Ordinal)).Take(2).ToArray();
            return matchesByIdent.Length == 1 ? matchesByIdent[0].UserData : null;
        }

        var name = NormalizeChatSenderName(sender.TextValue);
        if (name.Length == 0)
            return null;

        var localMatches = local.IsValid
            && string.Equals(name, NormalizeChatSenderName(local.Name), StringComparison.OrdinalIgnoreCase);
        var matchesByName = pairs
            .Where(pair => string.Equals(name, NormalizeChatSenderName(pair.GetPlayerName()), StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();

        if (localMatches)
            return matchesByName.Length == 0 ? _apiController.CurrentUser : null;

        return matchesByName.Length == 1 ? matchesByName[0].UserData : null;
    }

    private static SeString? BuildVanityColouredSender(SeString sender, ElezenStrings.Colour colours)
    {
        if (sender.Payloads.Count == 0)
        {
            return string.IsNullOrWhiteSpace(sender.TextValue)
                ? null
                : ElezenStrings.BuildColouredString(sender.TextValue, colours);
        }

        var builder = new SeStringBuilder();
        builder.Append(ElezenStrings.BuildColourStartString(colours));
        builder.Append(sender);
        builder.Append(ElezenStrings.BuildColourEndString(colours));
        return builder.Build();
    }

    private static string NormalizeChatSenderName(string? rawSender)
    {
        if (string.IsNullOrWhiteSpace(rawSender))
        {
            return string.Empty;
        }

        var sender = rawSender.Trim();
        if (sender.StartsWith("From ", StringComparison.OrdinalIgnoreCase))
        {
            sender = sender[5..];
        }
        else if (sender.StartsWith("To ", StringComparison.OrdinalIgnoreCase))
        {
            sender = sender[3..];
        }

        return sender.Trim(' ', '<', '>', '[', ']', '(', ')');
    }
}
