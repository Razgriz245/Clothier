using System;
using System.Collections.Generic;
using Clothier.Automation;
using Dalamud.Configuration;

namespace Clothier;

/// <summary> Orders for the designs in the browser grid. </summary>
public enum GridSort
{
    NameAscending,
    NameDescending,
    Color,
    ThumbnailFirst,
    CreatedNewest,
    CreatedOldest,
}

/// <summary> A Clothier folder. Folders form a tree through <see cref="ParentId"/>; null means a root folder. </summary>
[Serializable]
public class FolderEntry
{
    public Guid    Id       { get; set; } = Guid.NewGuid();
    public Guid?   ParentId { get; set; }
    public string  Name     { get; set; } = string.Empty;
}

[Serializable]
public class Configuration : IPluginConfiguration
{
    /// <summary> 1: first Clothier config. 2: default tile size raised from 96 to 140. </summary>
    public int Version { get; set; } = 2;

    /// <summary> All Clothier folders, as a flat list. </summary>
    public List<FolderEntry> Folders { get; set; } = [];

    /// <summary> Which folder each Glamourer design (by GUID) is filed in. Designs not in here are unsorted. </summary>
    public Dictionary<Guid, Guid> DesignFolders { get; set; } = [];

    /// <summary> Clothier's own automation sets (Glamourer's can't be changed over IPC). </summary>
    public List<AutomationSet> AutomationSets { get; set; } = [];

    /// <summary> Thumbnail PNG file names (in the plugin config directory's thumbnails folder) by design. </summary>
    public Dictionary<Guid, string> Thumbnails { get; set; } = [];

    /// <summary> Favorite designs. Favorites are a view in the browser, not a folder: the designs stay where they are filed. </summary>
    public HashSet<Guid> Favorites { get; set; } = [];

    /// <summary> Clear leftover advanced dyes before Clothier applies a design (Glamourer can keep the previous design's). </summary>
    public bool ClearDyesBeforeApply { get; set; } = true;

    /// <summary> How much of the thumbnail's height the waist-to-head portrait takes up. </summary>
    public float ThumbnailFill { get; set; } = 0.8f;

    /// <summary> Space kept above the head, as a fraction of the portrait height (room for hair and hats). </summary>
    public float ThumbnailTopMargin { get; set; } = 0.06f;

    /// <summary> Measure the character's brightness and adjust the game's Character Lighting while capturing a thumbnail. </summary>
    public bool ThumbnailBrighten { get; set; } = true;

    /// <summary> Highest Character Lighting the automatic adjustment may use, as a share of the setting's range. </summary>
    public float ThumbnailLightLevel { get; set; } = 1f;

    /// <summary> Brightness (median luma of the body, 0..1) the automatic adjustment aims for. </summary>
    public float ThumbnailTargetBrightness { get; set; } = 0.45f;

    /// <summary> Extra seconds to wait for a design to load before a thumbnail is taken (for slow PCs). </summary>
    public float ThumbnailExtraWait { get; set; }

    /// <summary> Time of day shown in thumbnails (on this client only, restored afterwards). </summary>
    public Clothier.Thumbnails.ThumbnailTime ThumbnailTime { get; set; } = Clothier.Thumbnails.ThumbnailTime.Noon;

    /// <summary> Eorzean hour (0-23) for <see cref="Clothier.Thumbnails.ThumbnailTime.Custom"/>. </summary>
    public int ThumbnailHour { get; set; } = 12;

    /// <summary> Weather shown in thumbnails (on this client only, restored afterwards). </summary>
    public Clothier.Thumbnails.ThumbnailWeather ThumbnailWeather { get; set; } = Clothier.Thumbnails.ThumbnailWeather.ClearSkies;

    /// <summary> Character Lighting value to put back if the game closed during a capture. </summary>
    public uint? PendingCharaLightRestore { get; set; }

    /// <summary> The Help guide has been shown once (it opens by itself on first use). </summary>
    public bool HelpSeen { get; set; }

    /// <summary> The first-use offer to import Glamourer's folders has been made (or wasn't needed). </summary>
    public bool ImportOffered { get; set; }

    /// <summary> How designs are ordered in the grid (folders always come first, by name). </summary>
    public GridSort GridSort { get; set; } = GridSort.NameAscending;

    /// <summary> Grid filter: only designs without a thumbnail. </summary>
    public bool FilterNoThumbnail { get; set; }

    /// <summary> Grid filter: only designs used in a Clothier automation set. </summary>
    public bool FilterAutomation { get; set; }

    /// <summary> The search box searches every folder instead of the open one. </summary>
    public bool SearchEverywhere { get; set; }

    /// <summary> Master switch for Clothier's automation. </summary>
    public bool AutomationEnabled { get; set; } = true;

    /// <summary> Edge length of a design tile in the browser grid, before global scaling. </summary>
    public float TileSize { get; set; } = 140f;

    /// <summary> Width of the folder tree pane, before global scaling. </summary>
    public float TreeWidth { get; set; } = 220f;

    /// <summary> Whether the preview pane on the right of the browser is shown. </summary>
    public bool PreviewOpen { get; set; } = true;

    /// <summary> Width of the preview pane, before global scaling. </summary>
    public float PreviewWidth { get; set; } = 280f;

    public void Save()
        => Plugin.PluginInterface.SavePluginConfig(this);
}
