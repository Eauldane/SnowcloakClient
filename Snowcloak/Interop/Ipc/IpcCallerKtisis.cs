using System.Text.Json.Nodes;
using CommonSync.Contracts;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;
using Dalamud.Plugin.Services;
using Snowcloak.Core.Appearance;

namespace Snowcloak.Interop.Ipc;

public sealed class IpcCallerKtisis(IDalamudPluginInterface plugin, IFramework framework) : IIpcCaller
{
    public const string Name = "Ktisis";
    private const string RequiredVersion = "IPC 1.0";
    private readonly ICallGateSubscriber<(int, int)> _version = plugin.GetIpcSubscriber<(int, int)>("Ktisis.ApiVersion");
    private readonly ICallGateSubscriber<bool> _posing = plugin.GetIpcSubscriber<bool>("Ktisis.IsPosing");
    private readonly ICallGateSubscriber<uint, Task<string?>> _save = plugin.GetIpcSubscriber<uint, Task<string?>>("Ktisis.SavePose");
    private readonly ICallGateSubscriber<uint, string, bool, bool, bool, Task<bool>> _load =
        plugin.GetIpcSubscriber<uint, string, bool, bool, bool, Task<bool>>("Ktisis.LoadPoseExtended");

    public IpcStatus Status { get; private set; } = IpcStatus.Missing(Name, IpcRole.Special, IpcCapability.Pose, RequiredVersion);
    public bool APIAvailable => Status.IsAvailable;

    public void CheckAPI()
    {
        if (!_version.HasFunction)
        {
            Status = IpcStatus.Missing(Name, IpcRole.Special, IpcCapability.Pose, RequiredVersion);
            return;
        }

        try
        {
            var (major, minor) = _version.InvokeFunc();
            var version = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"IPC {major}.{minor}");
            if (major != 1)
                Status = IpcStatus.VersionMismatch(Name, IpcRole.Special, IpcCapability.Pose, version, RequiredVersion);
            else if (_posing.HasFunction && _save.HasFunction && _load.HasFunction)
                Status = IpcStatus.Available(Name, IpcRole.Special, IpcCapability.Pose, version);
            else
                Status = IpcStatus.Error(Name, IpcRole.Special, IpcCapability.Pose, "Pose IPC is unavailable.", version, RequiredVersion);
        }
        catch (IpcNotReadyError)
        {
            Status = IpcStatus.Missing(Name, IpcRole.Special, IpcCapability.Pose, RequiredVersion);
        }
        catch (Exception error)
        {
            Status = IpcStatus.Error(Name, IpcRole.Special, IpcCapability.Pose, error.Message, requiredVersion: RequiredVersion);
        }
    }

    public async Task<GposeBody?> Capture(ushort index, Func<bool> current)
    {
        var source = await framework.RunOnTick<string?>(() =>
            current() && APIAvailable && _posing.InvokeFunc()
                ? _save.InvokeFunc(index)
                : Task.FromResult<string?>(null)).ConfigureAwait(false);
        if (source == null || JsonNode.Parse(source)?["Bones"] is not JsonObject { Count: > 0 } bones)
            return null;

        return GposeSourceCodec.Decode(new JsonObject { ["Bones"] = bones.DeepClone() }.ToJsonString()) with
        {
            ModelDifference = null,
            ModelAbsolute = null,
        };
    }

    public Task<bool> Apply(ushort index, GposeBody pose, Func<bool> current, bool requirePosing = true)
    {
        var source = GposeSourceCodec.Encode(new GposeBody(pose.Groups, null, null, null, null));
        return framework.RunOnTick<bool>(() =>
            current() && APIAvailable && (!requirePosing || _posing.InvokeFunc())
                ? _load.InvokeFunc(index, source, true, true, true)
                : Task.FromResult(false));
    }

    public void Dispose() { }
}
