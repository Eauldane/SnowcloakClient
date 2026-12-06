using Microsoft.Extensions.Hosting;

namespace Snowcloak.Configuration;

public sealed class StateDocumentWarmup : IHostedService
{
    public StateDocumentWarmup(IEnumerable<IStateDocument> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        foreach (var document in documents)
        {
            _ = document;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
