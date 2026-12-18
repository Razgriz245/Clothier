using System;
using Clothier.Automation;
using Clothier.Folders;
using Clothier.GameData;
using Clothier.Glamourer;
using Clothier.Penumbra;
using Clothier.Thumbnails;
using Clothier.Windows;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace Clothier;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static INotificationManager NotificationManager { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static ITextureReadbackProvider TextureReadbackProvider { get; private set; } = null!;
    [PluginService] internal static IGameConfig GameConfig { get; private set; } = null!;

    private const string CommandName = "/clothier";

    public Configuration Configuration { get; }

    public readonly WindowSystem WindowSystem = new("Clothier");

    private readonly GlamourerService   glamourer;
    private readonly PenumbraService    penumbra;
    private readonly AutomationService  automationService;
    private readonly ConfigWindow       configWindow;
    private readonly HelpWindow         helpWindow;
    private readonly MainWindow         mainWindow;
    private readonly AutomationWindow   automationWindow;
    private readonly ThumbnailCapture   thumbnailCapture;
    private readonly ThumbnailBatch     thumbnailBatch;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        if (Configuration.Version < 1)
        {
            // Version 0 was the sample template's config; nothing in it carries over.
            Configuration = new Configuration();
            Configuration.Save();
        }

        if (Configuration.Version < 2)
        {
            // The default tile size went from 96 to 140; keep a size the user picked themselves.
            if (Math.Abs(Configuration.TileSize - 96f) < 0.5f)
                Configuration.TileSize = 140f;
            Configuration.Version = 2;
            Configuration.Save();
        }

        var folders    = new FolderStore(Configuration);
        var automation = new AutomationStore(Configuration);
        var catalog    = new GameDataCatalog();
        glamourer         = new GlamourerService(() => Configuration.ClearDyesBeforeApply);
        penumbra          = new PenumbraService(glamourer);
        var thumbnails = new ThumbnailStore(Configuration);
        thumbnailCapture  = new ThumbnailCapture(Configuration, glamourer, thumbnails);
        thumbnailBatch    = new ThumbnailBatch(thumbnailCapture, glamourer);
        // Automation must not reapply while a thumbnail capture owns the player's appearance.
        automationService = new AutomationService(automation, glamourer, () => thumbnailCapture.IsBusy);
        // The import dialog lives in the main window; mainWindow is assigned below, before any click can happen.
        configWindow      = new ConfigWindow(Configuration, glamourer, () => mainWindow?.OpenImport());
        helpWindow        = new HelpWindow(Configuration);
        automationWindow  = new AutomationWindow(automation, automationService, glamourer, catalog);
        mainWindow = new MainWindow(Configuration, folders, glamourer, automation, automationService, catalog,
            automationWindow.Toggle, thumbnails, thumbnailCapture, thumbnailBatch, configWindow.Toggle, OpenHelp, penumbra);
        var thumbnailPanel = new ThumbnailPanelWindow(thumbnailCapture, Configuration);

        WindowSystem.AddWindow(new ThumbnailOverlayWindow(thumbnailCapture, thumbnailPanel));
        WindowSystem.AddWindow(configWindow);
        WindowSystem.AddWindow(helpWindow);
        WindowSystem.AddWindow(mainWindow);
        WindowSystem.AddWindow(automationWindow);
        WindowSystem.AddWindow(thumbnailPanel);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the Clothier design browser. \"/clothier automation\" opens the automation sets, \"/clothier help\" the guide.",
        });

        PluginInterface.UiBuilder.Draw         += WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi   += ToggleMainUi;
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.Draw         -= WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi   -= ToggleMainUi;
        CommandManager.RemoveHandler(CommandName);

        // Restore the game UI and the player, and stop automation, before the Glamourer connection goes away.
        thumbnailBatch.Dispose();
        thumbnailCapture.Dispose();
        automationService.Dispose();
        WindowSystem.RemoveAllWindows();
        configWindow.Dispose();
        mainWindow.Dispose();
        automationWindow.Dispose();
        penumbra.Dispose();
        glamourer.Dispose();
    }

    private void OnCommand(string command, string args)
    {
        var arg = args.Trim();
        if (arg.Equals("automation", StringComparison.OrdinalIgnoreCase) || arg.Equals("auto", StringComparison.OrdinalIgnoreCase))
            automationWindow.Toggle();
        else if (arg.Equals("help", StringComparison.OrdinalIgnoreCase))
            OpenHelp();
        else
            mainWindow.Toggle();
    }

    private void OpenHelp()
    {
        helpWindow.IsOpen = true;
        helpWindow.BringToFront();
    }

    public void ToggleConfigUi()
        => configWindow.Toggle();

    public void ToggleMainUi()
        => mainWindow.Toggle();
}
