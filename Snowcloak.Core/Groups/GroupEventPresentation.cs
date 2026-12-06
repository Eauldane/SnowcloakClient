using Snowcloak.API.Dto.Group;
using Snowcloak.API.Events;

namespace Snowcloak.Core.Groups;

public readonly record struct GroupEventOccurrence(GroupEventDto Series, GroupEventDto Display, bool IsActive);

public static class GroupEventPresentation
{
    private static readonly TimeSpan DefaultActiveWindow = TimeSpan.FromHours(1);

    public static GroupEventOccurrence? Resolve(GroupEventDto series, DateTime nowUtc)
    {
        var timed = series.EndsAtUtc.HasValue ? series : series with
        {
            EndsAtUtc = new DateTime(series.StartsAtUtc.Ticks
                + Math.Min(DefaultActiveWindow.Ticks, DateTime.MaxValue.Ticks - series.StartsAtUtc.Ticks), DateTimeKind.Utc),
        };
        var occurrence = GroupEventSchedule.Expand(timed, nowUtc, DateTime.MaxValue, limit: 2)
            .FirstOrDefault(item => item.EndsAtUtc > nowUtc);
        return occurrence == null ? null : new GroupEventOccurrence(series, occurrence, occurrence.StartsAtUtc <= nowUtc);
    }
}
