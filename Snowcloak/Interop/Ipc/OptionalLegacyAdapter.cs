using System.Text;
using CommonSync.Contracts;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Snowcloak.API.CommonSync;
using Snowcloak.Core.Appearance;

namespace Snowcloak.Interop.Ipc;

public sealed class OptionalLegacyAdapter(IDalamudPluginInterface plugin, IFramework framework, IObjectTable objects,
    ICustomizePlusIpc morphs, IHonorificIpc title, IPetNamesIpc pet, IHeelsIpc positionals, IpcCallerBrio gpose, IMoodlesIpc moodles)
{
    public bool Available(string domain) => domain switch
    {
        "morphs" => morphs.APIAvailable, "title" => title.APIAvailable, "pet" => pet.APIAvailable, "positionals" => positionals.APIAvailable,
        "status-displays" => moodles.APIAvailable,
        "gpose-pose" or "gpose-world" => gpose.APIAvailable, _ => false,
    };
    public Task<ModuleBody?> Capture(SyncDomain domain, ushort index, Func<bool> current) => framework.RunOnFrameworkThread(() =>
    {
        Require(domain, current);
        switch (domain)
        {
            case SyncDomain.Morphs:
                var active = plugin.GetIpcSubscriber<ushort, (int, Guid?)>("CustomizePlus.Profile.GetActiveProfileIdOnCharacter").InvokeFunc(index);
                if (active.Item1 == 3) return (ModuleBody)new MorphsBody([]);
                if (active.Item1 != 0 || !active.Item2.HasValue) throw new InvalidOperationException("Morphs capture failed.");
                var profile = plugin.GetIpcSubscriber<Guid, (int, string?)>("CustomizePlus.Profile.GetByUniqueId").InvokeFunc(active.Item2.Value);
                if (profile.Item1 != 0 || profile.Item2 == null) throw new InvalidOperationException("Morphs profile capture failed.");
                return MorphsSourceCodec.Decode(Convert.ToBase64String(Encoding.UTF8.GetBytes(profile.Item2)));
            case SyncDomain.Title:
                var json = plugin.GetIpcSubscriber<string>("Honorific.GetLocalCharacterTitle").InvokeFunc(); return TitleSourceCodec.Decode(string.IsNullOrEmpty(json) ? string.Empty : Convert.ToBase64String(Encoding.UTF8.GetBytes(json)));
            case SyncDomain.Pet:
                var names = plugin.GetIpcSubscriber<string>("PetRenamer.GetPlayerData").InvokeFunc(); return string.IsNullOrEmpty(names) ? null : PetSourceCodec.Decode(names);
            case SyncDomain.Positionals: return PositionalsSourceCodec.Decode(plugin.GetIpcSubscriber<string>("SimpleHeels.GetLocalPlayer").InvokeFunc());
            case SyncDomain.StatusDisplays:
                var statuses = plugin.GetIpcSubscriber<nint, string>("Moodles.GetStatusManagerByPtrV2").InvokeFunc(objects[index]!.Address);
                return StatusDisplaysSourceCodec.Decode(statuses ?? throw new InvalidOperationException("Moodles capture is unavailable."));
            default: throw new InvalidOperationException("Use the authorized Gpose capture path.");
        }
    });
    public Task<Guid?> Apply(SyncDomain domain, ModuleBody body, ushort index, Func<bool> current) => framework.RunOnFrameworkThread(() =>
    {
        Require(domain, current);
        switch (body)
        {
            case MorphsBody morph:
                var source = MorphsSourceCodec.Encode(morph);
                if (source.Length == 0) return (Guid?)null;
                var result = plugin.GetIpcSubscriber<ushort, string, (int, Guid?)>("CustomizePlus.Profile.SetTemporaryProfileOnCharacter").InvokeFunc(index, Encoding.UTF8.GetString(Convert.FromBase64String(source)));
                if (result.Item1 != 0 || !result.Item2.HasValue) throw new InvalidOperationException("Morphs application was rejected."); return result.Item2;
            case TitleBody t:
                plugin.GetIpcSubscriber<int, string, object>("Honorific.SetCharacterTitle").InvokeAction(index, Encoding.UTF8.GetString(Convert.FromBase64String(TitleSourceCodec.Encode(t)))); break;
            case PositionalsBody p: plugin.GetIpcSubscriber<int, string, object?>("SimpleHeels.RegisterPlayer").InvokeAction(index, PositionalsSourceCodec.Encode(p)); break;
            case StatusDisplaysBody statuses:
                if (statuses.Statuses.Any(status => (status.Modifiers & ~0x7fu) != 0
                    || !Enum.IsDefined((MoodlesStatusType)status.Type) || !Enum.IsDefined((MoodlesChainTrigger)status.ChainTrigger)))
                    throw new NotSupportedException("Moodles does not support the supplied status behavior.");
                plugin.GetIpcSubscriber<nint, string, object>("Moodles.SetStatusManagerByPtrV2").InvokeAction(objects[index]!.Address, StatusDisplaysSourceCodec.Encode(statuses)); break;
            case PetBody p:
                if (objects[index] is not IPlayerCharacter actor || actor.Name.TextValue != p.Owner.Name || actor.HomeWorld.RowId != p.Owner.HomeWorld || !ContentIdMatches(actor, p.Owner.ContentId))
                    throw new InvalidDataException("Pet owner does not match the authorized actor.");
                plugin.GetIpcSubscriber<string, object>("PetRenamer.SetPlayerData").InvokeAction(PetSourceCodec.Encode(p)); break;
            default: throw new NotSupportedException("Unsupported legacy domain body.");
        }
        return (Guid?)null;
    });
    public Task Release(string domain, ushort index, Guid? profile, Func<bool> current) => framework.RunOnFrameworkThread(() =>
    {
        if (!Available(domain)) throw new InvalidOperationException("The legacy provider is unavailable for cleanup.");
        if (domain == "morphs" && profile.HasValue)
        {
            var result = plugin.GetIpcSubscriber<Guid, int>("CustomizePlus.Profile.DeleteTemporaryProfileByUniqueId").InvokeFunc(profile.Value);
            if (result is not (0 or 1 or 3)) throw new InvalidOperationException("Morphs release failed."); return;
        }
        if (!current()) return;
        switch (domain)
        {
            case "title": plugin.GetIpcSubscriber<int, object>("Honorific.ClearCharacterTitle").InvokeAction(index); break;
            case "positionals": plugin.GetIpcSubscriber<int, object?>("SimpleHeels.UnregisterPlayer").InvokeAction(index); break;
            case "pet": plugin.GetIpcSubscriber<ushort, object>("PetRenamer.ClearPlayerData").InvokeAction(index); break;
            case "status-displays": plugin.GetIpcSubscriber<nint, object>("Moodles.ClearStatusManagerByPtrV2").InvokeAction(objects[index]!.Address); break;
        }
    });
    private static unsafe bool ContentIdMatches(IPlayerCharacter actor, ulong contentId)
        => contentId != 0 && ((FFXIVClientStructs.FFXIV.Client.Game.Character.BattleChara*)actor.Address)->Character.ContentId == contentId;
    private void Require(SyncDomain domain, Func<bool> current)
    {
        if (!Available(OptionalState.Id(domain))) throw new InvalidOperationException("The selected legacy provider is unavailable.");
        if (!current()) throw new InvalidOperationException("The actor generation changed.");
    }
}
