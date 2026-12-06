namespace Snowcloak.Services.ServerConfiguration;

public static class ServiceAddress
{
    public static bool TryNormalize(string address, out string normalized)
    {
        normalized = string.Empty;
        if (!Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("ws" or "wss" or "http" or "https")
            || string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;

        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme is "https" or "wss" ? "wss" : "ws",
            Port = uri.IsDefaultPort ? -1 : uri.Port
        };
        normalized = builder.Uri.AbsoluteUri.TrimEnd('/');
        return true;
    }

    public static string Normalize(string address)
        => TryNormalize(address, out var normalized) ? normalized
            : throw new InvalidDataException("Service address must be an HTTP or WebSocket base address without credentials, a query or a fragment.");

    public static bool Equivalent(string first, string second)
        => TryNormalize(first, out var left) && TryNormalize(second, out var right)
            && string.Equals(left, right, StringComparison.Ordinal);

    public static Uri ToHttpUri(string address)
    {
        var uri = new Uri(Normalize(address));
        return new UriBuilder(uri)
        {
            Scheme = uri.Scheme == "wss" ? "https" : "http",
            Port = uri.IsDefaultPort ? -1 : uri.Port
        }.Uri;
    }
}
