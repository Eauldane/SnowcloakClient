namespace Snowcloak.Game.Scheduling;

public interface IFrameTickProfiler
{
    bool IsEnabled { get; }
    void Run(string counterName, Action action);
    void RecordAllocation(string counterName, long allocatedBytes);
}
