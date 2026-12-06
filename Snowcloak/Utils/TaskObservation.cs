using Microsoft.Extensions.Logging;

namespace Snowcloak.Utils;

internal static class TaskObservation
{
    public static async Task ObserveAsync(Task task, ILogger logger, string operationName)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            logger.LogTrace("Background operation {OperationName} was cancelled", operationName);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Background operation {OperationName} failed", operationName);
        }
    }
}
