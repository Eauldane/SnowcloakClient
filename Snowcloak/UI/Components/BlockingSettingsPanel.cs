using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using ElezenTools.UI;
using Snowcloak.Services;
using Snowcloak.Services.ServerConfiguration;

namespace Snowcloak.UI.Components;

public sealed class BlockingSettingsPanel(UserSafetyStore safety, NotesStore notes, UiFontService fonts)
{
    private string _uid = string.Empty;
    private string _search = string.Empty;
    private bool _oldestFirst;

    public void Draw()
    {
        safety.EnsureLoaded();
        fonts.SettingsHeading("Block a user");
        var buttonWidth = ImGui.CalcTextSize("Block user").X + ImGui.GetStyle().FramePadding.X * 2;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - buttonWidth - ImGui.GetStyle().ItemSpacing.X);
        ImGui.InputTextWithHint("##block-uid", "Player UID", ref _uid, 10);
        ImGui.SameLine();
        using (ImRaii.Disabled(!safety.IsAvailable || safety.IsBusy || string.IsNullOrWhiteSpace(_uid)))
        {
            if (ImGui.Button("Block user", new Vector2(buttonWidth, 0)))
            {
                safety.Block(_uid.Trim());
                _uid = string.Empty;
            }
        }

        ImGuiHelpers.ScaledDummy(5);
        ElezenImgui.ColouredWrappedText("Blocking removes direct pairing and temporary party sync. It also blocks discovery, pair requests and chat between you.", SnowcloakColours.CompactTextMuted);
        ElezenImgui.ColouredWrappedText("Appearance from shared syncshells may still be visible.", SnowcloakColours.CompactTextMuted);

        fonts.SettingsHeading("Blocked users");
        var blocked = safety.State.BlockedUsers;
        ImGui.SameLine();
        ImGui.TextDisabled($"({blocked.Count})");
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##blocked-search", "Search by name, note or UID", ref _search, 255);

        if (!safety.IsAvailable)
        {
            ImGui.TextDisabled("Connect to manage blocked users.");
            return;
        }
        if (!string.IsNullOrWhiteSpace(safety.Status))
            ElezenImgui.ColouredWrappedText(safety.Status, SnowcloakColours.CompactTextMuted);
        if (safety.IsBusy)
            ImGui.TextDisabled("Updating blocked users...");
        if (blocked.Count == 0)
        {
            if (!safety.IsBusy && !safety.HasError)
            {
                fonts.SettingsHeading("No blocked users");
                ElezenImgui.WrappedText("You can also block someone from their pair menu or profile.");
            }
            return;
        }

        var rows = blocked.Select(block => new
        {
            Block = block,
            Note = safety.ResolveBlockNote(block.User.UID),
            Reason = notes.GetBlockReason(block.User.UID),
        }).Where(row => string.IsNullOrWhiteSpace(_search)
            || row.Block.User.AliasOrUID.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || row.Block.User.UID.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || row.Note.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || row.Reason.Contains(_search, StringComparison.OrdinalIgnoreCase));
        rows = _oldestFirst ? rows.OrderBy(row => row.Block.BlockedAtUtc) : rows.OrderByDescending(row => row.Block.BlockedAtUtc);
        var displayed = rows.ToList();
        if (displayed.Count == 0)
        {
            ImGui.TextDisabled("No matching blocked users.");
            return;
        }

        using var table = ImRaii.Table("blocked-users", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
        if (!table) return;
        ImGui.TableSetupColumn("User", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Blocked", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("30 Dec 2026").X + 16 * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("Unblock").X + ImGui.GetStyle().FramePadding.X * 2);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextDisabled("User");
        ImGui.TableNextColumn();
        if (ImGui.Selectable(_oldestFirst ? "Blocked ↑" : "Blocked ↓"))
            _oldestFirst = !_oldestFirst;

        foreach (var row in displayed)
        {
            using var id = ImRaii.PushId(row.Block.User.UID);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            var name = string.IsNullOrWhiteSpace(row.Block.User.Alias) ? row.Note : row.Block.User.Alias;
            ImGui.TextUnformatted(name);
            if (!string.Equals(name, row.Note, StringComparison.Ordinal))
                ImGui.TextColored(SnowcloakColours.CompactTextMuted, row.Note);
            var reason = row.Reason;
            ImGui.SetNextItemWidth(-1);
            if (ImGui.InputTextWithHint("##reason", "Reason (optional, local)", ref reason, 2000))
                notes.SetBlockReason(row.Block.User.UID, reason);
            ImGuiHelpers.ScaledDummy(4);
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(row.Block.BlockedAtUtc.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture));
            ImGui.TableNextColumn();
            using (ImRaii.Disabled(safety.IsBusy))
            {
                if (ImGui.Button("Unblock"))
                    safety.Unblock(row.Block.User.UID);
            }
        }
    }
}
