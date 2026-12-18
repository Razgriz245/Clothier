# Clothier — Dalamud plugin for FFXIV (extension of Glamourer)

## What it does
Reads all saved Glamourer designs and shows them in a Windows-Explorer-style window where the user organizes
them into Clothier's own folders. Folders appear as tiles in the grid next to the design thumbnails (double-click
to open, Up/breadcrumb to go back; right-click to rename or delete with confirmation). Right-clicking empty space
creates a folder or a new design (saved in Glamourer via AddDesign, filed in the current folder; options to disable all equipment (Equipment, Bonus, Materials) or all appearance (Customize, Parameters) by turning off Apply switches in the GetState JSON). "Import
Folders" (a button in Settings; ConfigWindow calls MainWindow.OpenImport, the dialog lives in the main window;
offered once on first use, after the Help guide is closed and only if Glamourer has folders: ImportOffered)
copies Glamourer's own folder tree (from the designs' FullPath in GetDesignListExtended) into
Clothier's folders, merging with existing ones; Glamourer's folders are never changed. A resizable,
collapsible preview pane on the right shows the selected design's thumbnail large, with Make/Retake Thumbnail,
Frame, Apply to Yourself, Edit in Glamourer and Apply to current Automation. Below them, "Penumbra mods": the
mods enabled in the player's effective Penumbra collection whose changed items include one of the design's applied
gear items (matched by item name; PenumbraService, cached per design, stale on Penumbra events); clicking one
opens it in Penumbra (OpenMainWindow, Mods tab). When several listed mods change the same item, their
Penumbra priorities are shown (higher wins; lower ones are yellow, "likely overridden"). Penumbra is optional.

Far right of the toolbar: a SyncAlt icon button, "Revert the player character to their automation state."
(like Glamourer's): Glamourer RevertToAutomation IPC on the player, then Clothier's own automation set is
reapplied (AutomationService.RequestApply).

Help: a guide with one tab per topic (HelpWindow, 6 tabs) opens by itself the first time the main window opens
(Configuration.HelpSeen), and again from the toolbar's question-mark icon or "/clothier help". Keep its text in step
with new features.

## Right-click actions on a design
1. Apply to Yourself (same as Glamourer's button). Before Clothier applies a design (Apply to Yourself, its
   automation once per run so entries keep layering, thumbnail apply and restore) it clears leftover advanced dyes,
   a Glamourer quirk: GlamourerService.PrepareApply -> ClearAdvancedDyes applies a reset-only GetState JSON (every
   Apply off, empty Materials, ResetAdvancedDyes true) via ApplyState, then ApplyDesign as usual. Designs are never
   edited. Setting ClearDyesBeforeApply (default on). Relies on Glamourer honouring ResetAdvancedDyes in ApplyState.
2. Apply to current Automation (if the set uses >1 design, ask which one to replace).
   This uses Clothier's OWN automation sets (Clothier/Automation), not Glamourer's: Glamourer has no IPC for
   automation sets, and its automation.json can't be edited safely. Clothier applies the character's enabled
   set via ApplyDesign after login, job and zone changes and after Glamourer's own automation runs.
3. Edit in Glamourer (also tile double-click): opens Glamourer's window on the Designs tab with the design
   selected (OpenDesign IPC; falls back to OpenMainWindow on the Designs tab). Clothier has no design editor
   of its own: Glamourer 1.7.1.3 doesn't serve UpdateDesign, so there's no IPC way to change an existing design
4. Thumbnail: "Make Thumbnail" is one click. It snapshots the player, applies the design, waits for it to
   load, then glides the game camera (eased moves, no feedback wobble) to the character's front, slightly
   above eye level, and zooms to a waist-up portrait (measured from the skeleton's head and waist bones). It
   hides the HUD and nameplates, measures the character's on-screen brightness (median luma of the body, read
   back from the game frame) and adjusts the game's Character Lighting setting to reach a target brightness
   (optional; left alone when already right, e.g. daylight; restored afterwards, even after a crash), then
   captures the game frame (before ImGui is drawn; one automatic retry), saves a
   512px JPEG (quality 0.9; PNG if no JPEG encoder) for the preview plus a 256px "-s" copy for grid tiles and folder
   pictures (ThumbnailStore.GridTexture; no mipmaps, so a 512 would shimmer on small tiles) in the plugin config
   directory; older thumbnails are a single 256px PNG and still work. Then it restores the camera, lighting, the player and the UI. It refuses (with a
   message) when mounted, in combat, in a cutscene, in GPose or zoning. Portrait fill and space above the head
   are settings. Loading counts as done only after >= 1 s (+ "Extra wait before the shot" setting) and once the
   player has stayed drawn with no pending model loads (CharacterBase.HasModelInSlotLoaded /
   HasModelFilesInSlotLoaded == 0; ignored with a Warning if they stay set 8 s while drawn) for 0.75 s and
   20 frames (timeout 30 s); right before the shot the body
   brightness must stop changing (readings 0.25 s apart, max 4 s). During every capture the time of day and weather are overridden on this client only
   (ThumbnailScene: Framework ClientTime Eorzea time override + EnvManager.ActiveWeather; settings, default
   noon + Clear Skies; held each frame, restored right after the shot). Make Thumbnail has two options: Regular, and Without equipment (after applying the design,
   every armour/accessory slot and the glasses are set to Nothing via SetItem/SetBonusItem with Once; weapons
   stay; the snapshot restore undoes it). "Folder Thumbnails" (toolbar) runs Make Thumbnail for every design
   filed directly in the current folder, one after another (ThumbnailBatch; confirmation popup with a time
   warning, optional "only without a thumbnail" and outfit; progress + Stop in the toolbar's second row; one
   summary toast; stops on combat/mount/logout). "Frame Thumbnail" is the secondary, manual option: an overlay with guide lines and a 1:1
   capture box, with the design previewed on the player while framing; it never moves the camera
5. Delete design: deletes the design IN GLAMOURER through the DeleteDesign IPC (explicitly agreed by the user),
   only after a confirmation popup; refused while a thumbnail capture runs.
   Afterwards Clothier drops its folder mapping, thumbnail and automation entries for it.
6. Cut / Copy (also toolbar icon buttons; Paste on empty space, folder tiles and the toolbar):
   the grid selection on an in-memory clipboard. Cut + Paste only moves designs and folders between Clothier
   folders (folders: CanMoveFolder, invalid ones skipped with a toast; tiles are
   faded while cut). Folders are never copied (user decision); Copy takes only the selected designs.
   Copy + Paste creates one new design per copied design IN GLAMOURER (GetDesignJObject → AddDesign, like
   New design), files it in the target folder and copies its thumbnail; if the name is taken in that folder
   it becomes "Name - Copy", "Name - Copy (2)" ... like Explorer.
7. Multi-select in the grid: Ctrl-click toggles, Shift-click selects a range from the anchor (Ctrl+Shift adds),
   a click on empty space clears; the selection is pruned to what the grid shows. Dragging a
   selected tile drags the whole selection (DragState holds lists; DesignPayload when only designs, so the
   Automation drop zone accepts designs only). Right-click on an unselected tile makes it the selection; the
   per-design actions (Apply, Edit, Thumbnail, Delete) still act on the right-clicked design.

## Browser UI (main window)
- Toolbar row 1: icon buttons with tooltips (Refresh, New Folder, Automation, Folder Thumbnails, Settings, Help,
  Preview), Cut/Copy/Paste, Undo, the search box with a scope toggle (globe: this folder / every folder,
  Configuration.SearchEverywhere; "everywhere" results show their folder path and have "Show in folder"),
  Revert at the far right. Row 2: sort combo (GridSort; "date created" reads each design's CreationDate via GetDesignJObject, about 40 per frame, only for the shown designs, cached in memory for the session; accepts DateTimeOffset, DateTime, string or Unix-ms values; a failed read is logged once and never triggers a list refresh; the status line says when no dates came back) and filters (FilterNoThumbnail, FilterAutomation),
  the "Wearing: X [Revert] [x]" chip after Apply to Yourself, and the batch progress.
- Tree nodes show the number of designs directly inside; a status line under the grid counts what is shown.
- NO keyboard shortcuts: they clash with game keybinds and movement (user decision). The only input besides the
  mouse is Ctrl + mouse wheel over the grid, which changes Tile size (saved after 1 s; the grid doesn't scroll
  while Ctrl is held). Undo (toolbar icon) reverts the last move (drag, cut-paste, remove from folder); one level,
  in memory; copies, deletes and imports are not undoable.
- Multi-selection right-click: Make Thumbnails for selected (ThumbnailBatch with an explicit list), Remove from
  folders, Delete N items.
- Favorites (config.Favorites, design IDs) are a VIEW, not a folder (user decision): the tree row "Favorites"
  (star icon, count) sits under Home; the grid then shows every favorite design with its folder path, no folder
  tiles, and New folder / Paste / create are off. Add/remove via right-click (also for a multi-selection), the
  preview pane's star, or dropping designs on the Favorites row/crumb (adds, never moves). A gold star chip marks
  favorites at the top left of their tiles. Deleting a design removes it from Favorites.
- Tile badge (top right): robot = used in automation (tooltip names the sets). No Penumbra badge and no hover
  picture (the preview pane shows both). During a batch the tile being shot pulses with a camera icon and
  finished ones get a check (ThumbnailBatch.CurrentId / Finished).
- Look: colours come from the user's Dalamud theme via Windows/Theme.cs. One accent (the theme's CheckMark
  colour) for anything "active": selection, toggles, progress, the winning priority, the Wearing text. Don't
  hard-code colours, except warning yellow, delete red, the gold favorite star and the Explorer-yellow folders. Design tiles are square
  cards (light shadow, the picture or a plain fill, no placeholder icon; the Glamourer colour as a left stripe, a
  dark name strip at the bottom, an accent outline when selected). Folder tiles are NOT cards: just the yellow
  folder (with up to 4 thumbnails, no icon when empty) and its name under it, a soft fill when hovered/selected
  (user decision). Tree rows have icons and dimmed counts. The preview
  groups its buttons under Theme.SectionTitle headings (the bindings have no ImGui.SeparatorText).

## Tech
- C#, Dalamud.NET.Sdk, ImGui via Dalamud's Windowing API
- Glamourer integration ONLY through Glamourer.Api IPC (see docs/glamourer-api.md)
- Penumbra (optional) ONLY through Penumbra.Api IPC (submodule; see docs/penumbra-api.md), read-only except
  opening its window; check ApiVersion (breaking 5) first
- Game data (jobs, worlds) via IDataManager/Lumina sheets
- Clothier's own data (folders, design-to-folder mapping, thumbnail paths) in the plugin
  config directory; never write to Glamourer's files unless explicitly agreed

## Rules
- Always check that Glamourer is present (ApiVersion) before calling IPC; degrade gracefully
- Wrap IPC and game calls in try/catch — exceptions can crash the game
- Previews must be revertible (restore the player's original state on cancel/close)
- Build with `dotnet build` after every change and fix all warnings