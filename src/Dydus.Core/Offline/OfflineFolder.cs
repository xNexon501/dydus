namespace Dydus.Core.Offline;

/// <summary>
/// The layout of the folder that carries drivers to a PC without internet (on a USB stick):
/// <c>DYDUS-offline\devices.json</c> (the PC's anonymized device list), <c>manifest.json</c> (what was downloaded for
/// it), <c>packages\&lt;n&gt;-&lt;name&gt;\</c> (one folder per package, <see cref="PackageFolderName"/>) and <c>README.txt</c> (what this is, for a person who
/// finds the folder).
/// </summary>
public static class OfflineFolder
{
    /// <summary>The folder made inside the folder the user picks. WHY ASCII: FAT32 sticks and any Windows language.</summary>
    public const string Name = "DYDUS-offline";

    public const string ListFile = "devices.json";

    public const string ManifestFile = "manifest.json";

    public const string PackagesFolder = "packages";

    public const string ReadmeFile = "README.txt";
}
