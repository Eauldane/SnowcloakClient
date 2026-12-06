namespace Snowcloak.FileCache;

public enum FileState
{
    Valid,
    RequireUpdate,
    RequireDeletion,
    Unavailable,
}
