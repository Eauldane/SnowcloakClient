using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Snowcloak.UI;

internal sealed class ReleaseNotesCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private ReleaseNotesCatalog(Release[] releases, Version installedVersion, bool isPrerelease, bool includePreviews)
    {
        InstalledVersion = new Version(installedVersion.Major, installedVersion.Minor, Math.Max(0, installedVersion.Build));
        Releases = releases.Where(release => includePreviews || release.Version <= InstalledVersion)
            .OrderByDescending(release => release.Version)
            .ToArray();
        CurrentAnnouncement = Releases.FirstOrDefault(release => release.Announce && release.Version <= InstalledVersion);
        Announcement = isPrerelease ? null : CurrentAnnouncement;
    }

    public Version InstalledVersion { get; }
    public IReadOnlyList<Release> Releases { get; }
    public Release? CurrentAnnouncement { get; }
    public Release? Announcement { get; }

    public static ReleaseNotesCatalog Load(ILogger logger, bool includePreviews)
    {
        var assembly = typeof(ReleaseNotesCatalog).Assembly;
        using var resource = assembly.GetManifestResourceStream("Snowcloak.ReleaseNotes.json");
        var installedVersion = assembly.GetName().Version!;
        var informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        return Read(resource, installedVersion, informationalVersion, includePreviews, logger);
    }

    internal static ReleaseNotesCatalog Read(Stream? resource, Version installedVersion, string informationalVersion,
        bool includePreviews, ILogger logger)
    {
        var isPrerelease = informationalVersion.Split('+', 2)[0].Contains('-', StringComparison.Ordinal);
        Release[] releases;
        try
        {
            releases = JsonSerializer.Deserialize<Release[]>(resource ?? throw new JsonException("Missing release notes resource."), JsonOptions)
                ?? throw new JsonException("Expected a list of releases.");

            if (releases.Any(release => release?.Version is not { Build: >= 0, Revision: -1 }
                    || release.Sections is not { Length: > 0 }
                    || release.Sections.Any(section => string.IsNullOrWhiteSpace(section?.Heading)
                        || section.Changes is not { Length: > 0 }
                        || section.Changes.Any(string.IsNullOrWhiteSpace)))
                || releases.Select(release => release.Version).Distinct().Count() != releases.Length)
            {
                throw new JsonException("Release notes need unique three-part versions and nonempty sections.");
            }
        }
        catch (JsonException ex)
        {
            logger.LogError(ex, "Unable to load Snowcloak release notes");
            releases = [];
        }

        return new ReleaseNotesCatalog(releases, installedVersion, isPrerelease, includePreviews);
    }

    internal sealed record Release(Version Version, bool Announce, Section[] Sections);
    internal sealed record Section(string Heading, string[] Changes);
}
