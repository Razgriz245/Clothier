# Penumbra API usage

Clothier talks to Penumbra only through the `Penumbra.Api` submodule (https://github.com/Ottermandias/Penumbra.Api),
the same way it uses `Glamourer.Api`. Penumbra is optional: without it the preview pane just says it is not
available. All calls live in `Clothier/Penumbra/PenumbraService.cs` and are wrapped in try/catch.

Tested against Penumbra 1.7.2.1 (API breaking version 5).

| IPC | Label | Used for |
|---|---|---|
| `ApiVersion` | `Penumbra.ApiVersion.V5` | Availability check; breaking version must be 5 |
| `GetCollectionForObject` | `Penumbra.GetCollectionForObject.V5` | The player's (object 0) effective collection |
| `GetCollection` | `Penumbra.GetCollection` | Fallback when logged out: the `Current` collection |
| `GetChangedItemAdapterDictionary` | `Penumbra.GetChangedItemAdapterDictionary` | Mod directory → changed items (by name) |
| `GetCurrentModSettings` | `Penumbra.GetCurrentModSettings.V5` | Whether a matching mod is enabled in that collection, and its priority there |
| `GetModList` | `Penumbra.GetModList` | Mod display names |
| `OpenMainWindow` | `Penumbra.OpenMainWindow.V5` | Open the Mods tab with a mod selected |
| `Initialized`, `Disposed`, `ModSettingChanged`, `ModAdded`, `ModDeleted` | events | Mark the cached lookup stale |

## How a design's mods are found

1. `Glamourer.GetDesignJObject` → `Equipment.<slot>` with `Apply: true` (both weapons and the 10 gear slots),
   plus `Bonus.Glasses`.
2. Item ids are resolved to names with the Lumina `Item` sheet. Ids at or above `0xFFFFFC00` are Glamourer's
   "Nothing" items; ids not in the sheet (custom models) are skipped. Glasses ids carry kind `2` in the top 16
   bits; the low 32 bits are the `Glasses` row.
3. A mod matches when its changed-items dictionary has one of those names as a key. Penumbra lists every item
   that shares a changed model, so this is best effort: it can include mods that change a different variant.
4. Matching mods are kept only if `GetCurrentModSettings` reports them enabled in the player's collection.

The adapter dictionary is fetched again for every lookup, never kept: Penumbra disposes it when it reloads.

When more than one listed mod changes the same item, the preview shows each one's priority in the player's
collection (from `GetCurrentModSettings`); the higher priority likely wins. This is per item, not per file: two mods
on the same item may replace different files and both apply.
