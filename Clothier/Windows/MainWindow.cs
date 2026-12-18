using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Clothier.Automation;
using Clothier.Folders;
using Clothier.GameData;
using Clothier.Glamourer;
using Clothier.Penumbra;
using Clothier.Thumbnails;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Components;
using Glamourer.Api.Enums;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace Clothier.Windows;

/// <summary> The design browser: Clothier's folder tree on the left, a grid of Glamourer designs on the right. </summary>
public sealed class MainWindow : Window, IDisposable
{
    private const string NamePopupId    = "###ClothierFolderName";
    private const string DeletePopupId  = "###ClothierFolderDelete";
    private const int    MaxNameLength  = 64;

    private readonly Configuration    config;
    private readonly FolderStore      folders;
    private readonly GlamourerService glamourer;

    // Selection. A null folder means "Home": the top level, with the designs that aren't in any folder.
    private Guid? selectedFolder;
    private bool  favoritesView; // the grid shows Favorites instead of selectedFolder
    private string search = string.Empty;

    // Grid selection: any number of designs and folder tiles (Ctrl / Shift click), like Explorer.
    private readonly record struct GridItem(bool IsFolder, Guid Id);
    private readonly HashSet<Guid> selDesigns = [];
    private readonly HashSet<Guid> selFolders = [];
    private GridItem?       primary;            // the last-clicked item, shown in the preview pane
    private GridItem?       anchor;             // where a Shift-click range starts
    private List<GridItem>  gridOrder = [];     // the grid as last drawn: folders, then designs
    private bool            scrollToPrimary;    // scroll the primary tile into view on the next draw
    private ILookup<Guid?, DesignInfo> byFolder = Array.Empty<DesignInfo>().ToLookup(d => (Guid?)null);
    private readonly HashSet<Guid> revealInTree = [];

    // "New design" popup state.
    private string newDesignName = string.Empty;
    private bool   newDesignEmpty;
    private bool   newDesignNoEquipment; // kept for the session, not saved
    private bool   newDesignNoCustomize;
    private bool   focusNewDesign;

    // "Import from Glamourer" popup state.
    private bool          importMoveSorted;
    private bool          importFirstUse;    // opened by the first-use offer: welcome text and "Not now"
    private ImportPreview importPreview;

    // Popup state.
    private string? popupToOpen;
    private bool    renaming;        // false: creating a new folder
    private Guid?   nameParent;      // parent for a new folder
    private Guid    nameTarget;      // folder being renamed
    private string  nameBuffer = string.Empty;
    private bool    focusName;
    private Guid    deleteTarget;

    // "Apply to current Automation" popup state.
    private DesignInfo?   automationDesign;
    private CharacterKey  automationCharacter;
    private int           automationChoice;   // entry index to replace, or -1 to add a new entry

    private readonly Action             openAutomation;
    private readonly AutomationStore    automation;
    private readonly AutomationService  automationService;
    private readonly GameDataCatalog    catalog;
    private readonly ThumbnailStore     thumbnails;
    private readonly ThumbnailCapture   capture;
    private readonly ThumbnailBatch     batch;
    private readonly Action             openSettings;
    private readonly Action             openHelp;
    private readonly PenumbraService    penumbra;

    // "Folder Thumbnails" popup state.
    private bool            batchOnlyMissing;
    private ThumbnailOutfit batchOutfit;

    /// <summary> A single capture or a folder batch owns the player's appearance right now. </summary>
    private bool CaptureBusy
        => capture.IsBusy || batch.IsRunning;

    // "Delete design" popup state.
    private DesignInfo? deleteDesign;

    // Cut / Copy / Paste, in memory only. Folders can only be cut (moved), never copied.
    private enum ClipMode { Cut, Copy }
    private List<Guid> clipDesigns = [];
    private List<Guid> clipFolders = [];
    private ClipMode   clipMode;

    /// <summary> Empty space between grid tiles (before scaling); right-clicking it opens the "create" menu. </summary>
    private const float TileGap      = 14f;
    private const float SplitterSize = 6f;

    public MainWindow(Configuration config, FolderStore folders, GlamourerService glamourer,
        AutomationStore automation, AutomationService automationService, GameDataCatalog catalog, Action openAutomation,
        ThumbnailStore thumbnails, ThumbnailCapture capture, ThumbnailBatch batch, Action openSettings, Action openHelp,
        PenumbraService penumbra)
        : base("Clothier###ClothierMain")
    {
        this.openHelp          = openHelp;
        this.penumbra          = penumbra;
        this.batch             = batch;
        this.openSettings      = openSettings;
        this.thumbnails        = thumbnails;
        this.capture           = capture;
        this.config            = config;
        this.folders           = folders;
        this.glamourer         = glamourer;
        this.automation        = automation;
        this.automationService = automationService;
        this.catalog           = catalog;
        this.openAutomation    = openAutomation;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(520, 320),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    public void Dispose() { }

    public override void OnOpen()
    {
        glamourer.RequestRefresh();
        // First use: show the guide next to the browser.
        if (!config.HelpSeen)
            openHelp();
    }

    public override void Draw()
    {
        glamourer.Update();
        DragState.Tick();
        if (selectedFolder is { } sel && folders.Get(sel) is null)
            selectedFolder = null;
        // A design that is gone from Glamourer, or a deleted folder, can't be pasted.
        if (glamourer.IsAvailable)
            clipDesigns.RemoveAll(d => glamourer.Design(d) is null);
        clipFolders.RemoveAll(f => folders.Get(f) is null);
        if (wearing is { } w && glamourer.IsAvailable && glamourer.Design(w.Id) is null)
            wearing = null;

        // One pass over all designs per frame: which designs are in which folder (tree counts and the grid).
        byFolder = glamourer.Designs.ToLookup(d => folders.FolderOf(d.Id));

        DrawToolbar();
        DrawTreePane();
        ImGui.SameLine(0, 0);
        DrawSplitter();
        ImGui.SameLine(0, 0);

        // tree | splitter | grid | splitter | preview: the grid gets what the preview leaves.
        var scale        = ImGuiHelpers.GlobalScale;
        var previewWidth = config.PreviewOpen ? config.PreviewWidth * scale : 0f;
        var gridWidth    = ImGui.GetContentRegionAvail().X - (config.PreviewOpen ? previewWidth + SplitterSize * scale : 0f);
        DrawGridPane(MathF.Max(gridWidth, 100 * scale));
        if (config.PreviewOpen)
        {
            ImGui.SameLine(0, 0);
            DrawPreviewSplitter();
            ImGui.SameLine(0, 0);
            DrawPreviewPane(previewWidth);
        }

        OfferImportOnce();
        if (popupToOpen is not null)
        {
            ImGui.OpenPopup(popupToOpen);
            popupToOpen = null;
        }

        DrawNamePopup();
        DrawDeletePopup();
        DrawAutomationPopup();
        DrawNewDesignPopup();
        DrawImportPopup();
        DrawDeleteDesignPopup();
        DrawDeleteManyPopup();
        DrawFolderThumbnailsPopup();
    }

    /// <summary> An icon button with a tooltip (shown even when disabled). Returns whether it was clicked. </summary>
    private static bool ToolIcon(string id, FontAwesomeIcon icon, string tooltip, bool enabled = true)
    {
        bool clicked;
        using (ImRaii.Disabled(!enabled))
            clicked = ImGuiComponents.IconButton(id, icon);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(tooltip);
        return clicked;
    }

    private void DrawToolbar()
    {
        if (ToolIcon("##refresh", FontAwesomeIcon.Redo, "Refresh the design list from Glamourer."))
            glamourer.RequestRefresh();

        ImGui.SameLine();
        if (ToolIcon("##newFolder", FontAwesomeIcon.FolderPlus,
                favoritesView ? "New folder\nFolders can't be created in Favorites." : "New folder here.", !favoritesView))
            BeginCreate(selectedFolder);

        ImGui.SameLine();
        if (ToolIcon("##automation", FontAwesomeIcon.Robot, "Automation sets."))
            openAutomation();

        ImGui.SameLine();
        var loggedIn = Plugin.ClientState.IsLoggedIn;
        var canBatch = loggedIn && !CaptureBusy && glamourer.IsAvailable && FolderDesigns(false).Any();
        if (ToolIcon("##folderThumbs", FontAwesomeIcon.Images,
                !loggedIn   ? "Folder Thumbnails\nLog in to use this."
              : CaptureBusy ? "Folder Thumbnails\nA thumbnail is being made."
              : favoritesView ? "Folder Thumbnails\nMake a thumbnail for every favorite design."
              : "Folder Thumbnails\nMake a thumbnail for every design in this folder.", canBatch))
            BeginFolderThumbnails(FolderDesigns(false).Select(d => d.Id).ToList(), null);

        ToolbarDivider();
        if (ToolIcon("##settings", FontAwesomeIcon.Cog, "Settings."))
            openSettings();

        ImGui.SameLine();
        if (ToolIcon("##help", FontAwesomeIcon.QuestionCircle, "Help: a short guide to Clothier."))
            openHelp();

        ImGui.SameLine();
        if (ToolIcon("##preview", FontAwesomeIcon.Columns, config.PreviewOpen ? "Hide the preview pane." : "Show the preview pane."))
            TogglePreview();

        // Clipboard and undo.
        ToolbarDivider();
        DrawClipboardButtons();
        ImGui.SameLine();
        if (ToolIcon("##undo", FontAwesomeIcon.Undo, UndoTooltip(), undo is not null))
            Undo();

        // The search box and its scope, then the revert button against the right edge.
        ToolbarDivider();
        var style       = ImGui.GetStyle();
        var iconWidth   = ImGui.GetFrameHeight() + style.FramePadding.X * 2;
        var searchRoom  = ImGui.GetContentRegionAvail().X - 2 * (iconWidth + style.ItemSpacing.X);
        ImGui.SetNextItemWidth(Math.Max(Math.Min(250 * ImGuiHelpers.GlobalScale, searchRoom), 50 * ImGuiHelpers.GlobalScale));
        ImGui.InputTextWithHint("##search", config.SearchEverywhere ? "Search everywhere" : "Search this folder", ref search, 128);
        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Button, Theme.AccentSoft, config.SearchEverywhere))
        {
            if (ToolIcon("##searchScope", FontAwesomeIcon.Globe, config.SearchEverywhere
                    ? "Searching every folder. Click to search only this folder."
                    : "Searching this folder. Click to search every folder."))
            {
                config.SearchEverywhere = !config.SearchEverywhere;
                config.Save();
            }
        }

        DrawRevertButton();

        // Second row: sort and filters, what you're trying on, and the folder-thumbnail progress.
        ImGui.Spacing();
        DrawSortAndFilters();
        DrawWearingChip();
        DrawBatchProgress();
        ImGui.Spacing();
    }

    /// <summary> A thin vertical line between toolbar groups, on the same row. </summary>
    private static void ToolbarDivider()
    {
        var scale  = ImGuiHelpers.GlobalScale;
        var gap    = 6 * scale;
        ImGui.SameLine(0, gap);
        var pos    = ImGui.GetCursorScreenPos();
        var height = ImGui.GetFrameHeight();
        ImGui.GetWindowDrawList().AddLine(pos + new Vector2(0, height * 0.15f), pos + new Vector2(0, height * 0.85f),
            ImGui.GetColorU32(ImGuiCol.Separator), scale);
        ImGui.Dummy(new Vector2(1, height));
        ImGui.SameLine(0, gap);
    }

    private static readonly (GridSort Value, string Label)[] SortOptions =
    [
        (GridSort.NameAscending,  "Name (A to Z)"),
        (GridSort.NameDescending, "Name (Z to A)"),
        (GridSort.Color,          "Glamourer colour"),
        (GridSort.ThumbnailFirst, "With thumbnail first"),
        (GridSort.CreatedNewest,  "Newest first (date created)"),
        (GridSort.CreatedOldest,  "Oldest first (date created)"),
    ];

    private void DrawSortAndFilters()
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Sort:");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(150 * ImGuiHelpers.GlobalScale);
        var label = SortOptions.FirstOrDefault(o => o.Value == config.GridSort).Label ?? SortOptions[0].Label;
        using (var combo = ImRaii.Combo("##gridSort", label))
        {
            if (combo.Success)
            {
                foreach (var (value, text) in SortOptions)
                {
                    if (ImGui.Selectable(text, value == config.GridSort))
                    {
                        config.GridSort = value;
                        config.Save();
                    }
                }
            }
        }

        ImGui.SameLine(0, 12 * ImGuiHelpers.GlobalScale);
        var noThumb = config.FilterNoThumbnail;
        if (ImGui.Checkbox("No thumbnail", ref noThumb))
        {
            config.FilterNoThumbnail = noThumb;
            config.Save();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Only show designs that don't have a thumbnail yet.");

        ImGui.SameLine();
        var inAutomation = config.FilterAutomation;
        if (ImGui.Checkbox("Used in automation", ref inAutomation))
        {
            config.FilterAutomation = inAutomation;
            config.Save();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Only show designs used in one of your Clothier automation sets.");
    }

    // ---------------------------------------------------------------- trying designs on

    /// <summary> The design last applied with Apply to Yourself, until reverted or dismissed. </summary>
    private DesignInfo? wearing;

    private void ApplyToSelf(DesignInfo design)
    {
        var result = glamourer.ApplyToSelf(design.Id);
        NotifyApplyResult(design, result);
        if (result == GlamourerApiEc.Success)
            wearing = design;
    }

    /// <summary> "Wearing: X [Revert] [x]" after Apply to Yourself, so trying designs on is easy to undo. </summary>
    private void DrawWearingChip()
    {
        if (wearing is not { } design)
            return;

        ImGui.SameLine(0, 20 * ImGuiHelpers.GlobalScale);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Accent, $"Wearing: {design.Name}");
        ImGui.SameLine();
        using (ImRaii.Disabled(!Plugin.ClientState.IsLoggedIn || !glamourer.IsAvailable || CaptureBusy))
        {
            if (ImGui.SmallButton("Revert##wearing"))
                RevertToAutomationState();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Take it off: revert your character to their automation state.");
        ImGui.SameLine();
        if (ImGui.SmallButton("x##wearingDismiss"))
            wearing = null;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Keep wearing it and hide this.");
    }

    /// <summary> Glamourer's revert-to-automation for the player, then Clothier's automation set on top. </summary>
    private void RevertToAutomationState()
    {
        var result = glamourer.RevertToAutomation(GlamourerService.LocalPlayer);
        if (result == GlamourerApiEc.Success)
        {
            automationService.RequestApply();
            wearing = null;
        }
        else
        {
            Notify.Warning($"Couldn't revert to your automation state: {Notify.Describe(result)}");
        }
    }

    /// <summary> Glamourer's "revert to automation" for the player, then Clothier's own automation set on top. </summary>
    private void DrawRevertButton()
    {
        var size = ImGuiComponents.GetIconButtonWithTextWidth(FontAwesomeIcon.SyncAlt, string.Empty);
        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - size));

        var loggedIn = Plugin.ClientState.IsLoggedIn;
        using (ImRaii.Disabled(!loggedIn || !glamourer.IsAvailable || CaptureBusy))
        {
            if (ImGuiComponents.IconButton("##revertAutomation", FontAwesomeIcon.SyncAlt))
                RevertToAutomationState();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Revert the player character to their automation state.\n"
              + (!loggedIn               ? "Log in to use this."
                : !glamourer.IsAvailable ? glamourer.UnavailableReason ?? "Glamourer is not available."
                : CaptureBusy            ? "Wait for the thumbnail to finish."
                : "Also reapplies your Clothier automation set."));
    }

    // ---------------------------------------------------------------- folder thumbnails

    private const string BatchPopupId = "###ClothierFolderThumbnails";

    /// <summary> The designs filed directly in the current folder (search and subfolders ignored). </summary>
    private IEnumerable<DesignInfo> FolderDesigns(bool onlyMissing)
        => (favoritesView ? FavoriteDesigns() : glamourer.Designs.Where(d => folders.FolderOf(d.Id) == selectedFolder))
            .Where(d => !onlyMissing || !thumbnails.Has(d.Id));

    // The designs the "Make Thumbnails" popup works on, and how to describe them ("in \"Casual\"" or "selected").
    private List<Guid> batchDesigns = [];
    private string     batchWhere   = string.Empty;

    /// <summary> Ask before making thumbnails for these designs. <paramref name="label"/> null = the current folder. </summary>
    private void BeginFolderThumbnails(List<Guid> designs, string? label)
    {
        batchDesigns     = designs;
        batchWhere       = label ?? (favoritesView ? "in Favorites"
                                     : selectedFolder is { } f && folders.Get(f) is { } folder ? $"in \"{folder.Name}\"" : "in Home");
        batchOnlyMissing = false;
        batchOutfit      = ThumbnailOutfit.Regular;
        popupToOpen      = BatchPopupId;
    }

    private void DrawFolderThumbnailsPopup()
    {
        using var popup = ImRaii.PopupModal("Make Thumbnails" + BatchPopupId, ImGuiWindowFlags.AlwaysAutoResize);
        if (!popup.Success)
            return;

        var designs = batchDesigns
            .Select(glamourer.Design).OfType<DesignInfo>()
            .Where(d => !batchOnlyMissing || !thumbnails.Has(d.Id))
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var minutes = Math.Max(1, (int)Math.Ceiling(designs.Count * ThumbnailBatch.EstimatePerDesign.TotalMinutes));

        ImGui.Text($"This makes a thumbnail for each of the {Plural(designs.Count, "design")} {batchWhere}, one after another.");
        ImGui.TextColored(ImGuiColors.DalamudYellow, $"This may take some time (about {Plural(minutes, "minute")}).");
        ImGui.TextColored(ImGuiColors.DalamudYellow, "Your camera and appearance are used for every shot and the HUD is hidden while it runs.\n"
          + "Stay out of combat and off mounts. You can stop at any time.");
        ImGui.Spacing();

        ImGui.Checkbox("Only designs without a thumbnail", ref batchOnlyMissing);
        ImGui.TextUnformatted("Outfit:");
        ImGui.SameLine();
        if (ImGui.RadioButton("Regular", batchOutfit == ThumbnailOutfit.Regular))
            batchOutfit = ThumbnailOutfit.Regular;
        ImGui.SameLine();
        if (ImGui.RadioButton("Without equipment", batchOutfit == ThumbnailOutfit.NoEquipment))
            batchOutfit = ThumbnailOutfit.NoEquipment;
        ImGui.Spacing();

        // Cancel first and focused, so Enter doesn't start a long run by accident.
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        if (ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape))
            ImGui.CloseCurrentPopup();

        ImGui.SameLine();
        using (ImRaii.Disabled(designs.Count == 0 || CaptureBusy || !Plugin.ClientState.IsLoggedIn))
        {
            if (ImGui.Button("Start"))
            {
                batch.Start(designs.Select(d => d.Id).ToList(), batchOutfit);
                ImGui.CloseCurrentPopup();
            }
        }
    }

    private void DrawBatchProgress()
    {
        if (!batch.IsRunning)
            return;

        ImGui.SameLine(0, 20 * ImGuiHelpers.GlobalScale);
        var current = Math.Min(batch.Processed + 1, batch.Total);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted($"Thumbnails {current} / {batch.Total}");
        ImGui.SameLine();
        ImGui.ProgressBar(batch.Total > 0 ? (float)batch.Processed / batch.Total : 0f,
            new Vector2(150 * ImGuiHelpers.GlobalScale, ImGui.GetFrameHeight()), batch.Current ?? string.Empty);
        ImGui.SameLine();
        if (ImGui.Button("Stop"))
            batch.Stop();
    }

    // ---------------------------------------------------------------- folder tree

    private void DrawTreePane()
    {
        var width = config.TreeWidth * ImGuiHelpers.GlobalScale;
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10 * ImGuiHelpers.GlobalScale));
        using var child = ImRaii.Child("##ClothierTree", new Vector2(width, 0), true);
        padding.Pop();
        if (!child.Success)
            return;

        DrawUnsortedNode();
        DrawFavoritesNode();
        foreach (var folder in folders.Children(null).ToList())
            DrawFolderNode(folder);

        // Right-click on empty space in the tree.
        using var ctx = ImRaii.ContextPopup("##ClothierTreeContext", ImGuiPopupFlags.MouseButtonRight | ImGuiPopupFlags.NoOpenOverItems);
        if (ctx.Success && ImGui.MenuItem("New top-level folder"))
            BeginCreate(null);
    }

    private void DrawUnsortedNode()
    {
        var flags = ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen | ImGuiTreeNodeFlags.SpanAvailWidth;
        if (selectedFolder is null && !favoritesView)
            flags |= ImGuiTreeNodeFlags.Selected;

        ImGui.TreeNodeEx("      Home##ClothierHome", flags);
        DecorateTreeRow(FontAwesomeIcon.Home, byFolder[null].Count());
        if (ImGui.IsItemClicked())
            SelectFolder(null);
        if (ImGui.IsItemHovered() && !DragState.IsDragging)
            ImGui.SetTooltip("The top level: your folders and the designs that aren't in any folder.\n"
              + "Drop a design here to take it out of its folder, or a folder to move it to the top level.");

        DropTarget(null);
    }

    /// <summary> The Favorites row under Home: opens the Favorites view; dropping designs on it adds them to favorites. </summary>
    private void DrawFavoritesNode()
    {
        var flags = ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen | ImGuiTreeNodeFlags.SpanAvailWidth;
        if (favoritesView)
            flags |= ImGuiTreeNodeFlags.Selected;

        ImGui.TreeNodeEx("      Favorites##ClothierFavorites", flags);
        DecorateTreeRow(FontAwesomeIcon.Star, FavoriteDesigns().Count());
        if (ImGui.IsItemClicked())
            OpenFavorites();
        if (ImGui.IsItemHovered() && !DragState.IsDragging)
            ImGui.SetTooltip("Your favorite designs, wherever they are filed.\nDrop designs here to add them (they stay in their folders).");

        FavoritesDropTarget();
    }

    /// <summary> Make the last item accept dragged designs and add them to favorites, without moving them. Folders are ignored. </summary>
    private void FavoritesDropTarget()
    {
        using var target = ImRaii.DragDropTarget();
        if (!target.Success || !DragState.IsDragging)
            return;

        var adding = DragState.Designs.Where(d => !IsFavorite(d)).ToList();
        if (adding.Count == 0 || ImGui.AcceptDragDropPayload(DragState.Payload).IsNull)
            return;

        SetFavorite(adding, true);
        DragState.Clear();
    }

    // ---------------------------------------------------------------- favorites

    private bool IsFavorite(Guid designId)
        => config.Favorites.Contains(designId);

    /// <summary> The favorite designs that still exist in Glamourer. </summary>
    private IEnumerable<DesignInfo> FavoriteDesigns()
        => glamourer.Designs.Where(d => config.Favorites.Contains(d.Id));

    /// <summary> Add designs to favorites or remove them, save, and say what changed. </summary>
    private void SetFavorite(IReadOnlyCollection<Guid> designIds, bool favorite)
    {
        var changed = designIds.Count(id => favorite ? config.Favorites.Add(id) : config.Favorites.Remove(id));
        if (changed == 0)
            return;

        config.Save();
        var what = changed == 1 && glamourer.Design(designIds.First()) is { } design ? design.Name : Plural(changed, "design");
        Notify.Success(favorite ? $"Added {what} to Favorites." : $"Removed {what} from Favorites.");
    }

    private void OpenFavorites()
    {
        if (favoritesView)
            return;

        favoritesView    = true;
        pendingSelection = null;
        ClearSelection();
    }

    /// <summary> Draws an icon before the last tree row's name (which starts with spaces for it) and its count, dimmed, at the right. </summary>
    private static void DecorateTreeRow(FontAwesomeIcon icon, int count)
    {
        var drawList = ImGui.GetWindowDrawList();
        var min      = ImGui.GetItemRectMin();
        var max      = ImGui.GetItemRectMax();
        var style    = ImGui.GetStyle();
        var textY    = min.Y + style.FramePadding.Y;
        var iconX    = min.X + ImGui.GetTreeNodeToLabelSpacing();
        using (ImRaii.PushFont(UiBuilder.IconFont))
            drawList.AddText(new Vector2(iconX, textY), Theme.AccentU32, icon.ToIconString());

        if (count <= 0)
            return;

        var text = count.ToString();
        var size = ImGui.CalcTextSize(text);
        drawList.AddText(new Vector2(max.X - size.X - style.FramePadding.X, textY), Theme.Dim, text);
    }

    private void DrawFolderNode(FolderEntry folder)
    {
        var flags = ImGuiTreeNodeFlags.OpenOnArrow | ImGuiTreeNodeFlags.OpenOnDoubleClick | ImGuiTreeNodeFlags.SpanAvailWidth;
        if (!folders.HasChildren(folder.Id))
            flags |= ImGuiTreeNodeFlags.Leaf;
        if (selectedFolder == folder.Id)
            flags |= ImGuiTreeNodeFlags.Selected;
        if (revealInTree.Remove(folder.Id))
            ImGui.SetNextItemOpen(true);

        var count = byFolder[folder.Id].Count();
        var open  = ImGui.TreeNodeEx($"      {folder.Name}##{folder.Id}", flags);
        DecorateTreeRow(open && !flags.HasFlag(ImGuiTreeNodeFlags.Leaf) ? FontAwesomeIcon.FolderOpen : FontAwesomeIcon.Folder, count);
        if (ImGui.IsItemClicked() && !ImGui.IsItemToggledOpen())
            SelectFolder(folder.Id);

        using (var ctx = ImRaii.ContextPopupItem($"##ctx{folder.Id}"))
        {
            if (ctx.Success)
            {
                if (ImGui.MenuItem("New subfolder"))
                    BeginCreate(folder.Id);
                if (ImGui.MenuItem("Rename"))
                    BeginRename(folder);
                if (ImGui.MenuItem("Delete"))
                    BeginDelete(folder);
            }
        }

        using (var source = ImRaii.DragDropSource())
        {
            if (source.Success)
            {
                DragState.Set([], [folder.Id]);
                ImGui.Text($"Move folder \"{folder.Name}\"");
            }
        }

        DropTarget(folder.Id);

        if (!open)
            return;

        foreach (var child in folders.Children(folder.Id).ToList())
            DrawFolderNode(child);
        ImGui.TreePop();
    }

    /// <summary> Make the last item accept dropped designs and folders. A null target means Unsorted / top level. </summary>
    private void DropTarget(Guid? targetFolder)
    {
        using var target = ImRaii.DragDropTarget();
        if (!target.Success || !DragState.IsDragging)
            return;

        // Only highlight the target when at least one dragged item would actually move there.
        var anyMoves = DragState.Designs.Any(d => folders.FolderOf(d) != targetFolder)
         || DragState.Folders.Any(f => folders.CanMoveFolder(f, targetFolder));
        if (!anyMoves || ImGui.AcceptDragDropPayload(DragState.Payload).IsNull)
            return;

        MoveItems(DragState.Designs, DragState.Folders, targetFolder);
        DragState.Clear();
    }

    /// <summary>
    ///   Move designs and folders into a folder (null = Home). Folders that can't go there (into themselves or a
    ///   folder inside them) are skipped with a message. Returns what was moved.
    /// </summary>
    private List<GridItem> MoveItems(IReadOnlyList<Guid> designIds, IReadOnlyList<Guid> folderIds, Guid? targetFolder)
    {
        var moved       = new List<GridItem>();
        var undoDesigns = new List<(Guid, Guid?)>();
        var undoFolders = new List<(Guid, Guid?)>();
        foreach (var design in designIds)
        {
            var from = folders.FolderOf(design);
            if (folders.AssignDesign(design, targetFolder))
            {
                moved.Add(new GridItem(false, design));
                undoDesigns.Add((design, from));
            }
        }

        var skipped = 0;
        foreach (var folder in folderIds)
        {
            if (folders.Get(folder) is not { } entry || entry.ParentId == targetFolder)
                continue;

            var from = entry.ParentId;
            if (folders.MoveFolder(folder, targetFolder))
            {
                moved.Add(new GridItem(true, folder));
                undoFolders.Add((folder, from));
            }
            else
            {
                ++skipped;
            }
        }

        if (moved.Count > 0)
            undo = new UndoMove(moved.Count == 1 ? "the last move" : $"the last move ({moved.Count} items)", undoDesigns, undoFolders);

        if (skipped > 0)
            Notify.Warning(skipped == 1
                ? "1 folder wasn't moved: a folder can't go into itself or a folder inside it."
                : $"{skipped} folders weren't moved: a folder can't go into itself or a folder inside it.");
        return moved;
    }

    // ---------------------------------------------------------------- undo

    /// <summary> Where moved items came from, so the last move can be undone. One level, in memory only. </summary>
    private sealed record UndoMove(string Label, List<(Guid Design, Guid? From)> Designs, List<(Guid Folder, Guid? From)> Folders);

    private UndoMove? undo;

    private string UndoTooltip()
        => undo is { } u
            ? $"Undo {u.Label}"
            : "Undo\nUndoes the last move of designs or folders. Copies, deletes and imports can't be undone.";

    /// <summary> Put the items of the last move back where they were. </summary>
    private void Undo()
    {
        if (undo is not { } last)
            return;

        undo = null;
        var restored = new List<GridItem>();
        foreach (var (design, from) in last.Designs)
        {
            if (from is { } f && folders.Get(f) is null)
                continue; // its old folder has been deleted since

            folders.AssignDesign(design, from);
            restored.Add(new GridItem(false, design));
        }

        foreach (var (folder, from) in last.Folders)
        {
            if (folders.Get(folder) is null || from is { } p && folders.Get(p) is null)
                continue;

            folders.MoveFolder(folder, from);
            restored.Add(new GridItem(true, folder));
        }

        SelectLater(restored);
        var missed = last.Designs.Count + last.Folders.Count - restored.Count;
        if (missed > 0)
            Notify.Warning($"{Plural(missed, "item")} couldn't go back: their old folder no longer exists.");
    }

    private void SelectFolder(Guid? folder)
    {
        if (selectedFolder == folder && !favoritesView)
            return;

        favoritesView    = false;
        selectedFolder   = folder;
        pendingSelection = null;
        ClearSelection();
    }

    // ---------------------------------------------------------------- grid selection

    private bool IsSelected(GridItem item)
        => item.IsFolder ? selFolders.Contains(item.Id) : selDesigns.Contains(item.Id);

    private int SelectionCount
        => selDesigns.Count + selFolders.Count;

    private void ClearSelection()
    {
        selDesigns.Clear();
        selFolders.Clear();
        primary = null;
        anchor  = null;
    }

    private void AddToSelection(GridItem item)
        => (item.IsFolder ? selFolders : selDesigns).Add(item.Id);

    /// <summary> Make one item the whole selection. </summary>
    private void SelectOnly(GridItem item)
    {
        ClearSelection();
        AddToSelection(item);
        primary = item;
        anchor  = item;
    }

    /// <summary> Select several items, e.g. what was just pasted. The first becomes the primary one. </summary>
    private void SelectItems(IReadOnlyList<GridItem> items)
    {
        ClearSelection();
        foreach (var item in items)
            AddToSelection(item);
        primary = anchor = items.Count > 0 ? items[0] : null;
    }

    /// <summary> A click on a tile: plain selects it alone, Ctrl toggles it, Shift selects a range (Ctrl+Shift adds one). </summary>
    private void ClickItem(GridItem item)
    {
        var io = ImGui.GetIO();
        if (io.KeyShift && anchor is { } start && gridOrder.IndexOf(start) is var from and >= 0 && gridOrder.IndexOf(item) is var to and >= 0)
        {
            if (!io.KeyCtrl)
            {
                selDesigns.Clear();
                selFolders.Clear();
            }

            for (var i = Math.Min(from, to); i <= Math.Max(from, to); ++i)
                AddToSelection(gridOrder[i]);
            primary = item;
            return;
        }

        if (io.KeyCtrl)
        {
            if (IsSelected(item))
            {
                (item.IsFolder ? selFolders : selDesigns).Remove(item.Id);
                if (primary == item)
                    primary = null;
            }
            else
            {
                AddToSelection(item);
                primary = item;
            }

            anchor = item;
            return;
        }

        SelectOnly(item);
    }

    /// <summary> Right-clicking an item outside the selection makes it the selection, like Explorer. </summary>
    private void EnsureSelected(GridItem item)
    {
        if (!IsSelected(item))
            SelectOnly(item);
    }

    private void SelectAll()
    {
        foreach (var item in gridOrder)
            AddToSelection(item);
        primary ??= gridOrder.Count > 0 ? gridOrder[0] : null;
        anchor  ??= primary;
    }

    /// <summary> The selected items in grid order. </summary>
    private List<GridItem> SelectedItems()
        => gridOrder.Where(IsSelected).ToList();

    // Items to select once they show up in the grid: new designs only appear after Glamourer's list refreshes.
    private List<GridItem>? pendingSelection;
    private int             pendingFrames;

    private void SelectLater(List<GridItem> items)
    {
        pendingSelection = items.Count > 0 ? items : null;
        pendingFrames    = 60;
    }

    /// <summary> Drop selected items that are no longer shown (moved away, deleted, hidden by the search). </summary>
    private void PruneSelection()
    {
        if (pendingSelection is not null)
        {
            var shownNow = pendingSelection.Where(gridOrder.Contains).ToList();
            if (shownNow.Count == pendingSelection.Count || --pendingFrames <= 0)
            {
                if (shownNow.Count > 0)
                    SelectItems(shownNow);
                pendingSelection = null;
            }
        }

        var shown = gridOrder.ToHashSet();
        selDesigns.RemoveWhere(d => !shown.Contains(new GridItem(false, d)));
        selFolders.RemoveWhere(f => !shown.Contains(new GridItem(true, f)));
        if (primary is { } p && !IsSelected(p))
            primary = null;
    }

    /// <summary> Open a folder in the grid, and expand the tree down to it. </summary>
    private void Navigate(Guid? folder)
    {
        SelectFolder(folder);
        revealInTree.Clear();
        foreach (var ancestor in folders.PathTo(folder).SkipLast(1))
            revealInTree.Add(ancestor.Id);
    }

    // ---------------------------------------------------------------- splitter

    private void DrawSplitter()
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.InvisibleButton("##ClothierSplitter", new Vector2(6 * scale, ImGui.GetContentRegionAvail().Y));
        if (ImGui.IsItemHovered() || ImGui.IsItemActive())
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEw);

        if (ImGui.IsItemActive())
        {
            var maxWidth = Math.Max(120f, (ImGui.GetWindowWidth() / scale) - 200f);
            config.TreeWidth = Math.Clamp(config.TreeWidth + ImGui.GetIO().MouseDelta.X / scale, 120f, maxWidth);
        }

        if (ImGui.IsItemDeactivated())
            config.Save();
    }

    // ---------------------------------------------------------------- design grid

    private void DrawGridPane(float width)
    {
        using var group = ImRaii.Group();
        DrawAddressBar(width);

        // Leave one line under the grid for the status line.
        var statusHeight = ImGui.GetTextLineHeightWithSpacing();
        // While Ctrl is held the wheel zooms the tiles instead of scrolling.
        var gridFlags = ImGui.GetIO().KeyCtrl ? ImGuiWindowFlags.NoScrollWithMouse : ImGuiWindowFlags.None;
        var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10 * ImGuiHelpers.GlobalScale));
        using (var child = ImRaii.Child("##ClothierGrid", new Vector2(width, -statusHeight), true, gridFlags))
        {
            padding.Dispose();
            if (child.Success)
                DrawGridContents();
        }

        DrawStatusLine();
    }

    // What the grid shows this frame, for the status line.
    private int  shownFolders;
    private int  shownDesigns;
    private bool gridFiltered;
    private HashSet<Guid> automationUsed = [];

    /// <summary> Search scope "Everywhere" with a search typed: results from every folder, with their paths. </summary>
    private bool SearchingEverywhere
        => config.SearchEverywhere && search.Length > 0;

    private void DrawGridContents()
    {
        if (!glamourer.IsAvailable)
        {
            ImGui.TextColored(ImGuiColors.DalamudYellow, glamourer.UnavailableReason ?? "Glamourer is not available.");
            shownFolders = shownDesigns = 0;
            return;
        }

        automationUsed = automation.Sets.SelectMany(s => s.Entries).Select(e => e.DesignId).ToHashSet();
        var everywhere = SearchingEverywhere;
        var favorites  = favoritesView && !everywhere;

        // Folders: the open folder's subfolders, or every folder matching the search (none in Favorites).
        var subfolders = (everywhere ? folders.All() : favorites ? [] : folders.Children(selectedFolder))
            .Where(f => search.Length == 0 || f.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var shown = (everywhere ? glamourer.Designs : favorites ? FavoriteDesigns() : byFolder[selectedFolder])
            .Where(d => search.Length == 0 || d.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
            .Where(d => !config.FilterNoThumbnail || !thumbnails.Has(d.Id))
            .Where(d => !config.FilterAutomation || automationUsed.Contains(d.Id))
            .ToList();
        var dateSort = config.GridSort is GridSort.CreatedNewest or GridSort.CreatedOldest;
        datesLoading = dateSort && !EnsureCreatedDates(shown);
        datesMissing = dateSort && !datesLoading && shown.Count > 0 && shown.All(d => CreatedOf(d) is null);
        var designs = SortDesigns(shown).ToList();

        shownFolders = subfolders.Count;
        shownDesigns = designs.Count;
        gridFiltered = search.Length > 0 || config.FilterNoThumbnail || config.FilterAutomation;

        gridOrder = subfolders.Select(f => new GridItem(true, f.Id))
            .Concat(designs.Select(d => new GridItem(false, d.Id)))
            .ToList();
        PruneSelection();
        HandleTileZoom();

        if (subfolders.Count == 0 && designs.Count == 0)
        {
            ImGui.TextDisabled(gridFiltered
                ? "Nothing matches the search or filters."
                : favorites
                    ? "No favorites yet. Right-click a design and pick Add to Favorites, or drag designs onto Favorites."
                : selectedFolder is null
                    ? "No folders or unsorted designs. Right-click to create a folder or a design."
                    : "This folder is empty. Drag designs here, or right-click to create a folder or a design.");
        }

        var scale   = ImGuiHelpers.GlobalScale;
        var tile    = config.TileSize * scale;
        var spacing = TileGap * scale;
        var columns = Math.Max(1, (int)((ImGui.GetContentRegionAvail().X + spacing) / (tile + spacing)));

        // Folders first, then designs, like Explorer. The gap between tiles is empty space, so right-clicking it
        // opens the "create" menu. (Spacing is set per tile rather than pushed as a style, so the tiles' own
        // right-click menus keep normal spacing.)
        var rowGap = spacing - ImGui.GetStyle().ItemSpacing.Y;
        var index  = 0;
        void NextTile()
        {
            if (index % columns != 0)
                ImGui.SameLine(0, spacing);
            else if (index > 0)
                ImGui.SetCursorPosY(ImGui.GetCursorPosY() + rowGap);
            ++index;
        }

        foreach (var folder in subfolders)
        {
            NextTile();
            DrawFolderTile(folder, tile, everywhere ? PathLabel(folder.ParentId) : null);
        }

        foreach (var design in designs)
        {
            NextTile();
            DrawTile(design, tile, everywhere || favorites ? PathLabel(folders.FolderOf(design.Id)) : null);
        }

        scrollToPrimary = false;

        // A plain click on empty space clears the selection, like Explorer (but not a click on the scrollbar).
        var io        = ImGui.GetIO();
        var onContent = io.MousePos.X < ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X;
        if (ImGui.IsWindowHovered() && onContent && !ImGui.IsAnyItemHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left)
         && !io.KeyCtrl && !io.KeyShift)
            ClearSelection();

        DrawGridContextMenu();
    }

    private IEnumerable<DesignInfo> SortDesigns(IEnumerable<DesignInfo> designs)
        => config.GridSort switch
        {
            GridSort.NameDescending => designs.OrderByDescending(d => d.Name, StringComparer.OrdinalIgnoreCase),
            GridSort.Color          => designs.OrderBy(d => d.Color).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase),
            GridSort.ThumbnailFirst => designs.OrderBy(d => thumbnails.Has(d.Id) ? 0 : 1).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase),
            // Unknown dates (still loading, or missing) go last either way.
            GridSort.CreatedNewest  => designs.OrderBy(d => CreatedOf(d) is null ? 1 : 0).ThenByDescending(CreatedOf)
                .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase),
            GridSort.CreatedOldest  => designs.OrderBy(d => CreatedOf(d) is null ? 1 : 0).ThenBy(CreatedOf)
                .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase),
            _                       => designs.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase),
        };

    // Creation dates read from Glamourer, cached for the session (a creation date never changes).
    private readonly Dictionary<Guid, DateTimeOffset?> createdDates = [];
    private bool datesLoading;
    private bool datesMissing; // a date sort is picked but Glamourer gave no dates for what's shown
    private const int DatesPerFrame = 40;

    private DateTimeOffset? CreatedOf(DesignInfo design)
        => createdDates.GetValueOrDefault(design.Id);

    /// <summary>
    ///   Read a few missing creation dates for these designs (each is a full design read over IPC, so they are spread
    ///   over frames). Returns true once all of them are known.
    /// </summary>
    private bool EnsureCreatedDates(IEnumerable<DesignInfo> designs)
    {
        var missing = designs.Where(d => !createdDates.ContainsKey(d.Id)).ToList();
        foreach (var design in missing.Take(DatesPerFrame))
            createdDates[design.Id] = glamourer.CreationDate(design.Id);
        return missing.Count <= DatesPerFrame;
    }

    /// <summary> "Home" or "Outfits > Casual": where an item lives, for search results from every folder. </summary>
    private string PathLabel(Guid? folder)
    {
        var path = folders.PathTo(folder);
        return path.Count == 0 ? "Home" : string.Join(" > ", path.Select(f => f.Name));
    }

    /// <summary> "38 designs · 4 folders · 3 selected" under the grid. </summary>
    private void DrawStatusLine()
    {
        var text = $"{Plural(shownDesigns, "design")} · {Plural(shownFolders, "folder")}";
        if (SelectionCount > 0)
            text += $" · {SelectionCount} selected";
        if (datesLoading)
            text += " · loading dates…";
        else if (datesMissing)
            text += " · Glamourer didn't give creation dates (see /xllog)";
        if (SearchingEverywhere)
            text += " · searching every folder";
        else if (gridFiltered)
            text += " · filtered";
        ImGui.TextDisabled(text);
    }

    // ---------------------------------------------------------------- grid keyboard and zoom

    private DateTime zoomSaveAt = DateTime.MaxValue;

    /// <summary> Ctrl + mouse wheel over the grid changes the tile size; saved once the wheel stops. </summary>
    private void HandleTileZoom()
    {
        var io = ImGui.GetIO();
        if (io.KeyCtrl && io.MouseWheel != 0 && ImGui.IsWindowHovered())
        {
            config.TileSize = Math.Clamp(config.TileSize + MathF.Sign(io.MouseWheel) * 8f, 64f, 256f);
            zoomSaveAt      = DateTime.UtcNow.AddSeconds(1);
        }

        if (DateTime.UtcNow >= zoomSaveAt)
        {
            zoomSaveAt = DateTime.MaxValue;
            config.Save();
        }
    }

    /// <summary> Up button and a clickable breadcrumb of the current folder; every part accepts drops. </summary>
    private void DrawAddressBar(float width)
    {
        var path   = favoritesView ? [] : folders.PathTo(selectedFolder);
        var startX = ImGui.GetCursorPosX();

        using (ImRaii.Disabled(selectedFolder is null && !favoritesView))
        {
            if (ImGui.ArrowButton("##up", ImGuiDir.Up))
                Navigate(path.Count > 1 ? path[^2].Id : null);
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Up one level");

        ImGui.SameLine();
        if (ImGui.Button("Home##crumbHome"))
            Navigate(null);
        DropTarget(null);

        foreach (var folder in path)
        {
            ImGui.SameLine(0, 4 * ImGuiHelpers.GlobalScale);
            ImGui.TextDisabled(">");
            ImGui.SameLine(0, 4 * ImGuiHelpers.GlobalScale);
            if (ImGui.Button($"{folder.Name}##crumb{folder.Id}"))
                Navigate(folder.Id);
            DropTarget(folder.Id);
        }

        if (favoritesView)
        {
            ImGui.SameLine(0, 4 * ImGuiHelpers.GlobalScale);
            ImGui.TextDisabled(">");
            ImGui.SameLine(0, 4 * ImGuiHelpers.GlobalScale);
            using (ImRaii.PushFont(UiBuilder.IconFont))
                ImGui.TextColored(ImGuiColors.DalamudYellow, FontAwesomeIcon.Star.ToIconString());
            ImGui.SameLine(0, 4 * ImGuiHelpers.GlobalScale);
            ImGui.Button("Favorites##crumbFavorites");
            FavoritesDropTarget();
        }

        // Tab at the right edge that shows or hides the preview pane.
        var tabX = startX + width - ImGui.GetFrameHeight();
        ImGui.SameLine();
        if (ImGui.GetCursorPosX() < tabX)
            ImGui.SetCursorPosX(tabX);
        if (ImGui.ArrowButton("##previewTab", config.PreviewOpen ? ImGuiDir.Right : ImGuiDir.Left))
            TogglePreview();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(config.PreviewOpen ? "Hide the preview" : "Show the preview");
    }

    private void TogglePreview()
    {
        config.PreviewOpen = !config.PreviewOpen;
        config.Save();
    }

    // ---------------------------------------------------------------- preview pane

    private void DrawPreviewSplitter()
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.InvisibleButton("##ClothierPreviewSplitter", new Vector2(SplitterSize * scale, ImGui.GetContentRegionAvail().Y));
        if (ImGui.IsItemHovered() || ImGui.IsItemActive())
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEw);

        // Dragging left widens the pane.
        if (ImGui.IsItemActive())
        {
            var maxWidth = Math.Max(160f, ImGui.GetWindowWidth() / scale / 2);
            config.PreviewWidth = Math.Clamp(config.PreviewWidth - ImGui.GetIO().MouseDelta.X / scale, 160f, maxWidth);
        }

        if (ImGui.IsItemDeactivated())
            config.Save();
    }

    /// <summary> The selected design's thumbnail, large, with quick actions; or the selected folder's preview. </summary>
    private void DrawPreviewPane(float width)
    {
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(10 * ImGuiHelpers.GlobalScale));
        using var child = ImRaii.Child("##ClothierPreview", new Vector2(width, 0), true);
        padding.Pop();
        if (!child.Success)
            return;

        var size     = ImGui.GetContentRegionAvail().X;
        var drawList = ImGui.GetWindowDrawList();
        var rounding = 4 * ImGuiHelpers.GlobalScale;

        if (SelectionCount > 1)
        {
            ImGui.TextColored(Theme.Accent, $"{SelectionCount} items selected");
            ImGui.Separator();
        }

        if (primary is { IsFolder: false, Id: var designId } && glamourer.Design(designId) is { } design)
        {
            DrawFavoriteStar(design);
            ImGui.SameLine();
            TitleText(design.Name);
            ImGui.Spacing();

            var start  = ImGui.GetCursorScreenPos();
            var border = design.Color != 0 ? design.Color : ImGui.GetColorU32(ImGuiCol.Border);
            ImGui.Dummy(new Vector2(size));
            if (thumbnails.Texture(design.Id) is { } texture)
            {
                drawList.AddImageRounded(texture.Handle, start, start + new Vector2(size), Vector2.Zero, Vector2.One, 0xFFFFFFFFu, rounding);
            }
            else
            {
                drawList.AddRectFilled(start, start + new Vector2(size), (border & 0x00FFFFFFu) | 0x40000000u, rounding);
                const string hint = "No thumbnail yet";
                var textSize = ImGui.CalcTextSize(hint);
                drawList.AddText(start + (new Vector2(size) - textSize) / 2, ImGui.GetColorU32(ImGuiCol.TextDisabled), hint);
            }

            drawList.AddRect(start, start + new Vector2(size), border, rounding);
            ImGui.Spacing();

            var loggedIn = Plugin.ClientState.IsLoggedIn;
            var hasThumb = thumbnails.Has(design.Id);
            Theme.SectionTitle("Thumbnail");
            using (ImRaii.Disabled(!loggedIn || CaptureBusy))
            {
                if (ImGui.Button(hasThumb ? "Retake Thumbnail" : "Make Thumbnail"))
                    ImGui.OpenPopup("###ClothierMakeThumbnail");
                using (var options = ImRaii.Popup("###ClothierMakeThumbnail"))
                {
                    if (options.Success)
                        DrawMakeThumbnailOptions(design);
                }

                ImGui.SameLine();
                if (ImGui.Button("Frame"))
                    capture.StartManual(design);
            }

            Theme.SectionTitle("Wear");
            using (ImRaii.Disabled(!loggedIn))
            {
                if (ImGui.Button("Apply to Yourself"))
                    ApplyToSelf(design);
                if (ImGui.Button("Apply to current Automation"))
                    BeginApplyToAutomation(design);
            }

            Theme.SectionTitle("Glamourer");
            if (ImGui.Button("Edit in Glamourer"))
                OpenInGlamourer(design);

            if (!loggedIn)
                ImGui.TextDisabled("Log in to use these.");

            DrawPenumbraMods(design);
            return;
        }

        if (primary is { IsFolder: true, Id: var folderId } && folders.Get(folderId) is { } folder)
        {
            TitleText(folder.Name);
            var inside = glamourer.Designs.Where(d => folders.FolderOf(d.Id) == folderId).ToList();
            ImGui.TextDisabled($"{Plural(folders.Children(folderId).Count(), "folder")}, {Plural(inside.Count, "design")}");
            ImGui.Spacing();

            var start = ImGui.GetCursorScreenPos();
            ImGui.Dummy(new Vector2(size));
            DrawFolderGraphic(drawList, start, size, inside);

            if (ImGui.Button("Open"))
                Navigate(folderId);
            return;
        }

        if (SelectionCount == 0)
            ImGui.TextDisabled("Select a design to preview it.");
    }

    /// <summary> The preview pane's star: gold when the design is a favorite; click to add or remove it. </summary>
    private void DrawFavoriteStar(DesignInfo design)
    {
        var favorite = IsFavorite(design.Id);
        bool clicked;
        using (ImRaii.PushColor(ImGuiCol.Text, favorite ? ImGuiColors.DalamudYellow : ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]))
            clicked = ImGuiComponents.IconButton("##favoriteStar", FontAwesomeIcon.Star);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(favorite ? "Remove from Favorites" : "Add to Favorites");
        if (clicked)
            SetFavorite([design.Id], !favorite);
    }

    /// <summary> A heading in the preview pane: the text at 1.25 times the normal size, wrapped. </summary>
    private static void TitleText(string text)
    {
        ImGui.SetWindowFontScale(1.25f);
        ImGui.TextWrapped(text);
        ImGui.SetWindowFontScale(1f);
    }

    /// <summary> The enabled Penumbra mods that change the design's gear; clicking one opens it in Penumbra. </summary>
    private void DrawPenumbraMods(DesignInfo design)
    {
        Theme.SectionTitle("Penumbra mods");
        if (ImGuiComponents.IconButton("##penumbraRefresh", FontAwesomeIcon.SyncAlt))
            penumbra.MarkStale();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Check Penumbra's mods again.");

        var lookup = penumbra.ModsFor(design);
        if (lookup.CollectionName is { } collection)
        {
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled($"In \"{collection}\":");
        }
        if (lookup.Reason is { } reason)
        {
            ImGui.TextWrapped(reason);
            return;
        }

        if (lookup.AnyShared)
            ImGui.TextDisabled("Mods that change the same item show their priority; the higher one wins.");

        foreach (var mod in lookup.Mods)
        {
            // A mod sharing an item shows its priority at the right; yellow if a higher one likely overrides it.
            var start    = ImGui.GetCursorPos();
            var priority = mod.Shared ? $"Priority {mod.Priority}" : null;
            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudYellow, mod.Overridden))
            {
                if (ImGui.Selectable($"{mod.Name}##penumbra{mod.Directory}") && !penumbra.OpenMod(mod))
                    Notify.Warning($"Couldn't open {mod.Name} in Penumbra.");
            }

            var hovered = ImGui.IsItemHovered();
            if (priority is not null)
            {
                var end = ImGui.GetCursorPos();
                ImGui.SetCursorPos(new Vector2(ImGui.GetWindowContentRegionMax().X - ImGui.CalcTextSize(priority).X, start.Y));
                ImGui.TextColored(mod.Overridden ? ImGuiColors.DalamudYellow : Theme.Accent, priority);
                ImGui.SetCursorPos(end);
            }

            if (hovered)
                ImGui.SetTooltip(ModTooltip(mod));
        }
    }

    /// <summary> The design's items a mod changes, and how it compares with other listed mods on shared items. </summary>
    private static string ModTooltip(ModMatch mod)
    {
        var lines = new List<string>();
        foreach (var item in mod.Items)
        {
            var line = $"{item.Slot}: {item.Name}";
            if (item.Others.Count > 0)
            {
                var higher = item.Others.Where(o => o.Priority > mod.Priority).ToList();
                var equal  = item.Others.Where(o => o.Priority == mod.Priority).ToList();
                var lower  = item.Others.Where(o => o.Priority < mod.Priority).ToList();
                if (higher.Count > 0)
                    line += $"\n    likely overridden by {Rivals(higher)}";
                if (equal.Count > 0)
                    line += $"\n    same priority as {Rivals(equal)} (Penumbra decides by its own order)";
                if (lower.Count > 0)
                    line += $"\n    wins over {Rivals(lower)}";
            }

            lines.Add(line);
        }

        if (mod.Shared)
            lines.Add($"\nThis mod's priority: {mod.Priority}. Mods that change the same item may still replace different\n"
              + "files (for example one the model, the other only the textures), so both can show.");
        lines.Add("\nClick to open this mod in Penumbra.");
        return string.Join("\n", lines);

        static string Rivals(IEnumerable<ModRival> rivals)
            => string.Join(", ", rivals.Select(r => $"{r.Name} (priority {r.Priority})"));
    }

    /// <summary> Right-click on empty grid space: create a folder or a design here. </summary>
    private void DrawGridContextMenu()
    {
        using var ctx = ImRaii.ContextPopup("##ClothierGridContext", ImGuiPopupFlags.MouseButtonRight | ImGuiPopupFlags.NoOpenOverItems);
        if (!ctx.Success)
            return;

        if (favoritesView)
        {
            ImGui.TextDisabled("Designs and folders can't be created in Favorites.");
            return;
        }

        var where = selectedFolder is { } f && folders.Get(f) is { } folder ? $"in \"{folder.Name}\"" : "at the top level";
        ImGui.TextDisabled($"Create {where}");
        ImGui.Separator();

        if (ImGui.MenuItem("New folder"))
            BeginCreate(selectedFolder);

        if (PlayerMenuItem("New design", Plugin.ClientState.IsLoggedIn))
            BeginNewDesign();
        if (ImGui.IsItemHovered() && Plugin.ClientState.IsLoggedIn)
            ImGui.SetTooltip("Saves a new design in Glamourer and puts it in this folder.");

        ImGui.Separator();
        DrawPasteMenuItem(selectedFolder);
    }

    // ---------------------------------------------------------------- cards

    /// <summary> Height of the name strip at the bottom of a card: the name, plus the folder path when searching everywhere. </summary>
    private static float StripHeight(string? path)
        => ImGui.GetTextLineHeight() * (path is null ? 1 : 2) + 6 * ImGuiHelpers.GlobalScale;

    /// <summary> A tile's clickable area with no highlight of its own: the card draws its hover and selection. </summary>
    private static bool CardSelectable(string id, bool selected, ImGuiSelectableFlags flags, float tile)
    {
        using var colors = ImRaii.PushColor(ImGuiCol.Header, 0u)
            .Push(ImGuiCol.HeaderHovered, 0u)
            .Push(ImGuiCol.HeaderActive, 0u);
        return ImGui.Selectable(id, selected, flags, new Vector2(tile));
    }

    /// <summary> The name (and path) on a dark gradient strip over the bottom of a card. </summary>
    private static void DrawNameStrip(ImDrawListPtr drawList, Vector2 min, float tile, string name, string? path, bool faded)
    {
        var scale  = ImGuiHelpers.GlobalScale;
        var strip  = StripHeight(path);
        var fade   = ImGui.GetTextLineHeight() * 0.8f;
        var max    = min + new Vector2(tile);
        var top    = max.Y - strip;
        var dark   = Fade(0xC0000000u, faded);
        var clear  = 0x00000000u;

        // A short fade into the solid strip, which follows the card's rounded bottom corners.
        drawList.AddRectFilledMultiColor(new Vector2(min.X, top - fade), new Vector2(max.X, top), clear, clear, dark, dark);
        drawList.AddRectFilled(new Vector2(min.X, top), max, dark, Theme.CardRounding, ImDrawFlags.RoundCornersBottom);

        var pad   = 4 * scale;
        var label = Ellipsize(name, tile - 2 * pad);
        var size  = ImGui.CalcTextSize(label);
        drawList.AddText(new Vector2(min.X + (tile - size.X) / 2, top + 3 * scale), Fade(0xFFFFFFFFu, faded), label);
        if (path is null)
            return;

        var where = Ellipsize(path, tile - 2 * pad);
        var wSize = ImGui.CalcTextSize(where);
        drawList.AddText(new Vector2(min.X + (tile - wSize.X) / 2, top + 3 * scale + ImGui.GetTextLineHeight()),
            Fade(Theme.WithAlpha(0xFFFFFFFFu, 0.6f), faded), where);
    }

    /// <summary> The card's outline: accent and tint when selected, a lighter border when hovered. </summary>
    private static void DrawCardFrame(ImDrawListPtr drawList, Vector2 min, float tile, bool selected, bool hovered, bool faded)
    {
        var max = min + new Vector2(tile);
        if (selected)
        {
            drawList.AddRectFilled(min, max, Theme.AccentSoft, Theme.CardRounding);
            drawList.AddRect(min, max, Theme.AccentU32, Theme.CardRounding, ImDrawFlags.None, 2 * ImGuiHelpers.GlobalScale);
        }
        else
        {
            drawList.AddRect(min, max, Fade(hovered ? Theme.CardBorderHover : Theme.CardBorder, faded), Theme.CardRounding);
        }
    }

    private void ScrollIntoViewIfPrimary(GridItem item)
    {
        if (scrollToPrimary && primary == item)
            ImGui.SetScrollHereY(0.5f);
    }

    private void DrawFolderTile(FolderEntry folder, float tile, string? path)
    {
        using var id = ImRaii.PushId(folder.Id.ToString());

        var start    = ImGui.GetCursorScreenPos();
        var item     = new GridItem(true, folder.Id);
        var selected = IsSelected(item);
        if (CardSelectable("##folderTile", selected, ImGuiSelectableFlags.AllowDoubleClick, tile))
            ClickItem(item);
        ScrollIntoViewIfPrimary(item);

        var hovered = ImGui.IsItemHovered();
        var open    = hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left);
        if (hovered && !DragState.IsDragging)
        {
            var subfolderCount = folders.Children(folder.Id).Count();
            var designCount    = byFolder[folder.Id].Count();
            ImGui.SetTooltip($"{folder.Name}\n{(path is null ? string.Empty : $"In {path}\n")}"
              + $"{Plural(subfolderCount, "folder")}, {Plural(designCount, "design")}\nDouble-click to open.");
        }

        // No card: the yellow folder with its name under it, and a soft highlight when hovered or selected.
        // Cut folders are faded.
        var faded    = clipMode == ClipMode.Cut && clipFolders.Contains(folder.Id);
        var drawList = ImGui.GetWindowDrawList();
        var max      = start + new Vector2(tile);
        if (selected)
            drawList.AddRectFilled(start, max, Theme.AccentSoft, Theme.CardRounding);
        else if (hovered)
            drawList.AddRectFilled(start, max, ImGui.GetColorU32(ImGuiCol.HeaderHovered, 0.5f), Theme.CardRounding);

        var art = tile - StripHeight(path);
        DrawFolderGraphic(drawList, start + new Vector2((tile - art) / 2, 0), art, byFolder[folder.Id], faded);
        DrawFolderName(drawList, start, tile, folder.Name, path, faded);

        using (var ctx = ImRaii.ContextPopupItem("##folderContext"))
        {
            if (ctx.Success)
            {
                EnsureSelected(item);
                ImGui.TextDisabled(SelectionCount > 1 ? $"{SelectionCount} items selected" : folder.Name);
                ImGui.Separator();
                if (ImGui.MenuItem("Open"))
                    open = true;
                if (path is not null && ImGui.MenuItem("Show in folder"))
                    ShowInFolder(item, folder.ParentId);
                ImGui.Separator();
                DrawCutCopyMenuItems();
                DrawPasteMenuItem(folder.Id);
                ImGui.Separator();
                if (SelectionCount > 1)
                {
                    DrawSelectionMenuItems();
                }
                else
                {
                    if (ImGui.MenuItem("Rename"))
                        BeginRename(folder);
                    if (ImGui.MenuItem("Delete"))
                        BeginDelete(folder);
                }
            }
        }

        using (var source = ImRaii.DragDropSource())
        {
            if (source.Success)
                BeginGridDrag(item, $"Move folder \"{folder.Name}\"");
        }

        DropTarget(folder.Id);

        if (open)
            Navigate(folder.Id);
    }

    // Folder colours (ABGR), close to Explorer's.
    private const uint FolderBody = 0xFF3CC8F5;
    private const uint FolderTab  = 0xFF1EA8DC;
    private const uint FolderEdge = 0xFF1080B0;

    /// <summary> The folder's name (and path) centred under its picture, in the normal text colour. </summary>
    private static void DrawFolderName(ImDrawListPtr drawList, Vector2 min, float tile, string name, string? path, bool faded)
    {
        var pad  = 4 * ImGuiHelpers.GlobalScale;
        var top  = min.Y + tile - StripHeight(path) + 3 * ImGuiHelpers.GlobalScale;
        var text = Ellipsize(name, tile - 2 * pad);
        drawList.AddText(new Vector2(min.X + (tile - ImGui.CalcTextSize(text).X) / 2, top), Fade(ImGui.GetColorU32(ImGuiCol.Text), faded), text);
        if (path is null)
            return;

        var where = Ellipsize(path, tile - 2 * pad);
        drawList.AddText(new Vector2(min.X + (tile - ImGui.CalcTextSize(where).X) / 2, top + ImGui.GetTextLineHeight()),
            Fade(Theme.Dim, faded), where);
    }

    /// <summary> A folder shape (tab, then body) in a square, with up to four thumbnails of its designs, like Explorer. </summary>
    private void DrawFolderGraphic(ImDrawListPtr drawList, Vector2 start, float size, IEnumerable<DesignInfo> designsInside,
        bool faded = false)
    {
        var scale    = ImGuiHelpers.GlobalScale;
        var rounding = 3 * scale;
        var bodyMin  = start + new Vector2(size * 0.06f, size * 0.24f);
        var bodyMax  = start + new Vector2(size * 0.94f, size * 0.88f);
        drawList.AddRectFilled(start + new Vector2(size * 0.06f, size * 0.14f), start + new Vector2(size * 0.44f, size * 0.28f), Fade(FolderTab, faded), rounding);
        drawList.AddRectFilled(bodyMin, bodyMax, Fade(FolderBody, faded), rounding);
        drawList.AddRect(bodyMin, bodyMax, Fade(FolderEdge, faded), rounding);

        var previews = designsInside
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => thumbnails.GridTexture(d.Id))
            .OfType<Dalamud.Interface.Textures.TextureWraps.IDalamudTextureWrap>()
            .Take(4)
            .ToList();
        if (previews.Count == 0)
            return;

        var inset   = size * 0.05f;
        var gap     = 2 * scale;
        var cell    = MathF.Min((bodyMax.X - bodyMin.X - 2 * inset - gap) / 2, (bodyMax.Y - bodyMin.Y - 2 * inset - gap) / 2);
        var gridW   = 2 * cell + gap;
        var areaMin = new Vector2((bodyMin.X + bodyMax.X - gridW) / 2, bodyMin.Y + inset);
        for (var i = 0; i < previews.Count; ++i)
        {
            var min = areaMin + new Vector2(i % 2 * (cell + gap), i / 2 * (cell + gap));
            drawList.AddImageRounded(previews[i].Handle, min, min + new Vector2(cell), Vector2.Zero, Vector2.One, Fade(0xFFFFFFFFu, faded), rounding);
        }
    }

    private static string Plural(int count, string noun)
        => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    private void DrawTile(DesignInfo design, float tile, string? path)
    {
        using var id = ImRaii.PushId(design.Id.ToString());

        var start    = ImGui.GetCursorScreenPos();
        var item     = new GridItem(false, design.Id);
        var selected = IsSelected(item);
        if (CardSelectable("##tile", selected, ImGuiSelectableFlags.None, tile))
            ClickItem(item);
        ScrollIntoViewIfPrimary(item);

        var hovered = ImGui.IsItemHovered();
        if (hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) && !ImGui.GetIO().KeyCtrl && !ImGui.GetIO().KeyShift)
            OpenInGlamourer(design);

        var texture = thumbnails.GridTexture(design.Id);
        if (hovered && !DragState.IsDragging)
            DrawTileTooltip(design, path);

        // Card: shadow, the thumbnail (or a plain fill with a light tint of the design's Glamourer colour), a stripe
        // of that colour on the left edge, the name strip, then the outline. A cut design is drawn faded.
        var faded    = clipMode == ClipMode.Cut && clipDesigns.Contains(design.Id);
        var drawList = ImGui.GetWindowDrawList();
        var scale    = ImGuiHelpers.GlobalScale;
        var max      = start + new Vector2(tile);
        Theme.Shadowed(drawList, start, max, faded ? 0.4f : 1f);
        if (texture is not null)
        {
            drawList.AddImageRounded(texture.Handle, start, max, Vector2.Zero, Vector2.One, Fade(0xFFFFFFFFu, faded), Theme.CardRounding);
        }
        else
        {
            drawList.AddRectFilled(start, max, Fade(ImGui.GetColorU32(ImGuiCol.FrameBg) | 0xFF000000u, faded), Theme.CardRounding);
            if (design.Color != 0)
                drawList.AddRectFilled(start, max, Fade((design.Color & 0x00FFFFFFu) | 0x30000000u, faded), Theme.CardRounding);
        }

        if (design.Color != 0)
            drawList.AddRectFilled(start, new Vector2(start.X + 3 * scale, max.Y), Fade(design.Color | 0xFF000000u, faded),
                Theme.CardRounding, ImDrawFlags.RoundCornersLeft);

        DrawNameStrip(drawList, start, tile, design.Name, path, faded);
        DrawCardFrame(drawList, start, tile, selected, hovered, faded);
        DrawTileBadges(drawList, start, tile, design);
        DrawBatchMarker(drawList, start, tile, design.Id);

        DrawDesignContextMenu(design, item, path);

        using var source = ImRaii.DragDropSource();
        if (source.Success)
            BeginGridDrag(item, $"Move \"{design.Name}\"");
    }

    /// <summary> The design's name, where it is (search results), and the automation sets that use it. </summary>
    private void DrawTileTooltip(DesignInfo design, string? path)
    {
        var lines = new List<string> { design.Name };
        if (path is not null)
            lines.Add($"In {path}");
        if (CreatedOf(design) is { } created)
            lines.Add($"Created {created.ToLocalTime():d MMM yyyy}");
        if (automationUsed.Contains(design.Id))
        {
            var sets = automation.Sets.Where(s => s.Entries.Any(e => e.DesignId == design.Id)).Select(s => s.Name).Distinct();
            lines.Add($"Used in automation: {string.Join(", ", sets)}");
        }

        ImGui.SetTooltip(string.Join("\n", lines));
    }

    /// <summary> A small icon on a dark rounded chip, at a corner of a card. </summary>
    private static void DrawChipIcon(ImDrawListPtr drawList, FontAwesomeIcon icon, Vector2 min, uint color)
    {
        var scale = ImGuiHelpers.GlobalScale;
        using var font = ImRaii.PushFont(UiBuilder.IconFont);
        var text = icon.ToIconString();
        var size = ImGui.CalcTextSize(text);
        var pad  = 3 * scale;
        drawList.AddRectFilled(min, min + size + new Vector2(2 * pad), 0xB0000000u, 4 * scale);
        drawList.AddText(min + new Vector2(pad), color, text);
    }

    /// <summary> The "used in automation" robot in the card's top-right corner. </summary>
    private void DrawTileBadges(ImDrawListPtr drawList, Vector2 start, float tile, DesignInfo design)
    {
        if (tile < 64 * ImGuiHelpers.GlobalScale)
            return;

        // Favorite: a gold star at the top left, unless the batch marker is using that corner.
        var batchCorner = batch.IsRunning && (batch.CurrentId == design.Id || batch.Finished.Contains(design.Id));
        if (IsFavorite(design.Id) && !batchCorner)
            DrawChipIcon(drawList, FontAwesomeIcon.Star, start + new Vector2(4 * ImGuiHelpers.GlobalScale),
                ImGui.GetColorU32(ImGuiColors.DalamudYellow));

        if (!automationUsed.Contains(design.Id))
            return;

        float width;
        using (ImRaii.PushFont(UiBuilder.IconFont))
            width = ImGui.CalcTextSize(FontAwesomeIcon.Robot.ToIconString()).X;
        var pad = 4 * ImGuiHelpers.GlobalScale;
        DrawChipIcon(drawList, FontAwesomeIcon.Robot, new Vector2(start.X + tile - width - 3 * pad, start.Y + pad), Theme.AccentU32);
    }

    /// <summary> During Folder Thumbnails: a pulsing accent outline and camera on the design being shot, a check on finished ones. </summary>
    private void DrawBatchMarker(ImDrawListPtr drawList, Vector2 start, float tile, Guid designId)
    {
        if (!batch.IsRunning)
            return;

        var scale = ImGuiHelpers.GlobalScale;
        var pad   = 4 * scale;
        if (batch.CurrentId == designId)
        {
            var pulse = 0.5f + 0.5f * MathF.Sin((float)ImGui.GetTime() * 6f);
            drawList.AddRect(start, start + new Vector2(tile), Theme.WithAlpha(Theme.AccentU32, 0.45f + 0.55f * pulse),
                Theme.CardRounding, ImDrawFlags.None, 3 * scale);
            DrawChipIcon(drawList, FontAwesomeIcon.Camera, start + new Vector2(pad), Theme.AccentU32);
        }
        else if (batch.Finished.Contains(designId))
        {
            DrawChipIcon(drawList, FontAwesomeIcon.Check, start + new Vector2(pad), Theme.AccentU32);
        }
    }

    /// <summary>
    ///   A drag from a grid tile: a selected tile carries the whole selection, an unselected one becomes the
    ///   selection and is dragged alone. Called every frame of the drag.
    /// </summary>
    private void BeginGridDrag(GridItem item, string singleLabel)
    {
        if (!IsSelected(item))
            SelectOnly(item);

        DragState.Set(selDesigns, selFolders);
        ImGui.Text(SelectionCount > 1 ? $"Move {SelectionCount} items" : singleLabel);
    }

    /// <summary> Clear the search and open the folder an item lives in, with the item selected. </summary>
    private void ShowInFolder(GridItem item, Guid? folder)
    {
        search = string.Empty;
        Navigate(folder);
        SelectLater([item]);
        scrollToPrimary = true;
    }

    private void DrawDesignContextMenu(DesignInfo design, GridItem item, string? path)
    {
        using var ctx = ImRaii.ContextPopupItem("##designContext");
        if (!ctx.Success)
            return;

        EnsureSelected(item);
        ImGui.TextDisabled(design.Name);
        if (SelectionCount > 1)
            ImGui.TextDisabled($"({SelectionCount} items selected)");
        ImGui.Separator();

        var loggedIn = Plugin.ClientState.IsLoggedIn;
        if (PlayerMenuItem("Apply to Yourself", loggedIn))
            ApplyToSelf(design);

        if (PlayerMenuItem("Apply to current Automation", loggedIn))
            BeginApplyToAutomation(design);

        if (ImGui.MenuItem("Edit in Glamourer"))
            OpenInGlamourer(design);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Opens Glamourer's design tab with this design selected.");

        if (path is not null && ImGui.MenuItem("Show in folder"))
            ShowInFolder(item, folders.FolderOf(design.Id));

        if (SelectionCount <= 1)
        {
            var favorite = IsFavorite(design.Id);
            if (ImGui.MenuItem(favorite ? "Remove from Favorites" : "Add to Favorites"))
                SetFavorite([design.Id], !favorite);
        }

        ImGui.Separator();
        DrawCutCopyMenuItems();
        ImGui.Separator();

        if (SelectionCount > 1)
        {
            DrawSelectionMenuItems();
            return;
        }

        DrawThumbnailMenu(design, loggedIn);

        if (folders.FolderOf(design.Id) is not null)
        {
            ImGui.Separator();
            if (ImGui.MenuItem("Remove from folder"))
                MoveItems([design.Id], [], null);
        }

        ImGui.Separator();
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed))
        {
            if (ImGui.MenuItem("Delete design"))
                BeginDeleteDesign(design);
        }
    }

    /// <summary> Bulk actions for a multi-selection, in either tile's right-click menu. </summary>
    private void DrawSelectionMenuItems()
    {
        var designs  = SelectedItems().Where(i => !i.IsFolder).Select(i => i.Id).ToList();
        var loggedIn = Plugin.ClientState.IsLoggedIn;

        if (designs.Count > 0)
        {
            if (PlayerMenuItem($"Make Thumbnails for {Plural(designs.Count, "selected design")}", loggedIn && !CaptureBusy))
                BeginFolderThumbnails(designs, designs.Count == 1 ? "selected" : "that are selected");

            var notFavorite = designs.Where(d => !IsFavorite(d)).ToList();
            var favorite    = designs.Where(IsFavorite).ToList();
            if (notFavorite.Count > 0 && ImGui.MenuItem($"Add {Plural(notFavorite.Count, "design")} to Favorites"))
                SetFavorite(notFavorite, true);
            if (favorite.Count > 0 && ImGui.MenuItem($"Remove {Plural(favorite.Count, "design")} from Favorites"))
                SetFavorite(favorite, false);

            var filed = designs.Where(d => folders.FolderOf(d) is not null).ToList();
            if (filed.Count > 0 && ImGui.MenuItem($"Remove {Plural(filed.Count, "design")} from their folders"))
                MoveItems(filed, [], null);
            ImGui.Separator();
        }

        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed))
        {
            if (ImGui.MenuItem($"Delete {SelectionCount} items"))
                BeginDeleteSelection();
        }
    }

    // ---------------------------------------------------------------- cut / copy / paste

    private const float FadedAlpha = 0.45f;

    /// <summary> A colour (ABGR) at <see cref="FadedAlpha"/> of its opacity when <paramref name="faded"/>. </summary>
    private static uint Fade(uint color, bool faded)
        => faded ? (color & 0x00FFFFFFu) | ((uint)((color >> 24) * FadedAlpha) << 24) : color;

    /// <summary> Cut the selection: its designs and folders move when pasted. </summary>
    private void CutSelection()
    {
        var items = SelectedItems();
        if (items.Count == 0)
            return;

        clipDesigns = items.Where(i => !i.IsFolder).Select(i => i.Id).ToList();
        clipFolders = items.Where(i => i.IsFolder).Select(i => i.Id).ToList();
        clipMode    = ClipMode.Cut;
    }

    /// <summary> Copy the selected designs. Folders can't be copied, so any selected folders are left out. </summary>
    private void CopySelection()
    {
        var designs = SelectedItems().Where(i => !i.IsFolder).Select(i => i.Id).ToList();
        if (designs.Count == 0)
            return;

        clipDesigns = designs;
        clipFolders = [];
        clipMode    = ClipMode.Copy;
    }

    private bool CanCut
        => SelectionCount > 0;

    private bool CanCopy
        => selDesigns.Count > 0;

    private bool CanPaste
        => clipDesigns.Count > 0 || clipFolders.Count > 0;

    /// <summary> The Cut / Copy / Paste icon buttons of the toolbar. </summary>
    private void DrawClipboardButtons()
    {
        using (ImRaii.Disabled(!CanCut))
        {
            if (ImGuiComponents.IconButton("##clipCut", FontAwesomeIcon.Cut))
                CutSelection();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(SelectionCount > 1 ? $"Cut {SelectionCount} items" : "Cut");

        ImGui.SameLine();
        using (ImRaii.Disabled(!CanCopy))
        {
            if (ImGuiComponents.IconButton("##clipCopy", FontAwesomeIcon.Copy))
                CopySelection();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(CopyTooltip());

        ImGui.SameLine();
        using (ImRaii.Disabled(!CanPaste || favoritesView))
        {
            if (ImGuiComponents.IconButton("##clipPaste", FontAwesomeIcon.Paste))
                Paste(selectedFolder);
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(favoritesView ? "Paste\nOpen a folder to paste into; Favorites isn't a folder."
              : CanPaste ? $"Paste {ClipboardDescription()} into this folder" : "Paste");
    }

    private string CopyTooltip()
    {
        if (selDesigns.Count == 0)
            return selFolders.Count > 0 ? "Copy\nFolders can't be copied, only cut and pasted." : "Copy";

        var text = selDesigns.Count > 1 ? $"Copy {selDesigns.Count} designs" : "Copy";
        return selFolders.Count > 0 ? text + "\nThe selected folders are left out: folders can't be copied." : text;
    }

    /// <summary> "\"Name\"" for one item on the clipboard, otherwise "N items". </summary>
    private string ClipboardDescription()
    {
        var count = clipDesigns.Count + clipFolders.Count;
        if (count != 1)
            return $"{count} items";

        var name = clipDesigns.Count == 1 ? glamourer.Design(clipDesigns[0])?.Name : folders.Get(clipFolders[0])?.Name;
        return name is null ? "1 item" : $"\"{name}\"";
    }

    /// <summary> Cut and Copy for the selection, in a right-click menu. </summary>
    private void DrawCutCopyMenuItems()
    {
        if (ImGui.MenuItem(SelectionCount > 1 ? $"Cut {SelectionCount} items" : "Cut", string.Empty, false, CanCut))
            CutSelection();

        if (ImGui.MenuItem(selDesigns.Count > 1 ? $"Copy {selDesigns.Count} designs" : "Copy", string.Empty, false, CanCopy))
            CopySelection();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) && selFolders.Count > 0)
            ImGui.SetTooltip(selDesigns.Count == 0 ? "Folders can't be copied, only cut and pasted." : "The selected folders are left out: folders can't be copied.");
    }

    private void DrawPasteMenuItem(Guid? targetFolder)
    {
        if (ImGui.MenuItem("Paste", string.Empty, false, CanPaste))
            Paste(targetFolder);
    }

    /// <summary> Paste the clipboard into a folder (null = Home): move what was cut, copy what was copied. </summary>
    private void Paste(Guid? targetFolder)
    {
        if (clipMode == ClipMode.Cut)
        {
            var moved = MoveItems(clipDesigns.ToList(), clipFolders.ToList(), targetFolder);
            clipDesigns = [];
            clipFolders = [];
            if (targetFolder == selectedFolder)
                SelectLater(moved);
            return;
        }

        // Copies: one Glamourer design each. Names given out in this paste count as taken, so two copies never clash.
        var pasted    = new List<GridItem>();
        var newNames  = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failed    = 0;
        var sources   = clipDesigns.Select(glamourer.Design).OfType<DesignInfo>().ToList();
        foreach (var design in sources)
        {
            if (PasteCopy(design, targetFolder, newNames, sources.Count == 1) is { } newId)
                pasted.Add(new GridItem(false, newId));
            else
                ++failed;
        }

        if (pasted.Count > 0 && targetFolder == selectedFolder)
            SelectLater(pasted);

        if (sources.Count > 1)
        {
            if (failed == 0)
                Notify.Success($"Pasted {Copies(pasted.Count)}.");
            else
                Notify.Warning($"Pasted {Copies(pasted.Count)}; {failed} couldn't be copied.");
        }
    }

    /// <summary>
    ///   Create a copy of a design in Glamourer, file it in the folder and give it the same thumbnail. Returns the new
    ///   design's ID, or null if it failed. A failure is always reported; success only when <paramref name="announce"/>.
    /// </summary>
    private Guid? PasteCopy(DesignInfo design, Guid? targetFolder, HashSet<string> newNames, bool announce)
    {
        var data = glamourer.GetDesignJObject(design.Id);
        if (data is null)
        {
            Notify.Warning($"Couldn't read {design.Name} from Glamourer, so it wasn't copied.");
            return null;
        }

        var name = CopyName(design.Name, targetFolder, newNames);
        var (result, newId) = glamourer.AddDesign(data.ToString(Newtonsoft.Json.Formatting.None), name);
        if (result != GlamourerApiEc.Success || newId == Guid.Empty)
        {
            Notify.Warning($"Couldn't copy {design.Name}: {Notify.Describe(result, design.Name)}");
            return null;
        }

        newNames.Add(name);
        if (targetFolder is { } folder)
            folders.AssignDesign(newId, folder);
        thumbnails.CopyFrom(design.Id, newId);
        if (announce)
            Notify.Success($"Copied {design.Name} as {name}.");
        return newId;
    }

    private static string Copies(int count)
        => count == 1 ? "1 copy" : $"{count} copies";

    /// <summary>
    /// The name for a pasted copy, like Explorer: unchanged if no design in the folder has it, otherwise
    /// "Name - Copy", then "Name - Copy (2)", "Name - Copy (3)" ...
    /// </summary>
    private string CopyName(string name, Guid? targetFolder, IReadOnlySet<string> alsoTaken)
    {
        var taken = glamourer.Designs
            .Where(d => folders.FolderOf(d.Id) == targetFolder)
            .Select(d => d.Name)
            .Concat(alsoTaken)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!taken.Contains(name))
            return name;

        var candidate = $"{name} - Copy";
        for (var i = 2; taken.Contains(candidate); ++i)
            candidate = $"{name} - Copy ({i})";
        return candidate;
    }

    // ---------------------------------------------------------------- delete design

    private const string DeleteDesignPopupId = "###ClothierDeleteDesign";

    /// <summary> Ask before deleting a design, unless something is using it right now. </summary>
    private void BeginDeleteDesign(DesignInfo design)
    {
        if (CaptureBusy)
        {
            Notify.Warning("A thumbnail is being made. Wait for it to finish first.");
            return;
        }

        deleteDesign = design;
        popupToOpen  = DeleteDesignPopupId;
    }

    private void DrawDeleteDesignPopup()
    {
        using var popup = ImRaii.PopupModal("Delete Design" + DeleteDesignPopupId, ImGuiWindowFlags.AlwaysAutoResize);
        if (!popup.Success)
            return;

        if (deleteDesign is not { } design)
        {
            ImGui.CloseCurrentPopup();
            return;
        }

        ImGui.Text($"Delete \"{design.Name}\"?");
        ImGui.TextColored(ImGuiColors.DalamudRed, "This also deletes it from Glamourer. It can't be undone.");

        var uses = automation.UsesOf(design.Id);
        if (thumbnails.Has(design.Id) || folders.FolderOf(design.Id) is not null || uses > 0)
        {
            ImGui.Spacing();
            ImGui.TextDisabled("Clothier will also remove:");
            if (thumbnails.Has(design.Id))
                ImGui.BulletText("its thumbnail");
            if (folders.FolderOf(design.Id) is { } f && folders.Get(f) is { } folder)
                ImGui.BulletText($"its place in the folder \"{folder.Name}\"");
            if (uses > 0)
                ImGui.BulletText(uses == 1 ? "1 Clothier automation entry that uses it" : $"{uses} Clothier automation entries that use it");
        }

        ImGui.Spacing();
        // Cancel first and focused, so Enter doesn't delete by accident.
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        if (ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            deleteDesign = null;
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Button, ImGuiColors.DalamudRed with { W = 0.6f }))
        {
            if (ImGui.Button("Delete"))
            {
                DeleteDesign(design);
                deleteDesign = null;
                ImGui.CloseCurrentPopup();
            }
        }
    }

    /// <summary> Delete a design in Glamourer, then drop everything Clothier kept for it. </summary>
    private bool DeleteDesign(DesignInfo design, bool quiet = false)
    {
        // Re-check: a capture may have started while the popup was open.
        if (CaptureBusy)
        {
            Notify.Warning($"{design.Name} is in use right now, so it wasn't deleted.");
            return false;
        }

        var result = glamourer.DeleteDesign(design.Id);
        if (result != GlamourerApiEc.Success)
        {
            Notify.Warning($"Couldn't delete {design.Name}: {Notify.Describe(result, design.Name)}");
            return false;
        }

        folders.AssignDesign(design.Id, null);
        thumbnails.Remove(design.Id);
        automation.RemoveDesign(design.Id);
        if (config.Favorites.Remove(design.Id))
            config.Save();
        selDesigns.Remove(design.Id);
        if (wearing?.Id == design.Id)
            wearing = null;
        if (!quiet)
            Notify.Success($"Deleted {design.Name} from Glamourer.");
        return true;
    }

    // ---------------------------------------------------------------- delete a selection

    private const string DeleteManyPopupId = "###ClothierDeleteMany";
    private List<Guid> deleteManyDesigns = [];
    private List<Guid> deleteManyFolders = [];

    /// <summary> Delete key / "Delete N items": one item uses its usual dialog, several get one confirmation. </summary>
    private void BeginDeleteSelection()
    {
        var items = SelectedItems();
        if (items.Count == 1)
        {
            if (items[0].IsFolder && folders.Get(items[0].Id) is { } folder)
                BeginDelete(folder);
            else if (!items[0].IsFolder && glamourer.Design(items[0].Id) is { } design)
                BeginDeleteDesign(design);
            return;
        }

        if (items.Count == 0)
            return;

        if (CaptureBusy)
        {
            Notify.Warning("A thumbnail is being made. Wait for it to finish first.");
            return;
        }

        deleteManyDesigns = items.Where(i => !i.IsFolder).Select(i => i.Id).ToList();
        deleteManyFolders = items.Where(i => i.IsFolder).Select(i => i.Id).ToList();
        popupToOpen       = DeleteManyPopupId;
    }

    private void DrawDeleteManyPopup()
    {
        using var popup = ImRaii.PopupModal("Delete Items" + DeleteManyPopupId, ImGuiWindowFlags.AlwaysAutoResize);
        if (!popup.Success)
            return;

        var designs = deleteManyDesigns.Select(glamourer.Design).OfType<DesignInfo>().ToList();
        var toDrop  = deleteManyFolders.Select(folders.Get).OfType<FolderEntry>().ToList();
        if (designs.Count + toDrop.Count == 0)
        {
            ImGui.CloseCurrentPopup();
            return;
        }

        ImGui.Text($"Delete {Plural(designs.Count + toDrop.Count, "item")}?");
        if (designs.Count > 0)
            ImGui.TextColored(ImGuiColors.DalamudRed, $"{Plural(designs.Count, "design")} will be deleted from Glamourer. This can't be undone.");
        if (toDrop.Count > 0)
            ImGui.TextDisabled($"{Plural(toDrop.Count, "folder")} will be removed; what's inside moves up a level.");

        // The list, scrolling when it's long.
        var lineHeight = ImGui.GetTextLineHeightWithSpacing();
        using (ImRaii.Child("##deleteManyList", new Vector2(420 * ImGuiHelpers.GlobalScale,
                   Math.Min(designs.Count + toDrop.Count, 10) * lineHeight + ImGui.GetStyle().WindowPadding.Y * 2), true))
        {
            foreach (var folder in toDrop)
                ImGui.BulletText($"Folder: {folder.Name}");
            foreach (var design in designs)
                ImGui.BulletText(design.Name);
        }

        ImGui.Spacing();
        // Cancel first and focused, so Enter doesn't delete by accident.
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        if (ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape))
            ImGui.CloseCurrentPopup();

        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Button, ImGuiColors.DalamudRed with { W = 0.6f }))
        {
            if (ImGui.Button("Delete"))
            {
                var deleted = designs.Count(d => DeleteDesign(d, quiet: true));
                foreach (var folder in toDrop)
                {
                    folders.Delete(folder.Id);
                    selFolders.Remove(folder.Id);
                }

                if (deleted > 0 || toDrop.Count > 0)
                    Notify.Success($"Deleted {Plural(deleted, "design")} and {Plural(toDrop.Count, "folder")}.");
                ImGui.CloseCurrentPopup();
            }
        }
    }

    /// <summary> The two kinds of automatic thumbnail, as menu items (used in a submenu and in a popup). </summary>
    private void DrawMakeThumbnailOptions(DesignInfo design)
    {
        if (ImGui.MenuItem("Regular"))
            capture.StartAuto(design);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Previews the design, turns and zooms the camera to a waist-up portrait,\ncaptures it without the HUD, then restores your camera and appearance.");

        if (ImGui.MenuItem("Without equipment"))
            capture.StartAuto(design, ThumbnailOutfit.NoEquipment);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Same, but with every armour and accessory slot and the glasses removed,\nso the thumbnail shows the design's appearance. Weapons stay.");
    }

    private void DrawThumbnailMenu(DesignInfo design, bool loggedIn)
    {
        using var menu = ImRaii.Menu("Thumbnail");
        if (!menu.Success)
            return;

        using (ImRaii.Disabled(CaptureBusy))
        {
            using (ImRaii.Disabled(!loggedIn))
            {
                using var make = ImRaii.Menu("Make Thumbnail");
                if (make.Success)
                    DrawMakeThumbnailOptions(design);
            }

            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) && !loggedIn)
                ImGui.SetTooltip("Log in to use this.");

            if (PlayerMenuItem("Frame Thumbnail", loggedIn))
                capture.StartManual(design);
            if (ImGui.IsItemHovered() && loggedIn && !CaptureBusy)
                ImGui.SetTooltip("Previews the design and shows a capture square you frame yourself.");
        }

        if (thumbnails.Has(design.Id))
        {
            ImGui.Separator();
            if (ImGui.MenuItem("Remove Thumbnail"))
                thumbnails.Remove(design.Id);
        }
    }

    // ---------------------------------------------------------------- apply to automation

    private const string AutomationPopupId = "###ClothierApplyToAutomation";

    /// <summary> Put a design into the current character's automation set, asking only when there is a choice to make. </summary>
    private void BeginApplyToAutomation(DesignInfo design)
    {
        if (AutomationService.CurrentCharacter() is not { } character)
        {
            Notify.Warning("Your character isn't available right now.");
            return;
        }

        var set = automation.ActiveSet(character.Name, character.HomeWorld);
        switch (set?.Entries.Count)
        {
            case 0:
                automation.AddEntry(set, design.Id);
                FinishApplyToAutomation(set, null, design);
                return;
            case 1:
                var old = automation.ReplaceEntry(set.Entries[0], design.Id);
                FinishApplyToAutomation(set, old, design);
                return;
        }

        // No set yet, or several designs: ask.
        automationDesign    = design;
        automationCharacter = character;
        automationChoice    = set is null ? -1 : 0;
        popupToOpen         = AutomationPopupId;
    }

    private void DrawAutomationPopup()
    {
        using var popup = ImRaii.PopupModal("Apply to Automation" + AutomationPopupId, ImGuiWindowFlags.AlwaysAutoResize);
        if (!popup.Success)
            return;

        if (automationDesign is not { } design)
        {
            ImGui.CloseCurrentPopup();
            return;
        }

        var character = automationCharacter;
        var set       = automation.ActiveSet(character.Name, character.HomeWorld);
        if (set is null)
        {
            ImGui.Text($"{character.Name} has no enabled Clothier automation set.");
            if (ImGui.Button($"Create a set with \"{design.Name}\""))
            {
                var created = automation.Create(character.Name, character.Name, character.HomeWorld, design.Id);
                automation.SetEnabled(created, true);
                FinishApplyToAutomation(created, null, design);
                ImGui.CloseCurrentPopup();
            }
        }
        else
        {
            ImGui.Text($"\"{set.Name}\" uses {set.Entries.Count} designs. Which one should \"{design.Name}\" replace?");
            ImGui.Spacing();
            for (var i = 0; i < set.Entries.Count; ++i)
            {
                var entry = set.Entries[i];
                var name  = glamourer.Design(entry.DesignId)?.Name ?? "Missing design";
                ImGui.RadioButton($"{name}  ({catalog.JobsLabel(entry.Jobs)})##entry{i}", ref automationChoice, i);
            }

            ImGui.RadioButton("Add as a new entry", ref automationChoice, -1);
            ImGui.Spacing();
            if (ImGui.Button("OK"))
            {
                if (automationChoice >= 0 && automationChoice < set.Entries.Count)
                {
                    var old = automation.ReplaceEntry(set.Entries[automationChoice], design.Id);
                    FinishApplyToAutomation(set, old, design);
                }
                else
                {
                    automation.AddEntry(set, design.Id);
                    FinishApplyToAutomation(set, null, design);
                }

                ImGui.CloseCurrentPopup();
            }
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape))
            ImGui.CloseCurrentPopup();
    }

    /// <summary> Apply the changed set right away and say what happened. </summary>
    private void FinishApplyToAutomation(AutomationSet set, Guid? replaced, DesignInfo design)
    {
        automationDesign = null;
        var change = replaced is { } old
            ? $"{glamourer.Design(old)?.Name ?? "Missing design"} → {design.Name}"
            : $"added {design.Name}";

        if (automationService.ApplyNow() is { } problem)
            Notify.Warning($"{set.Name}: {change}. {problem}");
        else
            Notify.Success($"{set.Name}: {change}.");
    }

    /// <summary> Hand a design over to Glamourer's own editor. </summary>
    private void OpenInGlamourer(DesignInfo design)
    {
        if (!glamourer.IsAvailable)
        {
            Notify.Warning(glamourer.UnavailableReason ?? "Glamourer is not available.");
            return;
        }

        if (!glamourer.OpenInGlamourer(design.Id))
            Notify.Warning($"Couldn't select {design.Name} in Glamourer directly. Select it in Glamourer's design list.");
    }

    /// <summary> A menu item that acts on the player, disabled with an explanation while logged out. </summary>
    private static bool PlayerMenuItem(string label, bool loggedIn)
    {
        bool clicked;
        using (ImRaii.Disabled(!loggedIn))
            clicked = ImGui.MenuItem(label);

        if (!loggedIn && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Log in to use this.");
        return clicked;
    }

    /// <summary> Show a toast describing the outcome of an apply. A null result means the IPC call itself failed. </summary>
    private static void NotifyApplyResult(DesignInfo design, GlamourerApiEc? result)
    {
        if (Notify.Check(result, design.Name))
            Notify.Success($"Applied {design.Name}.");
    }

    /// <summary> Shorten text with "..." so it fits in the given width. </summary>
    private static string Ellipsize(string text, float width)
    {
        if (ImGui.CalcTextSize(text).X <= width)
            return text;

        for (var length = text.Length - 1; length > 0; --length)
        {
            var candidate = string.Concat(text.AsSpan(0, length).TrimEnd(), "...");
            if (ImGui.CalcTextSize(candidate).X <= width)
                return candidate;
        }

        return "...";
    }

    // ---------------------------------------------------------------- popups

    private void BeginCreate(Guid? parent)
    {
        renaming    = false;
        nameParent  = parent;
        nameBuffer  = "New Folder";
        focusName   = true;
        popupToOpen = NamePopupId;
    }

    private void BeginRename(FolderEntry folder)
    {
        renaming    = true;
        nameTarget  = folder.Id;
        nameParent  = folder.ParentId;
        nameBuffer  = folder.Name;
        focusName   = true;
        popupToOpen = NamePopupId;
    }

    private void BeginDelete(FolderEntry folder)
    {
        deleteTarget = folder.Id;
        popupToOpen  = DeletePopupId;
    }

    private void DrawNamePopup()
    {
        using var popup = ImRaii.PopupModal((renaming ? "Rename Folder" : "New Folder") + NamePopupId,
            ImGuiWindowFlags.AlwaysAutoResize);
        if (!popup.Success)
            return;

        if (focusName)
        {
            ImGui.SetKeyboardFocusHere();
            focusName = false;
        }

        ImGui.SetNextItemWidth(250 * ImGuiHelpers.GlobalScale);
        var enter = ImGui.InputText("##folderName", ref nameBuffer, MaxNameLength, ImGuiInputTextFlags.EnterReturnsTrue);
        var error = folders.ValidateName(nameParent, nameBuffer, renaming ? nameTarget : null);
        if (error is not null)
            ImGui.TextColored(ImGuiColors.DalamudRed, error);

        bool confirm;
        using (ImRaii.Disabled(error is not null))
            confirm = ImGui.Button("OK") || (enter && error is null);

        if (confirm)
        {
            if (renaming)
            {
                folders.Rename(nameTarget, nameBuffer);
            }
            else if (folders.Create(nameParent, nameBuffer) is { } created)
            {
                SelectFolder(created.Id);
            }

            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape))
            ImGui.CloseCurrentPopup();
    }

    private void DrawDeletePopup()
    {
        using var popup = ImRaii.PopupModal("Delete Folder" + DeletePopupId, ImGuiWindowFlags.AlwaysAutoResize);
        if (!popup.Success)
            return;

        if (folders.Get(deleteTarget) is not { } folder)
        {
            ImGui.CloseCurrentPopup();
            return;
        }

        var destination = folder.ParentId is { } p && folders.Get(p) is { } parent ? $"\"{parent.Name}\"" : "Home (the top level)";
        ImGui.Text($"Delete the folder \"{folder.Name}\"?");
        ImGui.Text($"Its designs and subfolders will move to {destination}.");
        ImGui.TextDisabled("No Glamourer designs are deleted.");

        if (ImGui.Button("Delete"))
        {
            folders.Delete(folder.Id);
            selFolders.Remove(folder.Id);
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape))
            ImGui.CloseCurrentPopup();
    }

    // ---------------------------------------------------------------- new design

    private const string NewDesignPopupId = "###ClothierNewDesign";

    private void BeginNewDesign()
    {
        newDesignName  = "New Design";
        newDesignEmpty = false;
        focusNewDesign = true;
        popupToOpen    = NewDesignPopupId;
    }

    private void DrawNewDesignPopup()
    {
        using var popup = ImRaii.PopupModal("New Design" + NewDesignPopupId, ImGuiWindowFlags.AlwaysAutoResize);
        if (!popup.Success)
            return;

        if (focusNewDesign)
        {
            ImGui.SetKeyboardFocusHere();
            focusNewDesign = false;
        }

        ImGui.SetNextItemWidth(250 * ImGuiHelpers.GlobalScale);
        var enter = ImGui.InputText("Name##newDesignName", ref newDesignName, 128, ImGuiInputTextFlags.EnterReturnsTrue);

        if (ImGui.RadioButton("From my current appearance", !newDesignEmpty))
            newDesignEmpty = false;
        using (ImRaii.PushIndent())
        using (ImRaii.Disabled(newDesignEmpty))
        {
            ImGui.Checkbox("Disable all equipment", ref newDesignNoEquipment);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("Gear, weapons, glasses, dyes and the hat/visor/weapon toggles won't be applied.\n"
                  + "They are still saved; you can turn them on in Glamourer later.");
            ImGui.Checkbox("Disable all appearance", ref newDesignNoCustomize);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("Race, face, hair, body and other customization (including advanced skin and hair colours)\n"
                  + "won't be applied. They are still saved; you can turn them on in Glamourer later.");
            if (!newDesignEmpty && newDesignNoEquipment && newDesignNoCustomize)
                ImGui.TextDisabled("With both disabled, the design changes nothing (like an empty one).");
        }

        if (ImGui.RadioButton("Empty design (changes nothing until you edit it)", newDesignEmpty))
            newDesignEmpty = true;

        var where = selectedFolder is { } f && folders.Get(f) is { } folder ? $"the folder \"{folder.Name}\"" : "Home";
        ImGui.TextDisabled($"It is saved in Glamourer, and Clothier files it in {where}.");

        var nameOk   = newDesignName.Trim().Length > 0;
        var loggedIn = Plugin.ClientState.IsLoggedIn;
        if (!loggedIn)
            ImGui.TextColored(ImGuiColors.DalamudYellow, "Log in to create a design.");

        bool create;
        using (ImRaii.Disabled(!nameOk || !loggedIn))
            create = ImGui.Button("Create") || (enter && nameOk && loggedIn);

        if (create)
        {
            CreateDesign(newDesignName.Trim(), newDesignEmpty, newDesignNoEquipment, newDesignNoCustomize);
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape))
            ImGui.CloseCurrentPopup();
    }

    /// <summary>
    ///   Create a design in Glamourer from the player's current state and file it in the current folder. An empty
    ///   design has every Apply switch off; otherwise equipment and/or appearance can be disabled the same way.
    /// </summary>
    private void CreateDesign(string name, bool empty, bool noEquipment, bool noCustomize)
    {
        if (empty)
            noEquipment = noCustomize = false;

        string? data;
        if (empty || noEquipment || noCustomize)
        {
            var state = glamourer.GetState(GlamourerService.LocalPlayer);
            if (state is not null)
            {
                if (empty)
                {
                    GlamourerService.ClearApplyFlags(state);
                }
                else
                {
                    if (noEquipment)
                        DisableEquipment(state);
                    if (noCustomize)
                        DisableCustomize(state);
                }
            }

            data = state?.ToString(Newtonsoft.Json.Formatting.None);
        }
        else
        {
            data = glamourer.GetStateBase64(GlamourerService.LocalPlayer);
        }

        if (data is null)
        {
            Notify.Warning("Couldn't read your current appearance from Glamourer, so no design was created.");
            return;
        }

        var (result, id) = glamourer.AddDesign(data, name);
        if (result != GlamourerApiEc.Success || id == Guid.Empty)
        {
            Notify.Warning($"Couldn't create {name}: {Notify.Describe(result, name)}");
            return;
        }

        if (selectedFolder is { } folder)
            folders.AssignDesign(id, folder);
        SelectLater([new GridItem(false, id)]);
        var leftOut = (noEquipment, noCustomize) switch
        {
            (true, true)  => " (equipment and appearance disabled)",
            (true, false) => " (equipment disabled)",
            (false, true) => " (appearance disabled)",
            _             => string.Empty,
        };
        Notify.Success($"Created {name} in Glamourer{leftOut}.");
    }

    /// <summary> Turn off the Apply switches for gear, weapons, glasses, the hat/visor/weapon toggles and advanced dyes. </summary>
    private static void DisableEquipment(Newtonsoft.Json.Linq.JObject state)
    {
        if (state["Equipment"] is { } equipment)
            GlamourerService.ClearApplyFlags(equipment);
        if (state["Bonus"] is { } bonus)
            GlamourerService.ClearApplyFlags(bonus);
        if (state["Materials"] is Newtonsoft.Json.Linq.JObject materials)
            foreach (var entry in materials.Properties().Select(p => p.Value).OfType<Newtonsoft.Json.Linq.JObject>())
                if (entry["Enabled"] is { Type: Newtonsoft.Json.Linq.JTokenType.Boolean })
                    entry["Enabled"] = false;
    }

    /// <summary> Turn off the Apply switches for customization and its advanced parameters (skin, hair colours...). </summary>
    private static void DisableCustomize(Newtonsoft.Json.Linq.JObject state)
    {
        if (state["Customize"] is { } customize)
            GlamourerService.ClearApplyFlags(customize);
        if (state["Parameters"] is { } parameters)
            GlamourerService.ClearApplyFlags(parameters);
    }

    // ---------------------------------------------------------------- import from Glamourer

    private const string ImportPopupId = "###ClothierImportGlamourer";

    /// <summary> What an import would do. </summary>
    private readonly record struct ImportPreview(int NewFolders, int ExistingFolders, int DesignsToPlace, int DesignsInFolders);

    /// <summary> Settings > Import Folders: show the browser with the import dialog. </summary>
    public void OpenImport()
    {
        IsOpen = true;
        BringToFront();
        BeginImport();
    }

    /// <summary>
    ///   On first use, offer the import once: after the Help guide has been closed (a modal would block it), once
    ///   Glamourer's designs have loaded, and only if some of them are in Glamourer folders.
    /// </summary>
    private void OfferImportOnce()
    {
        if (config.ImportOffered || !config.HelpSeen || popupToOpen is not null
         || !glamourer.IsAvailable || !glamourer.HasFolderPaths || glamourer.Designs.Count == 0)
            return;

        config.ImportOffered = true;
        config.Save();
        if (glamourer.Designs.Any(d => d.GlamourerFolders.Length > 0))
        {
            BeginImport();
            importFirstUse = true;
        }
    }

    private void BeginImport()
    {
        importFirstUse   = false;
        importMoveSorted = false;
        importPreview    = PreviewImport();
        popupToOpen      = ImportPopupId;
    }

    /// <summary> The designs to import and their Glamourer folder paths. </summary>
    private IEnumerable<(DesignInfo Design, string[] Path)> ImportCandidates()
        => glamourer.Designs
            .Select(d => (Design: d, Path: d.GlamourerFolders))
            .Where(x => x.Path.Length > 0 && (importMoveSorted || folders.FolderOf(x.Design.Id) is null));

    private ImportPreview PreviewImport()
    {
        var newPaths      = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var existingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var found         = new Dictionary<string, FolderEntry?>(StringComparer.OrdinalIgnoreCase);
        var toPlace       = 0;
        var inFolders     = glamourer.Designs.Count(d => d.GlamourerFolders.Length > 0);

        foreach (var (design, path) in ImportCandidates())
        {
            FolderEntry? target = null;
            for (var i = 1; i <= path.Length; ++i)
            {
                var key = string.Join('/', path[..i]);
                if (!found.TryGetValue(key, out var folder))
                    found[key] = folder = folders.FindPath(path[..i]);
                (folder is null ? newPaths : existingPaths).Add(key);
                target = folder;
            }

            if (target is null || folders.FolderOf(design.Id) != target.Id)
                ++toPlace;
        }

        return new ImportPreview(newPaths.Count, existingPaths.Count, toPlace, inFolders);
    }

    private void DrawImportPopup()
    {
        using var popup = ImRaii.PopupModal("Import Folders from Glamourer" + ImportPopupId, ImGuiWindowFlags.AlwaysAutoResize);
        if (!popup.Success)
            return;

        if (importFirstUse)
        {
            ImGui.TextColored(Theme.Accent, "Welcome to Clothier! You have folders in Glamourer. Copy them into Clothier now?");
            ImGui.Spacing();
        }

        ImGui.Text("Copy the folders you made in Glamourer into Clothier and file the designs into them.");
        ImGui.TextDisabled($"{Plural(importPreview.DesignsInFolders, "design")} are in folders in Glamourer.");
        ImGui.Spacing();

        if (ImGui.Checkbox("Also move designs I've already put in Clothier folders", ref importMoveSorted))
            importPreview = PreviewImport();

        ImGui.Spacing();
        ImGui.BulletText($"{Plural(importPreview.NewFolders, "new folder")} will be created"
          + (importPreview.ExistingFolders > 0 ? $" ({importPreview.ExistingFolders} already exist and will be reused)." : "."));
        ImGui.BulletText($"{Plural(importPreview.DesignsToPlace, "design")} will be placed.");
        ImGui.TextDisabled("Designs at Glamourer's top level stay where they are. Empty Glamourer folders aren't copied,\n"
          + "because Glamourer only reports folders through the designs inside them. Nothing changes in Glamourer.");
        if (importFirstUse)
            ImGui.TextDisabled("You can do this any time from Settings > Import Folders.");
        ImGui.Spacing();

        using (ImRaii.Disabled(importPreview.NewFolders == 0 && importPreview.DesignsToPlace == 0))
        {
            if (ImGui.Button("Import"))
            {
                RunImport();
                ImGui.CloseCurrentPopup();
            }
        }

        ImGui.SameLine();
        if (ImGui.Button(importFirstUse ? "Not now" : "Cancel") || ImGui.IsKeyPressed(ImGuiKey.Escape))
            ImGui.CloseCurrentPopup();
    }

    private void RunImport()
    {
        var created = 0;
        var placed  = 0;
        foreach (var (design, path) in ImportCandidates().ToList())
        {
            var folder = folders.EnsurePath(path, ref created);
            if (folders.AssignDesignUnsaved(design.Id, folder.Id))
                ++placed;
        }

        folders.Save();
        Notify.Success($"Imported Glamourer's folders: {Plural(created, "folder")} created, {Plural(placed, "design")} placed.");
    }
}
