using Snowcloak.Game.Scheduling;

namespace Snowcloak.Services;

public sealed class FrameSchedulerProfiler : IFrameTickProfiler
{
    private readonly PerformanceCollectorService _performanceCollector;

    public FrameSchedulerProfiler(PerformanceCollectorService performanceCollector)
    {
        _performanceCollector = performanceCollector;
    }

    public bool IsEnabled => _performanceCollector.IsEnabled;

    public void Run(string counterName, Action action)
    {
        if (IsEnabled) _performanceCollector.LogPerformance(this, $"{counterName}", action);
        else action();
    }

    public void RecordAllocation(string counterName, long allocatedBytes)
        => _performanceCollector.RecordAllocation($"FrameScheduler=>{counterName}", allocatedBytes);
}
