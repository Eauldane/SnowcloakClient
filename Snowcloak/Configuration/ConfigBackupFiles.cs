namespace Snowcloak.Configuration;

internal static class ConfigBackupFiles
{
    public static IEnumerable<string> Find(string directory, string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName) + ".";
        var extension = Path.GetExtension(fileName);
        return Directory.EnumerateFiles(directory).Where(path =>
        {
            var name = Path.GetFileName(path);
            return name.Length == stem.Length + 14 + extension.Length
                && name.StartsWith(stem, StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                && name.AsSpan(stem.Length, 14).IndexOfAnyExceptInRange('0', '9') < 0;
        });
    }
}
