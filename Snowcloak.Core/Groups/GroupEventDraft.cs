using System.Globalization;
using Snowcloak.API.Data.Enum;
using Snowcloak.API.Dto.Group;
using Snowcloak.API.Dto.Roleplay;

namespace Snowcloak.Core.Groups;

public sealed class GroupEventDraft
{
    public Guid Id;
    public string Title = "", Description = "", Start = "", Plot = "", World = "", Hosts = "", Tags = "", Warnings = "", Banner = "", Until = "";
    public int DurationMinutes = 120, Capacity, Interval = 1, DaysMask, OccurrenceCount;
    public bool ReminderEnabled = true, IsPublic, Recurring;
    public ProfileContentRating Rating;
    public RpEventRecurrenceFrequency Frequency = RpEventRecurrenceFrequency.Weekly;
    private GroupEventDto? _original;
    private string _originalStart = "", _originalUntil = "";
    private int _originalDuration;

    public GroupEventDraft() => Reset(DateTime.Now.AddHours(1).ToString("g", CultureInfo.CurrentCulture));
    public GroupEventDraft(string start) => Reset(start);

    public void Load(GroupEventDto value)
    {
        _original = value;
        Id = value.Id;
        Title = value.Title;
        Description = value.Description ?? "";
        Start = _originalStart = value.StartsAtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        DurationMinutes = _originalDuration = Math.Max(15, (int)(value.EndsAtUtc.GetValueOrDefault(value.StartsAtUtc.AddHours(2)) - value.StartsAtUtc).TotalMinutes);
        ReminderEnabled = value.ReminderEnabled;
        Plot = value.Plot ?? "";
        World = value.WorldId?.ToString(CultureInfo.InvariantCulture) ?? "";
        Hosts = string.Join(", ", value.Hosts);
        Tags = string.Join(", ", value.ThemeTags);
        Warnings = string.Join(", ", value.ContentWarnings);
        Capacity = value.Capacity ?? 0;
        Banner = value.BannerImageHash ?? "";
        IsPublic = value.IsPublic;
        Rating = value.ContentRating;
        Recurring = value.Recurrence != null;
        Frequency = value.Recurrence?.Frequency ?? RpEventRecurrenceFrequency.Weekly;
        Interval = value.Recurrence?.Interval ?? 1;
        DaysMask = value.Recurrence?.DaysOfWeekMask ?? 0;
        Until = _originalUntil = value.Recurrence?.UntilUtc?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "";
        OccurrenceCount = value.Recurrence?.OccurrenceCount ?? 0;
    }

    public void Reset(string start)
    {
        Load(new GroupEventDto(Guid.Empty, "", DateTime.Now.AddHours(1).ToUniversalTime()) { ReminderEnabled = true });
        Start = start;
        _original = null;
    }

    public GroupEventDto ToDto(DateTime parsedStart)
    {
        var startsAt = _original != null && Start == _originalStart ? _original.StartsAtUtc : parsedStart.ToUniversalTime();
        var until = _original != null && Until == _originalUntil ? _original.Recurrence?.UntilUtc
            : DateTime.TryParse(Until, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var end) ? end.ToUniversalTime() : (DateTime?)null;
        var result = _original is null ? new GroupEventDto(Id == Guid.Empty ? Guid.NewGuid() : Id, Title.Trim(), startsAt) : _original with { };
        return result with
        {
            Title = Title.Trim(), Description = Optional(Description), StartsAtUtc = startsAt,
            EndsAtUtc = _original != null && Start == _originalStart && DurationMinutes == _originalDuration ? _original.EndsAtUtc : startsAt.AddMinutes(DurationMinutes),
            ReminderEnabled = ReminderEnabled, Plot = Optional(Plot),
            WorldId = uint.TryParse(World, NumberStyles.None, CultureInfo.InvariantCulture, out var world) && world > 0 ? world : null,
            Hosts = Terms(Hosts), ThemeTags = Terms(Tags), ContentWarnings = Terms(Warnings),
            Capacity = Capacity > 0 ? Capacity : null, BannerImageHash = Optional(Banner), IsPublic = IsPublic, ContentRating = Rating,
            Recurrence = Recurring ? new GroupEventRecurrenceDto { Frequency = Frequency, Interval = Interval,
                DaysOfWeekMask = Frequency == RpEventRecurrenceFrequency.Weekly ? DaysMask : 0,
                UntilUtc = until, OccurrenceCount = OccurrenceCount > 0 ? OccurrenceCount : null } : null,
        };
    }

    private static string? Optional(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static List<string> Terms(string value) => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
