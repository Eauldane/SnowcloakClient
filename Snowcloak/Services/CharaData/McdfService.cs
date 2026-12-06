using Snowcloak.API.Data;
using ElezenTools.Services;
using System.Collections.Concurrent;
using ElezenTools.Core.Async;
using Microsoft.Extensions.Logging;
using Snowcloak.Interop.Ipc;
using Snowcloak.PlayerData.Handlers;
using Snowcloak.Services.CharaData.Models;

namespace Snowcloak.Services.CharaData;

public sealed class McdfService : IDisposable
{
    private readonly ILogger<McdfService> _logger;
    private readonly CharaDataFileHandler _fileHandler;
    private readonly CharaDataCharacterHandler _characterHandler;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly IpcManager _ipcManager;
    private readonly CharaDataApplicationService _applicationService;
    private readonly ConcurrentDictionary<Guid, Task> _applications = new();

    public McdfService(ILogger<McdfService> logger, CharaDataFileHandler fileHandler,
        CharaDataCharacterHandler characterHandler, DalamudUtilService dalamudUtilService,
        IpcManager ipcManager, CharaDataApplicationService applicationService)
    {
        _logger = logger;
        _fileHandler = fileHandler;
        _characterHandler = characterHandler;
        _dalamudUtilService = dalamudUtilService;
        _ipcManager = ipcManager;
        _applicationService = applicationService;
    }

    public AsyncOp McdfApplication { get; } = new();
    public AsyncOp Export { get; } = new();
    public Task<(MareCharaFileHeader LoadedFile, long ExpectedLength)>? LoadedMcdfHeader { get; private set; }

    public bool IsBusy => McdfApplication.IsRunning || Export.IsRunning || _applications.Values.Any(static task => !task.IsCompleted);

    public void LoadMcdf(string filePath)
    {
        LoadedMcdfHeader = _fileHandler.LoadCharaFileHeader(filePath);
        McdfApplication.Reset();
    }

    public Task ApplyFileAsync(string filePath, string charaName, nint? expectedAddress = null)
        => StartApplication(async () =>
        {
            var selected = await _fileHandler.LoadCharaFileHeader(filePath).ConfigureAwait(false);
            await ApplySelectedFileAsync(selected, charaName, expectedAddress).ConfigureAwait(false);
        });

    public void McdfApplyToTarget(string charaName)
    {
        var selected = LoadedMcdfHeader;
        if (selected?.IsCompletedSuccessfully != true) return;
        var header = selected.Result;
        _ = StartApplication(() => ApplySelectedFileAsync(header, charaName));
    }

    private Task StartApplication(Func<Task> operation)
    {
        var id = Guid.NewGuid();
        var task = McdfApplication.Run(operation);
        _applications[id] = task;
        _ = task.ContinueWith(_ => _applications.TryRemove(id, out var ignored),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    private async Task ApplySelectedFileAsync((MareCharaFileHeader LoadedFile, long ExpectedLength) selected, string charaName, nint? expectedAddress = null)
    {
        List<string> actuallyExtractedFiles = [];
        var applicationId = Guid.NewGuid();
        try
        {
            using var tempHandler = await _characterHandler.TryCreateGameObjectHandler(charaName, true).ConfigureAwait(false);
            if (tempHandler == null || expectedAddress.HasValue && tempHandler.Address != expectedAddress.Value)
                throw new InvalidOperationException("The selected character is no longer available.");
            var playerChar = await _dalamudUtilService.GetPlayerCharacterAsync().ConfigureAwait(false);
            var isSelf = playerChar != null && string.Equals(playerChar.Name.TextValue, tempHandler.Name, StringComparison.Ordinal);
            var charaFile = selected.LoadedFile;
            _applicationService.ApplicationProgress.Report("Extracting MCDF data");
            var extractedFiles = _fileHandler.McdfExtractFiles(charaFile, selected.ExpectedLength, actuallyExtractedFiles);
            foreach (var entry in charaFile.CharaFileData.FileSwaps.SelectMany(k => k.GamePaths, (k, p) => new KeyValuePair<string, string>(p, k.FileSwapPath)))
                extractedFiles[entry.Key] = entry.Value;

            _applicationService.ApplicationProgress.Report("Applying MCDF data");
            var extended = await CharaDataMetaInfoExtendedDto.Create(new(charaFile.FilePath, new UserData(string.Empty)), _dalamudUtilService).ConfigureAwait(false);
            await _applicationService.ApplyDataAsync(applicationId, tempHandler, isSelf, autoRevert: false, extended,
                extractedFiles, charaFile.CharaFileData.ManipulationData, charaFile.CharaFileData.CommonSyncAppearance ?? charaFile.CharaFileData.GlamourerData,
                charaFile.CharaFileData.CustomizePlusData, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to apply MCDF");
            throw;
        }
        finally
        {
            foreach (var file in actuallyExtractedFiles)
            {
                try { File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Could not delete an extracted MCDF file");
                }
            }
        }
    }

    public Task McdfApplyToGposeTarget()
    {
        var selected = LoadedMcdfHeader;
        if (selected?.IsCompletedSuccessfully != true) return Task.CompletedTask;
        var header = selected.Result;
        return StartApplication(async () =>
        {
            var apply = await _applicationService.CanApplyInGpose().ConfigureAwait(false);
            if (!apply.CanApply) throw new InvalidOperationException("The selected GPose character is no longer available.");
            await ApplySelectedFileAsync(header, apply.TargetName).ConfigureAwait(false);
        });
    }

    public void McdfSpawnApplyToGposeTarget()
    {
        var selected = LoadedMcdfHeader;
        if (selected?.IsCompletedSuccessfully != true) return;
        var header = selected.Result;
        _ = StartApplication(async () =>
        {
            var newActor = await _ipcManager.Domains.SpawnGposeActorAsync().ConfigureAwait(false)
                ?? throw new InvalidOperationException("Could not create the GPose character.");
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            var target = await Service.RunOnFrameworkAsync(() =>
            {
                unsafe { GposeService.GposeTarget = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)newActor.Address; }
                return (Name: newActor.Name.TextValue, newActor.Address);
            }).ConfigureAwait(false);
            await ApplySelectedFileAsync(header, target.Name, target.Address).ConfigureAwait(false);
        });
    }

    public void SaveMareCharaFile(string description, string filePath)
        => _ = Export.Run(() => _fileHandler.SaveCharaFileAsync(description, filePath));

    public void Dispose()
    {
        try
        {
            var tasks = new[] { McdfApplication.Task, Export.Task, LoadedMcdfHeader }
                .Where(t => t is { IsCompleted: false }).Cast<Task>()
                .Concat(_applications.Values.Where(static task => !task.IsCompleted)).Distinct().ToArray();
            if (tasks.Length != 0)
                Task.WhenAll(tasks).Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "MCDF service task drain observed a failure");
        }
    }
}
