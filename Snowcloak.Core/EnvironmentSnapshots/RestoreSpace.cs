namespace Snowcloak.Core.EnvironmentSnapshots;

public readonly record struct RestoreSpaceFile(string DestinationVolume, long Bytes, long OriginalBytes);

public static class RestoreSpace
{
    public static Dictionary<string, long> RequiredBytes(string recoveryVolume, IEnumerable<RestoreSpaceFile> files, bool includeStaging, long alreadyStagedBytes = 0)
    {
        var required = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            Add(recoveryVolume, checked(file.OriginalBytes + (includeStaging ? file.Bytes : 0)));
            Add(file.DestinationVolume, file.Bytes);
        }
        if (includeStaging) Add(recoveryVolume, -alreadyStagedBytes);
        return required;

        void Add(string volume, long bytes) => required[volume] = checked(required.GetValueOrDefault(volume) + bytes);
    }
}
