# Glamourer IPC API reference

Reference for the IPC surface exposed by Glamourer, as defined in the `Glamourer.Api` submodule
(`Glamourer.Api/IpcSubscribers/`, API v2.8.3, commit `7882fb1`, 2026-11-29).

Every subscriber class is constructed with the plugin's `IDalamudPluginInterface` and called via `Invoke(...)`:

```csharp
using Glamourer.Api.IpcSubscribers;

var version = new ApiVersion(Plugin.PluginInterface).Invoke();          // (Major, Minor)
var designs = new GetDesignList(Plugin.PluginInterface).Invoke();       // Dictionary<Guid, string>
var ec      = new ApplyDesign(Plugin.PluginInterface).Invoke(id, 0);    // object index 0 = local player
```

Calls throw `IpcNotReadyError` if Glamourer isn't loaded. Subscribe to `Initialized` / `Disposed` to track availability.

## Automation sets: not available over IPC

**No IPC function can list, read, create, modify, enable, disable or delete Automation sets.** There
are no automation-set types in the API either. Neither `Glamourer.Api` nor Glamourer's own provider
registration (`Glamourer/Api/IpcProviders.cs` on the `testing` branch) has anything for them.

Everything automation-related that *does* exist:

| What | Kind | What it does |
|---|---|---|
| `RevertToAutomation(objectIndex, key, flags)` | Function | Resets an actor's state to whatever its automation set would produce. |
| `RevertToAutomationName(playerName, key, flags)` | Function | Same, by player name. |
| `OpenMainWindow(open, MainTabType.Automation)` | Function | Opens Glamourer's UI on the Automation tab. It doesn't select a set. |
| `StateFinalized` with `RevertAutomation` (6) / `ReapplyAutomation` (8) | Event | Tells you that automation was applied to an actor. It doesn't say which set or design. |
| `ApplyFlag.Once` | Flag | Applies a change "without forcing the state into automation", so the next automation trigger (zone change, job change and so on) overrides it again. |

Inside Glamourer, `AutoDesignManager` keeps the sets and saves them to `automation.json` in Glamourer's
config directory (`pluginConfigs/Glamourer/automation.json`). Clothier could **read** that file directly,
but that is an internal, unversioned format. **Writing** to it would not work: Glamourer keeps the sets in
memory and would overwrite the file the next time it saves, without reloading Clothier's changes. To manage
outfits per character or job, Clothier would need its own rules that call `ApplyDesign`/`ApplyState` itself,
or Glamourer would need to add automation IPC upstream.

## Conventions

- **Return codes** (`GlamourerApiEc`): `Success`=0, `NothingDone`=1, `ActorNotFound`=2, `ActorNotHuman`=3,
  `DesignNotFound`=4, `ItemInvalid`=5, `InvalidKey`=6, `InvalidState`=7, `CouldNotParse`=8,
  `DesignWriteProtected`=9, `UnknownError`=`int.MaxValue`.
- **`objectIndex`**: game object table index (0 = local player).
- **`*Name` variants**: match **players only** (no NPCs) by name. They also work on players who aren't
  currently loaded, as long as Glamourer has a saved state for them. Setters act on every matching player;
  getters return the first match. Prefer the index-based versions.
- **`key`**: lock key. `0` means no lock. If a state is locked, you must pass its key to change it. With
  `ApplyFlag.Lock` set, the state is locked with your key after the call.
- **`ApplyFlag`** (`[Flags] ulong`): `Once`=0x1, `Equipment`=0x2, `Customization`=0x4, `Lock`=0x8.
  - Defaults: `DesignDefault` = Once|Equipment|Customization, `StateDefault` = Equipment|Customization|Lock,
    `RevertDefault` = Equipment|Customization.
- **IPC label** is the string Dalamud registers. Use it if you call `GetIpcSubscriber` by hand.

## Plugin / base (`PluginState.cs`)

| Class | IPC label | Parameters | Returns |
|---|---|---|---|
| `ApiVersion` | `Glamourer.ApiVersion.V2` | — | `(int Major, int Minor)` |
| `AutoReloadGearEnabled` | `Glamourer.AutoReloadGearEnabled` | — | `bool`: Glamourer's "auto redraw equipment on mod changes" setting |
| `OpenMainWindow` | `Glamourer.OpenMainWindow` | `bool? open` (null = toggle), `MainTabType tab = None` | — |
| `OpenDesign` | `Glamourer.OpenDesign` | `Guid designId` | — (opens the main window on the Designs tab with that design selected; Clothier's "Edit in Glamourer") |
| `OpenActorIndex` | `Glamourer.OpenActorIndex` | `int objectIndex` | — |
| `OpenActorName` | `Glamourer.OpenActorName` | `string name`, `ushort world = ushort.MaxValue` (any world) | — |
| `OpenQuickDesignBar` | `Glamourer.OpenQuickDesignBar` | `bool? open`, `Guid designId = default` | — |
| `OpenEquipmentBarIndex` | `Glamourer.OpenEquipmentBarIndex` | `bool? open`, `int objectIndex = -1` | — |
| `OpenEquipmentBarName` | `Glamourer.OpenEquipmentBarName` | `bool? open`, `string name`, `ushort world = ushort.MaxValue` | — |
| `Initialized` (event) | `Glamourer.Initialized` | `Action` | Fires when Glamourer's API is ready |
| `Disposed` (event) | `Glamourer.Disposed` | `Action` | Fires when Glamourer's API goes away |

`MainTabType`: `None`=-1, `Settings`=0, `Debug`=1, `Actors`=2, `Designs`=3, `Automation`=4, `Unlocks`=5,
`Messages`=6, `Npcs`=7.

## Designs (`Designs.cs`)

| Class | IPC label | Parameters | Returns |
|---|---|---|---|
| `GetDesignList` | `Glamourer.GetDesignList.V2` | — | `Dictionary<Guid, string>` (GUID → display name) |
| `GetDesignListExtended` | `Glamourer.GetDesignListExtended` | — | `Dictionary<Guid, (string DisplayName, string FullPath, uint DisplayColor, bool ShownInQdb)>` |
| `GetExtendedDesignData` | `Glamourer.GetExtendedDesignData` | `Guid designId` | `(DisplayName, FullPath, DisplayColor, ShownInQdb)`, or empty values if the design isn't found |
| `ApplyDesign` | `Glamourer.ApplyDesign` | `Guid designId`, `int objectIndex`, `uint key = 0`, `ApplyFlag flags = DesignDefault` | `GlamourerApiEc` (DesignNotFound, ActorNotFound, InvalidKey, Success) |
| `ApplyDesignName` | `Glamourer.ApplyDesignName` | `Guid designId`, `string playerName`, `uint key = 0`, `ApplyFlag flags = DesignDefault` | `GlamourerApiEc` |
| `AddDesign` | `Glamourer.AddDesign` | `string designData` (Base64 or JSON), `string designName`, `out Guid createdGuid` | `GlamourerApiEc` (CouldNotParse, Success) |
| `UpdateDesign` | `Glamourer.UpdateDesign` | `Guid designId`, `string designData` (Base64 or JSON), `DesignUpdateFlag flags = None` | `GlamourerApiEc` (DesignNotFound, DesignWriteProtected, NothingDone, CouldNotParse, UnknownError, Success). **Not served by Glamourer 1.7.1.3** (calling it throws), so Clothier doesn't use it and sends edits to Glamourer via `OpenDesign`. |
| `DeleteDesign` | `Glamourer.DeleteDesign` | `Guid designId` | `GlamourerApiEc` (Success, NothingDone) |
| `GetDesignBase64` | `Glamourer.GetDesignBase64` | `Guid designId` | `string?` |
| `GetDesignJObject` | `Glamourer.GetDesignJObject` | `Guid designId` | `JObject?` (Newtonsoft) |

Clothier uses `FullPath` (Glamourer's folder path plus the design name, separated by `/`, e.g.
`Raids/Savage/My Design`) to import Glamourer's folder tree. This is the only IPC view of Glamourer's folders:
empty folders aren't visible. Clothier's "New design" uses `AddDesign` with the player's current state
(`GetStateBase64`), or with the `GetState` JSON with every `Apply*` switch turned off for an empty design. Glamourer
puts the new design at its own top level. Clothier's "Delete design" uses `DeleteDesign`, only after the user
confirms; this permanently deletes the design in Glamourer.

`DesignUpdateFlag` sets which sections to **skip** (`None` = update everything in the input): `SkipEquipment`,
`SkipStains`, `SkipCrests`, `SkipBonusItems`, `SkipMeta`, `SkipCustomize`, `SkipParameters`, `SkipMaterials`,
`SkipApplicationRules`, `SkipMods`*, `SkipLinks`*, `SkipMetadata`*, `SkipSettings`*, `All`.
(* only apply when the input is a full design.)

## Items (`Items.cs`)

| Class | IPC label | Parameters | Returns |
|---|---|---|---|
| `SetItem` | `Glamourer.SetItem.V3` | `int objectIndex`, `ApiEquipSlot slot`, `ulong itemId`, `IReadOnlyList<byte> stain`, `uint key = 0`, `ApplyFlag flags = Once` | `GlamourerApiEc` (ItemInvalid, ActorNotFound, ActorNotHuman, InvalidKey, Success) |
| `SetItemName` | `Glamourer.SetItemName.V2` | `string playerName`, `ApiEquipSlot slot`, `ulong itemId`, `IReadOnlyList<byte> stain`, `uint key = 0`, `ApplyFlag flags = Once` | `GlamourerApiEc` |
| `SetBonusItem` | `Glamourer.SetBonusItem` | `int objectIndex`, `ApiBonusSlot slot`, `ulong bonusItemId` (0 = remove), `uint key = 0`, `ApplyFlag flags = Once` | `GlamourerApiEc` |
| `SetBonusItemName` | `Glamourer.SetBonusItemName.V2` | `string playerName`, `ApiBonusSlot slot`, `ulong bonusItemId`, `uint key = 0`, `ApplyFlag flags = Once` | `GlamourerApiEc` |
| `SetMetaState` | `Glamourer.SetMetaState` | `int objectIndex`, `MetaFlag types`, `bool newValue`, `uint key = 0`, `ApplyFlag flags = Once` | `GlamourerApiEc` |
| `SetMetaStateName` | `Glamourer.SetMetaStateName` | `string playerName`, `MetaFlag types`, `bool newValue`, `uint key = 0`, `ApplyFlag flags = Once` | `GlamourerApiEc` |

- `itemId` can be a normal game item ID or one of Glamourer's custom IDs (for models with no item).
  Bonus items can't use custom IDs.
- `ApiEquipSlot`: `MainHand`=1, `OffHand`=2, `Head`=3, `Body`=4, `Hands`=5, `Legs`=7, `Feet`=8, `Ears`=9,
  `Neck`=10, `Wrists`=11, `RFinger`=12, `LFinger`=14.
- `ApiBonusSlot`: `Glasses`=1.
- `MetaFlag` (combinable): `Wetness`=0x1, `HatState`=0x2, `VisorState`=0x4, `WeaponState`=0x8, `EarState`=0x10.

## State (`State.cs`)

| Class | IPC label | Parameters | Returns |
|---|---|---|---|
| `GetState` | `Glamourer.GetState` | `int objectIndex`, `uint key = 0` | `(GlamourerApiEc, JObject?)` |
| `GetStateName` | `Glamourer.GetStateName` | `string playerName`, `uint key = 0` | `(GlamourerApiEc, JObject?)` |
| `GetStateBase64` | `Glamourer.GetStateBase64` | `int objectIndex`, `uint key = 0` | `(GlamourerApiEc, string?)` |
| `GetStateBase64Name` | `Glamourer.GetStateBase64Name` | `string playerName`, `uint key = 0` | `(GlamourerApiEc, string?)` |
| `ApplyState` | `Glamourer.ApplyState` | `JObject state` **or** `string base64State`, `int objectIndex`, `uint key = 0`, `ApplyFlag flags = StateDefault` | `GlamourerApiEc` (ActorNotFound, InvalidKey, ActorNotHuman, Success) |
| `ApplyStateName` | `Glamourer.ApplyStateName` | `JObject`/`string` state, `string playerName`, `uint key = 0`, `ApplyFlag flags = StateDefault` | `GlamourerApiEc` |
| `ReapplyState` | `Glamourer.ReapplyState` | `int objectIndex`, `uint key = 0`, `ApplyFlag flags = StateDefault` (respects Once, Lock) | `GlamourerApiEc` |
| `ReapplyStateName` | `Glamourer.ReapplyStateName` | `string playerName`, `uint key = 0`, `ApplyFlag flags = StateDefault` | `GlamourerApiEc` |
| `RevertState` | `Glamourer.RevertState` | `int objectIndex`, `uint key = 0`, `ApplyFlag flags = RevertDefault` (respects Equipment, Customization) | `GlamourerApiEc` (ActorNotFound, InvalidKey, Success, NothingDone) |
| `RevertStateName` | `Glamourer.RevertStateName` | `string playerName`, `uint key = 0`, `ApplyFlag flags = RevertDefault` | `GlamourerApiEc` |
| `UnlockState` | `Glamourer.UnlockState` | `int objectIndex`, `uint key = 0` | `GlamourerApiEc` |
| `CanUnlock` | `Glamourer.CanUnlock` | `int objectIndex`, `uint key`, `out bool isLocked`, `out bool canUnlock` | `GlamourerApiEc` (ActorNotFound, InvalidState, Success) |
| `UnlockStateName` | `Glamourer.UnlockStateName` | `string playerName`, `uint key = 0` | `GlamourerApiEc` |
| `DeletePlayerState` | `Glamourer.DeletePlayerState` | `string playerName`, `ushort worldId = ushort.MaxValue` (all worlds), `uint key = 0` | `GlamourerApiEc` (InvalidKey, Success, NothingDone) |
| `UnlockAll` | `Glamourer.UnlockAll` | `uint key` | `int` (number of states unlocked) |
| `RevertToAutomation` | `Glamourer.RevertToAutomation.V2` | `int objectIndex`, `uint key = 0`, `ApplyFlag flags = RevertDefault` (respects Once, Lock) | `GlamourerApiEc` |
| `RevertToAutomationName` | `Glamourer.RevertToAutomationName` | `string playerName`, `uint key = 0`, `ApplyFlag flags = RevertDefault` | `GlamourerApiEc` |

### Events (`State.cs`)

Each event is a static class. Call `X.Subscriber(pi, handler)` and dispose the returned `EventSubscriber`
when the plugin unloads.

| Class | IPC label | Handler signature | Fires when |
|---|---|---|---|
| `StateChanged` | `Penumbra.StateChanged.V2` | `Action<nint>` (game object address) | An actor's tracked state changes |
| `StateChangedWithType` | `Penumbra.StateChangedWithType` | `Action<nint, StateChangeType>` | Same, and also gives the kind of change |
| `StateFinalized` | `Penumbra.StateFinalized` | `Action<nint, StateFinalizationType>` | A grouped change finishes (for example after a whole design is applied) |
| `GPoseChanged` | `Penumbra.GPoseChanged` | `Action<bool>` (true = entered GPose) | Entering or leaving GPose |
| `AutoReloadGearChanged` | `Glamourer.AutoReloadGearChanged` | `Action<bool>` | The auto-reload-gear setting is toggled |

The four state events really are registered under a `Penumbra.` prefix: the `Label` constant, which is what
Dalamud uses, says `Penumbra.`, even though the unused `LabelU8` says `Glamourer.`. This doesn't matter if
you use the subscriber classes, but it does if you call `GetIpcSubscriber` by hand. Similarly,
`RevertToAutomation.LabelU8` lacks the `.V2` suffix that `Label` has.

`StateChangeType`: `Model`, `EntireCustomize`, `Customize`, `Equip`, `Weapon`, `Stains`, `Crest`, `Parameter`,
`MaterialValue`, `Design`, `Reset`, `Other` (meta toggle), `Reapply`, `BonusItem`.

`StateFinalizationType`: `ModelChange`, `DesignApplied`, `Revert`, `RevertCustomize`, `RevertEquipment`,
`RevertAdvanced`, `RevertAutomation`, `Reapply`, `ReapplyAutomation`, `Gearset`.

## Design JSON

`GetDesignJObject`, `GetState` and `UpdateDesign` all use the same format: Glamourer's design file format, as
stored in `pluginConfigs/Glamourer/designs/<guid>.json`. Clothier now only uses it through `GetState` (for
"New design", thumbnail snapshots and clearing leftover advanced dyes). Advanced dyes are the top-level
`Materials` object; the design-level `ResetAdvancedDyes` (bool) makes Glamourer drop the actor's advanced dyes
before applying. Clothier sends a reset-only state (all `Apply*` off, empty `Materials`, `ResetAdvancedDyes`
true) through `ApplyState` before applying a design. The notes below come from its removed design editor and are kept for
reference:

```jsonc
{
  "Equipment": {
    "Body": { "ItemId": 36845, "Stain": 82, "Stain2": 0, "Crest": false,
              "Apply": true, "ApplyStain": true, "ApplyCrest": false },
    // also MainHand, OffHand, Head, Hands, Legs, Feet, Ears, Neck, Wrists, RFinger, LFinger,
    // and the meta toggles Hat, VieraEars, Visor and Weapon (each { "Show"/"IsToggled": bool, "Apply": bool })
  },
  "Bonus":     { "Glasses": { "BonusId": 562949953421505, "Apply": true } },
  "Customize": {
    "Race": { "Value": 1, "Apply": true },
    // also Gender, BodyType, Height, Clan, Face, Hairstyle, Highlights, SkinColor, EyeColorRight, HairColor,
    // HighlightsColor, FacialFeature1..7, LegacyTattoo, TattooColor, Eyebrows, EyeColorLeft, EyeShape,
    // SmallIris, Nose, Jaw, Mouth, Lipstick, LipColor, MuscleMass, TailShape, BustSize, FacePaint,
    // FacePaintReversed, FacePaintColor
    "Wetness": { "Value": false, "Apply": true }   // a bool, not a customization value
  }
}
```

- **Item IDs:** normal game items use their `Item` sheet row. Values above `uint.MaxValue` are Glamourer's custom
  IDs for models with no item. "Nothing" is `uint.MaxValue - 128 - slot`, where `slot` is the `ApiEquipSlot`
  value; `SetItem` also accepts `0` for Nothing.
- **Bonus IDs** in the JSON are tagged: `(2 << 48) | GlassesRow` for real glasses and `3 << 48` for Nothing.
  `SetBonusItem`, by contrast, takes the plain `Glasses` row ID, or `0` for none.
- **Customization values** are the masked bytes. Single-bit options store the bit itself, not 0/1:
  `Highlights`, `LegacyTattoo`, `SmallIris`, `Lipstick` and `FacePaintReversed` are `0`/`128`, and
  `FacialFeatureN` is `0`/`1 << (N-1)`. `EyeShape`, `Mouth` and `FacePaint` use 7 bits (0–127).
  A non-human design has `"Array"` (Base64) instead of the per-key objects.
- **`ApplyState` flags restrict what is applied:** `Customization` alone applies only the customization fields
  marked `Apply` in the JSON, `Equipment` alone applies only gear, and both apply both. `Once` makes it a manual
  (unpinned) change. Clothier's editor previews customization with `Customization | Once`, then calls `GetState`
  to read back the values Glamourer actually applied, which corrects invalid combinations after a race change.
- **`UpdateDesign`** with a full design JSON writes only the sections whose `Skip*` flag is not set. The editor
  saves with everything skipped except `Equipment`, `Stains`, `BonusItems`, `Customize` and `ApplicationRules`.

## Legacy (`IpcSubscribers/Legacy/`)

These are older signatures that new code shouldn't use. Most of them take `ICharacter?` or a name, return
`void` or `bool`, and have no flags. Glamourer currently still serves only two of them, for backward
compatibility:

| Class | IPC label | Parameters | Still served? |
|---|---|---|---|
| `SetItemV2` | `Glamourer.SetItem.V2` | `int objectIndex`, `ApiEquipSlot`, `ulong itemId`, `byte stain`, `uint key`, `ApplyFlag` | Yes |
| `SetItemName` | `Glamourer.SetItemName` | `string name`, `ApiEquipSlot`, `ulong itemId`, `byte stain`, `uint key`, `ApplyFlag` | Yes |
| `ApiVersions` | `Glamourer.ApiVersions` | — → `(int, int)` | No |
| `GetDesignList` | `Glamourer.GetDesignList` | — → `(string Name, Guid Identifier)[]` | No |
| `ApplyByGuid`, `ApplyByGuidOnce` | `Glamourer.ApplyByGuid[Once]` | `Guid design`, `string name` | No |
| `ApplyByGuidToCharacter`, `ApplyByGuidOnceToCharacter` | `Glamourer.ApplyByGuid[Once]ToCharacter` | `Guid design`, `ICharacter?` | No |
| `SetItem`, `SetItemOnce` | `Glamourer.SetItem[Once]` | `ICharacter?`, `byte slot`, `ulong itemId`, `byte stainId`, `uint key` → `GlamourerApiEc` | No |
| `SetItemByActorName`, `SetItemOnceByActorName` | `Glamourer.SetItem[Once]ByActorName` | `string actorName`, `byte slot`, `ulong itemId`, `byte stainId`, `uint key` | No |
| `Revert`, `RevertCharacter` | `Glamourer.Revert[Character]` | `string` / `ICharacter?` | No |
| `RevertLock`, `RevertCharacterLock` | `Glamourer.Revert[Character]Lock` | `string` / `ICharacter?`, `uint key` | No |
| `RevertToAutomation`, `RevertToAutomationCharacter` | `Glamourer.RevertToAutomation[Character]` | `string` / `ICharacter?`, `uint key` → `bool` | No |
| `Unlock`, `UnlockName` | `Glamourer.Unlock[Name]` | `ICharacter?` / `string`, `uint key` → `bool` | No |
| `GetAllCustomization[FromCharacter]` | `Glamourer.GetAllCustomization[FromCharacter]` | `string` / `ICharacter?` → `string?` (Base64) | No |
| `GetAllCustomizationLocked`, `GetAllCustomizationFromLockedCharacter` | `Glamourer.<name>` | `string` / `ICharacter?`, `uint key` → `string?` | No |
| `ApplyAll`, `ApplyAllOnce`, `ApplyOnlyEquipment`, `ApplyOnlyCustomization` (+ `ToCharacter`) | `Glamourer.<name>` | `string` / `ICharacter?`, `string stateBase64` | No |
| `ApplyAllLock`, `ApplyOnlyEquipmentLock`, `ApplyOnlyCustomizationLock` (+ `ToCharacterLock`) | `Glamourer.<name>` | `string` / `ICharacter?`, `string stateBase64`, `uint key` | No |
| `StateChanged` (event) | `Penumbra.StateChanged` | `Action<int, nint, Lazy<string>>` | No |

"Still served?" is based on the providers registered in Glamourer's `Glamourer/Api/IpcProviders.cs`
(`testing` branch, December 2026).
