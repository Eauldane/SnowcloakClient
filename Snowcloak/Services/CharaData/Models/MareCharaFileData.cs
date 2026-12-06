using Snowcloak.API.Data;
using Snowcloak.API.Data.Enum;
using Snowcloak.Core.Appearance;
using Snowcloak.FileCache;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Snowcloak.Services.CharaData.Models;

public record MareCharaFileData
{
    public string Description { get; set; } = string.Empty;
    public string GlamourerData { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CommonSyncAppearance { get; set; }
    public string CustomizePlusData { get; set; } = string.Empty;
    public string ManipulationData { get; set; } = string.Empty;
    public List<FileData> Files { get; set; } = [];
    public List<FileSwap> FileSwaps { get; set; } = [];

    public MareCharaFileData() { }
    public MareCharaFileData(FileCacheManager manager, string description, CharacterData dto)
    {
        Description = description;

        GlamourerData = dto.GlamourerData.GetValueOrDefault(ObjectKind.Player) ?? string.Empty;
        if (dto.AppearanceData.ContainsKey(ObjectKind.Player))
            CommonSyncAppearance = Snowcloak.Core.CharaData.SavedAppearance.Write(dto);

        dto.CustomizePlusData.TryGetValue(ObjectKind.Player, out var customizePlusData);
        CustomizePlusData = customizePlusData ?? string.Empty;
        if (CustomizePlusData.StartsWith("CSS1:", StringComparison.Ordinal))
        {
            var morphs = MorphsSourceCodec.Decode(CustomizePlusData);
            try { CustomizePlusData = MorphsSourceCodec.Encode(morphs); }
            catch (NotSupportedException) when (CommonSyncAppearance != null) { CustomizePlusData = string.Empty; }
        }
        ManipulationData = dto.ManipulationData;

        if (dto.FileReplacements.TryGetValue(ObjectKind.Player, out var fileReplacements))
        {
            var grouped = fileReplacements.GroupBy(f => f.Hash, StringComparer.OrdinalIgnoreCase);

            foreach (var file in grouped)
            {
                if (string.IsNullOrEmpty(file.Key))
                {
                    foreach (var item in file)
                    {
                        FileSwaps.Add(new FileSwap(item.GamePaths, item.FileSwapPath));
                    }
                }
                else
                {
                    var caches = manager.GetFileCachesByHash(file.First().Hash);
                    var filePath = (caches.Penumbra ?? caches.Cache ?? caches.Subst)?.ResolvedFilepath;
                    if (filePath == null)
                        throw new FileNotFoundException("A required appearance file is missing from the local cache. Restore it and retry the export.", file.First().Hash);
                    Files.Add(new FileData(file.SelectMany(f => f.GamePaths), checked((int)new FileInfo(filePath).Length), file.First().Hash));
                }
            }
        }
    }

    public byte[] ToByteArray()
    {
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this));
    }

    public static MareCharaFileData FromByteArray(byte[] data)
    {
        return JsonSerializer.Deserialize<MareCharaFileData>(Encoding.UTF8.GetString(data))!;
    }

    public record FileSwap(IEnumerable<string> GamePaths, string FileSwapPath);

    public record FileData(IEnumerable<string> GamePaths, int Length, string Hash);
}
