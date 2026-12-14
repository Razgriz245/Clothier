using System;
using System.Linq;
using System.Numerics;
using Clothier.Automation;
using Clothier.GameData;
using Clothier.Glamourer;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace Clothier.Windows;

/// <summary> Manage Clothier's automation sets: sets per character on the left, the selected set's designs on the right. </summary>
public sealed class AutomationWindow : Window, IDisposable
{
    private const string RenamePopupId = "###ClothierAutomationRename";
    private const string DeletePopupId = "###ClothierAutomationDelete";
    private const string JobsPopupId   = "###ClothierAutomationJobs";

    private readonly AutomationStore   store;
    private readonly AutomationService service;
    private readonly GlamourerService  glamourer;
    private readonly GameDataCatalog   catalog;

    private Guid?   selectedSet;
    private string? popupToOpen;
    private string  renameBuffer = string.Empty;
    private bool    renameFocus;
    private Guid    popupSet;
    private int     jobsEntry;
    private string  addSearch = string.Empty;

    public AutomationWindow(AutomationStore store, AutomationService service, GlamourerService glamourer, GameDataCatalog catalog)
        : base("Clothier Automation###ClothierAutomation")
    {
        this.store     = store;
        this.service   = service;
        this.glamourer = glamourer;
        this.catalog   = catalog;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(560, 300),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
        Size          = new Vector2(760, 440);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public void Dispose() { }

    public override void OnOpen()
        => glamourer.RequestRefresh();

    public override void Draw()
    {
        glamourer.Update();
        DragState.Tick();
        var character = AutomationService.CurrentCharacter();
        if (selectedSet is null && character is { } c)
            selectedSet = store.ActiveSet(c.Name, c.HomeWorld)?.Id;

        DrawHeader();
        ImGui.Separator();

        using (var left = ImRaii.Child("##ClothierAutomationSets", new Vector2(240 * ImGuiHelpers.GlobalScale, 0), true))
        {
            if (left.Success)
                DrawSetList(character);
        }

        ImGui.SameLine();
        using (var right = ImRaii.Child("##ClothierAutomationEntries", Vector2.Zero, true))
        {
            if (right.Success)
            {
                if (selectedSet is { } id && store.Get(id) is { } set)
                    DrawSet(set);
                else
                    ImGui.TextDisabled("Select or create a set on the left.");
            }
        }

        if (popupToOpen is not null)
        {
            ImGui.OpenPopup(popupToOpen);
            popupToOpen = null;
        }

        DrawRenamePopup();
        DrawDeletePopup();
        DrawJobsPopup();
    }

    private void DrawHeader()
    {
        var enabled = store.Enabled;
        if (ImGui.Checkbox("Enable Clothier automation", ref enabled))
            store.Enabled = enabled;

        ImGui.SameLine();
        using (ImRaii.Disabled(!Plugin.ClientState.IsLoggedIn))
        {
            if (ImGui.Button("Apply now"))
            {
                if (service.ApplyNow() is { } problem)
                    Notify.Warning(problem);
                else
                    Notify.Success("Applied your Clothier automation set.");
            }
        }

        ImGui.TextWrapped(
            "Clothier applies the enabled set of the character you're playing after login, job changes and zone changes, "
          + "designs in order from top to bottom. If Glamourer's own automation is also enabled for this character, "
          + "Glamourer applies first and Clothier's set goes on top.");
        if (!glamourer.IsAvailable)
            ImGui.TextColored(ImGuiColors.DalamudYellow, glamourer.UnavailableReason ?? "Glamourer is not available.");
    }

    // ---------------------------------------------------------------- set list

    private void DrawSetList(CharacterKey? character)
    {
        var groups = store.Sets
            .GroupBy(s => (s.CharacterName, s.HomeWorld))
            .OrderByDescending(g => character is { } c && g.Key.CharacterName == c.Name && g.Key.HomeWorld == c.HomeWorld)
            .ThenBy(g => g.Key.CharacterName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var group in groups)
        {
            ImGui.TextDisabled($"{group.Key.CharacterName} ({catalog.WorldName(group.Key.HomeWorld)})");
            foreach (var set in group.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList())
                DrawSetRow(set);
            ImGui.Spacing();
        }

        if (groups.Count == 0)
            ImGui.TextDisabled("No automation sets yet.");

        ImGui.Separator();
        using (ImRaii.Disabled(character is null))
        {
            if (ImGui.Button("New set for this character", new Vector2(-1, 0)) && character is { } c)
            {
                var set = store.Create(c.Name, c.Name, c.HomeWorld);
                selectedSet = set.Id;
            }
        }

        if (character is null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Log in to create a set for your character.");
    }

    private void DrawSetRow(AutomationSet set)
    {
        using var id = ImRaii.PushId(set.Id.ToString());
        var enabled = set.Enabled;
        if (ImGui.Checkbox("##enabled", ref enabled))
            store.SetEnabled(set, enabled);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Enabled. Only one set per character can be enabled.");

        ImGui.SameLine();
        if (ImGui.Selectable(set.Name, selectedSet == set.Id))
            selectedSet = set.Id;

        using var ctx = ImRaii.ContextPopupItem("##setContext");
        if (!ctx.Success)
            return;

        if (ImGui.MenuItem("Rename"))
        {
            popupSet     = set.Id;
            renameBuffer = set.Name;
            renameFocus  = true;
            popupToOpen  = RenamePopupId;
        }

        if (ImGui.MenuItem("Duplicate"))
            selectedSet = store.Duplicate(set).Id;

        if (ImGui.MenuItem("Delete"))
        {
            popupSet    = set.Id;
            popupToOpen = DeletePopupId;
        }
    }

    // ---------------------------------------------------------------- entries

    private void DrawSet(AutomationSet set)
    {
        ImGui.TextUnformatted($"{set.Name}  -  {set.CharacterName} ({catalog.WorldName(set.HomeWorld)})");
        if (!set.Enabled)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("(disabled)");
        }

        ImGui.Spacing();
        if (set.Entries.Count == 0)
            ImGui.TextDisabled("No designs yet. Add one below or drag one here from the design browser.");

        using (var table = ImRaii.Table("##entries", 4, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg))
        {
            if (table.Success)
            {
                ImGui.TableSetupColumn("#",       ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn("Design",  ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Jobs",    ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed);

                for (var i = 0; i < set.Entries.Count; ++i)
                {
                    if (!DrawEntry(set, i))
                        break; // The list changed; draw the rest next frame.
                }
            }
        }

        ImGui.Spacing();
        DrawAddDesign(set);
        DrawDropZone(set);
    }

    /// <summary> Draw one entry row. Returns false if the entry list was changed. </summary>
    private bool DrawEntry(AutomationSet set, int index)
    {
        var entry = set.Entries[index];
        using var id = ImRaii.PushId(index);
        ImGui.TableNextRow();

        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted($"{index + 1}.");

        ImGui.TableNextColumn();
        if (glamourer.Design(entry.DesignId) is { } design)
            ImGui.TextUnformatted(design.Name);
        else if (glamourer.IsAvailable)
            ImGui.TextColored(ImGuiColors.DalamudRed, "Missing design");
        else
            ImGui.TextDisabled(entry.DesignId.ToString());

        ImGui.TableNextColumn();
        if (ImGui.Button($"{catalog.JobsLabel(entry.Jobs)}##jobs", new Vector2(-1, 0)))
        {
            popupSet    = set.Id;
            jobsEntry   = index;
            popupToOpen = JobsPopupId;
        }

        ImGui.TableNextColumn();
        using (ImRaii.Disabled(index == 0))
        {
            if (ImGui.ArrowButton("##up", ImGuiDir.Up))
            {
                store.MoveEntry(set, index, index - 1);
                return false;
            }
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(index == set.Entries.Count - 1))
        {
            if (ImGui.ArrowButton("##down", ImGuiDir.Down))
            {
                store.MoveEntry(set, index, index + 1);
                return false;
            }
        }

        ImGui.SameLine();
        if (ImGui.Button("Remove"))
        {
            store.RemoveEntry(set, entry);
            return false;
        }

        return true;
    }

    private void DrawAddDesign(AutomationSet set)
    {
        ImGui.SetNextItemWidth(-1);
        using var combo = ImRaii.Combo("##addDesign", "Add design", ImGuiComboFlags.HeightLarge);
        if (!combo.Success)
        {
            addSearch = string.Empty;
            return;
        }

        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##addSearch", "Search designs...", ref addSearch, 128);

        foreach (var design in glamourer.Designs)
        {
            if (addSearch.Length > 0 && !design.Name.Contains(addSearch, StringComparison.OrdinalIgnoreCase))
                continue;

            if (ImGui.Selectable($"{design.Name}##{design.Id}"))
            {
                store.AddEntry(set, design.Id);
                addSearch = string.Empty;
            }
        }
    }

    /// <summary> A target for designs dragged from the browser grid. </summary>
    private void DrawDropZone(AutomationSet set)
    {
        using (ImRaii.PushColor(ImGuiCol.Button, ImGui.GetColorU32(ImGuiCol.FrameBg)))
            ImGui.Button("Drop designs here to add them", new Vector2(-1, 2 * ImGui.GetFrameHeight()));

        using var target = ImRaii.DragDropTarget();
        if (!target.Success || DragState.Designs.Count == 0)
            return;

        // Only designs are accepted: a drag that also carries folders has the folder tag and is refused here.
        if (!ImGui.AcceptDragDropPayload(DragState.DesignPayload).IsNull)
        {
            foreach (var design in DragState.Designs)
                store.AddEntry(set, design);
            DragState.Clear();
        }
    }

    // ---------------------------------------------------------------- popups

    private void DrawRenamePopup()
    {
        using var popup = ImRaii.PopupModal("Rename Set" + RenamePopupId, ImGuiWindowFlags.AlwaysAutoResize);
        if (!popup.Success)
            return;

        if (store.Get(popupSet) is not { } set)
        {
            ImGui.CloseCurrentPopup();
            return;
        }

        if (renameFocus)
        {
            ImGui.SetKeyboardFocusHere();
            renameFocus = false;
        }

        ImGui.SetNextItemWidth(250 * ImGuiHelpers.GlobalScale);
        var enter = ImGui.InputText("##name", ref renameBuffer, 64, ImGuiInputTextFlags.EnterReturnsTrue);
        var valid = renameBuffer.Trim().Length > 0;

        bool confirm;
        using (ImRaii.Disabled(!valid))
            confirm = ImGui.Button("OK") || (enter && valid);

        if (confirm)
        {
            store.Rename(set, renameBuffer);
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape))
            ImGui.CloseCurrentPopup();
    }

    private void DrawDeletePopup()
    {
        using var popup = ImRaii.PopupModal("Delete Set" + DeletePopupId, ImGuiWindowFlags.AlwaysAutoResize);
        if (!popup.Success)
            return;

        if (store.Get(popupSet) is not { } set)
        {
            ImGui.CloseCurrentPopup();
            return;
        }

        ImGui.Text($"Delete the automation set \"{set.Name}\"?");
        ImGui.TextDisabled("No Glamourer designs are deleted.");
        if (ImGui.Button("Delete"))
        {
            store.Delete(set);
            if (selectedSet == set.Id)
                selectedSet = null;
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape))
            ImGui.CloseCurrentPopup();
    }

    private void DrawJobsPopup()
    {
        using var popup = ImRaii.Popup(JobsPopupId);
        if (!popup.Success)
            return;

        if (store.Get(popupSet) is not { } set || jobsEntry < 0 || jobsEntry >= set.Entries.Count)
        {
            ImGui.CloseCurrentPopup();
            return;
        }

        var entry = set.Entries[jobsEntry];
        var all   = entry.Jobs.Count == 0;
        if (ImGui.Checkbox("All jobs", ref all) && all)
            store.SetJobs(entry, []);

        ImGui.Separator();
        if (!catalog.IsReady)
        {
            ImGui.TextDisabled("Loading jobs...");
            return;
        }

        const int columns = 6;
        using var table = ImRaii.Table("##jobs", columns, ImGuiTableFlags.SizingFixedFit);
        if (!table.Success)
            return;

        foreach (var job in catalog.Jobs)
        {
            ImGui.TableNextColumn();
            var on = entry.Jobs.Contains(job.Id);
            if (ImGui.Checkbox($"{job.Abbreviation}##{job.Id}", ref on))
                store.SetJobs(entry, on ? entry.Jobs.Append(job.Id) : entry.Jobs.Where(j => j != job.Id));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(job.Name);
        }
    }
}
