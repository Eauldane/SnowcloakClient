using System.Numerics;
using System.Globalization;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using ElezenTools.Data;
using ElezenTools.UI;
using ElezenTools.UI.Mvu;
using Snowcloak.API.Dto.TemporaryAppearance;
using Snowcloak.Services;
using Snowcloak.Services.Pairing;
using Snowcloak.UI.PairingAvailability;

namespace Snowcloak.UI.Components;

public static class PendingPairRequestSection
{
    public static void Draw(IReadOnlyList<PendingPairRequestRow> pendingRequests, IDispatcher dispatch)
    {
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(9f, 4f) * ImGuiHelpers.GlobalScale);
        using var spacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(7f, 5f) * ImGuiHelpers.GlobalScale);
        foreach (var request in pendingRequests.OrderBy(request => request.RequestedAt))
            DrawRequestRow(request, dispatch);
    }

    private static void DrawRequestRow(PendingPairRequestRow request, IDispatcher dispatch)
    {
        using var id = ImRaii.PushId(request.RequestId.ToString());
        var scale = ImGuiHelpers.GlobalScale;
        var name = request.ShowAlias ? $"{request.DisplayName} ({request.AliasOrUid})" : request.DisplayName;
        ImGui.BeginGroup();
        if (request.CharacterSnapshot is { ClassJobId: > 0 } snapshot)
        {
            ImGui.Dummy(DrawJobBadge(snapshot, ImGui.GetCursorScreenPos()));
            ImGui.SameLine();
        }
        ImGui.AlignTextToFramePadding();
        ImGui.PushTextWrapPos(0);
        ImGui.TextUnformatted(name);
        if (!string.IsNullOrWhiteSpace(request.MetadataText))
        {
            using var muted = ImRaii.PushColor(ImGuiCol.Text, SnowcloakColours.CompactTextMuted);
            ImGui.TextUnformatted(request.MetadataText);
        }
        ImGui.PopTextWrapPos();
        ImGui.Dummy(new Vector2(ImGui.GetContentRegionAvail().X, 0));
        ImGui.EndGroup();
        if (ImGui.IsItemHovered())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            ImGui.SetTooltip($"Requested {request.RequestedAt.LocalDateTime:g}");
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) || ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                ImGui.OpenPopup("##request");
        }

        using var colors = ImRaii.PushColor(ImGuiCol.PopupBg, Colour.WithAlpha(SnowcloakColours.CompactPanel, 1f));
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12, 10) * scale);
        var fullWidth = ElezenImgui.GetIconButtonTextSize(FontAwesomeIcon.UserPlus, "Pair permanently")
            + ElezenImgui.GetIconButtonTextSize(FontAwesomeIcon.Clock, "Pair temporarily...")
            + ElezenImgui.GetIconButtonTextSize(FontAwesomeIcon.Times, "Decline") + 2 * ImGui.GetStyle().ItemSpacing.X;
        var compact = fullWidth > ImGui.GetContentRegionAvail().X;
        if (ElezenImgui.ShowIconButton(FontAwesomeIcon.UserPlus, compact ? "Permanent" : "Pair permanently"))
            dispatch.Dispatch(new RespondPairRequestIntent(request.RequestId, true));
        var temporary = NextButton(FontAwesomeIcon.Clock, compact ? "Temporary..." : "Pair temporarily...");
        if (NextButton(FontAwesomeIcon.Times, "Decline"))
            dispatch.Dispatch(new RespondPairRequestIntent(request.RequestId, false));

        static bool NextButton(FontAwesomeIcon icon, string label)
        {
            var right = ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X;
            if (ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X + ElezenImgui.GetIconButtonTextSize(icon, label) <= right)
                ImGui.SameLine();
            return ElezenImgui.ShowIconButton(icon, label);
        }

        if (ImGui.BeginPopup("##request"))
        {
            var width = MathF.Max(ImGui.CalcTextSize(name).X, ImGui.CalcTextSize("View Snowcloak Profile").X + 52 * scale);
            ImGui.TextUnformatted(name);
            ModernSection.SoftSeparator();
            if (FrostbrandPlayerMenu.Item(FontAwesomeIcon.User, "View Snowcloak Profile", width))
                dispatch.Dispatch(new ViewProfileIntent(request.Ident));
            ModernSection.SoftSeparator();
            if (FrostbrandPlayerMenu.Item(FontAwesomeIcon.UserPlus, "Pair permanently", width))
                dispatch.Dispatch(new RespondPairRequestIntent(request.RequestId, true));
            temporary = FrostbrandPlayerMenu.Item(FontAwesomeIcon.Clock, "Pair temporarily...", width);
            if (FrostbrandPlayerMenu.Item(FontAwesomeIcon.Times, "Decline", width))
                dispatch.Dispatch(new RespondPairRequestIntent(request.RequestId, false));
            ModernSection.SoftSeparator();
            if (FrostbrandPlayerMenu.Item(FontAwesomeIcon.Flag, "Report", width))
                dispatch.Dispatch(new ReportRequesterIntent(request.RequesterUid, request.Ident));
            if (FrostbrandPlayerMenu.Item(FontAwesomeIcon.UserSlash, "Block all contact", width))
                dispatch.Dispatch(new BlockPairRequesterIntent(request.RequestId, request.RequesterUid));
            ImGui.EndPopup();
        }
        if (temporary) ImGui.OpenPopup("##duration");
        if (ImGui.BeginPopup("##duration"))
        {
            ImGui.TextUnformatted(name);
            ModernSection.SoftSeparator();
            Duration("30 minutes", TemporaryPairDuration.HalfHour);
            Duration("1 hour", TemporaryPairDuration.Hour);
            Duration("3 hours", TemporaryPairDuration.ThreeHours);
            Duration("Until logout", TemporaryPairDuration.UntilLogout);
            ImGui.EndPopup();
        }
        ModernSection.SoftSeparator();

        void Duration(string label, TemporaryPairDuration duration)
        {
            if (ImGui.MenuItem(label)) dispatch.Dispatch(new RespondPairRequestIntent(request.RequestId, true, duration));
        }
    }

    private static Vector2 DrawJobBadge(PairRequesterCharacterSnapshot snapshot, Vector2 min)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var job = ElezenData.Jobs.GetById(snapshot.ClassJobId);
        var label = string.IsNullOrWhiteSpace(job?.Abbreviation)
            ? snapshot.ClassJobId.ToString(CultureInfo.InvariantCulture)
            : job.Value.Abbreviation;
        var textSize = ImGui.CalcTextSize(label);
        var size = new Vector2(MathF.Max(34f * scale, textSize.X + 12f * scale), 24f * scale);
        var color = job?.ClassColour ?? SnowcloakColours.CompactTextMuted;
        var fill = new Vector4(color.X, color.Y, color.Z, 0.18f);

        ImGui.GetWindowDrawList().AddRectFilled(min, min + size, Colour.Vector4ToColour(fill), 3f * scale);
        ImGui.GetWindowDrawList().AddText(min + (size - textSize) * 0.5f, Colour.Vector4ToColour(color), label);
        return size;
    }
}
