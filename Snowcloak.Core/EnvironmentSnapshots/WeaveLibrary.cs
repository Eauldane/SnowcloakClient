using System.Text.Json.Nodes;

namespace Snowcloak.Core.EnvironmentSnapshots;

public sealed record WeaveLibrary(string Root, Dictionary<string, string> Packages, Dictionary<string, string> Overrides, string Json)
{
    public const string OverrideFolder = "Weave Overrides";

    public static bool IsSetting(string path) => path is "library.json" or "designs.json"
        || path.StartsWith("appearance-unlocks-", StringComparison.Ordinal) && path.EndsWith(".json", StringComparison.Ordinal) && !path.Contains('/');

    public static string Storage(string directory)
    {
        var path = Path.Combine(directory, "library.json");
        return File.Exists(path) ? Storage(directory, Parse(File.ReadAllText(path))) : Path.Combine(directory, "mods");
    }

    private static string Storage(string directory, JsonObject library)
    {
        var root = library["ModStorageDirectory"]?.GetValue<string>() ?? Path.Combine(directory, "mods");
        if (!Path.IsPathFullyQualified(root)) throw new InvalidDataException("Choose a mod folder in Weave.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    private static JsonObject Parse(string json)
    {
        if (JsonNode.Parse(json) is not JsonObject library || library["Version"]?.GetValue<int>() is not (1 or 2)
            || library["Mods"] is not JsonArray || library["Collections"] is not JsonArray)
            throw new InvalidDataException("Unsupported Weave library.");
        return library;
    }

    public static WeaveLibrary Read(string directory)
    {
        var path = Path.Combine(directory, "library.json");
        if (!File.Exists(path)) throw new IOException("Set up mod storage in Weave before backing up.");
        var library = Parse(File.ReadAllText(SnapshotSafety.Source(directory, "library.json")));
        var root = Storage(directory, library);
        var packages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in library["Mods"]!.AsArray())
        {
            var id = mod!["Id"]!.GetValue<Guid>();
            var archive = mod["ArchiveDirectory"]?.GetValue<string>() ?? Path.Combine(directory, "mods", id.ToString("N"));
            var folder = mod["Directory"]!.GetValue<string>();
            if (!Path.IsPathFullyQualified(archive) || !Path.IsPathFullyQualified(folder))
                throw new InvalidDataException("Invalid Weave mod path.");
            archive = Path.TrimEndingDirectorySeparator(Path.GetFullPath(archive));
            var name = Path.GetFileName(archive);
            if (!Guid.TryParseExact(name, "N", out var legacyId) || legacyId == Guid.Empty)
            {
                var marker = new FileInfo(Path.Combine(archive, ".weave-install"));
                if (!marker.Exists || marker.Length != 32 || marker.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    || !Guid.TryParseExact(File.ReadAllText(marker.FullName), "N", out var owner) || owner != id)
                    throw new InvalidDataException($"Weave cannot verify ownership of {name}. Check the installation in Weave.");
            }
            if (name.StartsWith('@') || name.Equals(OverrideFolder, StringComparison.OrdinalIgnoreCase) || packages.ContainsKey(name)) name = id.ToString("N");
            var relative = Path.GetRelativePath(archive, folder).Replace('\\', '/');
            var source = relative is "." ? archive : SnapshotSafety.Source(archive, relative);
            if (!File.Exists(Path.Combine(source, "meta.json"))) throw new IOException($"Weave mod {name} is missing meta.json.");
            packages.Add(name, archive);
            mod["ArchiveDirectory"] = name;
            mod["Directory"] = relative is "." ? name : name + "/" + relative;
        }
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in LocalFiles(library))
        {
            var target = file["Target"]!.GetValue<string>();
            if (!Path.IsPathFullyQualified(target)) throw new InvalidDataException("Invalid Weave override path.");
            var package = packages.FirstOrDefault(p => target.StartsWith(p.Value + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            if (package.Key == null)
            {
                if (!paths.TryGetValue(target, out var overridePath))
                {
                    overridePath = $"{paths.Count}/{Path.GetFileName(target)}";
                    paths.Add(target, overridePath);
                    overrides.Add(overridePath, SnapshotSafety.Source(Path.GetDirectoryName(target)!, Path.GetFileName(target)));
                }
                file["Target"] = OverrideFolder + "/" + overridePath;
                continue;
            }
            var relative = Path.GetRelativePath(package.Value, target).Replace('\\', '/');
            _ = SnapshotSafety.Source(package.Value, relative);
            file["Target"] = package.Key + "/" + relative;
        }
        library["PendingModUninstalls"] = new JsonArray();
        library["ModStorageDirectory"] = null;
        return new(root, packages, overrides, library.ToJsonString());
    }

    public static string Restore(string json, string root)
    {
        var library = Parse(json);
        if (!Path.IsPathFullyQualified(root) || string.Equals(Path.GetPathRoot(Path.GetFullPath(root)), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose a full path to a Weave mod folder.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { OverrideFolder };
        foreach (var mod in library["Mods"]!.AsArray())
        {
            var name = mod!["ArchiveDirectory"]!.GetValue<string>();
            var folder = mod["Directory"]!.GetValue<string>();
            if (name.Contains('/') || name.StartsWith('@') || !names.Add(name)
                || !folder.Equals(name, StringComparison.Ordinal) && !folder.StartsWith(name + "/", StringComparison.Ordinal))
                throw new InvalidDataException("Invalid Weave installation folder.");
            mod["ArchiveDirectory"] = SnapshotSafety.Destination(root, name);
            mod["Directory"] = SnapshotSafety.Destination(root, folder);
        }
        foreach (var file in LocalFiles(library))
        {
            var target = file["Target"]!.GetValue<string>();
            if (!names.Contains(target.Split('/')[0])) throw new InvalidDataException("Unknown Weave override folder.");
            file["Target"] = SnapshotSafety.Destination(root, target);
        }
        library["ModStorageDirectory"] = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        library["PendingModUninstalls"] = new JsonArray();
        return library.ToJsonString();
    }

    private static IEnumerable<JsonNode> LocalFiles(JsonObject library)
    {
        foreach (var collection in library["Collections"]!.AsArray())
            foreach (var file in collection!["Files"]!.AsArray())
                if (file!["Kind"]!.GetValue<int>() == 0) yield return file;
    }
}
