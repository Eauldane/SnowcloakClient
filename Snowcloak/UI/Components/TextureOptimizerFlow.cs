using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using ElezenTools.Core.Async;
using ElezenTools.UI;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using Snowcloak.Core.Analysis;
using Snowcloak.Interop.Ipc;
using Snowcloak.Services;
using System.Globalization;

namespace Snowcloak.UI.Components;

internal sealed class TextureOptimizerFlow : IDisposable, IProgress<(string, int)>
{
    private sealed record ConversionProgress(string Path, int Index, float Fraction);
    private volatile ConversionProgress _progress = new(string.Empty, 0, 0);
    private readonly CharacterAnalyzer _analyzer;
    // BC7 is 1 byte/pixel vs. 4 bytes/pixel for the uncompressed source most modded textures
    // ship as; no mip/dimension data is available on AnalysisFileEntry for an exact figure.
    private const double EstimatedBc7CompressionRatio = 0.25d;

    private readonly ILogger _logger;
    private readonly IpcManager _ipcManager;
    private readonly Dictionary<string, (TextureType TextureType, string[] Duplicates)> _plan = new(StringComparer.Ordinal);
    private readonly SingleFlightCts _cts = new();

    private bool _enabled;
    private bool _candidatesOnly;
    private IReadOnlyDictionary<string, AnalysisFileEntry>? _candidateSource;
    private IReadOnlyDictionary<string, AnalysisFileEntry>? _candidates;
    private bool _weave;
    private string? _result;
    private readonly Dictionary<string, string> _hashes = new(StringComparer.OrdinalIgnoreCase);
    private int _conversionTotal;

    public TextureOptimizerFlow(ILogger logger, IpcManager ipcManager, CharacterAnalyzer analyzer)
    {
        _logger = logger;
        _ipcManager = ipcManager;
        _analyzer = analyzer;
    }

    public AsyncOp Conversion { get; } = new();
    public bool Enabled => _enabled;
    public bool CandidatesOnly => _enabled && _candidatesOnly;

    public bool CanConvert(AnalysisFileSource source)
    {
        var native = source == AnalysisFileSource.NativeResources;
        if (_weave != native) ResetPlan();
        _weave = native;
        return native ? _ipcManager.Domains.CanConvertModTextures
            : source == AnalysisFileSource.Penumbra && !_ipcManager.Domains.UsesNativeResources;
    }

    public void ResetPlan()
    {
        _enabled = false;
        _candidatesOnly = false;
        _candidateSource = _candidates = null;
        _plan.Clear();
        _hashes.Clear();
    }

    public AnalysisBrowserColumn BuildColumn() => new(
        "BC7",
        96f * ImGuiHelpers.GlobalScale,
        ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort,
        sortSelector: null,
        drawCell: DrawCell);

    public void DrawOptionsPanel(IAnalysisSource source)
    {
        if (Conversion.IsRunning)
        {
            DrawProgress();
            return;
        }

        if (Conversion.IsCompleted)
        {
            // Reset() puts the op back to idle so this branch only fires once; AsyncOp has no
            // separate "consumed" flag, IsCompleted would otherwise stay true on every frame.
            if (Conversion.Faulted) _result = "Compression stopped. Check the Dalamud log and refresh your character data.";
            if (!_weave) _ = source.ComputeAnalysis(print: false, recalculate: true);
            ResetPlan();
            Conversion.Reset();
        }

        if (_result != null) ImGui.TextWrapped(_result);
        if (ImGui.Checkbox("Enable BC7 compression mode", ref _enabled) && !_enabled) ResetPlan();
        if (!_enabled) return;

        if (_weave)
        {
            ImGui.Checkbox("Show BC7 candidates only", ref _candidatesOnly);
        }
        else
        {
            ImGui.SameLine();
            ElezenImgui.ColouredText("Converting textures is irreversible!", ImGuiColors.DalamudRed);
            ElezenImgui.ColouredText("WARNING REGARDING TEXTURE COMPRESSION:", ImGuiColors.DalamudYellow);
            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudYellow))
                ImGui.TextWrapped("Converting to BC7 compression can reduce file size and VRAM use, especially for large textures."
                    + Environment.NewLine + "- Compression can cause some visual quality loss (colorsets, normal/greyscale maps especially)."
                    + Environment.NewLine + "- Not all textures benefit equally. Keep originals so you can reimport."
                    + Environment.NewLine + "- Texture compression is expensive and can take a while.");
        }

        if (_plan.Count == 0)
            return;

        if (AnalysisBrowser.DrawAccentButton(FontAwesomeIcon.PlayCircle,
            string.Format(CultureInfo.InvariantCulture, "Start compression of {0} texture(s)", _plan.Count), "start-compression"))
        {
            StartConversion();
        }
    }

    public IReadOnlyDictionary<string, AnalysisFileEntry> Candidates(IReadOnlyDictionary<string, AnalysisFileEntry> files)
    {
        if (_candidateSource == files && _candidates != null) return _candidates;
        _candidateSource = files;
        return _candidates = files.Values.Where(CanPick).ToDictionary(f => f.Hash, StringComparer.OrdinalIgnoreCase);
    }

    private bool CanPick(AnalysisFileEntry item)
        => item.FilePaths.Count != 0 && string.Equals(item.FileType, "tex", StringComparison.Ordinal)
            && (_weave ? item.TextureTraits is { CanConvertWithWeave: true } : !IsAlreadyBlockCompressed(item));

    private void DrawCell(AnalysisFileEntry item)
    {
        if (!_enabled || Conversion.IsRunning || !string.Equals(item.FileType, "tex", StringComparison.Ordinal)) return;
        if (!CanPick(item))
        {
            if (_weave) ImGui.TextDisabled(IsAlreadyBlockCompressed(item) ? "Compressed" : "Unsupported");
            return;
        }

        var filePath = item.FilePaths[0];
        var toConvert = _plan.ContainsKey(filePath);
        if (ImGui.Checkbox("###convert" + item.Hash, ref toConvert))
        {
            if (toConvert)
            {
                _plan[filePath] = (TextureType.Bc7Tex, item.FilePaths.Skip(1).ToArray());
                _hashes[filePath] = item.Hash;
            }
            else
            {
                _plan.Remove(filePath);
                _hashes.Remove(filePath);
            }
        }

        var risky = item.IsRiskyTexture;
        if (toConvert && !risky && (!_weave || item.TextureTraits?.Format is "A8R8G8B8" or "B8G8R8A8" or "B8G8R8X8" or "R8G8B8X8"))
        {
            ImGui.SameLine();
            var estimated = (long)(item.OriginalSize * EstimatedBc7CompressionRatio);
            using (ImRaii.PushColor(ImGuiCol.Text, SnowcloakColours.CompactTextMuted))
                ImGui.TextUnformatted(string.Format(CultureInfo.InvariantCulture, "~{0}", ElezenImgui.ByteToString(estimated)));
            ElezenImgui.AttachTooltip(string.Format(CultureInfo.InvariantCulture, "Estimated size after BC7 conversion: {0} -> ~{1}",
                ElezenImgui.ByteToString(item.OriginalSize), ElezenImgui.ByteToString(estimated)));
        }

        if (risky)
        {
            ImGui.SameLine();
            ElezenImgui.ShowIcon(FontAwesomeIcon.ExclamationTriangle, ImGuiColors.DalamudOrange);
            ElezenImgui.AttachTooltip("Texture flagged as risky for BC7 compression. Proceed with caution.");
            if (!toConvert)
                _plan.Remove(filePath);
        }
    }

    void IProgress<(string, int)>.Report((string, int) value) => Report(value.Item1, value.Item2, 0);

    private void Report(string path, int index, float fraction) => _progress = new(path, index, fraction);

    private void DrawProgress()
    {
        var current = _progress;
        var fraction = (Math.Max(0, current.Index - 1) + current.Fraction) / _conversionTotal;
        ImGui.ProgressBar(fraction, new(-1f, 0f), $"BC7   {current.Index:N0} / {_conversionTotal:N0}");
        if (ElezenImgui.ShowIconButton(FontAwesomeIcon.StopCircle, "Cancel compression"))
            _cts.Cancel();
        ImGui.SameLine();
        ImGui.TextUnformatted(Path.GetFileName(current.Path));
        ElezenImgui.AttachTooltip(current.Path);
    }

    private void StartConversion()
    {
        Report(string.Empty, 0, 0);
        var plan = new Dictionary<string, (TextureType TextureType, string[] Duplicates)>(_plan, StringComparer.Ordinal);
        _result = null;
        var weave = _weave;
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (weave)
            foreach (var (path, entry) in plan)
            {
                files[path] = _hashes[path];
                foreach (var duplicate in entry.Duplicates) files[duplicate] = _hashes[path];
            }
        _conversionTotal = weave ? files.Count : plan.Count;
        var snapshot = _analyzer.GetLastAnalysisSnapshot();

        _ = Conversion.Run(async () =>
        {
            using var scope = _cts.Begin();
            if (weave)
            {
                try
                {
                    var changed = await _ipcManager.Domains.ConvertModTextures(files.Keys.ToArray(), files.Values.ToArray(), Report, scope.Token).ConfigureAwait(false);
                    if (changed > 0) _analyzer.RefreshConvertedTextures(snapshot, files);
                    _result = $"Converted {changed} of {files.Count} files. {files.Count - changed} left unchanged.";
                }
                catch (OperationCanceledException) when (scope.Token.IsCancellationRequested) { _result = "Compression cancelled."; }
                catch (Exception error)
                {
                    _logger.LogError(error, "Weave texture compression failed");
                    _result = "Weave compression stopped. Check the Dalamud log and refresh your character data.";
                }
                return;
            }
            if (_ipcManager.Domains.UsesNativeResources) return;
            await _ipcManager.Penumbra.ConvertTextureFiles(_logger, plan, this, scope.Token).ConfigureAwait(false);
        });
    }

    private static bool IsAlreadyBlockCompressed(AnalysisFileEntry item)
    {
        var format = item.FormatSummary;
        return format.StartsWith("BC", StringComparison.OrdinalIgnoreCase)
            || format.StartsWith("ATI2", StringComparison.OrdinalIgnoreCase)
            || format.StartsWith("DXT", StringComparison.OrdinalIgnoreCase)
            || format.StartsWith("24864", StringComparison.Ordinal);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
