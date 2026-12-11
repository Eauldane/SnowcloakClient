using Dalamud.Plugin.Services;
using System.Diagnostics;

namespace Snowcloak.Interop.Ipc;

internal sealed class FrameworkFrameWindow : IDisposable
{
    private readonly IFramework _framework;
    private readonly object _sync = new();
    private long _lastUpdate = Stopwatch.GetTimestamp();
    private long _longestTicks;

    public FrameworkFrameWindow(IFramework framework)
    {
        _framework = framework;
        framework.Update += OnUpdate;
    }

    private void OnUpdate(IFramework framework)
    {
        lock (_sync)
        {
            var now = Stopwatch.GetTimestamp();
            _longestTicks = Math.Max(_longestTicks, now - _lastUpdate);
            _lastUpdate = now;
        }
    }

    public TimeSpan LongestGap
    {
        get
        {
            lock (_sync)
                return Stopwatch.GetElapsedTime(0, Math.Max(_longestTicks, Stopwatch.GetTimestamp() - _lastUpdate));
        }
    }

    public void Dispose() => _framework.Update -= OnUpdate;
}
