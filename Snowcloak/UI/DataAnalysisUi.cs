using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Data.Enum;
using Snowcloak.Interop.Ipc;
using Snowcloak.Services;
using Snowcloak.Services.Mediator;
using Snowcloak.UI.Components;
using System.Numerics;

namespace Snowcloak.UI;

public sealed class DataAnalysisUi : WindowMediatorSubscriberBase, IStaticWindow
{
    private readonly CharacterAnalyzer _characterAnalyzer;
    private readonly IpcManager _ipcManager;
    private readonly AnalysisBrowser _browser = new();
    private readonly TextureOptimizerFlow _optimizer;

    public DataAnalysisUi(ILogger<DataAnalysisUi> logger, SnowMediator mediator,
        CharacterAnalyzer characterAnalyzer, IpcManager ipcManager,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "Snowcloak Character Data Analysis###SnowcloakDataAnalysisUI", performanceCollectorService)
    {
        _characterAnalyzer = characterAnalyzer;
        _ipcManager = ipcManager;
        _optimizer = new TextureOptimizerFlow(logger, ipcManager, characterAnalyzer);
        WindowName = "Character Data Analysis";
        Mediator.Subscribe<CharacterDataAnalyzedMessage>(this, (_) => _browser.MarkDirty());
        SetScaledSizeConstraints(new Vector2(1100, 700), new Vector2(3840, 2160));
    }

    protected override void DrawInternal()
    {
        _browser.Draw(_characterAnalyzer,
            "This window shows you all files and their sizes that are currently in use through your character and associated entities.",
            _optimizer, RequestCapture);
    }

    public override void OnOpen()
    {
        _browser.MarkDirty();
        _browser.Reset(_optimizer.ResetPlan);
        if (!_characterAnalyzer.GetLastAnalysisSnapshot().Files.Any()) RequestCapture();
    }

    private void RequestCapture()
    {
        if (!_ipcManager.Domains.UsesNativeResources) return;
        var objects = _characterAnalyzer.GetLastAnalysisSnapshot().Objects;
        Mediator.Publish(new NativeResourceFilesChangedMessage(ObjectKind.Player));
        foreach (var kind in objects.Keys)
            if (kind != ObjectKind.Player) Mediator.Publish(new NativeResourceFilesChangedMessage(kind));
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        if (!disposing) return;

        _optimizer.Dispose();
    }
}
