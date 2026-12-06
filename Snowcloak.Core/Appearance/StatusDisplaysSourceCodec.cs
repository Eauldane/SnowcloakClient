using System.Collections.Immutable;
using CommonSync.Contracts;

namespace Snowcloak.Core.Appearance;

public static class StatusDisplaysSourceCodec
{
    public static StatusDisplaysBody Decode(string source) => FromStatuses(MoodlesDataParser.ReadStatusList(source));

    public static StatusDisplaysBody DecodeLegacy(string source)
    {
        if (!MoodlesDataParser.TryParsePayload(source, out var payload))
            throw new InvalidDataException("Unsupported legacy Moodles status data.");
        return FromStatuses(payload.Statuses);
    }

    private static StatusDisplaysBody FromStatuses(IEnumerable<MoodlesStatusData> statuses)
        => new(statuses.Select(status => new StatusDisplay(status.GUID, status.IconID, status.Title,
            status.Description, status.CustomFXPath, status.ExpiresAt, (int)status.Type, (uint)status.Modifiers,
            status.Stacks, status.StackSteps, status.ChainedStatus, (int)status.ChainTrigger,
            status.Applier, status.Dispeller)).ToImmutableArray());

    public static string Encode(StatusDisplaysBody body)
    {
        if (body.Statuses.Length == 0) return string.Empty;
        var statuses = body.Statuses.Select(status => new MoodlesStatusData
        {
            GUID = status.Id, IconID = status.IconId, Title = status.Title, Description = status.Description,
            CustomFXPath = status.CustomVfx, ExpiresAt = status.ExpiresAtMs, Type = (MoodlesStatusType)status.Type,
            Modifiers = (MoodlesModifiers)status.Modifiers, Stacks = status.Stacks, StackSteps = status.StackSteps,
            ChainedStatus = status.ChainedId, ChainTrigger = (MoodlesChainTrigger)status.ChainTrigger,
            Applier = status.Applier, Dispeller = status.Dispeller,
        });
        if (!MoodlesDataParser.TrySerialize(statuses, out var result))
            throw new InvalidDataException("Moodles status data could not be encoded.");
        return result;
    }
}
