using System.Collections.Immutable;
using CommonSync.Contracts;
using Snowcloak.API.CommonSync;
using Snowcloak.API.Data;
using Snowcloak.API.Data.Enum;

namespace Snowcloak.Core.Appearance;

public static class StatusDisplaysProjection
{
    public static void Normalize(CharacterData data)
    {
        if (data.StatusDisplaysData.TryGetValue(ObjectKind.Player, out var document))
            data.MoodlesData = StatusDisplaysSourceCodec.Encode(Body(document));
        else if (data.CommonSyncVersion < 3 && !string.IsNullOrEmpty(data.MoodlesData))
            SetPlayer(data, StatusDisplaysSourceCodec.DecodeLegacy(data.MoodlesData));
        else if (data.CommonSyncVersion >= 3)
            data.MoodlesData = string.Empty;
    }

    public static void SetPlayer(CharacterData data, StatusDisplaysBody body)
    {
        data.StatusDisplaysData[ObjectKind.Player] = AppearanceManifestCodec.OptionalDocument(SyncDomain.StatusDisplays, ObjectKind.Player, body);
        data.MoodlesData = StatusDisplaysSourceCodec.Encode(body);
    }

    public static bool SuppressCustomVfx(CharacterData data)
    {
        Normalize(data);
        if (!data.StatusDisplaysData.TryGetValue(ObjectKind.Player, out var document)) return false;
        var body = Body(document);
        if (body.Statuses.All(status => status.CustomVfx.Length == 0)) return false;
        SetPlayer(data, body with { Statuses = body.Statuses.Select(status => status with { CustomVfx = string.Empty }).ToImmutableArray() });
        return true;
    }

    private static StatusDisplaysBody Body(byte[] document)
        => (StatusDisplaysBody)OptionalState.Decode(document, ObjectKind.Player, SyncDomain.StatusDisplays).Actor.Modules[0].Body;
}
