using System.Globalization;
using Dydus.Core.History;
using Dydus.Core.Settings;
using Dydus.Engine;

namespace Dydus.App;

/// <summary>The settings this process uses: read once at startup, changed only through <see cref="TrySave"/>.</summary>
internal static class AppConfig
{
    public static AppSettings Settings { get; private set; } = AppSettings.Default;

    /// <summary>Why the saved settings could not be read at startup (the defaults are used then), or null.</summary>
    public static string? LoadError { get; private set; }

    /// <summary>The language the UI was started in; a different saved choice takes effect after a restart.</summary>
    public static UiLanguage StartupLanguage { get; private set; }

    /// <summary>Raised on the UI thread after the settings changed.</summary>
    public static event EventHandler? Changed;

    public static void Load()
    {
        Settings = SettingsFile.Load(out string? error);
        LoadError = error;
        StartupLanguage = Settings.Language;
    }

#if DEBUG
    private static bool _inMemory;

    /// <summary>For the preview mode: these settings, and changes are kept only until the app closes.</summary>
    public static void UseInMemory(AppSettings settings)
    {
        _inMemory = true;
        Settings = settings;
        StartupLanguage = settings.Language;
    }
#endif

    /// <summary>The language the UI is in with this setting, never <see cref="UiLanguage.Windows"/>.</summary>
    /// <remarks>
    /// CurrentUICulture is the Windows display language (GetUserDefaultUILanguage; the process never sets it).
    /// WHY not left to MRT: on its own it follows the user's language list, which can differ from what Windows
    /// shows (seen: English Windows with Polish first in the list gave Polish WinUI strings next to English ones).
    /// </remarks>
    public static UiLanguage Shown(UiLanguage setting) => setting.Shown(CultureInfo.CurrentUICulture);

    /// <summary>The language tag the UI resources are loaded in.</summary>
    public static string LanguageTag(UiLanguage setting) => Shown(setting) switch
    {
        UiLanguage.Polish => "pl-PL",
        UiLanguage.Russian => "ru-RU",
        _ => "en-US",
    };

    /// <summary>Saves <paramref name="next"/> and makes it current. False with <paramref name="error"/> when it could not be written.</summary>
    public static bool TrySave(AppSettings next, out Exception? error)
    {
        ArgumentNullException.ThrowIfNull(next);
#if DEBUG
        if (_inMemory)
        {
            error = null;
            Settings = next;
            Changed?.Invoke(null, EventArgs.Empty);
            return true;
        }

#endif
        try
        {
            if (LoadError is not null)
            {
                SettingsFile.SetAsideUnreadable();
            }

            SettingsFile.Save(next);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex;
            return false;
        }

        error = null;
        Settings = next;
        LoadError = null;
        Changed?.Invoke(null, EventArgs.Empty);
        return true;
    }
}

/// <summary>What the window is busy with, for closing it and for restarting the app.</summary>
internal static class Activity
{
    private static bool _updating;
    private static bool _restoring;
    private static bool _fixing;
    private static bool _usingFolder;

    /// <summary>Raised on the UI thread when <see cref="Busy"/> may have changed.</summary>
    public static event EventHandler? Changed;

    /// <summary>An update run holds the run lock (from the start of the run to its summary).</summary>
    public static bool Updating
    {
        get => _updating;
        set
        {
            _updating = value;
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    /// <summary>A driver restore from the History tab is running.</summary>
    public static bool Restoring
    {
        get => _restoring;
        set
        {
            _restoring = value;
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    /// <summary>
    /// A device fix or a driver package removal from the Tools tab is running (e.g. a device uninstalled and not found
    /// again yet).
    /// </summary>
    public static bool Fixing
    {
        get => _fixing;
        set
        {
            _fixing = value;
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    /// <summary>
    /// A step of "Driver backup" or "PC without internet" is running. WHY not part of <see cref="Busy"/>: closing the
    /// window stops it at once instead of waiting for its end.
    /// </summary>
    public static bool UsingFolder
    {
        get => _usingFolder;
        set
        {
            _usingFolder = value;
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    public static bool Busy => _updating || _restoring || _fixing;

    /// <summary>
    /// Whether the app may end (or restart Windows) on its own right now. WHY not only <see cref="Busy"/>: ending in
    /// the middle of a copy leaves half a backup in the user's folder.
    /// </summary>
    public static bool CanExit => !Busy && !_usingFolder;

    /// <summary>
    /// A driver that was installed or put back works only after a restart of Windows. Stays set until the app ends:
    /// nothing but the restart takes it back.
    /// </summary>
    public static bool RestartDue { get; set; }

    /// <summary>Takes over a restart an earlier start of the app still waits for.</summary>
    public static void ReadRestartDue(InstallHistory? history) => RestartDue |= history is not null && PendingRestart.IsDue(history, RunningWindows.Now);

    /// <summary>
    /// Ends when no shown check waits for Windows Update any more: its answer is in the results, or other results took their place.
    /// </summary>
    public static Task WindowsUpdateAnswer { get; set; } = Task.CompletedTask;

    /// <summary>The user closed the window while busy: it closes once the run ends; no automatic restart then.</summary>
    public static bool CloseWhenDone { get; set; }
}
