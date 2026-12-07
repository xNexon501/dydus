namespace Dydus.Core.Background;

/// <summary>The programs of the background check and the fixed arguments they start each other with.</summary>
public static class BackgroundCommands
{
    /// <summary>The notifier: runs the check as the user and shows the notifications. Ships next to the app.</summary>
    public const string NotifierFileName = "dydus-notifier.exe";

    /// <summary>The app, started by "Install now" (it asks for admin rights itself).</summary>
    public const string AppFileName = "Dydus.exe";

    /// <summary>
    /// "Install now": the app runs its own check and checks the notified updates in its results. Followed by
    /// <see cref="Drivers"/> or <see cref="GraphicsCard"/>, the tab to show.
    /// </summary>
    public const string InstallFound = "--install-found";

    public const string Drivers = "drivers";

    public const string GraphicsCard = "graphics-card";
}
