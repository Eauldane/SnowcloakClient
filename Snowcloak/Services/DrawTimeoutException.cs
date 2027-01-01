namespace Snowcloak.Services;

internal sealed class DrawTimeoutException(TimeSpan timeout, string message, Exception? inner = null)
    : TimeoutException(message, inner)
{
    public TimeSpan Timeout { get; } = timeout;
}
