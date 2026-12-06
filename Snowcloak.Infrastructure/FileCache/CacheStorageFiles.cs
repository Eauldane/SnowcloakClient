namespace Snowcloak.Infrastructure.FileCache;

public static class CacheStorageFiles
{
    public static IEnumerable<string> Enumerate(string cacheRoot, string substituteRoot, CancellationToken token)
    {
        var roots = new[] { cacheRoot, substituteRoot }.Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var root in roots.Where(root => !roots.Any(other => !root.Equals(other, StringComparison.OrdinalIgnoreCase) && IsInside(root, other))))
        {
            token.ThrowIfCancellationRequested();
            if (!Directory.Exists(root)) continue;
            foreach (var path in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                yield return path;
            }
        }
    }

    private static bool IsInside(string path, string directory)
        => path.StartsWith((Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
}
