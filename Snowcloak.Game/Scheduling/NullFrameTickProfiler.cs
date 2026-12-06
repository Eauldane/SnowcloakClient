namespace Snowcloak.Game.Scheduling;

public sealed class NullFrameTickProfiler : IFrameTickProfiler
{
    public static NullFrameTickProfiler Instance { get; } = new();

    public bool IsEnabled => false;

    public void Run(string counterName, Action action) => action();

    public void RecordAllocation(string counterName, long allocatedBytes)
    {
    }
}
