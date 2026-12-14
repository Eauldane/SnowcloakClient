using Microsoft.Extensions.Logging;
using Snowcloak.Core.Scheduling;
using Snowcloak.Game.Scheduling;
using Snowcloak.PlayerData.Data;
using Snowcloak.Services.Mediator;
using Snowcloak.Configuration.Models;

namespace Snowcloak.Interop.Ipc;

public sealed partial class IpcManager : DisposableMediatorSubscriberBase
{
    public const string CustomizePlusIpcName = "CustomizePlus";
    public const string HeelsIpcName = "Heels";
    public const string HonorificIpcName = "Honorific";
    public const string MoodlesIpcName = "Moodles";
    public const string PetNamesIpcName = "PetNames";

    private readonly Dictionary<string, IpcStatus> _statusByName = new(StringComparer.Ordinal);
    private readonly IIpcCaller[] _ipcCallers;
    private readonly IFrameTickHandle _tick;
    private bool _requiredIpcAvailable;
    private bool _shownResourceUnavailable;
    private bool _shownAppearanceUnavailable;

    public IpcManager(ILogger<IpcManager> logger, SnowMediator mediator,
        IPenumbraIpc penumbraIpc, IGlamourerIpc glamourerIpc, ICustomizePlusIpc customizeIpc, IHeelsIpc heelsIpc,
        IHonorificIpc honorificIpc, IMoodlesIpc moodlesIpc, IPetNamesIpc ipcCallerPetNames, IpcCallerBrio ipcCallerBrio,
        IFrameScheduler frameScheduler, CommonSyncDomains domains, IpcCallerKtisis ktisis) : base(logger, mediator)
    {
        Domains = domains;
        CustomizePlus = customizeIpc;
        Heels = heelsIpc;
        Glamourer = glamourerIpc;
        Penumbra = penumbraIpc;
        Honorific = honorificIpc;
        Moodles = moodlesIpc;
        PetNames = ipcCallerPetNames;
        Brio = ipcCallerBrio;
        _ipcCallers =
        [
            Penumbra,
            Glamourer,
            CustomizePlus,
            Heels,
            Honorific,
            Moodles,
            PetNames,
            Brio,
            ktisis,
        ];

        _tick = frameScheduler.Register("IpcApiCheck", TickInterval.EveryMilliseconds(200), TickPriority.High, PeriodicApiStateCheck,
            FrameGates.Dead, FrameGates.Zoning, FrameGates.Cutscene);

        try
        {
            PeriodicApiStateCheck();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to check for some IPC, plugin not installed?");
        }
    }

    protected override void Dispose(bool disposing)
    {
        _tick.Dispose();
        base.Dispose(disposing);
    }

    public bool Initialized => Domains.ResourceAvailable && Domains.AppearanceAvailable;

    public CommonSyncDomains Domains { get; }

    public ICustomizePlusIpc CustomizePlus { get; init; }
    public IHonorificIpc Honorific { get; init; }
    public IHeelsIpc Heels { get; init; }
    public IGlamourerIpc Glamourer { get; }
    public IPenumbraIpc Penumbra { get; }
    public IMoodlesIpc Moodles { get; }
    public IPetNamesIpc PetNames { get; }

    public IpcCallerBrio Brio { get; }

    public IReadOnlyList<IpcStatus> GetStatuses()
        => _ipcCallers.Select(caller => caller.Status).ToArray();

    public IReadOnlyList<IpcStatus> GetRequiredStatuses() =>
    [
        Domains.AppearanceAvailable ? IpcStatus.Available("Appearance", IpcRole.Required, IpcCapability.Appearance, Domains.ProviderName("appearance", "Glamourer"))
            : IpcStatus.Missing("Appearance", IpcRole.Required, IpcCapability.Appearance),
        Domains.ResourceAvailable ? IpcStatus.Available("Resource", IpcRole.Required, IpcCapability.ModFiles | IpcCapability.MetaManipulations | IpcCapability.Redraw, Domains.ProviderName("resources", "Penumbra"))
            : IpcStatus.Missing("Resource", IpcRole.Required, IpcCapability.ModFiles | IpcCapability.MetaManipulations | IpcCapability.Redraw),
    ];

    public IReadOnlyList<IpcStatus> GetOptionalStatuses()
        => GetStatuses().Where(status => status.Role == IpcRole.Optional).Select(status => GetStatus(status.Name)).ToArray();

    public IpcStatus GetStatus(string ipcName)
    {
        var legacy = _statusByName.TryGetValue(ipcName, out var status) ? status : _ipcCallers.Select(caller => caller.Status).First(s => s.Name == ipcName);
        var domain = ipcName switch { CustomizePlusIpcName => Snowcloak.API.CommonSync.SyncDomain.Morphs, HeelsIpcName => Snowcloak.API.CommonSync.SyncDomain.Positionals, HonorificIpcName => Snowcloak.API.CommonSync.SyncDomain.Title, PetNamesIpcName => Snowcloak.API.CommonSync.SyncDomain.Pet, MoodlesIpcName => Snowcloak.API.CommonSync.SyncDomain.StatusDisplays, _ => (Snowcloak.API.CommonSync.SyncDomain?)null };
        if (!domain.HasValue) return legacy;
        return Domains.OptionalAvailable(domain.Value) ? IpcStatus.Available(domain.Value.ToString(), IpcRole.Optional, legacy.Capabilities, Domains.ProviderName(Snowcloak.API.CommonSync.OptionalState.Id(domain.Value), legacy.Name))
            : IpcStatus.Missing(domain.Value.ToString(), IpcRole.Optional, legacy.Capabilities);
    }

    public IReadOnlyList<IpcStatus> GetUnavailableOptionalStatusesForChanges(CharacterDataChangeSet changes)
    {
        ArgumentNullException.ThrowIfNull(changes);

        List<IpcStatus> statuses = [];
        AddUnavailableStatusForChange(statuses, changes, PlayerChanges.Morphs, CustomizePlusIpcName);
        AddUnavailableStatusForChange(statuses, changes, PlayerChanges.Positionals, HeelsIpcName);
        AddUnavailableStatusForChange(statuses, changes, PlayerChanges.Title, HonorificIpcName);
        AddUnavailableStatusForChange(statuses, changes, PlayerChanges.Moodles, MoodlesIpcName);
        AddUnavailableStatusForChange(statuses, changes, PlayerChanges.Pet, PetNamesIpcName);
        return statuses;
    }

    private void PeriodicApiStateCheck()
    {
        foreach (var caller in _ipcCallers)
        {
            caller.CheckAPI();
        }

        if (!Domains.UsesNativeResources) Penumbra.CheckModDirectory();
        if (Domains.Coordinator.DiscoveryComplete)
        {
            WarnUnavailable("Resource", Domains.ResourceAvailable, ref _shownResourceUnavailable);
            WarnUnavailable("Appearance", Domains.AppearanceAvailable, ref _shownAppearanceUnavailable);
        }

        foreach (var caller in _ipcCallers)
        {
            ReportApiState(caller.Status);
        }

        var requiredIpcAvailable = Initialized;
        if (_requiredIpcAvailable != requiredIpcAvailable)
        {
            _requiredIpcAvailable = requiredIpcAvailable;
            Mediator.Publish(new RequiredIpcAvailabilityChangedMessage(requiredIpcAvailable));
        }
    }

    private void WarnUnavailable(string domain, bool available, ref bool shown)
    {
        if (available) { shown = false; return; }
        if (shown) return;
        shown = true;
        Mediator.Publish(new NotificationMessage($"{domain} provider unavailable", $"No {domain.ToLowerInvariant()} provider is available.", NotificationType.Error));
    }

    private void ReportApiState(IpcStatus status)
    {
        if (!_statusByName.TryGetValue(status.Name, out var previous))
        {
            _statusByName[status.Name] = status;
            return;
        }

        if (previous == status) return;
        if (status.Name == "Penumbra") Domains.InvalidateLegacy("resources");
        if (status.Name == "Glamourer") Domains.InvalidateLegacy("appearance");
        if (status.Name == IpcCallerKtisis.Name) Domains.InvalidateLegacy("ktisis");
        var domain = status.Name switch { CustomizePlusIpcName => "morphs", HeelsIpcName => "positionals", HonorificIpcName => "title", PetNamesIpcName => "pet", MoodlesIpcName => "status-displays", "Brio" => "gpose-pose", _ => null };
        if (domain != null) { Domains.InvalidateLegacy(domain); if (domain == "gpose-pose") Domains.InvalidateLegacy("gpose-world"); }

        _statusByName[status.Name] = status;
        Mediator.Publish(new IpcStatusChangedMessage(status));

        if (status.Role == IpcRole.Optional && previous.IsAvailable != status.IsAvailable)
        {
            Mediator.Publish(new OptionalIpcAvailabilityChangedMessage(status.Name, status.IsAvailable));
        }
    }

    private void AddUnavailableStatusForChange(List<IpcStatus> statuses, CharacterDataChangeSet changes, PlayerChanges change, string ipcName)
    {
        if (!changes.ContainsAny(change))
        {
            return;
        }

        var status = GetStatus(ipcName);
        if (!status.IsAvailable)
        {
            statuses.Add(status);
        }
    }
}
