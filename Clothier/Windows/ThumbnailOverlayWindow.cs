using System;
using System.Numerics;
using Clothier.Thumbnails;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace Clothier.Windows;

/// <summary>
/// "Frame Thumbnail": a full-screen guide showing the square that will be captured, drawn while a manual capture
/// is framing. It takes no input, so the game camera keeps working underneath. It never appears in the image,
/// because the capture is taken before ImGui draws.
/// </summary>
public sealed class ThumbnailOverlayWindow : Window
{
    private readonly ThumbnailCapture     capture;
    private readonly ThumbnailPanelWindow panel;

    public ThumbnailOverlayWindow(ThumbnailCapture capture, ThumbnailPanelWindow panel)
        : base("###ClothierThumbnailOverlay",
            ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoSavedSettings
          | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoNav, true)
    {
        this.capture       = capture;
        this.panel         = panel;
        IsOpen             = true;
        RespectCloseHotkey = false;
    }

    public override bool DrawConditions()
        => capture.IsFraming;

    public override void PreDraw()
    {
        var viewport = CaptureGuards.Viewport();
        ImGui.SetNextWindowPos(viewport.Min);
        ImGui.SetNextWindowSize(viewport.Size);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0);
    }

    public override void PostDraw()
        => ImGui.PopStyleVar(2);

    public override void Draw()
    {
        if (panel.Box is not { } box)
            return;

        var viewport = CaptureGuards.Viewport();
        var drawList = ImGui.GetWindowDrawList();
        var dim      = ImGui.GetColorU32(new Vector4(0, 0, 0, 0.55f));
        var line     = ImGui.GetColorU32(new Vector4(1, 1, 1, 0.45f));
        var border   = ImGui.GetColorU32(ImGuiColors.DalamudYellow);
        var scale    = ImGuiHelpers.GlobalScale;

        // Dim everything outside the box.
        drawList.AddRectFilled(viewport.Min, new Vector2(viewport.Max.X, box.Min.Y), dim);
        drawList.AddRectFilled(new Vector2(viewport.Min.X, box.Max.Y), viewport.Max, dim);
        drawList.AddRectFilled(new Vector2(viewport.Min.X, box.Min.Y), new Vector2(box.Min.X, box.Max.Y), dim);
        drawList.AddRectFilled(new Vector2(box.Max.X, box.Min.Y), new Vector2(viewport.Max.X, box.Max.Y), dim);

        // Rule-of-thirds guides and the border.
        var third = box.Size / 3;
        for (var i = 1; i < 3; ++i)
        {
            drawList.AddLine(new Vector2(box.Min.X + third.X * i, box.Min.Y), new Vector2(box.Min.X + third.X * i, box.Max.Y), line, scale);
            drawList.AddLine(new Vector2(box.Min.X, box.Min.Y + third.Y * i), new Vector2(box.Max.X, box.Min.Y + third.Y * i), line, scale);
        }

        drawList.AddRect(box.Min, box.Max, border, 0, ImDrawFlags.None, 2 * scale);
    }
}

/// <summary> The controls for "Frame Thumbnail": follow the character or place the box by hand, then capture or cancel. </summary>
public sealed class ThumbnailPanelWindow : Window
{
    private readonly ThumbnailCapture capture;
    private readonly Configuration    config;

    private bool    wasFraming;
    private bool    follow = true;
    private float   sizeFraction = 0.5f;  // box side, as a fraction of the shorter screen side
    private Vector2 offset;               // box centre relative to the screen centre, -1..1 per axis
    private string? followProblem;

    public ThumbnailPanelWindow(ThumbnailCapture capture, Configuration config)
        : base("Frame Thumbnail###ClothierThumbnailPanel", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse)
    {
        this.capture       = capture;
        this.config        = config;
        IsOpen             = true;
        RespectCloseHotkey = false;
        ShowCloseButton    = false;
    }

    /// <summary> The square that will be captured, in screen coordinates, or null if there is none yet. </summary>
    public ScreenRect? Box { get; private set; }

    public override bool DrawConditions()
    {
        if (capture.IsFraming)
            return true;

        wasFraming = false;
        Box        = null;
        return false;
    }

    public override void PreDraw()
    {
        if (wasFraming)
            return;

        // A new framing session starts out following the character.
        wasFraming = true;
        follow     = true;
        FitToCharacter();
    }

    public override void Draw()
    {
        ImGui.Text($"Thumbnail for {capture.Design?.Name ?? "the design"}");
        ImGui.TextDisabled("Move the camera to frame the shot. The yellow square is captured.");
        ImGui.Spacing();

        if (ImGui.Checkbox("Follow character", ref follow) && follow)
            FitToCharacter();

        if (follow)
        {
            FitToCharacter();
            if (followProblem is not null)
                ImGui.TextColored(ImGuiColors.DalamudYellow, followProblem);
        }
        else
        {
            var changed = false;
            ImGui.SetNextItemWidth(220 * ImGuiHelpers.GlobalScale);
            changed |= ImGui.SliderFloat("Size", ref sizeFraction, 0.1f, 1f, "%.2f");
            ImGui.SetNextItemWidth(220 * ImGuiHelpers.GlobalScale);
            changed |= ImGui.SliderFloat("Horizontal", ref offset.X, -1f, 1f, "%.2f");
            ImGui.SetNextItemWidth(220 * ImGuiHelpers.GlobalScale);
            changed |= ImGui.SliderFloat("Vertical", ref offset.Y, -1f, 1f, "%.2f");
            if (changed || Box is null)
                Box = ManualBox();

            if (ImGui.Button("Fit to character"))
                FitToCharacter();
            if (followProblem is not null)
                ImGui.TextColored(ImGuiColors.DalamudYellow, followProblem);
        }

        ImGui.Spacing();
        using (ImRaii.Disabled(Box is null))
        {
            if (ImGui.Button("Capture") && Box is { } box)
                capture.Capture(box);
        }

        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
            capture.Cancel();
    }

    /// <summary> Put the box around the character and copy it into the manual controls. </summary>
    private void FitToCharacter()
    {
        if (CaptureGuards.CharacterSquare(config.ThumbnailFill, config.ThumbnailTopMargin, out followProblem) is not { } square)
        {
            Box ??= ManualBox();
            return;
        }

        var viewport  = CaptureGuards.Viewport();
        var shortSide = MathF.Min(viewport.Size.X, viewport.Size.Y);
        sizeFraction  = Math.Clamp(square.Size.X / shortSide, 0.1f, 1f);
        offset        = Vector2.Clamp((square.Center - viewport.Center) / (viewport.Size / 2), -Vector2.One, Vector2.One);
        Box           = square;
    }

    /// <summary> The box described by the manual controls, kept on screen. </summary>
    private ScreenRect ManualBox()
    {
        var viewport = CaptureGuards.Viewport();
        var side     = sizeFraction * MathF.Min(viewport.Size.X, viewport.Size.Y);
        var half     = new Vector2(side / 2);
        var center   = viewport.Center + offset * (viewport.Size / 2);
        center       = Vector2.Clamp(center, viewport.Min + half, viewport.Max - half);
        return ScreenRect.Square(center, side);
    }
}
