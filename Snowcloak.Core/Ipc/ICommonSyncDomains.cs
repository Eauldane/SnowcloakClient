using Microsoft.Extensions.Logging;
using Snowcloak.PlayerData.Handlers;
using ObjectKind = Snowcloak.API.Data.Enum.ObjectKind;

namespace Snowcloak.Interop.Ipc;

public interface ICommonSyncDomains
{
    bool UsesPenumbraAndGlamourer { get; }
    bool AppearanceAvailable { get; }
    bool ResourceAvailable { get; }
    Task ApplyResourceAsync(ILogger logger, string owner, IGameObjectHandle target, ObjectKind kind, byte[]? document, Dictionary<string, string> paths, bool updateFiles, bool updateMetadata, Guid applicationId, CancellationToken token);
    Task ApplyAppearanceAsync(ILogger logger, string owner, IGameObjectHandle target, ObjectKind kind, byte[]? document, Guid applicationId, CancellationToken token);
    Task ApplyOptionalAsync(ILogger logger, string owner, IGameObjectHandle target, ObjectKind kind, Snowcloak.API.CommonSync.SyncDomain domain, byte[]? document, Guid applicationId, CancellationToken token);
    Task<string?> RedrawAsync(ILogger logger, string owner, IGameObjectHandle target, ObjectKind kind, Guid applicationId, Action? onRedraw, CancellationToken token, bool replayAppearance = true);
    Task ReleaseAsync(string owner);
}
