namespace Snowcloak.FileCache;

public sealed record CacheIntegrityResult(IReadOnlyList<FileCacheEntity> InvalidFiles, int UnreadableFileCount);
