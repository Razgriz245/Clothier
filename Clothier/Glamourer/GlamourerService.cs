using System;
using System.Collections.Generic;
using System.Linq;
using Glamourer.Api.Enums;
using Glamourer.Api.IpcSubscribers;
using Luna;

namespace Clothier.Glamourer;

/// <summary> A Glamourer design as Clothier shows it. </summary>
/// <param name="FullPath"> Glamourer's folder path and name, e.g. "Raids/Savage/My Design". Empty if unknown. </param>
public sealed record DesignInfo(Guid Id, string Name, uint Color, string FullPath = "")
{
    /// <summary> The folders of the design in Glamourer's own tree, outermost first. Empty at Glamourer's root. </summary>
    public string[] GlamourerFolders
    {
        get
        {
            var parts = FullPath.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return parts.Length > 1 ? parts[..^1] : [];
        }
    }
}

/// <summary>
///   The only place Clothier talks to Glamourer. Every IPC call is guarded, so a missing or broken Glamourer
///   only ever results in <see cref="IsAvailable"/> being false and an empty design list.
/// </summary>
public sealed class GlamourerService : IDisposable
{
    /// <summary> The Glamourer API major version Clothier was written against. </summary>
    public const int RequiredMajor = 1;

    private readonly ApiVersion            apiVersion;
    private readonly GetDesignListExtended getDesignListExtended;
    private readonly GetDesignList         getDesignList;
    private readonly ApplyDesign           applyDesign;
    private readonly GetState              getState;
    private readonly GetStateBase64        getStateBase64;
    private readonly ApplyState            applyState;
    private readonly AddDesign             addDesign;
    private readonly DeleteDesign          deleteDesign;
    private readonly OpenDesign            openDesign;
    private readonly OpenMainWindow        openMainWindow;
    private readonly SetItem               setItem;
    private readonly SetBonusItem          setBonusItem;
    private readonly GetDesignJObject      getDesignJObject;
    private readonly RevertToAutomation    revertToAutomation;
    private readonly EventSubscriber<nint, StateFinalizationType> stateFinalized;
    private readonly EventSubscriber       initialized;
    private readonly EventSubscriber       disposed;

    private volatile bool refreshRequested = true;

    public bool IsAvailable { get; private set; }

    /// <summary> Why Glamourer is unavailable, for display. Null while it is available. </summary>
    public string? UnavailableReason { get; private set; } = "Glamourer has not been checked yet.";

    /// <summary> All designs, sorted by name. Empty while Glamourer is unavailable. </summary>
    public IReadOnlyList<DesignInfo> Designs { get; private set; } = [];

    private readonly Func<bool> clearDyesBeforeApply;

    /// <param name="clearDyesBeforeApply"> Whether to clear leftover advanced dyes before Clothier applies a design (a setting). </param>
    public GlamourerService(Func<bool> clearDyesBeforeApply)
    {
        this.clearDyesBeforeApply = clearDyesBeforeApply;
        var pi = Plugin.PluginInterface;
        apiVersion            = new ApiVersion(pi);
        getDesignListExtended = new GetDesignListExtended(pi);
        getDesignList         = new GetDesignList(pi);
        applyDesign           = new ApplyDesign(pi);
        getState              = new GetState(pi);
        getStateBase64        = new GetStateBase64(pi);
        applyState            = new ApplyState(pi);
        addDesign             = new AddDesign(pi);
        deleteDesign          = new DeleteDesign(pi);
        openDesign            = new OpenDesign(pi);
        openMainWindow        = new OpenMainWindow(pi);
        setItem               = new SetItem(pi);
        setBonusItem          = new SetBonusItem(pi);
        getDesignJObject      = new GetDesignJObject(pi);
        revertToAutomation    = new RevertToAutomation(pi);
        // These may fire on another thread, so they only flag a refresh; the UI thread does the IPC work.
        initialized = Initialized.Subscriber(pi, () => refreshRequested = true);
        disposed    = Disposed.Subscriber(pi, () => refreshRequested    = true);
        stateFinalized = StateFinalized.Subscriber(pi, (address, type) => ActorStateFinalized?.Invoke(address, type));
    }

    /// <summary>
    ///   Glamourer finished a grouped change on an actor (game object address, kind of change).
    ///   This can fire outside the UI thread, so handlers should only record it.
    /// </summary>
    public event Action<nint, StateFinalizationType>? ActorStateFinalized;

    /// <summary> A design from the cached list, or null if Glamourer doesn't have it (or isn't available). </summary>
    public DesignInfo? Design(Guid id)
        => Designs.FirstOrDefault(d => d.Id == id);

    /// <summary> Ask for the design list to be fetched again on the next <see cref="Update"/>. </summary>
    public void RequestRefresh()
        => refreshRequested = true;

    /// <summary> Call from the UI thread once per frame; refreshes the cached state if a refresh was requested. </summary>
    public void Update()
    {
        if (!refreshRequested)
            return;

        refreshRequested = false;
        Refresh();
    }

    private void Refresh()
    {
        if (!CheckVersion())
        {
            IsAvailable = false;
            Designs     = [];
            return;
        }

        try
        {
            Designs = FetchDesigns()
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            IsAvailable       = true;
            UnavailableReason = null;
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Could not read the design list from Glamourer.");
            IsAvailable       = false;
            UnavailableReason = "Could not read designs from Glamourer. See /xllog for details.";
            Designs           = [];
        }
    }

    private bool CheckVersion()
    {
        try
        {
            var (major, minor) = apiVersion.Invoke();
            if (major == RequiredMajor)
                return true;

            UnavailableReason = $"Glamourer's API version {major}.{minor} is not supported (Clothier needs {RequiredMajor}.x).";
            return false;
        }
        catch (Exception ex)
        {
            // IpcNotReadyError is the normal case when Glamourer isn't installed or loaded.
            if (ex is not Dalamud.Plugin.Ipc.Exceptions.IpcNotReadyError)
                Plugin.Log.Error(ex, "Could not query Glamourer's API version.");
            UnavailableReason = "Glamourer is not loaded. Install or enable Glamourer, then click Refresh.";
            return false;
        }
    }

    private IEnumerable<DesignInfo> FetchDesigns()
    {
        try
        {
            var list = getDesignListExtended.Invoke()
                .Select(kv => new DesignInfo(kv.Key, kv.Value.DisplayName, kv.Value.DisplayColor, kv.Value.FullPath ?? string.Empty))
                .ToList();
            HasFolderPaths = true;
            return list;
        }
        catch (Dalamud.Plugin.Ipc.Exceptions.IpcError ex)
        {
            // Older Glamourer builds without the extended list: fall back to names only.
            Plugin.Log.Debug(ex, "GetDesignListExtended unavailable, falling back to GetDesignList.");
            HasFolderPaths = false;
            return getDesignList.Invoke().Select(kv => new DesignInfo(kv.Key, kv.Value, 0));
        }
    }

    /// <summary> Whether the design list includes Glamourer's folder paths (needed to import Glamourer's folders). </summary>
    public bool HasFolderPaths { get; private set; }

    /// <summary> Create a new design in Glamourer from design data (Base64 or JSON). </summary>
    /// <returns> Glamourer's result code (null if the call itself failed) and the new design's ID. </returns>
    public (GlamourerApiEc? Result, Guid Id) AddDesign(string designData, string name)
    {
        var id     = Guid.Empty;
        var result = Guard(() => addDesign.Invoke(designData, name, out id), $"create design {name}");
        if (result == GlamourerApiEc.Success)
            RequestRefresh();
        return (result, id);
    }

    /// <summary> Permanently delete a design in Glamourer. Only on the user's explicit, confirmed request. </summary>
    /// <returns> Glamourer's result code, or null if the call itself failed. </returns>
    public GlamourerApiEc? DeleteDesign(Guid designId)
    {
        var result = Guard(() => deleteDesign.Invoke(designId), $"delete design {designId}");
        if (result == GlamourerApiEc.Success)
            RequestRefresh();
        return result;
    }

    /// <summary>
    ///   Apply a design to the local player (object index 0) like Glamourer's own Apply button: a manual, unlocked change
    ///   that automation may override on its next trigger.
    /// </summary>
    /// <returns> Glamourer's result code, or null if the IPC call itself failed. </returns>
    public GlamourerApiEc? ApplyToSelf(Guid designId)
    {
        PrepareApply(LocalPlayer);
        return ApplyDesign(designId, LocalPlayer);
    }

    /// <summary> Before Clothier applies a design (or a saved look): clear leftover advanced dyes, if the setting is on. </summary>
    public void PrepareApply(int objectIndex)
    {
        if (clearDyesBeforeApply())
            ClearAdvancedDyes(objectIndex);
    }

    /// <summary>
    ///   Drop the actor's advanced dyes and change nothing else. Glamourer can keep the previous design's dyes when the
    ///   next design has none for that item; this applies a reset-only state (every Apply switch off, no Materials,
    ///   ResetAdvancedDyes on) first. Designs themselves are never edited. Returns false if it failed.
    /// </summary>
    public bool ClearAdvancedDyes(int objectIndex)
        => Guard(() =>
        {
            if (getState.Invoke(objectIndex) is not (GlamourerApiEc.Success, { } state))
                return false;

            ClearApplyFlags(state);
            state["Materials"]         = new Newtonsoft.Json.Linq.JObject();
            state["ResetAdvancedDyes"] = true;
            var result = applyState.Invoke(state, objectIndex, 0, PreviewFlags);
            return result is GlamourerApiEc.Success or GlamourerApiEc.NothingDone;
        }, "clear advanced dyes", false);

    /// <summary> Turn off every "Apply..." switch in design JSON, so the design changes nothing. </summary>
    public static void ClearApplyFlags(Newtonsoft.Json.Linq.JToken token)
    {
        switch (token)
        {
            case Newtonsoft.Json.Linq.JObject obj:
                foreach (var property in obj.Properties())
                {
                    if (property.Name.StartsWith("Apply", StringComparison.Ordinal)
                     && property.Value.Type == Newtonsoft.Json.Linq.JTokenType.Boolean)
                        property.Value = false;
                    else
                        ClearApplyFlags(property.Value);
                }

                break;
            case Newtonsoft.Json.Linq.JArray array:
                foreach (var item in array)
                    ClearApplyFlags(item);
                break;
        }
    }


    /// <summary> The game object index of the local player. </summary>
    public const int LocalPlayer = 0;

    /// <summary> Flags for preview and restore calls: equipment and customization, manual (Once), never locked. </summary>
    public const ApplyFlag PreviewFlags = ApplyFlag.Once | ApplyFlag.Equipment | ApplyFlag.Customization;

    /// <summary> Apply a saved design to an actor with Glamourer's default design flags. </summary>
    public GlamourerApiEc? ApplyDesign(Guid designId, int objectIndex)
        => Guard(() => applyDesign.Invoke(designId, objectIndex, 0, ApplyFlagEx.DesignDefault), $"apply design {designId}");

    /// <summary> Drop all manual changes on an actor and go back to the game look plus Glamourer's automation. </summary>
    public GlamourerApiEc? RevertToAutomation(int objectIndex)
        => Guard(() => revertToAutomation.Invoke(objectIndex, 0, ApplyFlagEx.RevertDefault), "revert to automation");

    /// <summary> The full JSON of a design, or null if it doesn't exist or the call failed. </summary>
    public Newtonsoft.Json.Linq.JObject? GetDesignJObject(Guid designId)
        => Guard(() => getDesignJObject.Invoke(designId), $"read design {designId}", null);

    /// <summary> When the design was created in Glamourer (its "CreationDate"), or null if unknown. One full design read per call. </summary>
    public DateTimeOffset? CreationDate(Guid designId)
    {
        // Own try/catch rather than Guard: a bad date must not trigger a design list refresh.
        Newtonsoft.Json.Linq.JObject? design = null;
        Newtonsoft.Json.Linq.JToken?  token  = null;
        try
        {
            design = getDesignJObject.Invoke(designId);
            token  = design?.GetValue("CreationDate", StringComparison.OrdinalIgnoreCase);
            var date = (token as Newtonsoft.Json.Linq.JValue)?.Value switch
            {
                DateTimeOffset offset => offset,
                DateTime time         => new DateTimeOffset(time),
                string text when DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var parsed) => parsed,
                long ms               => DateTimeOffset.FromUnixTimeMilliseconds(ms),
                _                     => (DateTimeOffset?)null,
            };
            if (date is null)
                ReportMissingDate(designId, design, token, null);
            return date;
        }
        catch (Exception ex)
        {
            ReportMissingDate(designId, design, token, ex);
            return null;
        }
    }

    private bool missingDateReported;

    /// <summary> Log once per session why a creation date couldn't be read, so /xllog shows what Glamourer sent. </summary>
    private void ReportMissingDate(Guid designId, Newtonsoft.Json.Linq.JObject? design, Newtonsoft.Json.Linq.JToken? token, Exception? ex)
    {
        if (missingDateReported)
            return;

        missingDateReported = true;
        var keys  = design is null ? "no design data" : string.Join(", ", design.Properties().Take(8).Select(p => p.Name));
        var value = token is null ? "missing" : $"{token.Type} {(token as Newtonsoft.Json.Linq.JValue)?.Value?.GetType().Name} '{token}'";
        Plugin.Log.Warning(ex, $"Clothier: couldn't read a creation date (design {designId}). Keys: {keys}. CreationDate: {value}.");
    }

    /// <summary> An actor's current state in design-JSON format, or null on failure. </summary>
    public Newtonsoft.Json.Linq.JObject? GetState(int objectIndex)
        => Guard(() => getState.Invoke(objectIndex) is (GlamourerApiEc.Success, { } state) ? state : null, "read actor state", null);

    /// <summary> An actor's current state as Base64, or null on failure. </summary>
    public string? GetStateBase64(int objectIndex)
        => Guard(() => getStateBase64.Invoke(objectIndex) is (GlamourerApiEc.Success, { } state) ? state : null, "read actor state", null);

    /// <summary> Apply a state or design in JSON format to an actor. </summary>
    public GlamourerApiEc? ApplyState(Newtonsoft.Json.Linq.JObject state, int objectIndex, ApplyFlag flags)
        => Guard(() => applyState.Invoke(state, objectIndex, 0, flags), "apply state");

    /// <summary> Apply a state in Base64 format to an actor. </summary>
    public GlamourerApiEc? ApplyState(string base64State, int objectIndex, ApplyFlag flags)
        => Guard(() => applyState.Invoke(base64State, objectIndex, 0, flags), "apply state");

    /// <summary> Set one equipment slot (item and dyes) on an actor as a manual change. Item ID 0 means "Nothing". </summary>
    public GlamourerApiEc? SetItem(int objectIndex, ApiEquipSlot slot, ulong itemId, IReadOnlyList<byte> stains)
        => Guard(() => setItem.Invoke(objectIndex, slot, itemId, stains, 0, ApplyFlag.Once), $"set {slot}");

    /// <summary> Set a bonus slot on an actor as a manual change. <paramref name="rowId"/> is the Glasses sheet row; 0 removes it. </summary>
    public GlamourerApiEc? SetBonusItem(int objectIndex, ApiBonusSlot slot, ulong rowId)
        => Guard(() => setBonusItem.Invoke(objectIndex, slot, rowId, 0, ApplyFlag.Once), $"set {slot}");

    /// <summary>
    ///   Open Glamourer's main window on the Designs tab with this design selected, so the user can edit it there.
    ///   Clothier has no editor of its own: Glamourer 1.7.1.3 has no UpdateDesign IPC.
    ///   Falls back to just opening the Designs tab if the direct call fails.
    /// </summary>
    /// <returns> True if the design was selected; false if only the tab was opened, or nothing worked. </returns>
    public bool OpenInGlamourer(Guid designId)
    {
        if (Guard(() => { openDesign.Invoke(designId); return true; }, $"open design {designId} in Glamourer", false))
            return true;

        Guard(() => { openMainWindow.Invoke(true, MainTabType.Designs); return true; }, "open Glamourer's design tab", false);
        return false;
    }

    /// <summary> Run an IPC call that returns a result code; null means the call itself failed. </summary>
    private GlamourerApiEc? Guard(Func<GlamourerApiEc> call, string what)
    {
        var result = Guard<GlamourerApiEc?>(() => call(), what, null);
        if (result == GlamourerApiEc.DesignNotFound)
            RequestRefresh();
        return result;
    }

    /// <summary> Run an IPC call; on any exception, log it, schedule a refresh of the availability state and return <paramref name="fallback"/>. </summary>
    private T Guard<T>(Func<T> call, string what, T fallback)
    {
        try
        {
            return call();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, $"Glamourer IPC failed: could not {what}.");
            RequestRefresh();
            return fallback;
        }
    }

    public void Dispose()
    {
        stateFinalized.Dispose();
        initialized.Dispose();
        disposed.Dispose();
    }
}
