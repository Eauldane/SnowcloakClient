using Dalamud.Game.ClientState.Objects.Types;
using Microsoft.Extensions.Logging;
using Snowcloak.PlayerData.Handlers;
using Snowcloak.Services;
using Snowcloak.Services.Mediator;
using Snowcloak.Utils;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Dalamud.Plugin.Services;

namespace Snowcloak.Interop.Ipc;

public sealed class RedrawManager : IDisposable
{
    private readonly SnowMediator _snowMediator;
    private CancellationTokenSource _disposalCts = new();
    private readonly SemaphoreSlim _redrawSlots = new(2, 2);
    private int _disposed;

    private readonly IFramework _framework;

    public RedrawManager(SnowMediator snowMediator, IFramework framework)
    {
        _snowMediator = snowMediator;
        _framework = framework;
    }

    public async Task RunWithRedrawSlotAsync(ILogger logger, GameObjectHandler handler, Guid applicationId, Action<ICharacter> action, CancellationToken token,
        [CallerMemberName] string operation = "")
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(action);

        var queuedAt = Stopwatch.GetTimestamp();
        await _redrawSlots.WaitAsync(token).ConfigureAwait(false);
        var slotAcquiredAt = Stopwatch.GetTimestamp();
        using var frames = new FrameworkFrameWindow(_framework);
        try
        {
            await RunPenumbraRedrawAsync(logger, handler, applicationId, action, token).ConfigureAwait(false);
        }
        finally
        {
            _redrawSlots.Release();
            var totalMs = Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds;
            if (totalMs >= 50)
            {
                logger.LogWarning(
                    "Slow redraw lifecycle {ApplicationId} {Operation}: {TotalMs:F2}ms queue-to-completion, {SlotQueueMs:F2}ms waiting for a redraw slot, {LifecycleMs:F2}ms invocation/draw completion, longest framework update gap while holding slot {GapMs:F2}ms",
                    applicationId, operation,
                    totalMs,
                    Stopwatch.GetElapsedTime(queuedAt, slotAcquiredAt).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(slotAcquiredAt).TotalMilliseconds, frames.LongestGap.TotalMilliseconds);
            }
        }
    }

    private async Task RunPenumbraRedrawAsync(ILogger logger, GameObjectHandler handler, Guid applicationId, Action<ICharacter> action, CancellationToken token)
    {
        var disposalToken = _disposalCts.Token;
        var drawTimeout = TimeSpan.FromSeconds(15);
        using var timeout = new CancellationTokenSource(drawTimeout);
        _snowMediator.Publish(new PenumbraStartRedrawMessage(handler.Address));

        try
        {
            using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, token, disposalToken);
            var combinedToken = combinedCts.Token;
            await handler.ActOnFrameworkAfterEnsureNoDrawAsync(actor =>
            {
                var started = Stopwatch.GetTimestamp();
                try { action(actor); }
                finally
                {
                    var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (elapsed >= 50)
                        logger.LogWarning("Slow redraw framework action {ApplicationId}: {InvocationMs:F2}ms synchronous invocation", applicationId, elapsed);
                }
            }, combinedToken).ConfigureAwait(false);

            if (!disposalToken.IsCancellationRequested)
                await ObjectTableCache.WaitWhileCharacterIsDrawing(logger, handler, applicationId, 30000, combinedToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (timeout.IsCancellationRequested && !token.IsCancellationRequested && !disposalToken.IsCancellationRequested)
        {
            throw new DrawTimeoutException(drawTimeout, "The actor did not finish drawing within 15 seconds. Redraw the actor and try again.", error);
        }
        finally
        {
            _snowMediator.Publish(new PenumbraEndRedrawMessage(handler.Address));
        }
    }

    internal void Cancel()
    {
        var previous = Interlocked.Exchange(ref _disposalCts, new CancellationTokenSource());
        previous.CancelDispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _disposalCts.CancelDispose();
        _redrawSlots.Dispose();
    }
}
