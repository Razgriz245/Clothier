using System;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using GameFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace Clothier.Thumbnails;

/// <summary> Time of day for thumbnails. </summary>
public enum ThumbnailTime
{
    Current,
    Morning,
    Noon,
    Evening,
    Night,
    Custom,
}

/// <summary> Weather for thumbnails. The values are rows of the Weather sheet (0 = keep the current weather). </summary>
public enum ThumbnailWeather : byte
{
    Current    = 0,
    ClearSkies = 1,
    FairSkies  = 2,
}

/// <summary>
/// Temporarily sets the Eorzean time of day and the weather for a thumbnail. Both only change what this client
/// draws (nobody else sees it, nothing is saved), and both are put back by <see cref="Restore"/>.
/// The time uses the game's own Eorzea time override.
/// </summary>
public sealed unsafe class ThumbnailScene
{
    private const long SecondsPerEorzeaDay = 24 * 60 * 60;

    private bool  timeChanged;
    private bool  savedTimeOverridden;
    private long  savedTimeOverride;
    private long  wantedTime;

    private bool  weatherChanged;
    private byte  savedWeather;
    private byte  wantedWeather;

    /// <summary> When the last change was made; the sky and light need a moment to follow. </summary>
    public DateTime AppliedAt { get; private set; } = DateTime.MinValue;

    /// <summary> Whether anything was changed (so a capture should wait for it to show). </summary>
    public bool IsActive
        => timeChanged || weatherChanged;

    public static int HourOf(ThumbnailTime time, int customHour)
        => time switch
        {
            ThumbnailTime.Morning => 8,
            ThumbnailTime.Noon    => 12,
            ThumbnailTime.Evening => 18,
            ThumbnailTime.Night   => 22,
            _                     => Math.Clamp(customHour, 0, 23),
        };

    public void Apply(Configuration config)
    {
        Restore();
        try
        {
            if (config.ThumbnailTime != ThumbnailTime.Current && GameFramework.Instance() is var framework && framework != null)
            {
                ref var clock = ref framework->ClientTime;
                savedTimeOverridden = clock.IsEorzeaTimeOverridden;
                savedTimeOverride   = clock.EorzeaTimeOverride;
                var now  = clock.EorzeaTime;
                wantedTime = now - now % SecondsPerEorzeaDay + HourOf(config.ThumbnailTime, config.ThumbnailHour) * 3600L;
                timeChanged = true;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Thumbnail: could not change the time of day.");
            timeChanged = false;
        }

        try
        {
            if (config.ThumbnailWeather != ThumbnailWeather.Current && EnvManager.Instance() is var env && env != null)
            {
                savedWeather   = env->ActiveWeather;
                wantedWeather  = (byte)config.ThumbnailWeather;
                weatherChanged = true;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Thumbnail: could not change the weather.");
            weatherChanged = false;
        }

        if (!IsActive)
            return;

        Hold();
        AppliedAt = DateTime.UtcNow;
        Plugin.Log.Information($"Thumbnail scene: {(timeChanged ? $"time {HourOf(config.ThumbnailTime, config.ThumbnailHour)}:00" : "time unchanged")}, "
          + $"{(weatherChanged ? $"weather {config.ThumbnailWeather}" : "weather unchanged")}.");
    }

    /// <summary> Write the wanted time and weather again, in case the game's own update replaced them. Call every frame. </summary>
    public void Hold()
    {
        if (!IsActive)
            return;

        try
        {
            if (timeChanged && GameFramework.Instance() is var framework && framework != null)
            {
                framework->ClientTime.EorzeaTimeOverride     = wantedTime;
                framework->ClientTime.IsEorzeaTimeOverridden = true;
            }

            if (weatherChanged && EnvManager.Instance() is var env && env != null && env->ActiveWeather != wantedWeather)
            {
                env->ActiveWeather  = wantedWeather;
                env->TransitionTime = 0;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Thumbnail: could not hold the time and weather; putting them back.");
            Restore();
        }
    }

    /// <summary> Put back the time and weather from before <see cref="Apply"/>. Safe to call more than once. </summary>
    public void Restore()
    {
        if (timeChanged)
        {
            timeChanged = false;
            try
            {
                if (GameFramework.Instance() is var framework && framework != null)
                {
                    framework->ClientTime.EorzeaTimeOverride     = savedTimeOverride;
                    framework->ClientTime.IsEorzeaTimeOverridden = savedTimeOverridden;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning(ex, "Thumbnail: could not restore the time of day.");
            }
        }

        if (weatherChanged)
        {
            weatherChanged = false;
            try
            {
                if (EnvManager.Instance() is var env && env != null)
                {
                    env->ActiveWeather  = savedWeather;
                    env->TransitionTime = 0;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning(ex, "Thumbnail: could not restore the weather.");
            }
        }
    }
}
