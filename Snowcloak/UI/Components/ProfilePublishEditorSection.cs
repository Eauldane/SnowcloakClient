using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility.Raii;
using Snowcloak.API.Data.Enum;
using Snowcloak.Core.Profiles;

namespace Snowcloak.UI.Components;

public sealed class ProfilePublishEditorSection
{
    public void DrawChecklist(ProfileEditSession session)
    {
        var checks = GetCompletenessChecks(session);
        var complete = checks.Count(check => check.Complete);
        var completion = checks.Length == 0 ? 0f : complete / (float)checks.Length;

        CharacterProfileUiShared.DrawSectionTitle("Profile Checklist");
        using (ImRaii.PushColor(ImGuiCol.PlotHistogram, SnowcloakColours.OnlineBlue))
        {
            ImGui.ProgressBar(completion, new System.Numerics.Vector2(-1f, 0f), $"{complete}/{checks.Length} prompts");
        }

        ImGui.TextColored(
            complete == checks.Length ? ImGuiColors.HealerGreen : ImGuiColors.DalamudYellow,
            complete == checks.Length
                ? "Checklist complete."
                : "Optional fields.");

        foreach (var check in checks)
        {
            ImGui.TextColored(check.Complete ? ImGuiColors.HealerGreen : ImGuiColors.DalamudGrey, check.Complete ? "[x]" : "[ ]");
            ImGui.SameLine();
            ImGui.TextUnformatted(check.Label);
            if (!check.Complete && !string.IsNullOrWhiteSpace(check.Hint))
            {
                ImGui.SameLine();
                ImGui.TextColored(ImGuiColors.DalamudGrey, $"- {check.Hint}");
            }
        }
    }

    public void DrawContentControls(ProfileEditSession session, Action markDirty)
    {
        CharacterProfileUiShared.DrawSectionTitle("Publishing");
        DrawRatingCombo("Public profile rating", session.PublicContentRating, value => session.PublicContentRating = value, markDirty);
        DrawRatingCombo("Full profile rating", session.ContentRating, value => session.ContentRating = value, markDirty);
        if ((int)session.ContentRating < (int)session.PublicContentRating)
        {
            session.ContentRating = session.PublicContentRating;
            markDirty();
        }

        ImGui.TextColored(ImGuiColors.DalamudGrey, "Adult visibility follows reader settings.");
    }

    private static void DrawRatingCombo(string label, ProfileContentRating value, Action<ProfileContentRating> setValue, Action markDirty)
    {
        ProfileEditorFieldControls.DrawFieldLabel(label);
        if (!ImGui.BeginCombo($"##{label}", value.ToString()))
        {
            return;
        }

        foreach (var rating in Enum.GetValues<ProfileContentRating>())
        {
            if (ImGui.Selectable(rating.ToString(), rating == value))
            {
                setValue(rating);
                markDirty();
            }
        }

        ImGui.EndCombo();
    }

    private static ProfileChecklistItem[] GetCompletenessChecks(ProfileEditSession session)
        =>
        [
            new("Character name", !string.IsNullOrWhiteSpace(session.CharacterName), ""),
            new("Pronouns", !string.IsNullOrWhiteSpace(session.Pronouns), ""),
            new("Tagline or at-a-glance detail", !string.IsNullOrWhiteSpace(session.Tagline) || !string.IsNullOrWhiteSpace(session.AtAGlanceText), ""),
            new("RP status or approachability", !string.IsNullOrWhiteSpace(session.RpStatus) || !string.IsNullOrWhiteSpace(session.Approachability), ""),
            new("At least one RP hook", session.Hooks.Any(hook => !string.IsNullOrWhiteSpace(hook.Title) || !string.IsNullOrWhiteSpace(hook.Description)), ""),
            new("At least one tag", session.Tags.Count > 0, ""),
            new("Portrait", !string.IsNullOrWhiteSpace(session.ProfileImageHash), ""),
        ];

    private readonly record struct ProfileChecklistItem(string Label, bool Complete, string Hint);
}
