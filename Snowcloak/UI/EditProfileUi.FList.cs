using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility.Raii;
using Snowcloak.API.Data.Enum;
using Snowcloak.Core.Profiles;

namespace Snowcloak.UI;

public sealed partial class EditProfileUi
{
    private string _fListUrl = string.Empty;
    private string _fListIdent = string.Empty;
    private string? _fListError;
    private CancellationTokenSource? _fListCancellation;
    private Task<FListProfile>? _fListFetch;
    private FListProfile? _fListProfile;
    private bool _fListIdentity;
    private bool _fListBiography = true;
    private bool _fListFields = true;
    private bool _fListInterests = true;
    private int _fListAudience = (int)ProfileAudience.Owner;
    private int _fListRating = (int)ProfileContentRating.Adult;
    private bool _pendingFListOpen;

    private void OpenFListImport()
    {
        _pendingFListOpen = false;
        _showProfileSettings = true;
        _editorSection = EditorSection.Import;
        _compactPreview = false;
        _webBuilder?.Hide();
    }

    private void DrawFListImportEntry()
    {
        using var disabled = ImRaii.Disabled(IsBusy || _webFlushRequest != null);
        if (!ImGui.Button("Import F-List")) return;
        RequestFListImport();
    }

    private void RequestFListImport()
    {
        if (IsBusy || _webFlushRequest != null) return;
        if (!_webPreview && !_useNativeEditor && _webBuilder is { Ready: true, Connected: true, Failure: null })
        { _pendingFListOpen = true; BeginWebFlush(commitFocused: true); }
        else OpenFListImport();
    }

    private void ConsumeFListImport()
    {
        if (_fListIdent != _session.LoadedIdent)
        {
            CancelFListFetch(); _fListProfile = null; _fListError = null;
            _fListIdent = _session.LoadedIdent;
        }
        if (_fListFetch is not { IsCompleted: true } operation) return;
        try { _fListProfile = operation.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        catch (Exception error) { _fListError = error.Message; }
        _fListFetch = null;
        _fListCancellation?.Dispose(); _fListCancellation = null;
    }

    private void CancelFListFetch()
    {
        _fListCancellation?.Cancel(); _fListCancellation?.Dispose(); _fListCancellation = null;
        _fListFetch = null;
    }

    private void DrawFListImport()
    {
        ImGui.TextDisabled("Public profiles only. No login required.");
        using (var disabled = ImRaii.Disabled(_fListFetch != null))
        {
            if (ImGui.InputText("Profile URL", ref _fListUrl, 2048)) { _fListProfile = null; _fListError = null; }
            if (ImGui.Button("Fetch profile"))
            {
                _fListProfile = null; _fListError = null;
                _fListCancellation = new();
                _fListFetch = FListProfileClient.FetchAsync(_fListUrl, _fListCancellation.Token);
                _ = ProfileOperationTask.ObserveAsync(_fListFetch);
            }
        }
        if (_fListFetch != null)
        {
            ImGui.SameLine();
            if (ImGui.Button("Cancel fetch")) CancelFListFetch();
            ImGui.TextDisabled("Fetching profile...");
        }
        if (_fListError != null) { using var colour = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed); ImGui.TextWrapped(_fListError); }
        if (_fListProfile is not { } profile) return;
        ImGui.Separator();
        ImGui.TextUnformatted(profile.Name);
        if (profile.Title.Length > 0) ImGui.TextWrapped(profile.Title);
        ImGui.Checkbox("Replace name and title", ref _fListIdentity);
        ImGui.Checkbox("Biography (plain text)", ref _fListBiography);
        ImGui.Checkbox($"Character fields ({profile.Fields.Count})", ref _fListFields);
        ImGui.Checkbox($"Interests ({profile.Interests.Count})", ref _fListInterests);
        ImGui.Combo("New content audience", ref _fListAudience, ["Public", "Paired", "Owner"], 3);
        ImGui.Combo("Content rating", ref _fListRating, ["General", "Mature", "Adult"], 3);
        if (_session.Builder?.Preferences.Count > 0 && _fListInterests)
            ImGui.TextUnformatted($"Interests: {_session.Builder.PreferenceAudience} (existing audience)");
        ImGui.TextWrapped("Snowcloak imports as closely as possible, but may simplify the formatting and cannot copy images.");
        ImGui.TextDisabled("Custom interests do not use catalogue comparisons.");
        using (var disabled = ImRaii.Disabled(IsBusy || _webFlushRequest != null))
        {
            if (ImGui.Button("Import into draft"))
            {
                try
                {
                    var result = FListProfileImportPolicy.Apply(_session.ToDocument(), profile,
                        new(_fListIdentity, _fListBiography, _fListFields, _fListInterests, (ProfileAudience)_fListAudience, (ProfileContentRating)_fListRating));
                    _builderEditor.RememberExternalEdit(_session);
                    LoadDocument(result.Document, markDirty: true);
                    SaveCurrentDraftImmediately();
                    SetStatus($"Imported into draft: {result.FieldsAdded} fields, {result.InterestsAdded} interests. Kept {result.InterestsKept} existing interests.");
                    _fListError = null;
                }
                catch (ArgumentException error) { _fListError = error.Message; }
            }
        }
        ImGui.Separator();
        if (ImGui.CollapsingHeader("Biography preview")) ImGui.TextWrapped(profile.Biography);
        if (ImGui.CollapsingHeader("Character fields preview"))
            foreach (var field in profile.Fields) ImGui.TextWrapped($"{field.Group} / {field.Label}: {field.Value}");
        if (ImGui.CollapsingHeader("Interests preview"))
            foreach (var interest in profile.Interests)
            {
                ImGui.TextWrapped($"{interest.Rating}: {interest.Name}");
                if (interest.Note.Length > 0) ImGui.TextWrapped(interest.Note);
            }
    }
}
