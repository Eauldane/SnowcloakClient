using Snowcloak.API.Data;
using Snowcloak.API.Data.Comparer;
using Snowcloak.Interop.Ipc;
using Snowcloak.Configuration;
using Snowcloak.Configuration.Models;
using Snowcloak.PlayerData.Data;
using Snowcloak.PlayerData.Pairs;
using Snowcloak.Services.Mediator;
using System.Collections.Concurrent;
using System.Globalization;

namespace Snowcloak.Services;

public class PluginWarningNotificationService : IMediatorSubscriber
{
    private readonly ConcurrentDictionary<UserData, OptionalPluginWarning> _cachedOptionalPluginWarnings = new(UserDataComparer.Instance);
    private readonly IpcManager _ipcManager;
    private readonly SnowcloakConfigService _snowcloakConfigService;

    public SnowMediator Mediator { get; }
    
    public PluginWarningNotificationService(SnowcloakConfigService snowcloakConfigService, IpcManager ipcManager, SnowMediator mediator)
    {
        _snowcloakConfigService = snowcloakConfigService;
        _ipcManager = ipcManager;
        Mediator = mediator;
        Mediator.Subscribe<ClearProfileDataMessage>(this, message => ClearWarning(message.UserData));
        Mediator.Subscribe<DisconnectedMessage>(this, _ => _cachedOptionalPluginWarnings.Clear());
    }
    
    public void NotifyForMissingPlugins(UserData user, string playerName, IReadOnlyCollection<PlayerChanges> changes)
    {
        var warning = _cachedOptionalPluginWarnings.GetOrAdd(user, static _ => new());

        List<string> unavailablePluginsForData = [];
        var warnPositionals = changes.Contains(PlayerChanges.Positionals) && !warning.ShownHeelsWarning
            && TryAddUnavailablePlugin(unavailablePluginsForData, "Positionals", _ipcManager.GetStatus(IpcManager.HeelsIpcName));
        var warnMorphs = changes.Contains(PlayerChanges.Morphs) && !warning.ShownCustomizePlusWarning
            && TryAddUnavailablePlugin(unavailablePluginsForData, "Morphs", _ipcManager.GetStatus(IpcManager.CustomizePlusIpcName));

        var warnTitle = changes.Contains(PlayerChanges.Title) && !warning.ShownHonorificWarning
            && TryAddUnavailablePlugin(unavailablePluginsForData, "Title", _ipcManager.GetStatus(IpcManager.HonorificIpcName));

        var warnPet = changes.Contains(PlayerChanges.Pet) && !warning.ShowPetNicknamesWarning
            && TryAddUnavailablePlugin(unavailablePluginsForData, "Pet", _ipcManager.GetStatus(IpcManager.PetNamesIpcName));

        var warnMoodles = changes.Contains(PlayerChanges.Moodles) && !warning.ShownMoodlesWarning
            && TryAddUnavailablePlugin(unavailablePluginsForData, "Status displays", _ipcManager.GetStatus(IpcManager.MoodlesIpcName));

        if (unavailablePluginsForData.Count > 0 && !_snowcloakConfigService.Current.DisableOptionalPluginWarnings)
        {
            var title = "Unavailable optional plugins for {0}";
            var content = "Received data for {0} that needs optional plugins. Install, enable, or update {1} to experience their character fully.";
            Mediator.Publish(new NotificationMessage(string.Format(CultureInfo.InvariantCulture, title, playerName),
                string.Format(CultureInfo.InvariantCulture, content, playerName, string.Join(", ", unavailablePluginsForData)),
                NotificationType.Warning, TimeSpan.FromSeconds(10)));
            warning.ShownHeelsWarning |= warnPositionals;
            warning.ShownCustomizePlusWarning |= warnMorphs;
            warning.ShownHonorificWarning |= warnTitle;
            warning.ShowPetNicknamesWarning |= warnPet;
            warning.ShownMoodlesWarning |= warnMoodles;
        }
    }

    private static bool TryAddUnavailablePlugin(List<string> plugins, string displayName, IpcStatus status)
    {
        if (status.IsAvailable)
        {
            return false;
        }

        plugins.Add(string.Format(CultureInfo.InvariantCulture, "{0} ({1})", displayName, DescribeIpcReason(status)));
        return true;
    }

    private static string DescribeIpcReason(IpcStatus status)
        => status.State switch
        {
            IpcState.Missing => "missing",
            IpcState.Disabled => "disabled",
            IpcState.VersionMismatch => "unsupported version",
            IpcState.Error => "error",
            _ => "unavailable",
        };

    private void ClearWarning(UserData? user)
    {
        if (user == null)
        {
            _cachedOptionalPluginWarnings.Clear();
            return;
        }

        _cachedOptionalPluginWarnings.TryRemove(user, out _);
    }
}
