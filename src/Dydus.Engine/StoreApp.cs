namespace Dydus.Engine;

/// <summary>
/// An app that its maker gives out only through the Microsoft Store. DYDUŚ shows whether it is there and opens its page, the user
/// installs it. WHY not installed from here: Microsoft keeps the interface for that (<c>AppInstallManager</c>) for its own apps.
/// </summary>
/// <param name="ProductId">The Store's ID of the app, the end of its page's address.</param>
/// <param name="FamilyName">The package family name Windows lists it under.</param>
public sealed record StoreApp(string ProductId, string FamilyName)
{
    /// <summary>
    /// NVIDIA's classic Control Panel. GeForce drivers no longer bring it since 610.47. The family name is the one NVIDIA's own
    /// vGPU documentation shows.
    /// </summary>
    public static readonly StoreApp NvidiaControlPanel = new("9NF8H0H7WMLT", "NVIDIACorp.NVIDIAControlPanel_56jybvy8sckqj");

    /// <summary>The Store itself, which can be missing (Windows LTSC, removed by the user or by a company's rules).</summary>
    public const string StoreFamilyName = "Microsoft.WindowsStore_8wekyb3d8bbwe";

    /// <summary>The app's page on the web, for a PC without the Store.</summary>
    public Uri WebPage => new($"https://apps.microsoft.com/detail/{ProductId}");

    /// <summary>
    /// Whether a package is installed for the logged-on user; null when that can't be found out. WHY not just false then: "not
    /// installed" would be a claim nobody checked.
    /// </summary>
    /// <param name="user">The SID of the logged-on user. WHY asked for: apps of the Store are installed per user, and this process
    /// may run as the administrator who answered the UAC question.</param>
    /// <param name="has">Whether the user with this SID has a package of this family.</param>
    public static bool? IsInstalled(string familyName, Func<string> user, Func<string, string, bool> has)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(has);
        try
        {
            return has(user(), familyName);
        }
#pragma warning disable CA1031 // WHY every exception: Windows' package service reports its errors as many types, and each one means the same here.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }
}
