using ElezenTools.Services;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Snowcloak.API.Data;
using Snowcloak.API.Data.Enum;
using Snowcloak.API.Dto.CharaData;
using Microsoft.Extensions.Logging;
using Snowcloak.FileCache;
using Snowcloak.PlayerData.Factories;
using Snowcloak.PlayerData.Handlers;
using Snowcloak.PlayerData.Services;
using Snowcloak.Services.CharaData.Models;
using Snowcloak.WebAPI.Files;

namespace Snowcloak.Services.CharaData;

public sealed partial class CharaDataFileHandler : IDisposable
{
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly FileCacheManager _fileCacheManager;
    private readonly FileDownloadManager _fileDownloadManager;
    private readonly FileUploadManager _fileUploadManager;
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly ILogger<CharaDataFileHandler> _logger;
    private readonly MareCharaFileDataFactory _mareCharaFileDataFactory;
    private readonly SnapshotBuilder _snapshotBuilder;

    public CharaDataFileHandler(ILogger<CharaDataFileHandler> logger, FileDownloadManagerFactory fileDownloadManagerFactory, FileUploadManager fileUploadManager, FileCacheManager fileCacheManager,
            DalamudUtilService dalamudUtilService, GameObjectHandlerFactory gameObjectHandlerFactory, SnapshotBuilder snapshotBuilder)
    {
        ArgumentNullException.ThrowIfNull(fileDownloadManagerFactory);

        _fileDownloadManager = fileDownloadManagerFactory.Create();
        _logger = logger;
        _fileUploadManager = fileUploadManager;
        _fileCacheManager = fileCacheManager;
        _dalamudUtilService = dalamudUtilService;
        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        _snapshotBuilder = snapshotBuilder;
        _mareCharaFileDataFactory = new(fileCacheManager);
    }

    internal async Task<(Dictionary<string, string> ModPaths, List<FileReplacementData> MissingFiles)> ComputeMissingFilesAsync(
        CharaDataDownloadDto charaDataDownloadDto, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(charaDataDownloadDto);

        Dictionary<string, string> modPaths = [];
        List<FileReplacementData> missingFiles = [];
        foreach (var file in charaDataDownloadDto.FileGamePaths)
        {
            var localCacheFile = _fileCacheManager.GetFileCacheByHash(file.HashOrFileSwap);
            if (localCacheFile == null)
            {
                var existingFile = missingFiles.Find(f => string.Equals(f.Hash, file.HashOrFileSwap, StringComparison.Ordinal));
                if (existingFile == null)
                {
                    missingFiles.Add(new FileReplacementData()
                    {
                        Hash = file.HashOrFileSwap,
                        GamePaths = [file.GamePath]
                    });
                }
                else
                {
                    existingFile.GamePaths = existingFile.GamePaths.Concat([file.GamePath]).ToArray();
                }
            }
            else
            {
                modPaths[file.GamePath] = localCacheFile.ResolvedFilepath;
            }
        }

        var installedResources = await _fileCacheManager.FindInstalledResourcesAsync(missingFiles.Select(file => file.Hash), token).ConfigureAwait(false);
        missingFiles.RemoveAll(file =>
        {
            if (!installedResources.TryGetValue(file.Hash, out var installed) || !installed.IsCurrent()) return false;
            foreach (var path in file.GamePaths) modPaths[path] = installed.Path;
            return true;
        });

        foreach (var swap in charaDataDownloadDto.FileSwaps)
        {
            modPaths[swap.GamePath] = swap.HashOrFileSwap;
        }
        return (modPaths, missingFiles);
    }

    public async Task<CharacterData?> CreatePlayerData()
    {
        var chara = await _dalamudUtilService.GetPlayerCharacterAsync().ConfigureAwait(false);
        if (_dalamudUtilService.IsInGpose)
        {
            chara = (IPlayerCharacter?)(await _dalamudUtilService.GetGposeCharacterFromObjectTableByNameAsync(chara.Name.TextValue, _dalamudUtilService.IsInGpose).ConfigureAwait(false));
        }

        if (chara == null)
            return null;

        using var tempHandler = await _gameObjectHandlerFactory.Create(ObjectKind.Player,
                        () => _dalamudUtilService.GetCharacterFromObjectTableByIndex(chara.ObjectIndex)?.Address ?? IntPtr.Zero, isWatched: false).ConfigureAwait(false);
        PlayerData.Data.CharacterData newCdata = new();
        var fragment = await _snapshotBuilder.BuildCharacterData(tempHandler, CancellationToken.None).ConfigureAwait(false);
        newCdata.SetFragment(ObjectKind.Player, fragment);
        if (newCdata.FileReplacements.TryGetValue(ObjectKind.Player, out var playerData) && playerData != null)
        {
            foreach (var data in playerData.Select(g => g.GamePaths))
            {
                data.RemoveWhere(g => g.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)
                    || g.EndsWith(".tmb", StringComparison.OrdinalIgnoreCase)
                    || g.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)
                    || (g.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase)
                        && !g.Contains("/weapon/", StringComparison.OrdinalIgnoreCase)
                        && !g.Contains("/equipment/", StringComparison.OrdinalIgnoreCase))
                    || (g.EndsWith(".atex", StringComparison.OrdinalIgnoreCase)
                        && !g.Contains("/weapon/", StringComparison.OrdinalIgnoreCase)
                        && !g.Contains("/equipment/", StringComparison.OrdinalIgnoreCase)));
            }

            playerData.RemoveWhere(g => g.GamePaths.Count == 0);
        }

        return newCdata.ToAPI();
    }

    public void Dispose()
    {
        _fileDownloadManager.Dispose();
    }

    internal async Task DownloadFilesAsync(GameObjectHandler tempHandler, List<FileReplacementData> missingFiles, Dictionary<string, string> modPaths, CancellationToken token, string? repairContext = null)
    {
        ArgumentNullException.ThrowIfNull(tempHandler);
        ArgumentNullException.ThrowIfNull(missingFiles);
        ArgumentNullException.ThrowIfNull(modPaths);

        await _fileDownloadManager.InitiateDownloadList(tempHandler, missingFiles, token, repairContext: repairContext == null ? null : new Snowcloak.API.Dto.FileRepair.FileRepairRequest { Context = Snowcloak.API.Dto.FileRepair.FileRepairContext.CharaData, ContextId = repairContext }).ConfigureAwait(false);
        await _fileDownloadManager.DownloadFiles(tempHandler, missingFiles, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        foreach (var file in missingFiles.SelectMany(m => m.GamePaths, (FileEntry, GamePath) => (FileEntry.Hash, GamePath)))
        {
            var localFile = _fileCacheManager.GetFileCacheByHash(file.Hash)?.ResolvedFilepath;
            if (localFile == null)
            {
                throw new FileNotFoundException("File not found locally.");
            }
            modPaths[file.GamePath] = localFile;
        }
    }

    public Task<(MareCharaFileHeader loadedCharaFile, long expectedLength)> LoadCharaFileHeader(string filePath)
    {
        return Task.Run(() =>
        {
            try
            {
                var result = McdfIo.ReadHeader(filePath, _logger);
                return (result.Header, result.ExpectedLength);
            }
            catch (Exception ex)
            {
                throw new InvalidDataException("Could not read the selected MCDF file.", ex);
            }
        });
    }

    internal Dictionary<string, string> McdfExtractFiles(MareCharaFileHeader? charaFileHeader, long expectedLength, ICollection<string> extractedFiles)
    {
        if (charaFileHeader == null) return [];

        return McdfIo.ExtractFiles(
            charaFileHeader,
            expectedLength,
            () => Path.Combine(_fileCacheManager.CacheFolder, "mare_" + Guid.NewGuid().ToString("N") + ".tmp"),
            extractedFiles,
            _logger);
    }

    internal async Task UpdateCharaDataAsync(CharaDataExtendedUpdateDto updateDto, Func<bool>? isCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(updateDto);

        var data = await CreatePlayerData().ConfigureAwait(false);
        var savedAppearance = data == null ? null : Snowcloak.Core.CharaData.SavedAppearance.Write(data);

        await Service.RunOnFrameworkAsync(() =>
        {
            if (data == null || isCurrent?.Invoke() == false) return;
            updateDto.GlamourerData = savedAppearance;

            var hasCustomizeData = data.CustomizePlusData.TryGetValue(ObjectKind.Player, out var customizeDataString);
            if (!hasCustomizeData) updateDto.CustomizeData = null;
            else updateDto.CustomizeData = customizeDataString;

            updateDto.ManipulationData = data.ManipulationData;

            var hasFiles = data.FileReplacements.TryGetValue(ObjectKind.Player, out var fileReplacements);
            if (!hasFiles)
            {
                updateDto.SetFileGamePaths([]);
                updateDto.SetFileSwaps([]);
            }
            else
            {
                updateDto.SetFileGamePaths(fileReplacements!.Where(u => string.IsNullOrEmpty(u.FileSwapPath)).SelectMany(u => u.GamePaths, (file, path) => new GamePathEntry(file.Hash, path)));
                updateDto.SetFileSwaps(fileReplacements!.Where(u => !string.IsNullOrEmpty(u.FileSwapPath)).SelectMany(u => u.GamePaths, (file, path) => new GamePathEntry(file.FileSwapPath, path)));
            }
        }).ConfigureAwait(false);
    }

    internal async Task SaveCharaFileAsync(string description, string filePath)
    {
        try
        {
            var data = await CreatePlayerData().ConfigureAwait(false);
            if (data == null) throw new InvalidOperationException("Character appearance is unavailable. Retry the export.");

            var mareCharaFileData = _mareCharaFileDataFactory.Create(description, data);
            MareCharaFileHeader header = new(MareCharaFileHeader.CurrentVersion, mareCharaFileData);
            await McdfIo.WriteAsync(
                header,
                filePath,
                hash =>
                {
                    var caches = _fileCacheManager.GetFileCachesByHash(hash);
                    return (caches.Penumbra ?? caches.Cache ?? caches.Subst)?.ResolvedFilepath;
                },
                _logger).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogFailureSavingMareCharaFile(_logger, ex);
            throw;
        }
    }

    internal async Task<List<string>> UploadFiles(List<string> fileList, ValueProgress<string> uploadProgress, CancellationToken token)
    {
        return await _fileUploadManager.UploadFiles(fileList, uploadProgress, token).ConfigureAwait(false);
    }

    [LoggerMessage(EventId = 0, Level = LogLevel.Error, Message = "Failure Saving Mare Chara File")]
    private static partial void LogFailureSavingMareCharaFile(ILogger logger, Exception exception);
}
