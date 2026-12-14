using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;

namespace Clothier.Windows;

/// <summary>
///   What is being dragged between Clothier windows. ImGui's payload only carries the type tag; the IDs live here.
///   A drag carries any number of designs and folders (a multi-selection); its tag is
///   <see cref="DesignPayload"/> when it holds only designs, otherwise <see cref="FolderPayload"/>.
/// </summary>
internal static class DragState
{
    public const string DesignPayload = "CLOTHIER_DESIGN";
    public const string FolderPayload = "CLOTHIER_FOLDER";

    public static IReadOnlyList<Guid> Designs { get; private set; } = [];
    public static IReadOnlyList<Guid> Folders { get; private set; } = [];

    public static bool IsDragging
        => Designs.Count > 0 || Folders.Count > 0;

    /// <summary> The payload tag that matches what is being dragged. </summary>
    public static string Payload
        => Folders.Count > 0 ? FolderPayload : DesignPayload;

    /// <summary> Called by a drag source every frame of its drag. </summary>
    public static void Set(IEnumerable<Guid> designs, IEnumerable<Guid> folders)
    {
        Designs = designs.ToList();
        Folders = folders.ToList();
        ImGui.SetDragDropPayload(Payload, ReadOnlySpan<byte>.Empty);
    }

    public static void Clear()
    {
        Designs = [];
        Folders = [];
    }

    /// <summary>
    ///   Call at the start of each window's Draw. Drops are handled on the frame the mouse is released, in whichever window
    ///   is drawn, so the drag is only forgotten on a later frame.
    /// </summary>
    public static void Tick()
    {
        if (ImGui.IsMouseDown(ImGuiMouseButton.Left) || ImGui.IsMouseReleased(ImGuiMouseButton.Left))
            return;

        Clear();
    }
}
