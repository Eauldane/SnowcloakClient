using CommonSync.Contracts;
using Snowcloak.Interop.Ipc;

namespace Snowcloak.Core.Appearance;

public static class PetOwnerValidation
{
    public static void Require(PetOwner owner, string name, uint homeWorld, ulong contentId)
    {
        var mismatches = new List<string>();
        if (!string.Equals(owner.Name, name, StringComparison.Ordinal)) mismatches.Add("name");
        if (owner.HomeWorld != homeWorld) mismatches.Add("home world");
        if (owner.ContentId == 0) mismatches.Add("payload content ID is missing");
        else if (contentId == 0) mismatches.Add("target content ID is unavailable");
        else if (owner.ContentId != contentId) mismatches.Add("content ID");
        if (mismatches.Count != 0)
            throw new CommonSyncUnsupportedException("Pet owner validation failed: " + string.Join(", ", mismatches) + ".");
    }
}
