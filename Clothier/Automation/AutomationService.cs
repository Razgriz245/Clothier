using System;
using System.Collections.Generic;
using System.Threading;
using Clothier.Glamourer;
using Dalamud.Plugin.Services;
using Glamourer.Api.Enums;

namespace Clothier.Automation;

/// <summary> The character currently logged in, as automation sets identify it. </summary>
public readonly record struct CharacterKey(string Name, uint HomeWorld, uint Job);

/// <summary>
///   Runs Clothier's automation: after login, job changes, zone changes and Glamourer's own automation, it applies the
///   local character's enabled set. Triggers that arrive close together are merged into one apply.
/// </summary>
public sealed class AutomationService : IDisposable
{
    /// <summary> How long to wait after a trigger, so Glamourer's own automation and redraws finish first. </summary>
    private const long DelayMs = 500;

    /// <summary> How long to keep waiting for the character to become available after a trigger (e.g. while loading). </summary>
    private const long GiveUpMs = 15_000;

    private readonly AutomationStore  store;
    private readonly GlamourerService glamourer;
    private readonly Func<bool>       isPaused;
    private readonly HashSet<Guid>    warnedMissing = [];
    private readonly object           sync          = new();

    // Pending apply, guarded by sync because Glamourer's event can arrive on another thread.
    private long dueAt;
    private long giveUpAt;
    private bool pending;

    // The local player's game object address, refreshed every frame, so Glamourer events for other actors can be ignored off-thread.
    private nint localAddress;

    public AutomationService(AutomationStore store, GlamourerService glamourer, Func<bool> isPaused)
    {
        this.store     = store;
        this.glamourer = glamourer;
        this.isPaused  = isPaused;

        Plugin.ClientState.Login            += OnLogin;
        Plugin.ClientState.ClassJobChanged  += OnClassJobChanged;
        Plugin.ClientState.TerritoryChanged += OnTerritoryChanged;
        Plugin.Framework.Update             += OnFrameworkUpdate;
        glamourer.ActorStateFinalized       += OnStateFinalized;
    }

    public void Dispose()
    {
        Plugin.ClientState.Login            -= OnLogin;
        Plugin.ClientState.ClassJobChanged  -= OnClassJobChanged;
        Plugin.ClientState.TerritoryChanged -= OnTerritoryChanged;
        Plugin.Framework.Update             -= OnFrameworkUpdate;
        glamourer.ActorStateFinalized       -= OnStateFinalized;
    }

    /// <summary> The logged-in character, or null if there is none right now. Call on the framework thread. </summary>
    public static CharacterKey? CurrentCharacter()
    {
        if (Plugin.ObjectTable.LocalPlayer is not { } player)
            return null;

        return new CharacterKey(player.Name.TextValue, player.HomeWorld.RowId, player.ClassJob.RowId);
    }

    /// <summary>
    ///   Apply the current character's enabled set now. Returns a message for the user when something went wrong or there was
    ///   nothing to apply, or null after a successful apply.
    /// </summary>
    public string? ApplyNow()
    {
        if (CurrentCharacter() is not { } character)
            return "Your character isn't available right now.";

        if (store.ActiveSet(character.Name, character.HomeWorld) is not { } set)
            return $"{character.Name} has no enabled Clothier automation set.";

        return Apply(set, character.Job, notifyMissing: true);
    }

    /// <summary> Apply the character's enabled set shortly (after Glamourer finishes what it is doing). </summary>
    public void RequestApply()
        => Schedule();

    private void OnLogin()
        => Schedule();

    private void OnClassJobChanged(uint classJobId)
        => Schedule();

    private void OnTerritoryChanged(uint territory)
        => Schedule();

    private void OnStateFinalized(nint address, StateFinalizationType type)
    {
        // Only Glamourer's own automation (and gearset loads) on the local player should trigger Clothier.
        // Clothier's applies finalize as DesignApplied, so they never trigger a loop.
        if (address != 0 && address == Volatile.Read(ref localAddress)
         && type is StateFinalizationType.ReapplyAutomation or StateFinalizationType.RevertAutomation or StateFinalizationType.Gearset)
            Schedule();
    }

    private void Schedule()
    {
        var now = Environment.TickCount64;
        lock (sync)
        {
            pending  = true;
            dueAt    = now + DelayMs;
            giveUpAt = now + GiveUpMs;
        }
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        Volatile.Write(ref localAddress, Plugin.ObjectTable.LocalPlayer?.Address ?? 0);

        var now = Environment.TickCount64;
        lock (sync)
        {
            if (!pending || now < dueAt)
                return;
        }

        if (!store.Enabled)
        {
            Clear();
            return;
        }

        // Retry until the character is loaded, or a thumbnail capture is done, but not forever.
        if (Plugin.ObjectTable.LocalPlayer is not { } player || isPaused())
        {
            lock (sync)
            {
                if (now >= giveUpAt)
                    pending = false;
                else
                    dueAt = now + DelayMs;
            }

            return;
        }

        Clear();
        if (store.ActiveSet(player.Name.TextValue, player.HomeWorld.RowId) is { } set)
        {
            var message = Apply(set, player.ClassJob.RowId, notifyMissing: true);
            if (message is not null)
                Plugin.Log.Debug($"Clothier automation: {message}");
        }
    }

    private void Clear()
    {
        lock (sync)
            pending = false;
    }

    /// <summary> Apply the set's entries for a job in order. Returns a problem description, or null if all applied. </summary>
    private string? Apply(AutomationSet set, uint job, bool notifyMissing)
    {
        string? problem = null;
        var     applied = 0;
        // Clear leftover dyes once: the entries layer on each other, so clearing per entry would drop earlier entries' dyes.
        if (System.Linq.Enumerable.Any(set.Entries, e => e.AppliesTo(job)))
            glamourer.PrepareApply(GlamourerService.LocalPlayer);
        foreach (var entry in set.Entries)
        {
            if (!entry.AppliesTo(job))
                continue;

            var result = glamourer.ApplyDesign(entry.DesignId, GlamourerService.LocalPlayer);
            if (result == GlamourerApiEc.Success)
            {
                ++applied;
                continue;
            }

            problem = Notify.Describe(result);
            if (result == GlamourerApiEc.DesignNotFound && notifyMissing && warnedMissing.Add(entry.DesignId))
                Notify.Warning($"A design in the Clothier automation set \"{set.Name}\" no longer exists in Glamourer.");
            else
                Plugin.Log.Warning($"Clothier automation set \"{set.Name}\": could not apply design {entry.DesignId}: {problem}");
        }

        if (problem is null && applied == 0)
            return $"no design in \"{set.Name}\" applies to the current job.";

        Plugin.Log.Debug($"Clothier automation applied {applied} design(s) from \"{set.Name}\".");
        return problem;
    }
}
