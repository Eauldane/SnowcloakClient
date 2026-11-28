namespace Snowcloak.Core.EnvironmentSnapshots;

public static class SnapshotPlugins
{
    public static readonly string[] Names = ["Penumbra", "Glamourer", "CustomizePlus", "SimpleHeels", "Honorific", "Moodles", "PetRenamer"];

    public static bool IsSupported(string name) => Names.Contains(name, StringComparer.Ordinal);

    public static string DisplayName(string name) => name switch
    {
        "CustomizePlus" => "Customize+",
        "SimpleHeels" => "Heels",
        "PetRenamer" => "Pet Names",
        _ => name,
    };
}
