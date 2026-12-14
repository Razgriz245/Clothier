using System;
using Dalamud.Bindings.ImGui;

namespace Clothier.Windows;

/// <summary>
///   What is being dragged between Clothier windows. ImGui's payload only carries the type tag; the ID lives here.
/// </summary>
internal static class DragState
{
    public const string DesignPayload = "CLOTHIER_DESIGN";
    public const string FolderPayload = "CLOTHIER_FOLDER";

    public static Guid? Design;
    public static Guid? Folder;

    /// <summary>
    ///   Call at the start of each window's Draw. Drops are handled on the frame the mouse is released, in whichever window
    ///   is drawn, so the drag is only forgotten on a later frame.
    /// </summary>
    public static void Tick()
    {
        if (ImGui.IsMouseDown(ImGuiMouseButton.Left) || ImGui.IsMouseReleased(ImGuiMouseButton.Left))
            return;

        Design = null;
        Folder = null;
    }
}
