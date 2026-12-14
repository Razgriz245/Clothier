using System;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using GameCamera = FFXIVClientStructs.FFXIV.Client.Game.Camera;

namespace Clothier.Thumbnails;

/// <summary>
/// Moves the game camera for an automatic thumbnail, in a few smooth, eased moves:
/// 1. turn to the character's front, slightly above eye level;
/// 2. zoom to a distance worked out from one measurement, so the capture square fills most of the screen;
/// 3. at most one small correction.
/// The camera's orbit point stays where the game puts it (near the head); the capture square doesn't have to be
/// centred, only on screen, because the crop takes it from wherever it is. The original camera is always put back.
/// </summary>
public sealed unsafe class ThumbnailCamera
{
    public enum Progress { Working, Settled, Failed }

    private enum Phase { Facing, Zooming, Correcting }

    private const float MoveSeconds      = 0.35f;
    private const int   SettleFrames     = 3;      // frames to wait after a move before measuring
    private const float ElevationDegrees = 8f;     // camera this far above horizontal, looking slightly down
    private const float EdgeMargin       = 0.05f;  // share of the screen height kept free at the top and bottom
    private const float MaxSquare        = 0.9f;   // largest square side, as a share of the shorter screen side
    private const float CorrectionNeeded = 0.08f;  // only correct the zoom if it is off by more than this
    private const int   MaxBackOffs      = 3;

    // The camera as the player left it.
    private bool  saved;
    private float distance, interpDistance, dirH, dirV;

    // The current eased move.
    private float    fromDistance, fromH, fromV;
    private float    toDistance, toH, toV;
    private DateTime moveStart;
    private bool     moving;
    private int      settle;

    private Phase phase;
    private float pitchSign;
    private bool  pitchChecked;
    private int   backOffs;
    private float imageFill;
    private float topMargin;

    /// <summary> The last measurement, for the log. </summary>
    public string LastMeasurement { get; private set; } = "none";

    private static GameCamera* Active()
    {
        var manager = CameraManager.Instance();
        return manager == null ? null : manager->GetActiveCamera();
    }

    /// <summary> Remember the current camera. Returns false if there is no camera to control. </summary>
    public bool Save()
    {
        var camera = Active();
        if (camera == null)
            return false;

        distance       = camera->Distance;
        interpDistance = camera->InterpDistance;
        dirH           = camera->DirH;
        dirV           = camera->DirV;
        saved          = true;
        return true;
    }

    /// <summary> Put the camera back as it was. Safe to call more than once. </summary>
    public void Restore()
    {
        if (!saved)
            return;

        saved = false;
        var camera = Active();
        if (camera == null)
            return;

        camera->Distance       = distance;
        camera->InterpDistance = interpDistance;
        camera->DirH           = dirH;
        camera->DirV           = dirV;
    }

    /// <summary> Start moving to the character's front, slightly above eye level. </summary>
    /// <param name="imageFill"> Share of the thumbnail's height the portrait takes up. </param>
    /// <param name="margin"> Space above the head, as a share of the portrait height. </param>
    public bool Begin(float imageFill, float margin)
    {
        var camera = Active();
        if (!saved || camera == null || Plugin.ObjectTable.LocalPlayer is not { } player
         || CaptureGuards.CameraPosition() is not { } position)
            return false;

        this.imageFill = Math.Clamp(imageFill, 0.3f, 1f);
        topMargin      = margin;
        backOffs       = 0;
        pitchChecked   = false;
        LastMeasurement = "none";

        // Yaw: the game's convention, learned from where the camera is now relative to its DirH.
        var toCamera = position - player.Position;
        var yawOffset = MathF.Atan2(toCamera.X, toCamera.Z) - camera->DirH;
        var targetH   = Wrap(player.Rotation - yawOffset);

        // Pitch: learn how DirV relates to the camera's real elevation, if the current state tells us.
        var elevation = Elevation();
        pitchSign = MathF.Abs(camera->DirV) > 0.05f && elevation is { } e && MathF.Abs(e) > 0.02f
            ? MathF.Sign(e * camera->DirV)
            : -1f;

        phase = Phase.Facing;
        StartMove(camera->Distance, targetH, PitchFor(camera));
        return true;
    }

    /// <summary> Keep writing Clothier's camera values, so mouse input or the auto-camera can't move the shot. </summary>
    public void Hold()
    {
        if (!saved)
            return;

        var camera = Active();
        if (camera == null)
            return;

        var t = moving ? Ease(Math.Clamp((float)(DateTime.UtcNow - moveStart).TotalSeconds / MoveSeconds, 0f, 1f)) : 1f;
        if (moving && t >= 1f)
            moving = false;

        var d = fromDistance + (toDistance - fromDistance) * t;
        camera->Distance       = d;
        camera->InterpDistance = d;
        camera->DirH           = Wrap(fromH + Wrap(toH - fromH) * t);
        camera->DirV           = fromV + (toV - fromV) * t;
    }

    /// <summary> One frame of positioning. </summary>
    public Progress Step()
    {
        Hold();
        if (moving || ++settle < SettleFrames)
            return Progress.Working;

        var camera = Active();
        if (camera == null)
            return Fail("the camera disappeared");

        // After the first move, make sure the camera really is above the character, not below.
        if (phase == Phase.Facing && !pitchChecked)
        {
            pitchChecked = true;
            if (Elevation() is { } e && e < 0)
            {
                pitchSign = -pitchSign;
                StartMove(toDistance, toH, PitchFor(camera));
                return Progress.Working;
            }
        }

        if (CaptureGuards.MeasurePortrait(topMargin) is not { } portrait)
            return Fail("your character isn't available");

        var viewport = CaptureGuards.Viewport();
        var height   = viewport.Size.Y;
        var top      = (portrait.Rect.Min.Y - viewport.Min.Y) / height;
        var side     = MathF.Max(portrait.Rect.Size.Y / imageFill, portrait.Rect.Size.X * 1.05f) / height;
        LastMeasurement = $"top {top:0.00}, square {side:0.00} of screen height, distance {toDistance:0.00}, "
          + $"elevation {(Elevation() is { } el ? el * 180 / MathF.PI : float.NaN):0.0}°, on screen {portrait.OnScreen}";

        // Something is behind the camera or far off: back out and measure again.
        if (!portrait.OnScreen && (side > 1.5f || top < -0.5f || top > 1.5f))
        {
            if (++backOffs > MaxBackOffs)
                return Fail("your character couldn't be brought on screen");

            StartMove(Math.Clamp(toDistance * 1.5f, MinDistance(camera), camera->MaxDistance), toH, toV);
            return Progress.Working;
        }

        var k = ZoomFactor(top, side, MathF.Min(viewport.Size.X, viewport.Size.Y) / height);
        switch (phase)
        {
            case Phase.Facing:
                phase = Phase.Zooming;
                return ZoomBy(camera, k);
            case Phase.Zooming when MathF.Abs(k - 1) > CorrectionNeeded:
                phase = Phase.Correcting;
                return ZoomBy(camera, k);
            default:
                Plugin.Log.Debug($"Thumbnail camera in place: {LastMeasurement}.");
                return Progress.Settled;
        }
    }

    /// <summary>
    /// How much bigger (k &gt; 1) or smaller the picture should get. Screen positions scale around the screen centre
    /// (the camera's orbit point) roughly with 1/distance; pick the largest k that keeps the square on screen.
    /// </summary>
    private static float ZoomFactor(float top, float side, float shortSide)
    {
        var k = MaxSquare * shortSide / side;                            // square size
        if (top < 0.5f)
            k = MathF.Min(k, (0.5f - EdgeMargin) / (0.5f - top));        // square top stays below the top edge
        var below = top - 0.5f + side;
        if (below > 0)
            k = MathF.Min(k, (0.5f - EdgeMargin) / below);               // square bottom stays above the bottom edge
        return Math.Clamp(k, 0.1f, 10f);
    }

    private Progress ZoomBy(GameCamera* camera, float k)
    {
        var target = Math.Clamp(toDistance / k, MinDistance(camera), camera->MaxDistance);
        if (MathF.Abs(target - toDistance) < 0.01f)
        {
            Plugin.Log.Debug($"Thumbnail camera in place: {LastMeasurement}.");
            return Progress.Settled;
        }

        StartMove(target, toH, toV);
        return Progress.Working;
    }

    private Progress Fail(string why)
    {
        Plugin.Log.Warning($"Thumbnail camera: {why}. Last measurement: {LastMeasurement}.");
        return Progress.Failed;
    }

    private void StartMove(float targetDistance, float targetH, float targetV)
    {
        var camera = Active();
        if (camera != null)
        {
            fromDistance = camera->Distance;
            fromH        = camera->DirH;
            fromV        = camera->DirV;
        }

        toDistance = targetDistance;
        toH        = targetH;
        toV        = targetV;
        moveStart  = DateTime.UtcNow;
        moving     = true;
        settle     = 0;
    }

    private float PitchFor(GameCamera* camera)
        => Math.Clamp(pitchSign * ElevationDegrees * MathF.PI / 180f, camera->DirVMin, camera->DirVMax);

    /// <summary> Stay out of first person, which the game switches to near the minimum distance. </summary>
    private static float MinDistance(GameCamera* camera)
        => camera->MinDistance + 0.2f;

    /// <summary> The camera's angle above (positive) or below its orbit point, in radians. </summary>
    private static float? Elevation()
    {
        var camera = Active();
        if (camera == null)
            return null;

        Vector3 position = camera->CameraBase.SceneCamera.Position;
        Vector3 lookAt   = camera->CameraBase.SceneCamera.LookAtVector;
        var offset       = position - lookAt;
        var horizontal   = MathF.Sqrt(offset.X * offset.X + offset.Z * offset.Z);
        return horizontal < 1e-3f && MathF.Abs(offset.Y) < 1e-3f ? null : MathF.Atan2(offset.Y, horizontal);
    }

    private static float Ease(float t)
        => t * t * (3 - 2 * t);

    private static float Wrap(float angle)
    {
        while (angle > MathF.PI)
            angle -= 2 * MathF.PI;
        while (angle < -MathF.PI)
            angle += 2 * MathF.PI;
        return angle;
    }
}
