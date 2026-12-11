using System.Collections.Immutable;
using CommonSync.Contracts;
using Snowcloak.API.CommonSync;
using Snowcloak.API.Data;
using Snowcloak.API.Data.Enum;

namespace Snowcloak.Core.Appearance;

public static class ResourceProjection
{
    public static void UpdateFiles(CharacterData data, IEnumerable<ObjectKind>? changedRedirects = null)
    {
        foreach (var kind in changedRedirects ?? data.ResourceData.Keys.ToArray())
        {
            if (!data.ResourceData.TryGetValue(kind, out var document)) continue;
            var state = ResourceState.Decode(document, kind);
            var files = data.FileReplacements.TryGetValue(kind, out var replacements) ? replacements : [];
            var body = new ResourcesBody(files.SelectMany(file => file.GamePaths.Select(path => new ResourceBinding(path,
                file.FileSwapPath.Length == 0 ? (ResourceTarget)new ContentTarget(ContentHash.Parse(file.Hash)) : new SwapTarget(file.FileSwapPath)))).ToImmutableArray());
            data.ResourceData[kind] = new ResourceState(new((uint)kind, [new(body), new(state.Metadata)])).Encode();
        }
    }
}
