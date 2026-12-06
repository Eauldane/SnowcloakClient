using CommonSync.Contracts;

namespace Snowcloak.Interop.Ipc;

internal static class CommonSyncProviderSelection
{
    public const string Legacy = "legacy";

    public static string Resolve(string configured, string domain, IEnumerable<ProviderManifest> providers)
    {
        if (configured == Legacy) return string.Empty;
        if (configured.Length != 0) return configured;
        return providers.Where(provider => domain == "gpose" || domain.StartsWith("gpose-", StringComparison.Ordinal)
                ? provider.Domains.Any(d => d.Id == "gpose-pose") && provider.Domains.Any(d => d.Id == "gpose-world")
                : provider.Domains.Any(d => d.Id == domain))
            .OrderBy(provider => !provider.IpcPrefix.StartsWith("Weave.", StringComparison.Ordinal))
            .ThenBy(provider => provider.IpcPrefix, StringComparer.Ordinal)
            .Select(provider => provider.IpcPrefix).FirstOrDefault() ?? string.Empty;
    }
}
