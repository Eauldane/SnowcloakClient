using Snowcloak.API.Dto.Venue;
using ElezenTools.Housing;

namespace Snowcloak.Services.Venue;

public sealed class VenueSyncshellPrompt
{
    public VenueSyncshellPrompt(VenueSyncshellDto venue, HousingPlotLocation location)
    {
        PromptId = Guid.NewGuid();
        Venue = venue;
        Location = location;
    }

    public Guid PromptId { get; }

    internal DateTime? DepartedAtUtc { get; set; }

    public VenueSyncshellDto Venue { get; }

    public HousingPlotLocation Location { get; }
}
