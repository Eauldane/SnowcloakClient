using System.Collections.ObjectModel;
using Snowcloak.API.Data.Enum;

namespace Snowcloak.Core.Analysis;

public sealed class AnalysisSnapshot
{
    private static readonly IReadOnlyDictionary<ObjectKind, AnalysisObjectSnapshot> EmptyObjects =
        new ReadOnlyDictionary<ObjectKind, AnalysisObjectSnapshot>(new Dictionary<ObjectKind, AnalysisObjectSnapshot>());

    public static AnalysisSnapshot Empty { get; } = new(EmptyObjects, null, AnalysisFileSource.None);

    public AnalysisSnapshot(IEnumerable<AnalysisObjectSnapshot> objects, AnalysisFileSource source)
        : this(new ReadOnlyDictionary<ObjectKind, AnalysisObjectSnapshot>(
            ValidateObjects(objects).ToDictionary(obj => obj.Kind, obj => obj)), DateTimeOffset.UtcNow, source)
    {
    }

    private AnalysisSnapshot(IReadOnlyDictionary<ObjectKind, AnalysisObjectSnapshot> objects, DateTimeOffset? analyzedAt, AnalysisFileSource source)
    {
        Objects = objects;
        AnalyzedAt = analyzedAt;
        Source = source;
    }

    public IReadOnlyDictionary<ObjectKind, AnalysisObjectSnapshot> Objects { get; }
    public DateTimeOffset? AnalyzedAt { get; }
    public AnalysisFileSource Source { get; }
    public bool IsEmpty => Objects.Count == 0;
    public IEnumerable<AnalysisFileEntry> Files => Objects.Values.SelectMany(obj => obj.Files.Values);

    public AnalysisSnapshot UpdateFiles(IEnumerable<AnalysisFileEntry> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        var updates = new Dictionary<string, AnalysisFileEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            updates[file.Hash] = file;
        }
        if (updates.Count == 0) return this;

        return new AnalysisSnapshot(Objects.Values.Select(obj =>
            new AnalysisObjectSnapshot(obj.Kind, obj.Files.Values.Select(file =>
                updates.TryGetValue(file.Hash, out var updated)
                    ? file.WithSizes(updated.OriginalSize, updated.CompressedSize) : file))), Source);
    }

    private static IEnumerable<AnalysisObjectSnapshot> ValidateObjects(IEnumerable<AnalysisObjectSnapshot> objects)
    {
        ArgumentNullException.ThrowIfNull(objects);
        return objects;
    }
}
