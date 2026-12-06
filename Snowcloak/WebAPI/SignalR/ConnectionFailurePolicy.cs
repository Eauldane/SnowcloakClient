using System.Net;
using System.Net.WebSockets;

namespace Snowcloak.WebAPI.SignalR;

internal static class ConnectionFailurePolicy
{
    public static bool IsAuthenticationFailure(Exception error)
    {
        for (Exception? current = error; current != null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }) return true;
            if (current is WebSocketException && (current.Message.Contains("status code '401'", StringComparison.OrdinalIgnoreCase)
                || current.Message.Contains("status code '403'", StringComparison.OrdinalIgnoreCase))) return true;
        }
        return false;
    }
}
