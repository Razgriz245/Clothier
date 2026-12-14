using System;
using System.Collections.Generic;
using Clothier.Glamourer;
using Dalamud.Plugin.Services;

namespace Clothier.Thumbnails;

/// <summary>
/// Makes automatic thumbnails for a list of designs, one after another, using <see cref="ThumbnailCapture.StartAuto"/>
/// for each (which previews, frames, captures and restores). Reports once at the end instead of per design.
/// </summary>
public sealed class ThumbnailBatch : IDisposable
{
    /// <summary> Rough time one automatic thumbnail takes, for the estimate shown before starting. </summary>
    public static readonly TimeSpan EstimatePerDesign = TimeSpan.FromSeconds(8);

    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(0.3);  // between two captures

    private readonly ThumbnailCapture capture;
    private readonly GlamourerService glamourer;
    private readonly Queue<Guid>      queue = new();

    private ThumbnailOutfit outfit;
    private Guid?           waitingFor;      // the design whose capture is running
    private DateTime        nextStart;

    public bool    IsRunning { get; private set; }
    public int     Total     { get; private set; }
    public int     Done      { get; private set; }   // saved
    public int     Failed    { get; private set; }
    public string? Current   { get; private set; }   // name of the design being captured

    /// <summary> The design being captured right now, if any. </summary>
    public Guid? CurrentId
        => waitingFor;

    /// <summary> Designs whose thumbnail was saved in this run (cleared when the next run starts). </summary>
    public IReadOnlySet<Guid> Finished
        => finished;

    private readonly HashSet<Guid> finished = [];

    /// <summary> Designs handled so far, saved or failed. </summary>
    public int Processed
        => Done + Failed;

    public ThumbnailBatch(ThumbnailCapture capture, GlamourerService glamourer)
    {
        this.capture   = capture;
        this.glamourer = glamourer;
        capture.Finished       += OnCaptureFinished;
        Plugin.Framework.Update += Tick;
    }

    public void Start(IReadOnlyCollection<Guid> designs, ThumbnailOutfit outfitToUse)
    {
        if (IsRunning || designs.Count == 0)
            return;

        queue.Clear();
        foreach (var id in designs)
            queue.Enqueue(id);

        outfit     = outfitToUse;
        Total      = designs.Count;
        Done       = 0;
        Failed     = 0;
        finished.Clear();
        Current    = null;
        waitingFor = null;
        nextStart  = DateTime.UtcNow;
        IsRunning  = true;
        Plugin.Log.Information($"Thumbnail batch: starting {Total} designs.");
    }

    /// <summary> Stop now: the running capture is cancelled (which restores the player). </summary>
    public void Stop()
    {
        if (!IsRunning)
            return;

        End($"Stopped after {Processed} of {Total}.", warning: false);
    }

    private void Tick(IFramework _)
    {
        if (!IsRunning || waitingFor is not null || capture.IsBusy || DateTime.UtcNow < nextStart)
            return;

        try
        {
            StartNext();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Thumbnail batch failed.");
            End("Something went wrong. See /xllog for details.", warning: true);
        }
    }

    private void StartNext()
    {
        if (BatchRefusal() is { } refusal)
        {
            End(refusal, warning: true);
            return;
        }

        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (glamourer.Design(id) is not { } design)
            {
                ++Failed;   // deleted since the batch started
                continue;
            }

            Current    = design.Name;
            waitingFor = id;
            if (capture.StartAuto(design, outfit, quiet: true))
                return;

            // Refused before it started: stop if the game state is the reason, otherwise skip this design.
            waitingFor = null;
            ++Failed;
            if (BatchRefusal() is { } reason)
            {
                End(reason, warning: true);
                return;
            }
        }

        End(null, warning: false);
    }

    private void OnCaptureFinished(Guid designId, string? error)
    {
        if (!IsRunning || waitingFor != designId)
            return;

        waitingFor = null;
        nextStart  = DateTime.UtcNow + Pause;
        if (error is null)
        {
            ++Done;
            finished.Add(designId);
        }
        else
            ++Failed;

        // A failure because of the game state (combat, mount ...) ends the batch; others just skip the design.
        if (error is not null && BatchRefusal() is { } refusal)
            End(refusal, warning: true);
        else if (queue.Count == 0)
            End(null, warning: false);
    }

    /// <summary> A reason the whole batch can't go on, or null. </summary>
    private string? BatchRefusal()
    {
        if (!Plugin.ClientState.IsLoggedIn)
            return "You logged out.";
        if (!glamourer.IsAvailable)
            return glamourer.UnavailableReason ?? "Glamourer is not available.";

        return CaptureGuards.ConditionRefusal();
    }

    /// <summary> Finish the batch and report once. <paramref name="reason"/> is why it stopped early, or null when all were done. </summary>
    private void End(string? reason, bool warning)
    {
        IsRunning = false;
        queue.Clear();
        Current = null;
        if (waitingFor is not null)
        {
            waitingFor = null;
            capture.Cancel();
        }

        var made   = Done == 1 ? "1 thumbnail" : $"{Done} thumbnails";
        var failed = Failed > 0 ? $", {Failed} failed (see /xllog)" : string.Empty;
        Plugin.Log.Information($"Thumbnail batch ended: {Done} made, {Failed} failed, {Total} total. {reason}");
        if (reason is null)
        {
            if (Failed > 0)
                Notify.Warning($"Made {made}{failed}.");
            else
                Notify.Success($"Made {made}.");
        }
        else if (warning)
        {
            Notify.Warning($"Folder thumbnails stopped: {reason} Made {made}{failed}.");
        }
        else
        {
            Notify.Success($"Folder thumbnails: {reason} Made {made}{failed}.");
        }
    }

    public void Dispose()
    {
        Plugin.Framework.Update -= Tick;
        capture.Finished         -= OnCaptureFinished;
        IsRunning = false;
        queue.Clear();
    }
}
