using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;

namespace Clothier.Thumbnails;

/// <summary> Measures how bright the character looks on screen, from the game frame (before ImGui is drawn). </summary>
public static class LightMeter
{
    private const int SampleSize = 32;

    // DXGI formats the readback may come back in.
    private const int Rgba8      = 28;
    private const int Rgba8Srgb  = 29;
    private const int Bgra8      = 87;
    private const int Bgra8Srgb  = 91;

    /// <summary>
    /// The part of a capture square that is mostly the character's body: a centred column from near the top of the
    /// head down towards the waist. Background at the sides and the legs below are left out.
    /// </summary>
    public static ScreenRect BodyColumn(ScreenRect square, float portraitFill)
    {
        var side   = square.Size.X;
        var width  = side * 0.25f;
        var top    = square.Min.Y + side * 0.08f;
        var bottom = square.Min.Y + side * Math.Clamp(portraitFill, 0.3f, 1f) * 0.75f;
        return new ScreenRect(new Vector2(square.Center.X - width / 2, top), new Vector2(square.Center.X + width / 2, bottom));
    }

    /// <summary> The median perceived brightness (Rec. 709 luma, 0..1) of a screen region of the game frame. </summary>
    public static async Task<float> MeasureAsync(ScreenRect region, CancellationToken token)
    {
        var viewport = CaptureGuards.Viewport();
        var args = new ImGuiViewportTextureArgs
        {
            ViewportId            = ImGuiHelpers.MainViewport.ID,
            TakeBeforeImGuiRender = true,
            KeepTransparency      = false,
            Uv0                   = Vector2.Clamp((region.Min - viewport.Min) / viewport.Size, Vector2.Zero, Vector2.One),
            Uv1                   = Vector2.Clamp((region.Max - viewport.Min) / viewport.Size, Vector2.Zero, Vector2.One),
        };

        var frame = await Plugin.TextureProvider.CreateFromImGuiViewportAsync(args, "Clothier light meter", token);
        var (spec, data) = await Plugin.TextureReadbackProvider.GetRawImageAsync(frame,
            new TextureModificationArgs { NewWidth = SampleSize, NewHeight = SampleSize, DxgiFormat = Bgra8 }, false, token);

        var bgr = spec.DxgiFormat switch
        {
            Bgra8 or Bgra8Srgb => true,
            Rgba8 or Rgba8Srgb => false,
            _ => throw new NotSupportedException($"Unexpected pixel format {spec.DxgiFormat} from the light meter."),
        };

        var lumas = new float[spec.Width * spec.Height];
        var n     = 0;
        for (var y = 0; y < spec.Height; ++y)
        {
            var row = y * spec.Pitch;
            for (var x = 0; x < spec.Width; ++x)
            {
                var i = row + x * 4;
                if (i + 2 >= data.Length)
                    break;

                float r = bgr ? data[i + 2] : data[i];
                float g = data[i + 1];
                float b = bgr ? data[i] : data[i + 2];
                lumas[n++] = (0.2126f * r + 0.7152f * g + 0.0722f * b) / 255f;
            }
        }

        if (n == 0)
            throw new InvalidOperationException("The light meter read no pixels.");

        Array.Sort(lumas, 0, n);
        return lumas[n / 2];
    }
}
