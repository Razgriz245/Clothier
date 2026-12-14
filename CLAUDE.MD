# Clothier — Dalamud plugin for FFXIV (extension of Glamourer)

## What it does
Reads all saved Glamourer designs and shows them in a Windows-Explorer-style window where the user organizes
them into Clothier's own folders. Folders appear as tiles in the grid next to the design thumbnails (double-click
to open, Up/breadcrumb to go back; right-click to rename or delete with confirmation). Right-clicking empty space
creates a folder or a new design (saved in Glamourer via AddDesign, filed in the current folder). "Import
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
(Configuration.HelpSeen), and again from the toolbar's "Help" button or "/clothier help". Keep its text in step
with new features.

## Right-click actions on a design
1. Apply to Yourself (same as Glamourer's button)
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
   256px PNG in the plugin config directory, then restores the camera, lighting, the player and the UI. It refuses (with a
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
6. Cut / Copy (also toolbar icon buttons and Ctrl+X/C/V; Paste on empty space, folder tiles and the toolbar):
   the grid selection on an in-memory clipboard. Cut + Paste only moves designs and folders between Clothier
   folders (folders: CanMoveFolder, invalid ones skipped with a toast; tiles are
   faded while cut). Folders are never copied (user decision); Copy takes only the selected designs.
   Copy + Paste creates one new design per copied design IN GLAMOURER (GetDesignJObject → AddDesign, like
   New design), files it in the target folder and copies its thumbnail; if the name is taken in that folder
   it becomes "Name - Copy", "Name - Copy (2)" ... like Explorer.
7. Multi-select in the grid: Ctrl-click toggles, Shift-click selects a range from the anchor (Ctrl+Shift adds),
   Ctrl+A selects all, a click on empty space clears; the selection is pruned to what the grid shows. Dragging a
   selected tile drags the whole selection (DragState holds lists; DesignPayload when only designs, so the
   Automation drop zone accepts designs only). Right-click on an unselected tile makes it the selection; the
   per-design actions (Apply, Edit, Thumbnail, Delete) still act on the right-clicked design.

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