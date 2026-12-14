using System;
using Dalamud.Game.Config;

namespace Clothier.Thumbnails;

/// <summary>
/// Temporarily changes the game's "Character Lighting" graphics setting during a capture. The original value is also
/// kept in Clothier's config, so it is put back on the next load even if the game closes mid-capture.
/// </summary>
public sealed class ThumbnailLighting
{
    private readonly Configuration config;
    private bool changed;

    public ThumbnailLighting(Configuration config)
    {
        this.config = config;
        // A capture interrupted by a crash or game close left the setting changed; put it back (on the game thread).
        if (config.PendingCharaLightRestore is not null)
            Plugin.Framework.RunOnFrameworkThread(RestorePending);
    }

    /// <summary> The current Character Lighting value and the setting's range. </summary>
    public bool TryGetLevel(out uint current, out uint min, out uint max)
    {
        current = 0;
        min     = 0;
        max     = 100;
        try
        {
            if (!Plugin.GameConfig.TryGet(SystemConfigOption.CharaLight, out current))
                return false;

            if (Plugin.GameConfig.TryGet(SystemConfigOption.CharaLight, out UIntConfigProperties? properties) && properties is { } p
             && p.Maximum > p.Minimum)
            {
                min = p.Minimum;
                max = p.Maximum;
            }

            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Thumbnail: could not read Character Lighting.");
            return false;
        }
    }

    /// <summary> Set Character Lighting for the capture, remembering the player's own value the first time. </summary>
    public void SetLevel(uint level)
    {
        try
        {
            if (!changed)
            {
                if (!Plugin.GameConfig.TryGet(SystemConfigOption.CharaLight, out uint original))
                    return;

                config.PendingCharaLightRestore = original;
                config.Save();
                changed = true;
            }

            Plugin.GameConfig.Set(SystemConfigOption.CharaLight, level);
            Expected = level;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Thumbnail: could not change Character Lighting.");
        }
    }

    /// <summary> The level Clothier last set for the capture, or null while the player's own level is in effect. </summary>
    public uint? Expected { get; private set; }

    /// <summary> Whether the game's Character Lighting still has the level Clothier set (true if nothing was set). </summary>
    public bool IsApplied()
    {
        if (Expected is not { } expected)
            return true;

        try
        {
            return Plugin.GameConfig.TryGet(SystemConfigOption.CharaLight, out uint current) && current == expected;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Thumbnail: could not read Character Lighting.");
            return true;
        }
    }

    /// <summary> Put the player's own Character Lighting back. Safe to call more than once. </summary>
    public void Restore()
    {
        Expected = null;
        if (!changed)
            return;

        changed = false;
        RestorePending();
    }

    private void RestorePending()
    {
        if (config.PendingCharaLightRestore is not { } original)
            return;

        try
        {
            Plugin.GameConfig.Set(SystemConfigOption.CharaLight, original);
            Plugin.Log.Debug($"Thumbnail: Character Lighting restored to {original}.");
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Thumbnail: could not restore Character Lighting.");
        }

        config.PendingCharaLightRestore = null;
        config.Save();
    }
}
