using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Clothier.Glamourer;
using Glamourer.Api.Enums;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Plugin.Services;

namespace Clothier.Thumbnails;

/// <summary> What the character wears in an automatic thumbnail. </summary>
public enum ThumbnailOutfit
{
    /// <summary> The design as it is. </summary>
    Regular,

    /// <summary> The design's appearance with every armour and accessory slot empty (weapons stay). </summary>
    NoEquipment,
}

/// <summary>
/// Takes design thumbnails: preview the design on the player, wait for it to load, hide the game UI,
/// capture the game frame (before any ImGui is drawn), save a 256px PNG, then restore the player.
/// Runs as a small state machine on <see cref="IFramework.Update"/>.
/// </summary>
public sealed class ThumbnailCapture : IDisposable
{
    /// <summary> Side of the saved picture shown in the preview pane. </summary>
    public const int LargeSize = 512;

    /// <summary> Side of the copy drawn on grid tiles and folder pictures (tiles go up to 256; no mipmaps, so a 512 would shimmer). </summary>
    public const int SmallSize = 256;

    private const int    ReadyFramesNeeded = 20;  // consecutive "drawn" frames before the look counts as settled
    private const int    HiddenFramesNeeded = 2;  // frames rendered without the HUD before capturing
    private static readonly TimeSpan LoadTimeout     = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MinLoadWait     = TimeSpan.FromSeconds(1.0);   // after applying, before "loaded" can count
    private static readonly TimeSpan ReadyTimeNeeded = TimeSpan.FromSeconds(0.75);  // continuously ready for this long

    private static readonly TimeSpan PendingGiveUp   = TimeSpan.FromSeconds(8);     // model load flags stuck while drawn

    // WaitForLoad state.
    private DateTime? readySince;
    private DateTime? drawnSince;
    private bool      warnedPending;
    private bool      lastReady;
    private ulong     lastModelsPending, lastFilesPending;
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(3);  // per attempt; one retry

    private enum Stage { Idle, WaitingForLoad, PositioningCamera, Framing, HidingUi, MeteringLight, Stabilizing, Capturing, Saving }

    private readonly Configuration    config;
    private readonly GlamourerService glamourer;
    private readonly ThumbnailStore   store;
    private readonly ThumbnailCamera  camera = new();
    private readonly ThumbnailLighting lighting;
    private readonly ThumbnailScene    scene = new();

    private static readonly TimeSpan SceneSettle = TimeSpan.FromSeconds(1.5);  // after changing time/weather

    private Stage       stage = Stage.Idle;
    private DesignInfo? design;
    private bool        manual;
    private string?     snapshot;
    private bool        restored = true;
    private bool        uiHiddenByUs;
    private int         frames;
    private DateTime    stageStart;
    private ScreenRect  rect;
    private string?     fileName;

    private CancellationTokenSource?   cts;
    private ImGuiViewportTextureArgs?  captureArgs;
    private bool                       captureRetried;
    private Task<IDalamudTextureWrap>? captureTask;
    private Task?                      saveTask;

    public ThumbnailCapture(Configuration config, GlamourerService glamourer, ThumbnailStore store)
    {
        this.config    = config;
        this.glamourer = glamourer;
        this.store     = store;
        lighting       = new ThumbnailLighting(config);
        Plugin.Framework.Update += Tick;
    }

    /// <summary> A capture is in progress; the player's appearance belongs to it until it finishes. </summary>
    public bool IsBusy => stage != Stage.Idle;

    /// <summary> Waiting for the user to frame the shot in the manual overlay. </summary>
    public bool IsFraming => stage == Stage.Framing;

    public DesignInfo? Design => design;

    /// <summary>
    /// One click: Clothier turns and zooms the camera to a waist-up portrait and frames it automatically.
    /// Returns false (after telling the user why) if refused.
    /// </summary>
    public bool StartAuto(DesignInfo target, ThumbnailOutfit outfit = ThumbnailOutfit.Regular, bool quiet = false)
    {
        if (IsBusy)
            return Refuse("A thumbnail is already being made.");

        this.quiet  = quiet;
        LastRefusal = null;
        if (CommonRefusal() is { } refusal)
            return Refuse(refusal);
        if (CaptureGuards.CameraPosition() is null)
            return Refuse("The game camera isn't available right now.");

        return Begin(target, manual: false, outfit);
    }

    /// <summary> Preview the design and open the framing overlay; <see cref="Capture"/> takes the shot. </summary>
    public bool StartManual(DesignInfo target)
    {
        if (IsBusy)
            return Refuse("A thumbnail is already being made.");

        quiet       = false;
        LastRefusal = null;
        if (CommonRefusal() is { } refusal)
            return Refuse(refusal);

        return Begin(target, manual: true);
    }

    /// <summary> Take the manual shot of the given square. </summary>
    public void Capture(ScreenRect square)
    {
        if (stage != Stage.Framing)
            return;

        rect = square;
        Enter(Stage.HidingUi);
    }

    /// <summary> Stop and restore the player. </summary>
    public void Cancel()
    {
        if (IsBusy)
            Finish(null, cancelled: true);
    }

    public void Dispose()
    {
        Plugin.Framework.Update -= Tick;
        if (IsBusy)
            Finish("Clothier was unloaded during the capture.", cancelled: true);
    }

    // ---------------------------------------------------------------- start

    private string? CommonRefusal()
    {
        if (IsBusy)
            return "A thumbnail is already being made.";
        if (!glamourer.IsAvailable)
            return glamourer.UnavailableReason ?? "Glamourer is not available.";

        return CaptureGuards.ConditionRefusal();
    }

    /// <summary> Why the last start was refused, or null. </summary>
    public string? LastRefusal { get; private set; }

    /// <summary> Raised when a capture ends: the design and the error (null when the thumbnail was saved). </summary>
    public event Action<Guid, string?>? Finished;

    // A batch runs captures quietly: no toast per design (it reports once at the end).
    private bool quiet;

    private bool Refuse(string reason)
    {
        LastRefusal = reason;
        if (!quiet)
            Notify.Warning(reason);
        else
            Plugin.Log.Warning($"Thumbnail refused: {reason}");
        return false;
    }

    private bool Begin(DesignInfo target, bool manual, ThumbnailOutfit outfit = ThumbnailOutfit.Regular)
    {
        var state = glamourer.GetStateBase64(GlamourerService.LocalPlayer);
        if (state is null)
            return Refuse("Couldn't read your current appearance from Glamourer, so it couldn't be restored afterwards.");

        glamourer.PrepareApply(GlamourerService.LocalPlayer);
        var result = glamourer.ApplyDesign(target.Id, GlamourerService.LocalPlayer);
        if (!Notify.Check(result, target.Name))
        {
            // Whatever partly applied, put it back.
            glamourer.PrepareApply(GlamourerService.LocalPlayer);
            glamourer.ApplyState(state, GlamourerService.LocalPlayer, GlamourerService.PreviewFlags);
            return false;
        }

        if (outfit == ThumbnailOutfit.NoEquipment && StripEquipment() is { } failedSlot)
        {
            glamourer.ApplyState(state, GlamourerService.LocalPlayer, GlamourerService.PreviewFlags);
            return Refuse($"Couldn't remove the {failedSlot} for the thumbnail without equipment.");
        }

        design      = target;
        this.manual = manual;
        snapshot    = state;
        restored    = false;
        fileName    = null;
        cts         = new CancellationTokenSource();
        // Time of day and weather change while the design loads and the camera moves.
        scene.Apply(config);
        Plugin.Log.Information($"Thumbnail: applied {target.Name} ({(outfit == ThumbnailOutfit.NoEquipment ? "without equipment" : "regular")}), waiting for it to load.");
        readySince    = null;
        drawnSince    = null;
        warnedPending = false;
        lastReady     = false;
        stabilized = false;
        stableTask = null;
        Enter(Stage.WaitingForLoad);
        return true;
    }

    private static readonly ApiEquipSlot[] GearSlots =
    [
        ApiEquipSlot.Head, ApiEquipSlot.Body, ApiEquipSlot.Hands, ApiEquipSlot.Legs, ApiEquipSlot.Feet,
        ApiEquipSlot.Ears, ApiEquipSlot.Neck, ApiEquipSlot.Wrists, ApiEquipSlot.RFinger, ApiEquipSlot.LFinger,
    ];

    /// <summary>
    /// Empty every armour and accessory slot and the glasses on the player (temporary manual changes, undone by the
    /// snapshot restore). Weapons stay: Glamourer can't empty the main hand. Returns the slot that failed, or null.
    /// </summary>
    private string? StripEquipment()
    {
        foreach (var slot in GearSlots)
        {
            if (glamourer.SetItem(GlamourerService.LocalPlayer, slot, 0, [0, 0]) is not (GlamourerApiEc.Success or GlamourerApiEc.NothingDone))
                return slot.ToString();
        }

        if (glamourer.SetBonusItem(GlamourerService.LocalPlayer, ApiBonusSlot.Glasses, 0) is not (GlamourerApiEc.Success or GlamourerApiEc.NothingDone))
            return "glasses";

        return null;
    }

    // ---------------------------------------------------------------- per frame

    private void Enter(Stage next)
    {
        stage      = next;
        frames     = 0;
        stageStart = DateTime.UtcNow;
    }

    private void Tick(IFramework _)
    {
        if (stage == Stage.Idle)
            return;

        try
        {
            scene.Hold();
            Step();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Thumbnail capture failed.");
            Finish("Something went wrong while making the thumbnail. See /xllog for details.");
        }
    }

    private void Step()
    {
        // Until the frame is captured, the game state must stay suitable (no combat, zoning, cutscenes ...).
        if ((stage is Stage.WaitingForLoad or Stage.PositioningCamera or Stage.Framing or Stage.HidingUi or Stage.MeteringLight or Stage.Stabilizing)
         && CaptureGuards.ConditionRefusal() is { } refusal)
        {
            Finish(refusal);
            return;
        }

        switch (stage)
        {
            case Stage.WaitingForLoad:    WaitForLoad(); break;
            case Stage.PositioningCamera: PositionCamera(); break;
            case Stage.Framing:           break; // the overlay calls Capture or Cancel
            case Stage.HidingUi:          camera.Hold(); HideUi(); break;
            case Stage.MeteringLight:     camera.Hold(); MeterLight(); break;
            case Stage.Stabilizing:       camera.Hold(); Stabilize(); break;
            case Stage.Capturing:         camera.Hold(); WaitForCapture(); break;
            case Stage.Saving:         WaitForSave(); break;
        }
    }

    private void WaitForLoad()
    {
        var now = DateTime.UtcNow;
        if (now - stageStart > LoadTimeout)
        {
            Finish("Your character took too long to load the design. "
              + "On a slow PC, raise \"Extra wait before the shot\" in Clothier's settings.");
            return;
        }

        // Ready = drawn, no redraw pending, and no gear model files still loading. It has to stay that way for a
        // while (in time, not just frames, so slow PCs get the same wait), and not before the redraw had a chance to start.
        CaptureGuards.PlayerLoadState(out var drawn, out var modelsPending, out var filesPending);
        if (drawn != lastReady || modelsPending != lastModelsPending || filesPending != lastFilesPending)
        {
            Plugin.Log.Debug($"Thumbnail: load state drawn={drawn}, models pending 0x{modelsPending:X}, files pending 0x{filesPending:X}.");
            (lastReady, lastModelsPending, lastFilesPending) = (drawn, modelsPending, filesPending);
        }

        if (!drawn)
        {
            frames      = 0;
            readySince  = null;
            drawnSince  = null;
            return;
        }

        // Safety net: if the "loads pending" flags never clear while the character is drawn, don't wait on them forever.
        drawnSince ??= now;
        var loading = modelsPending != 0 || filesPending != 0;
        if (loading && now - drawnSince > PendingGiveUp)
        {
            if (!warnedPending)
                Plugin.Log.Warning($"Thumbnail: model load flags stayed set (0x{modelsPending:X} / 0x{filesPending:X}) for {PendingGiveUp.TotalSeconds:0} s; ignoring them.");
            warnedPending = true;
            loading       = false;
        }

        if (loading)
        {
            frames     = 0;
            readySince = null;
            return;
        }

        ++frames;
        readySince ??= now;
        var minimumWait = MinLoadWait + TimeSpan.FromSeconds(Math.Clamp(config.ThumbnailExtraWait, 0f, 10f));
        if (frames < ReadyFramesNeeded || now - readySince < ReadyTimeNeeded || now - stageStart < minimumWait)
            return;

        Plugin.Log.Debug($"Thumbnail: design loaded after {(now - stageStart).TotalSeconds:0.0} s.");
        if (manual)
        {
            Enter(Stage.Framing);
            return;
        }

        // Take over the camera only now: a redraw can move or turn the character.
        if (!camera.Save() || !camera.Begin(config.ThumbnailFill, config.ThumbnailTopMargin))
        {
            Finish("The game camera isn't available right now.");
            return;
        }

        Enter(Stage.PositioningCamera);
    }

    private void PositionCamera()
    {
        switch (camera.Step())
        {
            case ThumbnailCamera.Progress.Working:
                return;
            case ThumbnailCamera.Progress.Failed:
                Finish("Couldn't frame your character. Make sure nothing blocks the camera in front of them.");
                return;
        }

        // Best fit: if the square ended up a little too large, shrink it to the screen instead of failing.
        if (CaptureGuards.CharacterSquare(config.ThumbnailFill, config.ThumbnailTopMargin, out var reason, bestFit: true) is not { } square)
        {
            Finish($"Couldn't frame your character. {reason}");
            return;
        }

        rect = square;
        Enter(Stage.HidingUi);
    }

    private void HideUi()
    {
        if (frames == 0 && !Plugin.GameGui.GameUiHidden)
        {
            CaptureGuards.SetGameUiVisible(false);
            uiHiddenByUs = true;
        }

        if (++frames <= HiddenFramesNeeded)
            return;

        // Give a changed sky and light time to settle before measuring or capturing.
        if (scene.IsActive && DateTime.UtcNow - scene.AppliedAt < SceneSettle)
            return;

        // With the HUD gone, measure the lighting first (if enabled), then take the shot.
        if (config.ThumbnailBrighten && lighting.TryGetLevel(out var current, out var min, out var max))
            StartMetering(current, min, max);
        else
            BeginCapture();
    }

    // ---------------------------------------------------------------- light metering

    // A Character Lighting change takes a moment to reach the rendered frame, and a screen read may return a frame
    // from before the change. So after each change the meter keeps reading until the brightness stops moving.
    private enum MeterStep { MeasureBase, SettleProbe, SettleFinal }

    private const float TargetBand      = 0.06f;
    private const float MinUsefulChange = 0.02f;
    private const float StableDelta     = 0.01f;  // two readings this close in a row: the light has settled
    private static readonly TimeSpan MeterTimeout   = TimeSpan.FromSeconds(3);    // one screen read
    private static readonly TimeSpan MeterMinSettle = TimeSpan.FromSeconds(0.5);  // after a change, before reading
    private static readonly TimeSpan MeterMaxSettle = TimeSpan.FromSeconds(2.5);  // give up waiting for it to settle

    private MeterStep    meterStep;
    private Task<float>? meterTask;
    private DateTime     meterStart;
    private DateTime     settleStart;
    private float?       lastReading;
    private bool         meterBlind;          // metering failed: just wait, don't read
    private bool         lightingReapplied;   // the pre-capture check already re-set the level once
    private uint         levelBase, levelProbe, levelMin;
    private float        brightnessBase;

    private void StartMetering(uint current, uint min, uint max)
    {
        levelBase = current;
        var cap   = (uint)Math.Round(min + (max - min) * Math.Clamp(config.ThumbnailLightLevel, 0f, 1f));
        // The probe goes the way the first measurement asks for: up to the cap, or down to the minimum.
        levelProbe        = cap;
        levelMin          = min;
        meterBlind        = false;
        lightingReapplied = false;
        meterStep         = MeterStep.MeasureBase;
        StartMeasure();
        Enter(Stage.MeteringLight);
    }

    private void StartMeasure()
    {
        meterTask  = LightMeter.MeasureAsync(LightMeter.BodyColumn(rect, config.ThumbnailFill), cts!.Token);
        meterStart = DateTime.UtcNow;
    }

    /// <summary> The level was just changed: wait, then read until the brightness is stable. </summary>
    private void BeginSettle(MeterStep step)
    {
        meterStep   = step;
        meterTask   = null;
        lastReading = null;
        settleStart = DateTime.UtcNow;
        if (stage != Stage.MeteringLight)
            Enter(Stage.MeteringLight);
    }

    private void MeterLight()
    {
        var now = DateTime.UtcNow;
        if (meterTask is null)
        {
            // Settling: no reading before the minimum wait.
            if (now - settleStart < MeterMinSettle)
                return;

            if (meterBlind)
            {
                BeginCapture();
                return;
            }

            StartMeasure();
            return;
        }

        if (!meterTask.IsCompleted)
        {
            if (now - meterStart > MeterTimeout)
                MeterFailed(null);
            return;
        }

        var task = meterTask;
        meterTask = null;
        if (!task.IsCompletedSuccessfully)
        {
            MeterFailed(task.Exception);
            return;
        }

        var reading = task.Result;
        var target  = Math.Clamp(config.ThumbnailTargetBrightness, 0.1f, 0.9f);
        if (meterStep == MeterStep.MeasureBase)
        {
            brightnessBase = reading;
            if (MathF.Abs(brightnessBase - target) <= TargetBand)
            {
                Plugin.Log.Information($"Thumbnail lighting: brightness {brightnessBase:0.00} at level {levelBase} is within target {target:0.00}; no change.");
                BeginCapture();
                return;
            }

            if (brightnessBase > target)
                levelProbe = levelMin;
            if (levelProbe == levelBase)
            {
                Plugin.Log.Information($"Thumbnail lighting: brightness {brightnessBase:0.00} at level {levelBase}, already at the limit; no change.");
                BeginCapture();
                return;
            }

            lighting.SetLevel(levelProbe);
            BeginSettle(MeterStep.SettleProbe);
            return;
        }

        // Settling: keep reading until two readings in a row agree, or until it takes too long.
        var stable   = lastReading is { } previous && MathF.Abs(reading - previous) < StableDelta;
        var timedOut = now - settleStart > MeterMaxSettle;
        lastReading  = reading;
        if (!stable && !timedOut)
        {
            StartMeasure();
            return;
        }

        if (meterStep == MeterStep.SettleFinal)
        {
            Plugin.Log.Information($"Thumbnail lighting: settled at {reading:0.00}{(stable ? string.Empty : " (still changing, capturing anyway)")}.");
            BeginCapture();
            return;
        }

        // Probe settled: interpolate between the two (level, brightness) points.
        var brightnessProbe = reading;
        uint chosen;
        if (MathF.Abs(brightnessProbe - brightnessBase) < MinUsefulChange)
        {
            Plugin.Log.Warning($"Thumbnail lighting: changing Character Lighting from {levelBase} to {levelProbe} didn't change the "
              + $"brightness ({brightnessBase:0.00} → {brightnessProbe:0.00}{(stable ? string.Empty : ", not settled")}); keeping your own lighting.");
            chosen = levelBase;
            lighting.Restore();
        }
        else
        {
            var t  = Math.Clamp((target - brightnessBase) / (brightnessProbe - brightnessBase), 0f, 1f);
            chosen = (uint)Math.Round(levelBase + t * ((float)levelProbe - levelBase));
            lighting.SetLevel(chosen);
        }

        Plugin.Log.Information($"Thumbnail lighting: {brightnessBase:0.00} at level {levelBase}, {brightnessProbe:0.00} at {levelProbe}; "
          + $"target {target:0.00} → level {chosen}.");
        if (chosen == levelProbe)
        {
            // Already at that level and settled: no need to wait again.
            BeginCapture();
            return;
        }

        BeginSettle(MeterStep.SettleFinal);
    }

    /// <summary> Metering didn't work: keep the player's own lighting and take the shot once it is back. </summary>
    private void MeterFailed(Exception? exception)
    {
        Plugin.Log.Warning(exception, $"Thumbnail lighting: measuring failed ({(exception is null ? "timed out" : "error")}); keeping your own Character Lighting.");
        lighting.Restore();
        meterBlind = true;
        BeginSettle(MeterStep.SettleFinal);
    }

    /// <summary>
    /// Right before the shot: if the level Clothier set was changed back by something else, set it again and let it
    /// settle once more. Returns true when the shot has to wait.
    /// </summary>
    private bool LightingNeedsReapply()
    {
        if (lighting.Expected is not { } expected || lighting.IsApplied() || lightingReapplied || meterBlind)
            return false;

        Plugin.Log.Warning($"Thumbnail lighting: Character Lighting was reset before the capture; setting it to {expected} again.");
        lightingReapplied = true;
        lighting.SetLevel(expected);
        BeginSettle(MeterStep.SettleFinal);
        return true;
    }

    // ---------------------------------------------------------------- stabilizing

    // Last check before the shot: the character's brightness must stop changing (textures still sharpening,
    // gear still appearing on a slow PC). Two readings this far apart and this close count as stable.
    private static readonly TimeSpan StableGap     = TimeSpan.FromSeconds(0.25);
    private static readonly TimeSpan StableMaxWait = TimeSpan.FromSeconds(4);
    private const float              StableLuma    = 0.01f;

    private bool         stabilized;
    private Task<float>? stableTask;
    private float?       stableLast;
    private DateTime     stableStart, stableNext;

    private void StartStabilizing()
    {
        stableTask  = null;
        stableLast  = null;
        stableStart = DateTime.UtcNow;
        stableNext  = stableStart;
        Enter(Stage.Stabilizing);
    }

    private void Stabilize()
    {
        var now = DateTime.UtcNow;
        if (now - stableStart > StableMaxWait)
        {
            Plugin.Log.Debug("Thumbnail: the picture was still changing after 4 s; capturing anyway.");
            Stabilized();
            return;
        }

        if (stableTask is null)
        {
            if (now >= stableNext)
                stableTask = LightMeter.MeasureAsync(LightMeter.BodyColumn(rect, config.ThumbnailFill), cts!.Token);
            return;
        }

        if (!stableTask.IsCompleted)
            return;

        var task = stableTask;
        stableTask = null;
        if (!task.IsCompletedSuccessfully)
        {
            // Can't read the frame: don't hold the shot up over it.
            Plugin.Log.Debug(task.Exception, "Thumbnail: stability check failed; capturing anyway.");
            Stabilized();
            return;
        }

        var reading = task.Result;
        if (stableLast is { } previous && MathF.Abs(reading - previous) < StableLuma)
        {
            Plugin.Log.Debug($"Thumbnail: picture stable after {(now - stableStart).TotalSeconds:0.0} s.");
            Stabilized();
            return;
        }

        stableLast = reading;
        stableNext = now + StableGap;
    }

    private void Stabilized()
    {
        stabilized = true;
        BeginCapture();
    }

    // ---------------------------------------------------------------- capture

    private void BeginCapture()
    {
        if (LightingNeedsReapply())
            return;

        if (!stabilized)
        {
            StartStabilizing();
            return;
        }

        var viewport = CaptureGuards.Viewport();
        var uv0      = Vector2.Clamp((rect.Min - viewport.Min) / viewport.Size, Vector2.Zero, Vector2.One);
        var uv1      = Vector2.Clamp((rect.Max - viewport.Min) / viewport.Size, Vector2.Zero, Vector2.One);
        if (uv1.X - uv0.X <= 0 || uv1.Y - uv0.Y <= 0)
        {
            Finish("The capture area is empty.");
            return;
        }

        Plugin.Log.Debug($"Thumbnail: capturing {rect.Min} - {rect.Max}.");
        captureArgs = new ImGuiViewportTextureArgs
        {
            ViewportId            = ImGuiHelpers.MainViewport.ID,
            TakeBeforeImGuiRender = true, // no plugin windows, including Clothier's own overlay
            KeepTransparency      = false,
            Uv0                   = uv0,
            Uv1                   = uv1,
        };
        captureRetried = false;
        StartCaptureTask();
    }

    private void StartCaptureTask()
    {
        captureTask = Plugin.TextureProvider.CreateFromImGuiViewportAsync(captureArgs!.Value, "Clothier thumbnail capture", cts!.Token);
        Enter(Stage.Capturing);
    }

    private void WaitForCapture()
    {
        if (captureTask is not { IsCompleted: true } task)
        {
            if (DateTime.UtcNow - stageStart > CaptureTimeout)
                RetryCaptureOr("The screen capture didn't complete.", null);
            return;
        }

        if (!task.IsCompletedSuccessfully)
        {
            RetryCaptureOr("The screen capture failed. See /xllog for details.", task.Exception);
            return;
        }

        captureTask = null;

        // The frame is taken: give the player back their UI, camera, lighting, time, weather and appearance straight away.
        ShowUi();
        camera.Restore();
        scene.Restore();
        lighting.Restore();
        Restore();

        var encoder = PickEncoder();
        fileName = ThumbnailStore.NewFileName(design!.Id, encoder.Extension);
        saveTask = SaveAsync(task.Result, encoder, store.PathOf(fileName), store.PathOf(ThumbnailStore.SmallNameOf(fileName)), cts!.Token);
        Enter(Stage.Saving);
    }

    /// <summary> The capture failed or stalled: try once more with the UI still hidden, then give up. </summary>
    private void RetryCaptureOr(string error, Exception? exception)
    {
        Plugin.Log.Warning(exception, $"Thumbnail: screen capture attempt failed ({(exception is null ? "timed out" : "error")})"
          + (captureRetried ? "; giving up." : "; retrying once."));

        // A stalled task may still finish later; free its texture then.
        DisposeLate(captureTask);
        captureTask = null;

        if (captureRetried)
        {
            Finish(error);
            return;
        }

        captureRetried = true;
        StartCaptureTask();
    }

    private static void DisposeLate(Task<IDalamudTextureWrap>? task)
        => task?.ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully)
                t.Result.Dispose();
        }, TaskScheduler.Default);

    private void WaitForSave()
    {
        if (saveTask is not { IsCompleted: true } task)
            return;

        saveTask = null;
        if (!task.IsCompletedSuccessfully)
        {
            Plugin.Log.Error(task.Exception, "Thumbnail: saving the image failed.");
            TryDeleteFile(fileName);
            Finish("Saving the thumbnail failed. See /xllog for details.");
            return;
        }

        store.Set(design!.Id, fileName!);
        Finish(null);
    }

    /// <summary> The image format to save in: JPEG (photo-like renders compress far better), else PNG. </summary>
    private readonly record struct ThumbnailEncoder(Guid Container, string Extension, bool IsJpeg);

    private static ThumbnailEncoder PickEncoder()
    {
        var encoders = Plugin.TextureReadbackProvider.GetSupportedImageEncoderInfos().ToList();
        var jpeg = encoders.FirstOrDefault(e => e.Extensions.Any(x => x.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                                                                  || x.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)));
        if (jpeg is not null)
            return new ThumbnailEncoder(jpeg.ContainerGuid, ".jpg", true);

        var png = encoders.FirstOrDefault(e => e.Extensions.Any(x => x.Equals(".png", StringComparison.OrdinalIgnoreCase)))
         ?? throw new InvalidOperationException("No JPEG or PNG encoder is available.");
        return new ThumbnailEncoder(png.ContainerGuid, ".png", false);
    }

    /// <summary> Saves the capture twice: <see cref="LargeSize"/> for the preview and <see cref="SmallSize"/> for the grid. </summary>
    private static async Task SaveAsync(IDalamudTextureWrap captured, ThumbnailEncoder encoder, string largePath, string smallPath,
        CancellationToken token)
    {
        System.Collections.Generic.Dictionary<string, object>? props = encoder.IsJpeg ? new() { ["ImageQuality"] = 0.9f } : null;

        // The first resize takes ownership of the capture; the large wrap is kept open to make the small copy from.
        var large = await Plugin.TextureProvider.CreateFromExistingTextureAsync(captured,
            new TextureModificationArgs { NewWidth = LargeSize, NewHeight = LargeSize }, false, "Clothier thumbnail", token);
        try
        {
            var small = await Plugin.TextureProvider.CreateFromExistingTextureAsync(large,
                new TextureModificationArgs { NewWidth = SmallSize, NewHeight = SmallSize }, true, "Clothier thumbnail (grid)", token);
            await Plugin.TextureReadbackProvider.SaveToFileAsync(small, encoder.Container, smallPath, props, false, token);
            await Plugin.TextureReadbackProvider.SaveToFileAsync(large, encoder.Container, largePath, props, true, token);
        }
        finally
        {
            large.Dispose();
        }
    }

    // ---------------------------------------------------------------- finish

    /// <summary> Always runs at the end: show the UI, restore the player, clean up, and say what happened. </summary>
    private void Finish(string? error, bool cancelled = false)
    {
        var name     = design?.Name ?? "the design";
        var designId = design?.Id ?? Guid.Empty;
        if (error is not null)
            Plugin.Log.Warning($"Thumbnail for {name} failed during {stage}: {error} Camera: {camera.LastMeasurement}.");

        ShowUi();
        try
        {
            camera.Restore();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Thumbnail: could not restore the camera.");
        }

        scene.Restore();

        lighting.Restore();
        var restoreFailed = !Restore();

        cts?.Cancel();
        cts?.Dispose();
        cts = null;

        // A capture still in flight finishes later; free its texture then.
        DisposeLate(captureTask);
        captureTask = null;
        captureArgs = null;
        meterTask   = null;

        // A save still in flight is cancelled; drop its file if it got written anyway.
        if (saveTask is { } saving)
        {
            var orphan = fileName;
            saving.ContinueWith(_ => TryDeleteFile(orphan), TaskScheduler.Default);
        }

        saveTask = null;
        design   = null;
        snapshot = null;
        fileName = null;
        Enter(Stage.Idle);

        var restoreNote = restoreFailed ? " Your appearance could not be restored; use Glamourer to revert it." : string.Empty;
        if (quiet)
        {
            // Only a failed restore is worth interrupting a batch for.
            if (restoreFailed)
                Notify.Warning(restoreNote.Trim());
        }
        else if (error is not null)
            Notify.Warning($"No thumbnail for {name}: {error}{restoreNote}");
        else if (cancelled)
        {
            if (restoreFailed)
                Notify.Warning(restoreNote.Trim());
        }
        else
            Notify.Success($"Thumbnail saved for {name}.{restoreNote}");

        quiet = false;
        try
        {
            Finished?.Invoke(designId, error ?? (cancelled ? "Cancelled" : null));
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Thumbnail: a Finished handler failed.");
        }
    }

    private void ShowUi()
    {
        if (!uiHiddenByUs)
            return;

        uiHiddenByUs = false;
        try
        {
            CaptureGuards.SetGameUiVisible(true);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Thumbnail: could not show the game UI again.");
        }
    }

    /// <summary> Put the player's original appearance back, once. Returns false if that failed. </summary>
    private bool Restore()
    {
        if (restored || snapshot is null)
            return true;

        restored = true;
        // Drop the design's dyes first, so only the snapshot's own come back.
        glamourer.PrepareApply(GlamourerService.LocalPlayer);
        var result = glamourer.ApplyState(snapshot, GlamourerService.LocalPlayer, GlamourerService.PreviewFlags);
        return result is global::Glamourer.Api.Enums.GlamourerApiEc.Success or global::Glamourer.Api.Enums.GlamourerApiEc.NothingDone;
    }

    private void TryDeleteFile(string? name)
    {
        if (name is null)
            return;

        try
        {
            File.Delete(store.PathOf(name));
            File.Delete(store.PathOf(ThumbnailStore.SmallNameOf(name)));
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"Thumbnail: could not delete {name}.");
        }
    }
}
