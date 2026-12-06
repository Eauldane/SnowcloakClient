using System.Collections.Immutable;
using Snowcloak.CacheFile;
using Snowcloak.CacheFile.Enums;

namespace Snowcloak.FileCache;

public static class SupportedFileTypes
{
    private const string OpaqueExtension = "opaque";

    private static readonly ImmutableDictionary<string, FileExtension> ExtensionMap =
        new Dictionary<string, FileExtension>(StringComparer.OrdinalIgnoreCase)
        {
            [".mdl"] = FileExtension.MDL,
            [".tex"] = FileExtension.TEX,
            [".mtrl"] = FileExtension.MTRL,
            [".tmb"] = FileExtension.TMB,
            [".pap"] = FileExtension.PAP,
            [".avfx"] = FileExtension.AVFX,
            [".atex"] = FileExtension.ATEX,
            [".sklb"] = FileExtension.SKLB,
            [".eid"] = FileExtension.EID,
            [".phyb"] = FileExtension.PHYB,
            [".pbd"] = FileExtension.PBD,
            [".scd"] = FileExtension.SCD,
            [".skp"] = FileExtension.SKP,
            [".shpk"] = FileExtension.SHPK,
            [".dds"] = FileExtension.DDS,
        }.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);

    public static IImmutableSet<string> AllowedFileExtensions { get; } =
        ExtensionMap.Keys.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);

    public static bool IsAllowedPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return AllowedFileExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
    }

    public static string GetCacheExtension(IEnumerable<string> gamePaths)
    {
        foreach (var gamePath in gamePaths)
        {
            var extension = Path.GetExtension(gamePath);
            if (ExtensionMap.ContainsKey(extension)) return extension[1..];
        }

        return OpaqueExtension;
    }

    public static FileExtension GetCacheFileType(string path) =>
        ExtensionMap.GetValueOrDefault(Path.GetExtension(path), FileExtension.OPAQUE);
}
