using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace Clothier.Windows;

/// <summary> A short paged guide to Clothier's features. Shown once on first use; the Help button brings it back. </summary>
public sealed class HelpWindow : Window
{
    private readonly record struct Page(string Title, string[] Points);

    private static readonly Page[] Pages =
    [
        new("Welcome",
        [
            "Clothier shows all your Glamourer designs as picture tiles, so you can find outfits at a glance.",
            "You sort them into Clothier's own folders. Glamourer's own folders and designs are never rearranged.",
            "The window has a toolbar at the top, your folders on the left, the designs in the middle, and a large preview on the right.",
            "The toolbar buttons are icons: hover over one to see what it does.",
        ]),
        new("Folders",
        [
            "Double-click a folder to open it. Use Up or click a folder in the path at the top to go back. The tree shows how many designs each folder holds.",
            "Select several designs and folders with Ctrl-click (add or remove one) and Shift-click (a range). Click empty space to clear the selection.",
            "Drag designs and folders onto a folder to move them. Dragging a selected item moves the whole selection. The Undo icon undoes the last move.",
            "The search box searches this folder; click the globe next to it to search every folder. Results show where they are, and Show in folder jumps there.",
            "Sort the designs (by name, colour, thumbnail or date created) and filter them (no thumbnail yet, used in automation) on the second toolbar row. The line under the grid counts what's shown.",
            "Right-click empty space for New folder or New design (saved in Glamourer; you can disable all its equipment or all its appearance, so it changes only your looks or only your gear). Right-click a folder to open, cut, rename or delete it; its designs move up a level.",
            "Import Folders (in Settings) copies the folder layout you made in Glamourer into Clothier. Clothier also offers it the first time you use it.",
        ]),
        new("Designs",
        [
            "Right-click a design for Apply to Yourself, Apply to current Automation and Edit in Glamourer. Double-clicking a design also opens it in Glamourer.",
            "After Apply to Yourself, \"Wearing\" appears on the toolbar with a Revert button, so trying designs on is easy to undo.",
            "Cut, Copy and Paste with the toolbar icons or the right-click menu. They work on everything selected; folders can only be cut, not copied.",
            "With several items selected, the right-click menu can make thumbnails for them, take them out of their folders, or delete them all with one confirmation.",
            "Favorites: right-click a design and pick Add to Favorites, click the star next to its name in the preview, or drag designs onto Favorites in the tree. Favorites (under Home) shows them all; they stay in their own folders. A gold star marks them on their tiles.",
            "A small robot icon on a tile means the design is used in automation; hover the tile to see which sets.",
            "Ctrl + mouse wheel over the grid makes the tiles bigger or smaller.",
            "Before applying a design, Clothier clears any advanced dyes left over from the previous one (Glamourer can keep them). You can turn this off in Settings.",
            "Delete design removes the design from Glamourer itself. Clothier always asks first.",
        ]),
        new("Thumbnails",
        [
            "Make Thumbnail takes a picture of your character wearing the design: Regular, or Without equipment to show just the look.",
            "Clothier turns the camera, hides the HUD and sets the time of day, weather and lighting for the shot. Afterwards your look, camera and game are put back.",
            "Frame Thumbnail lets you place the shot yourself.",
            "Folder Thumbnails (the pictures icon) makes a thumbnail for every design in the current folder, one after another; the tile being shot is marked. You can stop at any time.",
            "Thumbnails can't be taken in combat, on a mount, in cutscenes or while zoning.",
            "If a thumbnail still shows the old outfit, raise \"Extra wait before the shot\" in Settings.",
        ]),
        new("Automation",
        [
            "Clothier has its own automation sets. They apply designs to your character after logging in, changing jobs or changing zones.",
            "Open them with the robot icon, or use Apply to current Automation on a design.",
            "The circular-arrows button at the far right of the toolbar reverts your character to their automation state.",
        ]),
        new("Preview & Settings",
        [
            "The preview on the right shows the selected design large, with its main actions. The columns icon shows or hides it; drag its edge to resize it.",
            "Below the actions, Penumbra mods lists the mods enabled in your Penumbra collection that change the design's gear. When several change the same item, their Penumbra priorities are shown: the higher one wins. Click a mod to open it in Penumbra.",
            "Settings (the cog icon) has the tile size, the thumbnail options (framing, time of day, weather and lighting) and Import Folders.",
            "Click the question-mark icon (or type /clothier help) to see this guide again.",
        ]),
    ];

    private readonly Configuration config;
    private int  page;
    private int? selectTab;   // a tab to switch to on the next frame (opening, Back, Next)

    public HelpWindow(Configuration config)
        : base("Clothier Help###ClothierHelp", ImGuiWindowFlags.NoCollapse)
    {
        this.config = config;
        Size          = new Vector2(600, 400);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(420, 300),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    public override void OnOpen()
    {
        page      = 0;
        selectTab = 0;
    }

    public override void OnClose()
    {
        if (config.HelpSeen)
            return;

        config.HelpSeen = true;
        config.Save();
    }

    public override void Draw()
    {
        var footer = ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().ItemSpacing.Y;
        using (var body = ImRaii.Child("##helpBody", new Vector2(0, -footer), false))
        {
            if (body.Success)
                DrawTabs();
        }

        ImGui.Separator();
        DrawNavigation();
    }

    /// <summary> One tab per topic, named after it. </summary>
    private void DrawTabs()
    {
        using var bar = ImRaii.TabBar("##helpTabs", ImGuiTabBarFlags.FittingPolicyScroll);
        if (!bar.Success)
            return;

        for (var i = 0; i < Pages.Length; ++i)
        {
            var flags = selectTab == i ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
            using var tab = ImRaii.TabItem($"{Pages[i].Title}###helpTab{i}", flags);
            if (!tab.Success)
                continue;

            page = i;
            ImGui.Spacing();
            DrawPoints(Pages[i]);
        }

        selectTab = null;
    }

    private static void DrawPoints(Page current)
    {
        foreach (var point in current.Points)
        {
            ImGui.Bullet();
            ImGui.SameLine();
            ImGui.TextWrapped(point);
            ImGui.Spacing();
        }
    }

    private void DrawNavigation()
    {
        using (ImRaii.Disabled(page == 0))
        {
            if (ImGui.Button("Back"))
                selectTab = page - 1;
        }

        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled($"{page + 1} of {Pages.Length}");

        var last  = page == Pages.Length - 1;
        var label = last ? "Done" : "Next";
        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(),
            ImGui.GetWindowContentRegionMax().X - ImGui.CalcTextSize(label).X - ImGui.GetStyle().FramePadding.X * 2));
        if (ImGui.Button(label))
        {
            if (last)
                IsOpen = false;
            else
                selectTab = page + 1;
        }
    }
}
