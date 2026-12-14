using Dalamud.Interface.ImGuiNotification;
using Glamourer.Api.Enums;

namespace Clothier;

/// <summary> Toast notifications and user-facing descriptions of Glamourer results. </summary>
internal static class Notify
{
    public static void Success(string content)
        => Show(NotificationType.Success, content);

    public static void Warning(string content)
        => Show(NotificationType.Warning, content);

    public static void Error(string content)
        => Show(NotificationType.Error, content);

    /// <summary> Describe a failed Glamourer result. A null result means the IPC call itself failed. </summary>
    public static string Describe(GlamourerApiEc? result, string? designName = null)
        => result switch
        {
            GlamourerApiEc.DesignNotFound       => $"{designName ?? "The design"} no longer exists in Glamourer.",
            GlamourerApiEc.ActorNotFound        => "Your character isn't available right now.",
            GlamourerApiEc.ActorNotHuman        => "Your character isn't human right now.",
            GlamourerApiEc.InvalidKey           => "Your appearance is locked by another plugin.",
            GlamourerApiEc.ItemInvalid          => "Glamourer can't put that item in this slot.",
            GlamourerApiEc.InvalidState         => "Glamourer couldn't read the appearance data.",
            GlamourerApiEc.CouldNotParse        => "Glamourer couldn't read the design data.",
            GlamourerApiEc.DesignWriteProtected => $"{designName ?? "The design"} is write-protected in Glamourer.",
            null                                => "Glamourer isn't available.",
            _                                   => $"Glamourer reported {result}.",
        };

    /// <summary> Warn about a Glamourer result if it wasn't a success. Returns whether it succeeded. </summary>
    public static bool Check(GlamourerApiEc? result, string? designName = null)
    {
        if (result == GlamourerApiEc.Success)
            return true;

        if (result is null)
            Error(Describe(result, designName));
        else
            Warning(Describe(result, designName));
        return false;
    }

    private static void Show(NotificationType type, string content)
        => Plugin.NotificationManager.AddNotification(new Notification
        {
            Title   = "Clothier",
            Content = content,
            Type    = type,
        });
}
