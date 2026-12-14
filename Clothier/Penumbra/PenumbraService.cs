using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Clothier.Glamourer;
using Lumina.Excel.Sheets;
using Newtonsoft.Json.Linq;
using Penumbra.Api.Enums;
using Luna;
using Penumbra.Api.IpcSubscribers;

namespace Clothier.Penumbra;

/// <summary> Another listed mod that changes the same item, with its priority. </summary>
public sealed record ModRival(string Name, int Priority);

/// <summary> One of the design's items that a mod changes, and the other listed mods that change it too. </summary>
public sealed record ModItem(string Slot, string Name, IReadOnlyList<ModRival> Others);

/// <summary> A Penumbra mod that changes some of a design's gear, with its priority in the player's collection. </summary>
public sealed record ModMatch(string Directory, string Name, int Priority, IReadOnlyList<ModItem> Items)
{
    /// <summary> Another listed mod changes one of the same items. </summary>
    public bool Shared
        => Items.Any(i => i.Others.Count > 0);

    /// <summary> A listed mod with a higher priority changes one of the same items, so it likely wins there. </summary>
    public bool Overridden
        => Items.Any(i => i.Others.Any(o => o.Priority > Priority));
}

/// <summary> The result of looking up a design's mods. <see cref="Reason"/> is set when there is nothing to list. </summary>
public sealed record ModLookup(IReadOnlyList<ModMatch> Mods, string? CollectionName, string? Reason)
{
    public static ModLookup Empty(string reason)
        => new([], null, reason);

    public bool AnyShared
        => Mods.Any(m => m.Shared);
}

/// <summary>
///   Optional Penumbra integration, through Penumbra.Api IPC only: which enabled mods change a design's gear, and
///   opening a mod in Penumbra. Every call is guarded; without Penumbra the lookup just reports that it is unavailable.
/// </summary>
public sealed class PenumbraService : IDisposable
{
    private const int RequiredBreaking = 5;

    private readonly GlamourerService glamourer;

    private readonly ApiVersion                      apiVersion;
    private readonly GetCollectionForObject          getCollectionForObject;
    private readonly GetCollection                   getCollection;
    private readonly GetChangedItemAdapterDictionary getChangedItems;
    private readonly GetCurrentModSettings           getModSettings;
    private readonly GetModList                      getModList;
    private readonly OpenMainWindow                  openMainWindow;
    private readonly EventSubscriber                 initialized;
    private readonly EventSubscriber                 disposed;
    private readonly EventSubscriber<ModSettingChange, Guid, string, bool> settingChanged;
    private readonly EventSubscriber<string>         modAdded;
    private readonly EventSubscriber<string>         modDeleted;

    // Cached lookups per design. Penumbra events only bump the generation (they may fire off the UI thread);
    // entries from an older generation are recomputed on the next lookup.
    private readonly Dictionary<Guid, (ModLookup Lookup, int Generation, DateTime At)> cache = [];
    private volatile int generation;

    // The availability check, cached for a few seconds: without Penumbra each check throws.
    private bool     available;
    private DateTime availableCheckedAt = DateTime.MinValue;
    private static readonly TimeSpan AvailabilityAge = TimeSpan.FromSeconds(5);

    /// <summary> Recheck now and then even without events, e.g. when Penumbra is installed later. </summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(30);

    public PenumbraService(GlamourerService glamourer)
    {
        this.glamourer = glamourer;
        var pi = Plugin.PluginInterface;
        apiVersion             = new ApiVersion(pi);
        getCollectionForObject = new GetCollectionForObject(pi);
        getCollection          = new GetCollection(pi);
        getChangedItems        = new GetChangedItemAdapterDictionary(pi);
        getModSettings         = new GetCurrentModSettings(pi);
        getModList             = new GetModList(pi);
        openMainWindow         = new OpenMainWindow(pi);
        initialized            = Initialized.Subscriber(pi, MarkStale);
        disposed               = Disposed.Subscriber(pi, MarkStale);
        settingChanged         = ModSettingChanged.Subscriber(pi, (_, _, _, _) => MarkStale());
        modAdded               = ModAdded.Subscriber(pi, _ => MarkStale());
        modDeleted             = ModDeleted.Subscriber(pi, _ => MarkStale());
    }

    public void Dispose()
    {
        initialized.Dispose();
        disposed.Dispose();
        settingChanged.Dispose();
        modAdded.Dispose();
        modDeleted.Dispose();
    }

    public void MarkStale()
    {
        Interlocked.Increment(ref generation);
        availableCheckedAt = DateTime.MinValue;
    }

    private bool IsFresh((ModLookup Lookup, int Generation, DateTime At) entry)
        => entry.Generation == generation && DateTime.UtcNow - entry.At < MaxAge;

    /// <summary> The enabled mods in the player's collection that change the design's gear. Cached; call every frame. </summary>
    public ModLookup ModsFor(DesignInfo design)
    {
        if (cache.TryGetValue(design.Id, out var entry) && IsFresh(entry))
            return entry.Lookup;

        var gen = generation;
        ModLookup lookup;
        try
        {
            lookup = Compute(design);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, $"Could not look up the Penumbra mods for {design.Name}.");
            lookup = ModLookup.Empty("Could not read Penumbra's mods. See /xllog for details.");
        }

        cache[design.Id] = (lookup, gen, DateTime.UtcNow);
        return lookup;
    }

    /// <summary> Open Penumbra's Mods tab with the mod selected. </summary>
    public bool OpenMod(ModMatch mod)
    {
        try
        {
            var result = openMainWindow.Invoke(TabType.Mods, mod.Directory, mod.Name);
            if (result == PenumbraApiEc.Success)
                return true;

            Plugin.Log.Warning($"Penumbra could not open {mod.Name}: {result}.");
            return false;
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, $"Could not open {mod.Name} in Penumbra.");
            return false;
        }
    }

    private ModLookup Compute(DesignInfo design)
    {
        if (!IsAvailable())
            return ModLookup.Empty("Penumbra is not installed or not available.");

        var items = DesignItems(design.Id);
        if (items is null)
            return ModLookup.Empty("Could not read this design from Glamourer.");
        if (items.Count == 0)
            return ModLookup.Empty("This design doesn't set any gear.");

        if (PlayerCollection() is not { } collection)
            return ModLookup.Empty("Could not find your Penumbra collection.");

        // Mods whose changed items include one of the design's items, regardless of their settings...
        var candidates = new List<(string Directory, List<(string Slot, string Name)> Items)>();
        foreach (var (directory, changed) in getChangedItems.Invoke())
        {
            var hits = items.Where(i => changed.ContainsKey(i.Name)).ToList();
            if (hits.Count > 0)
                candidates.Add((directory, hits));
        }

        // ... that are enabled in the player's collection, with their priority there.
        var names   = candidates.Count > 0 ? getModList.Invoke() : [];
        var enabled = new List<(string Directory, string Name, int Priority, List<(string Slot, string Name)> Items)>();
        foreach (var (directory, hits) in candidates)
        {
            var (result, settings) = getModSettings.Invoke(collection.Id, directory);
            if (result == PenumbraApiEc.Success && settings is { Item1: true } s)
                enabled.Add((directory, names.GetValueOrDefault(directory) ?? directory, s.Item2, hits));
        }

        // For each item, the other listed mods that change it too, highest priority first.
        var byItem = enabled
            .SelectMany(m => m.Items.Select(i => (Item: i.Name, Mod: m)))
            .ToLookup(x => x.Item, x => x.Mod);
        var mods = enabled.Select(m => new ModMatch(m.Directory, m.Name, m.Priority, m.Items
                .Select(i => new ModItem(i.Slot, i.Name, byItem[i.Name]
                    .Where(o => o.Directory != m.Directory)
                    .OrderByDescending(o => o.Priority)
                    .Select(o => new ModRival(o.Name, o.Priority))
                    .ToList()))
                .ToList()))
            .ToList();

        // Mods that share an item first, highest priority first; then the rest by name.
        mods.Sort((a, b) =>
        {
            if (a.Shared != b.Shared)
                return a.Shared ? -1 : 1;
            if (a.Shared && a.Priority != b.Priority)
                return b.Priority.CompareTo(a.Priority);
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return new ModLookup(mods, collection.Name, mods.Count == 0 ? "No enabled mods change this design's gear." : null);
    }

    private bool IsAvailable()
    {
        if (DateTime.UtcNow - availableCheckedAt < AvailabilityAge)
            return available;

        availableCheckedAt = DateTime.UtcNow;
        try
        {
            available = apiVersion.Invoke().Breaking == RequiredBreaking;
        }
        catch (Exception ex)
        {
            // IpcNotReadyError is the normal case when Penumbra isn't installed or loaded.
            if (ex is not Dalamud.Plugin.Ipc.Exceptions.IpcNotReadyError)
                Plugin.Log.Error(ex, "Could not query Penumbra's API version.");
            available = false;
        }

        return available;
    }

    /// <summary> The collection that applies to the player, or Penumbra's "current" collection when logged out. </summary>
    private (Guid Id, string Name)? PlayerCollection()
    {
        if (Plugin.ClientState.IsLoggedIn)
        {
            var (valid, _, effective) = getCollectionForObject.Invoke(0);
            if (valid)
                return effective;
        }

        return getCollection.Invoke(ApiCollectionType.Current);
    }

    // ---------------------------------------------------------------- the design's items

    private static readonly (string Key, string Label)[] Slots =
    [
        ("MainHand", "Main hand"), ("OffHand", "Off hand"), ("Head", "Head"), ("Body", "Body"), ("Hands", "Hands"),
        ("Legs", "Legs"), ("Feet", "Feet"), ("Ears", "Ears"), ("Neck", "Neck"), ("Wrists", "Wrists"),
        ("RFinger", "Right ring"), ("LFinger", "Left ring"),
    ];

    /// <summary> Item ids from here up are Glamourer's "Nothing" items. </summary>
    private const ulong NothingItems = 0xFFFF_FC00;

    /// <summary> Glamourer's bonus-item ids carry a kind in the top bits; 2 is a real Glasses row. </summary>
    private const ulong GlassesKind = 2;

    /// <summary> The design's applied gear as (slot label, item name); null if the design can't be read. </summary>
    private List<(string Slot, string Name)>? DesignItems(Guid designId)
    {
        if (glamourer.GetDesignJObject(designId) is not { } design)
            return null;

        var items = new List<(string, string)>();
        var sheet = Plugin.DataManager.GetExcelSheet<Item>();
        if (design["Equipment"] is JObject equipment)
        {
            foreach (var (key, label) in Slots)
            {
                if (equipment[key] is not JObject slot || slot.Value<bool?>("Apply") != true)
                    continue;

                var id = slot.Value<ulong?>("ItemId") ?? 0;
                if (id == 0 || id >= NothingItems || sheet.GetRowOrDefault((uint)id) is not { } item)
                    continue;

                var name = item.Name.ExtractText();
                if (name.Length > 0)
                    items.Add((label, name));
            }
        }

        if (design["Bonus"]?["Glasses"] is JObject glasses && glasses.Value<bool?>("Apply") == true)
        {
            var id = glasses.Value<ulong?>("BonusId") ?? 0;
            if (id >> 48 == GlassesKind
             && Plugin.DataManager.GetExcelSheet<Glasses>().GetRowOrDefault((uint)(id & 0xFFFF_FFFF)) is { } row)
            {
                var name = row.Name.ExtractText();
                if (name.Length > 0)
                    items.Add(("Glasses", name));
            }
        }

        return items;
    }
}
