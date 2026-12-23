using System.Numerics;
using Snowcloak.API.Dto.User;
using Snowcloak.API.Dto.Roleplay;

namespace Snowcloak.Core.Pairing;

public sealed record AvailabilityRow(
    string Ident,
    string DisplayName,
    string CharacterName,
    string Status,
    string GenderText,
    string TribeName,
    string RaceName,
    string ClassName,
    Vector4 ClassColor,
    short Level,
    string LevelText,
    ushort? HomeWorldId,
    string HomeWorldName,
    CharacterProfileSummaryDto? Profile,
    IReadOnlyList<UserProfileTagDto> VisibleTags,
    RpAvailabilityCardDto? RpCard,
    FrostbrandIntent Intent = FrostbrandIntent.None,
    bool CanRequest = false,
    bool AllowIntroductions = false,
    float Distance = float.PositiveInfinity);
