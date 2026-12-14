using System;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Utility;
using CameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;
using CharacterBase = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase;
using ObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;
using FFXIVClientStructs.FFXIV.Client.UI;
using Character = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace Clothier.Thumbnails;

/// <summary> A rectangle in ImGui screen coordinates. </summary>
public readonly record struct ScreenRect(Vector2 Min, Vector2 Max)
{
    public Vector2 Size   => Max - Min;
    public Vector2 Center => (Min + Max) / 2;

    public static ScreenRect Square(Vector2 center, float side)
        => new(center - new Vector2(side / 2), center + new Vector2(side / 2));
}

/// <summary> The waist-to-head portrait of the local player as projected on screen. </summary>
/// <param name="Rect"> Screen rectangle of the portrait, including the space above the head. </param>
/// <param name="OnScreen"> Whether all of it is in front of the camera and inside the screen. </param>
public readonly record struct Portrait(ScreenRect Rect, bool OnScreen);

/// <summary> The checks that decide whether a thumbnail can be taken, and the game reads they need. </summary>
public static unsafe class CaptureGuards
{
    /// <summary> Below this many pixels on screen, the grid's 256px copy gets blurry (the 512px preview is upscaled, as before). </summary>
    private const float SharpSide = ThumbnailCapture.SmallSize;

    // Skeleton-based measurements. The head bone sits at the base of the skull; the top of the head is this many
    // neck-to-head bone lengths above it. The portrait's lower edge sits a little below the waist bone.
    private const float HeadTopFactor  = 2.2f;
    private const float BelowWaist     = 0.12f; // fraction of the waist-to-head-top distance
    private const float ShoulderFactor = 1.6f;  // clavicle half-span → half-width including the arms

    // Fallbacks when the skeleton can't be read, as fractions of the character's height.
    private const float FallbackBottom    = 0.45f;
    private const float FallbackHalfWidth = 0.2f;

    /// <summary> Why a thumbnail can't be taken right now, or null if the game state allows one. </summary>
    public static string? ConditionRefusal()
    {
        if (!Plugin.ClientState.IsLoggedIn || Plugin.ObjectTable.LocalPlayer is null)
            return "Log in to make a thumbnail.";
        if (Plugin.ClientState.IsGPosing)
            return "Can't make a thumbnail in group pose.";

        var c = Plugin.Condition;
        if (c[ConditionFlag.Mounted] || c[ConditionFlag.RidingPillion])
            return "Can't make a thumbnail while mounted. Dismount first.";
        if (c[ConditionFlag.InCombat])
            return "Can't make a thumbnail in combat.";
        if (c[ConditionFlag.OccupiedInCutSceneEvent] || c[ConditionFlag.WatchingCutscene] || c[ConditionFlag.WatchingCutscene78])
            return "Can't make a thumbnail during a cutscene.";
        if (c[ConditionFlag.BetweenAreas] || c[ConditionFlag.BetweenAreas51])
            return "Can't make a thumbnail while changing areas.";

        return null;
    }

    /// <summary> The main viewport's position and size in ImGui screen coordinates. </summary>
    public static ScreenRect Viewport()
    {
        var vp = ImGuiHelpers.MainViewport;
        return new ScreenRect(vp.Pos, vp.Pos + vp.Size);
    }

    /// <summary>
    /// The square to capture: the portrait's top edge at the square's top, the portrait taking
    /// <paramref name="fill"/> of its height (the rest shows more of the legs), centred horizontally.
    /// Null with a reason if the portrait isn't fully on screen or the square doesn't fit on screen.
    /// A non-null square may still come with a hint in <paramref name="reason"/> (too small to be sharp).
    /// </summary>
    /// <param name="bestFit"> If the square is too large for the screen, shrink it to fit instead of refusing. </param>
    public static ScreenRect? CharacterSquare(float fill, float topMargin, out string? reason, bool bestFit = false)
    {
        reason = null;
        if (MeasurePortrait(topMargin) is not { } portrait)
        {
            reason = "Your character isn't available right now.";
            return null;
        }

        if (!portrait.OnScreen)
        {
            reason = "Your character's head and upper body must be on screen.";
            return null;
        }

        var viewport = Viewport();
        var rect     = portrait.Rect;
        var side     = MathF.Max(rect.Size.Y / Math.Clamp(fill, 0.3f, 1f), rect.Size.X * 1.05f);
        var largest = MathF.Min(viewport.Size.X, viewport.Size.Y);
        if (side > largest && bestFit)
        {
            Plugin.Log.Debug($"Thumbnail: square {side:0} px shrunk to the screen ({largest:0} px).");
            side = largest;
        }
        else if (side > largest)
        {
            reason = "Your character is too large on screen for this framing. Zoom the camera out a little.";
            return null;
        }

        if (side < SharpSide)
            reason = "Your character is small on screen; zoom in for a sharper thumbnail.";

        var min    = new Vector2(rect.Center.X - side / 2, rect.Min.Y);
        var square = new ScreenRect(min, min + new Vector2(side));

        // Keep the square inside the screen; it fits, so shifting it is enough.
        var shift = Vector2.Zero;
        if (square.Min.X < viewport.Min.X) shift.X = viewport.Min.X - square.Min.X;
        if (square.Max.X > viewport.Max.X) shift.X = viewport.Max.X - square.Max.X;
        if (square.Min.Y < viewport.Min.Y) shift.Y = viewport.Min.Y - square.Min.Y;
        if (square.Max.Y > viewport.Max.Y) shift.Y = viewport.Max.Y - square.Max.Y;
        return new ScreenRect(square.Min + shift, square.Max + shift);
    }

    /// <summary>
    /// Project the local player's waist-to-head portrait onto the screen. Null if the player isn't available.
    /// Only the body's centre line and its shoulder width are projected, so the rectangle hugs the character.
    /// </summary>
    public static Portrait? MeasurePortrait(float topMargin)
    {
        if (WorldPortrait() is not var (top, bottom, halfWidth))
            return null;

        top += Vector3.UnitY * (topMargin * MathF.Max(top.Y - bottom.Y, 0.1f));

        // Width is measured across the line of sight.
        var right = Vector3.UnitX;
        if (CameraPosition() is { } camera)
        {
            var toCamera = new Vector3(camera.X - (top.X + bottom.X) / 2, 0, camera.Z - (top.Z + bottom.Z) / 2);
            if (toCamera.LengthSquared() > 1e-4f)
                right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, toCamera));
        }

        var viewport = Viewport();
        var onScreen = true;
        var min      = new Vector2(float.MaxValue);
        var max      = new Vector2(float.MinValue);
        Span<Vector3> points =
        [
            top, bottom,
            top + right * halfWidth, top - right * halfWidth,
            bottom + right * halfWidth, bottom - right * halfWidth,
        ];
        foreach (var point in points)
        {
            var projected = Plugin.GameGui.WorldToScreen(point, out var screen, out var inView);
            if (!projected || !inView
             || screen.X < viewport.Min.X || screen.Y < viewport.Min.Y || screen.X > viewport.Max.X || screen.Y > viewport.Max.Y)
                onScreen = false;

            min = Vector2.Min(min, screen);
            max = Vector2.Max(max, screen);
        }

        return new Portrait(new ScreenRect(min, max), onScreen);
    }

    /// <summary> The portrait in world space: the head top, the bottom edge on the body's centre line, and the half-width. </summary>
    private static (Vector3 Top, Vector3 Bottom, float HalfWidth)? WorldPortrait()
    {
        if (Plugin.ObjectTable.LocalPlayer is not { } player || player.Address == nint.Zero)
            return null;

        var character = (Character*)player.Address;
        if (SkeletonPortrait(character) is { } fromBones)
            return fromBones;

        var height = character->GetHeight();
        if (height <= 0.1f)
            height = 1.7f;
        var foot = player.Position;
        return (foot + Vector3.UnitY * height, foot + Vector3.UnitY * (height * FallbackBottom), height * FallbackHalfWidth);
    }

    /// <summary> Measure the portrait from the head, neck, waist and clavicle bones. Null if the skeleton can't be read. </summary>
    private static (Vector3 Top, Vector3 Bottom, float HalfWidth)? SkeletonPortrait(Character* character)
    {
        var drawObject = character->GameObject.DrawObject;
        if (drawObject == null || drawObject->Object.GetObjectType() != ObjectType.CharacterBase)
            return null;

        var skeleton = ((CharacterBase*)drawObject)->Skeleton;
        if (skeleton == null || skeleton->PartialSkeletonCount < 1 || skeleton->PartialSkeletons == null)
            return null;

        var pose = skeleton->PartialSkeletons[0].GetHavokPose(0);
        if (pose == null || pose->Skeleton == null)
            return null;

        var modelPose = pose->AccessSyncedPoseModelSpace();
        if (modelPose == null)
            return null;

        var bones = pose->Skeleton->Bones;
        Vector3? head = null, neck = null, waist = null, clavicleL = null, clavicleR = null;
        var count = Math.Min(bones.Length, modelPose->Length);
        for (var i = 0; i < count; ++i)
        {
            var name = bones[i].Name.String;
            if (name is null)
                continue;

            ref Vector3? slot = ref head;
            switch (name)
            {
                case "j_kao":    slot = ref head; break;
                case "j_kubi":   slot = ref neck; break;
                case "j_kosi":   slot = ref waist; break;
                case "j_sako_l": slot = ref clavicleL; break;
                case "j_sako_r": slot = ref clavicleR; break;
                default:         continue;
            }

            var t = (*modelPose)[i].Translation;
            slot = new Vector3(t.X, t.Y, t.Z);
        }

        if (head is not { } h || neck is not { } n || waist is not { } w)
            return null;

        // Model space → world space with the skeleton's transform.
        var transform = skeleton->Transform;
        var position  = new Vector3(transform.Position.X, transform.Position.Y, transform.Position.Z);
        var rotation  = new Quaternion(transform.Rotation.X, transform.Rotation.Y, transform.Rotation.Z, transform.Rotation.W);
        var scale     = new Vector3(transform.Scale.X, transform.Scale.Y, transform.Scale.Z);
        Vector3 World(Vector3 model) => position + Vector3.Transform(model * scale, rotation);

        var headWorld  = World(h);
        var neckWorld  = World(n);
        var waistWorld = World(w);

        var top    = headWorld + Vector3.UnitY * (HeadTopFactor * Vector3.Distance(headWorld, neckWorld));
        var bottom = waistWorld - Vector3.UnitY * (BelowWaist * MathF.Max(top.Y - waistWorld.Y, 0.1f));
        bottom     = new Vector3(top.X, bottom.Y, top.Z); // keep the portrait upright under the head

        var halfWidth = clavicleL is { } l && clavicleR is { } r
            ? Vector3.Distance(World(l), World(r)) / 2 * ShoulderFactor
            : (top.Y - bottom.Y) * 0.35f;
        halfWidth = MathF.Max(halfWidth, 0.15f);
        return (top, bottom, halfWidth);
    }

    /// <summary> The active game camera's world position, if available. </summary>
    public static Vector3? CameraPosition()
    {
        var manager = CameraManager.Instance();
        if (manager == null)
            return null;

        var camera = manager->GetActiveCamera();
        if (camera == null)
            return null;

        return camera->CameraBase.SceneCamera.Position;
    }

    /// <summary>
    /// Whether the local player has finished (re)drawing after an appearance change: drawn, not waiting for a redraw,
    /// and no model files of the body still loading (gear swaps load new models without a full redraw).
    /// </summary>
    public static bool IsPlayerReady()
        => PlayerLoadState(out var drawn, out var modelsPending, out var filesPending) && drawn && modelsPending == 0 && filesPending == 0;

    /// <summary>
    /// The local player's draw state: <paramref name="drawn"/> = drawn and no redraw pending; the two bitmasks are the
    /// body's model slots with loads still pending. Returns false if there is no player.
    /// </summary>
    public static bool PlayerLoadState(out bool drawn, out ulong modelsPending, out ulong filesPending)
    {
        drawn         = false;
        modelsPending = 0;
        filesPending  = 0;
        if (Plugin.ObjectTable.LocalPlayer is not { } player || player.Address == nint.Zero)
            return false;

        var character = (Character*)player.Address;
        drawn = character->GameObject.DrawObject != null
             && (ulong)character->GameObject.RenderFlags == 0
             && character->GameObject.IsReadyToDraw();
        if (drawn && character->GameObject.DrawObject->Object.GetObjectType() == ObjectType.CharacterBase)
        {
            var body = (CharacterBase*)character->GameObject.DrawObject;
            modelsPending = (ulong)body->HasModelInSlotLoaded;
            filesPending  = (ulong)body->HasModelFilesInSlotLoaded;
        }

        return true;
    }

    /// <summary> Show or hide the game's HUD and nameplates, like Scroll Lock does. </summary>
    public static void SetGameUiVisible(bool visible)
    {
        var module = RaptureAtkModule.Instance();
        if (module != null)
            module->SetUiVisibility(visible);
    }
}
