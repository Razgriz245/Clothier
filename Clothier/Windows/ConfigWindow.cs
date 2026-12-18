using System;
using System.Linq;
using System.Numerics;
using Clothier.Glamourer;
using Clothier.Thumbnails;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace Clothier.Windows;

public sealed class ConfigWindow : Window, IDisposable
{
    private readonly Configuration    configuration;
    private readonly GlamourerService glamourer;
    private readonly Action           openImport;

    public ConfigWindow(Configuration configuration, GlamourerService glamourer, Action openImport)
        : base("Clothier Settings###ClothierSettings", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse)
    {
        this.configuration = configuration;
        this.glamourer     = glamourer;
        this.openImport    = openImport;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(300, 0), MaximumSize = new Vector2(600, 700) };
    }

    public void Dispose() { }

    public override void Draw()
    {
        var automation = configuration.AutomationEnabled;
        if (ImGui.Checkbox("Enable Clothier automation", ref automation))
        {
            configuration.AutomationEnabled = automation;
            configuration.Save();
        }

        var tileSize = configuration.TileSize;
        if (ImGui.SliderFloat("Tile size", ref tileSize, 64f, 256f, "%.0f"))
            configuration.TileSize = tileSize;
        if (ImGui.IsItemDeactivatedAfterEdit())
            configuration.Save();

        ImGui.Spacing();
        ImGui.TextDisabled("Thumbnails");

        var fill = configuration.ThumbnailFill * 100;
        if (ImGui.SliderFloat("Portrait fill", ref fill, 50f, 100f, "%.0f%%"))
            configuration.ThumbnailFill = fill / 100;
        if (ImGui.IsItemDeactivatedAfterEdit())
            configuration.Save();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("How much of the image height the waist-to-head area takes up.\nLess shows more of the legs.");

        var margin = configuration.ThumbnailTopMargin * 100;
        if (ImGui.SliderFloat("Space above head", ref margin, 0f, 20f, "%.0f%%"))
            configuration.ThumbnailTopMargin = margin / 100;
        if (ImGui.IsItemDeactivatedAfterEdit())
            configuration.Save();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Room kept above the head for hair and hats, as a share of the portrait height.");

        var extraWait = configuration.ThumbnailExtraWait;
        if (ImGui.SliderFloat("Extra wait before the shot", ref extraWait, 0f, 10f, "%.1f s"))
            configuration.ThumbnailExtraWait = extraWait;
        if (ImGui.IsItemDeactivatedAfterEdit())
            configuration.Save();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Clothier waits for the design to load before taking a thumbnail.\n"
              + "Raise this if thumbnails on your PC still show the old outfit.");

        DrawSceneSettings();

        var brighten = configuration.ThumbnailBrighten;
        if (ImGui.Checkbox("Adjust character lighting for thumbnails", ref brighten))
        {
            configuration.ThumbnailBrighten = brighten;
            configuration.Save();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Measures how bright your character looks and adjusts the game's Character Lighting\n"
              + "setting for the picture: raised at night or in dark weather, left alone in daylight.\n"
              + "Your own setting is put back afterwards.");

        if (brighten)
        {
            var target = configuration.ThumbnailTargetBrightness * 100;
            if (ImGui.SliderFloat("Target brightness", ref target, 30f, 65f, "%.0f%%"))
                configuration.ThumbnailTargetBrightness = target / 100;
            if (ImGui.IsItemDeactivatedAfterEdit())
                configuration.Save();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("How bright your character should look. Lower it if thumbnails look too bright.");

            var level = configuration.ThumbnailLightLevel * 100;
            if (ImGui.SliderFloat("Maximum lighting", ref level, 0f, 100f, "%.0f%%"))
                configuration.ThumbnailLightLevel = level / 100;
            if (ImGui.IsItemDeactivatedAfterEdit())
                configuration.Save();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("The highest Character Lighting the adjustment may use.");
        }

        DrawGlamourerSection();
    }

    /// <summary> One-time tools that work with Glamourer's data. </summary>
    private void DrawGlamourerSection()
    {
        ImGui.Spacing();
        ImGui.TextDisabled("Glamourer");

        using (ImRaii.Disabled(!glamourer.IsAvailable || !glamourer.HasFolderPaths))
        {
            if (ImGui.Button("Import Folders"))
                openImport();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(!glamourer.IsAvailable    ? glamourer.UnavailableReason ?? "Glamourer is not available."
                : !glamourer.HasFolderPaths ? "This Glamourer version doesn't report its design folders."
                : "Copy the folders you made in Glamourer into Clothier, and file the designs into them.");

        var clearDyes = configuration.ClearDyesBeforeApply;
        if (ImGui.Checkbox("Clear advanced dyes before applying a design", ref clearDyes))
        {
            configuration.ClearDyesBeforeApply = clearDyes;
            configuration.Save();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Glamourer can keep the previous design's advanced dyes when the new design has none for that item.\n"
              + "Clothier clears them first, then applies the design with its own dyes.\n"
              + "Used by Apply to Yourself, Clothier automation and thumbnails. Your designs are not changed.");
    }

    private static readonly (ThumbnailTime Value, string Label)[] TimeOptions =
    [
        (ThumbnailTime.Current, "Keep current"),
        (ThumbnailTime.Morning, "Morning (8:00)"),
        (ThumbnailTime.Noon,    "Noon (12:00)"),
        (ThumbnailTime.Evening, "Evening (18:00)"),
        (ThumbnailTime.Night,   "Night (22:00)"),
        (ThumbnailTime.Custom,  "Custom hour"),
    ];

    private static readonly (ThumbnailWeather Value, string Label)[] WeatherOptions =
    [
        (ThumbnailWeather.Current,    "Keep current"),
        (ThumbnailWeather.ClearSkies, "Clear Skies"),
        (ThumbnailWeather.FairSkies,  "Fair Skies"),
    ];

    private const string SceneHelp = "Only on your screen and only for the shot; put back afterwards.\n"
      + "Has no effect where the game doesn't use weather or time, such as some indoor areas.";

    /// <summary> Time of day and weather used while taking a thumbnail. </summary>
    private void DrawSceneSettings()
    {
        var timeLabel = TimeOptions.FirstOrDefault(o => o.Value == configuration.ThumbnailTime).Label ?? "Keep current";
        using (var combo = ImRaii.Combo("Time of day", timeLabel))
        {
            if (combo.Success)
            {
                foreach (var (value, label) in TimeOptions)
                {
                    if (ImGui.Selectable(label, value == configuration.ThumbnailTime))
                    {
                        configuration.ThumbnailTime = value;
                        configuration.Save();
                    }
                }
            }
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("The Eorzean time of day used for thumbnails.\n" + SceneHelp);

        if (configuration.ThumbnailTime == ThumbnailTime.Custom)
        {
            var hour = configuration.ThumbnailHour;
            if (ImGui.SliderInt("Hour", ref hour, 0, 23, "%d:00"))
                configuration.ThumbnailHour = hour;
            if (ImGui.IsItemDeactivatedAfterEdit())
                configuration.Save();
        }

        var weatherLabel = WeatherOptions.FirstOrDefault(o => o.Value == configuration.ThumbnailWeather).Label ?? "Keep current";
        using (var combo = ImRaii.Combo("Weather", weatherLabel))
        {
            if (combo.Success)
            {
                foreach (var (value, label) in WeatherOptions)
                {
                    if (ImGui.Selectable(label, value == configuration.ThumbnailWeather))
                    {
                        configuration.ThumbnailWeather = value;
                        configuration.Save();
                    }
                }
            }
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("The weather used for thumbnails.\n" + SceneHelp);
    }
}
