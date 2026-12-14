namespace Snowcloak.Core.EnvironmentSnapshots;

public static class SnapshotPlugins
{
    public static readonly string[] Names = ["Weave", "Penumbra", "Glamourer", "CustomizePlus", "SimpleHeels", "Honorific", "Moodles", "PetRenamer"];

    public static bool IsSupported(string name) => Names.Contains(name, StringComparer.Ordinal);

    public static bool ForProvider(string name, bool weave) => IsSupported(name)
        && (weave ? name is not ("Penumbra" or "Glamourer") : name is not "Weave");

    public static string DisplayName(string name) => name switch
    {
        "CustomizePlus" => "Customize+",
        "SimpleHeels" => "Heels",
        "PetRenamer" => "Pet Names",
        _ => name,
    };
}
