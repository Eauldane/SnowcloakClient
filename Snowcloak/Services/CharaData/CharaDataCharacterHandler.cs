using Snowcloak.API.Data.Enum;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Snowcloak.Core.Scheduling;
using Snowcloak.Game.Scheduling;
using Snowcloak.Interop.Ipc;
using Snowcloak.PlayerData.Factories;
using Snowcloak.PlayerData.Handlers;
using Snowcloak.Services.CharaData.Models;
using Snowcloak.Services.Mediator;

using ElezenTools.Services;

namespace Snowcloak.Services.CharaData;

public sealed class CharaDataCharacterHandler : DisposableMediatorSubscriberBase
{
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly IpcManager _ipcManager;
    private readonly IFrameTickHandle _tick;
    private readonly HashSet<HandledCharaDataEntry> _handledCharaData = new(ReferenceEqualityComparer.Instance);
    private readonly Lock _handledLock = new();
    private readonly ConcurrentDictionary<string, byte> _queuedReverts = new(StringComparer.Ordinal);

    public IEnumerable<HandledCharaDataEntry> HandledCharaData { get { lock (_handledLock) return _handledCharaData.ToArray(); } }

    public CharaDataCharacterHandler(ILogger<CharaDataCharacterHandler> logger, SnowMediator mediator,
        GameObjectHandlerFactory gameObjectHandlerFactory, DalamudUtilService dalamudUtilService,
        IpcManager ipcManager, IFrameScheduler frameScheduler)
        : base(logger, mediator)
    {
        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        _dalamudUtilService = dalamudUtilService;
        _ipcManager = ipcManager;
        mediator.Subscribe<GposeEndMessage>(this, (_) =>
        {
            foreach (var chara in HandledCharaData)
            {
                QueueRevert(chara);
            }
        });

        _tick = frameScheduler.RegisterGated("CharaDataCutscene", TickInterval.EveryFrame, TickPriority.Low, HandleCutsceneFrameworkUpdate,
            [FrameGates.Dead], [FrameGates.Cutscene]);
    }

    private void HandleCutsceneFrameworkUpdate()
    {
        if (!_dalamudUtilService.IsInGpose) return;

        foreach (var entry in HandledCharaData)
        {
            var chara = _dalamudUtilService.GetGposeCharacterFromObjectTableByName(entry.Name, onlyGposeCharacters: true);
            if (chara is null)
            {
                QueueRevert(entry);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        _tick.Dispose();
        base.Dispose(disposing);
        foreach (var chara in HandledCharaData)
        {
            QueueRevert(chara);
        }
    }

    private void QueueRevert(HandledCharaDataEntry entry)
    {
        if (!_queuedReverts.TryAdd(entry.Name, 0)) return;
        async Task Revert()
        {
            try { await RevertHandledChara(entry).ConfigureAwait(false); }
            catch (Exception error) { Logger.LogWarning(error, "Saved appearance cleanup is incomplete"); }
            finally { _queuedReverts.TryRemove(entry.Name, out _); }
        }
        _ = Revert();
    }

    public async Task RevertChara(string name, Guid? cPlusId)
    {
        await _ipcManager.Domains.ReleaseAsync("saved:" + name).ConfigureAwait(false);
        var actor = await _dalamudUtilService.GetGposeCharacterFromObjectTableByNameAsync(name, true).ConfigureAwait(false);
        if (actor != null) await _ipcManager.Domains.ReleaseGposeActorAsync(actor.Address).ConfigureAwait(false);
        if (cPlusId != null)
        {
            await _ipcManager.CustomizePlus.RevertByIdAsync(cPlusId).ConfigureAwait(false);
        }
    }

    public async Task<bool> RevertHandledChara(string name)
    {
        var handled = HandledCharaData.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal));
        if (handled == null) return false;
        await RevertChara(handled.Name, handled.CustomizePlus).ConfigureAwait(false);
        lock (_handledLock) _handledCharaData.Remove(handled);
        return true;
    }

    public async Task RevertHandledChara(HandledCharaDataEntry? handled)
    {
        if (handled == null) return;
        await RevertChara(handled.Name, handled.CustomizePlus).ConfigureAwait(false);
        lock (_handledLock) _handledCharaData.Remove(handled);
    }

    internal void AddHandledChara(HandledCharaDataEntry handledCharaDataEntry)
    {
        lock (_handledLock) _handledCharaData.Add(handledCharaDataEntry);
    }

    public void UpdateHandledData(Dictionary<string, CharaDataMetaInfoExtendedDto?> newData)
    {
        foreach (var handledData in HandledCharaData)
        {
            if (newData.TryGetValue(handledData.MetaInfo.FullId, out var metaInfo) && metaInfo != null)
            {
                handledData.MetaInfo = metaInfo;
            }
        }
    }

    public async Task<GameObjectHandler?> TryCreateGameObjectHandler(string name, bool gPoseOnly = false)
    {
        var handler = await _gameObjectHandlerFactory.Create(ObjectKind.Player,
            () => _dalamudUtilService.GetGposeCharacterFromObjectTableByName(name, gPoseOnly && _dalamudUtilService.IsInGpose)?.Address ?? IntPtr.Zero, false)
            .ConfigureAwait(false);
        if (handler.Address == nint.Zero) return null;
        return handler;
    }

    public async Task<GameObjectHandler?> TryCreateGameObjectHandler(int index)
    {
        var handler = await _gameObjectHandlerFactory.Create(ObjectKind.Player,
            () => _dalamudUtilService.GetCharacterFromObjectTableByIndex(index)?.Address ?? IntPtr.Zero, false)
            .ConfigureAwait(false);
        if (handler.Address == nint.Zero) return null;
        return handler;
    }
}
