using Snowcloak.Services;

namespace Snowcloak.Services.Pairing;

public sealed record PendingPairRequestRow(
    Guid RequestId,
    string Ident,
    DateTimeOffset RequestedAt,
    string DisplayName,
    string RequesterUid,
    string AliasOrUid,
    bool ShowAlias,
    PairRequesterCharacterSnapshot? CharacterSnapshot,
    string MetadataText);
