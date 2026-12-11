namespace Snowcloak.WebAPI.Files;

public sealed class MissingAppearanceFilesException(int count)
    : IOException($"Cannot publish the appearance because {count} referenced file(s) are not available locally.");
