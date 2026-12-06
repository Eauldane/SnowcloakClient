namespace Snowcloak.PlayerData.Data;

public class CharacterDataFragment
{
    public Dictionary<Snowcloak.API.CommonSync.SyncDomain, byte[]> OptionalData { get; set; } = [];
    public byte[] AppearanceData { get; set; } = [];
    public byte[] ResourceMetadata { get; set; } = CommonSync.Contracts.CanonicalCodec.EncodeBody(new CommonSync.Contracts.MetadataBody([]));
    public string CustomizePlusScale { get; set; } = string.Empty;
    public HashSet<FileReplacement> FileReplacements { get; set; } = [];
    public string GlamourerString { get; set; } = string.Empty;
}
