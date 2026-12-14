using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace Clothier.Windows;

/// <summary>
///   Clothier's look, derived from the user's Dalamud theme so custom themes still match. One accent colour for
///   everything "active" (selection, toggles, progress); yellow and red stay reserved for warnings and deleting.
/// </summary>
internal static class Theme
{
    /// <summary> The accent: the theme's check-mark colour. </summary>
    public static Vector4 Accent
        => ImGui.GetStyle().Colors[(int)ImGuiCol.CheckMark];

    public static uint AccentU32
        => ImGui.GetColorU32(Accent);

    /// <summary> The accent, see-through, for tinting a selected card. </summary>
    public static uint AccentSoft
        => ImGui.GetColorU32(Accent with { W = 0.22f });

    /// <summary> Secondary text: paths, counts, hints. </summary>
    public static uint Dim
        => ImGui.GetColorU32(ImGuiCol.TextDisabled);

    public static uint CardBorder
        => ImGui.GetColorU32(ImGuiCol.Border);

    public static uint CardBorderHover
        => ImGui.GetColorU32(ImGuiCol.ButtonHovered);

    public const uint Shadow = 0x1C000000u;

    public static float CardRounding
        => 6 * ImGuiHelpers.GlobalScale;

    /// <summary> A colour (ABGR) with its alpha multiplied by <paramref name="alpha"/>. </summary>
    public static uint WithAlpha(uint color, float alpha)
        => (color & 0x00FFFFFFu) | ((uint)((color >> 24) * alpha) << 24);

    /// <summary> A soft shadow under a card, offset down and right. </summary>
    public static void Shadowed(ImDrawListPtr drawList, Vector2 min, Vector2 max, float alpha = 1f)
    {
        var offset = new Vector2(2, 3) * ImGuiHelpers.GlobalScale;
        drawList.AddRectFilled(min + offset, max + offset, WithAlpha(Shadow, alpha), CardRounding);
    }

    /// <summary> A section heading: dimmed text followed by a separator line to the right edge, with a little room above. </summary>
    public static void SectionTitle(string text)
    {
        ImGui.Spacing();
        ImGui.TextDisabled(text);
        var min   = ImGui.GetItemRectMin();
        var max   = ImGui.GetItemRectMax();
        var gap   = 6 * ImGuiHelpers.GlobalScale;
        var right = ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X;
        if (max.X + gap < right)
        {
            var y = (min.Y + max.Y) / 2;
            ImGui.GetWindowDrawList().AddLine(new Vector2(max.X + gap, y), new Vector2(right, y), ImGui.GetColorU32(ImGuiCol.Separator));
        }
    }
}
