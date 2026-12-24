using System.Globalization;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;

namespace Dydus.Core.Offline;

/// <summary>
/// NVIDIA's or AMD's installer for a graphics card of the saved list, kept as downloaded. WHY not an
/// <see cref="OfflinePackage"/>: it is no INF package, and only its maker's signature says whose it is. Intel's driver is an ordinary
/// package of the Microsoft Update Catalog.
/// </summary>
public sealed record OfflineCard
{
    /// <summary>The installer's folder, relative to the offline folder.</summary>
    public required string Folder { get; init; }

    /// <summary>The installer: exactly one file.</summary>
    public required IReadOnlyList<OfflineFile> Files { get; init; }

    /// <summary>The card it was downloaded for, as the list named it (only shown).</summary>
    public required string DeviceName { get; init; }

    /// <summary>
    /// The PCI hardware IDs of the cards the maker offered it for. WHY not the maker's own list of cards: it is not in the file, and
    /// the maker was asked about exactly these.
    /// </summary>
    public required IReadOnlyList<string> CardIds { get; init; }

    public required GpuVendor Vendor { get; init; }
    public required GpuChannel Channel { get; init; }
    public required string Title { get; init; }

    /// <summary>See <see cref="GpuDriverOffer.Version"/>.</summary>
    public required string Version { get; init; }

    /// <summary>AMD only, see <see cref="GpuDriverOffer.InternalBuild"/>.</summary>
    public string? InternalBuild { get; init; }

    /// <summary><c>yyyy-MM-dd</c>.</summary>
    public required string Date { get; init; }

    public required string DownloadUrl { get; init; }
    public string? ReleaseNotesUrl { get; init; }
    public bool IsWhql { get; init; }

    /// <summary>The card's ID to keep in <see cref="CardIds"/>.</summary>
    public static string IdOf(GpuDevice card)
    {
        ArgumentNullException.ThrowIfNull(card);
        return card.Device.HardwareIds.First(id => PciDeviceId.TryParse(id, out _));
    }

    /// <summary>
    /// Whether the maker offered the installer for this card. WHY the whole ID with the board's: makers have packages for single
    /// boards (laptops above all), and the list came from this PC, so its card has the same one.
    /// </summary>
    public bool IsFor(GpuDevice card)
    {
        ArgumentNullException.ThrowIfNull(card);
        return CardIds.Any(id => PciDeviceId.TryParse(id, out var parsed) && parsed == card.Id);
    }

    public static OfflineCard From(GpuDriverOffer offer, GpuDevice card, string folder, IReadOnlyList<OfflineFile> files)
    {
        ArgumentNullException.ThrowIfNull(offer);
        ArgumentNullException.ThrowIfNull(card);
        return new()
        {
            Folder = folder,
            Files = files,
            DeviceName = card.Device.DisplayName,
            CardIds = [IdOf(card)],
            Vendor = offer.Vendor,
            Channel = offer.Channel,
            Title = offer.Title,
            Version = offer.Version,
            InternalBuild = offer.InternalBuild,
            Date = offer.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DownloadUrl = offer.DownloadUrl?.AbsoluteUri ?? throw new ArgumentException("The offer has no installer.", nameof(offer)),
            ReleaseNotesUrl = offer.ReleaseNotesUrl?.AbsoluteUri,
            IsWhql = offer.IsWhql,
        };
    }

    /// <summary>
    /// The title, when no number is in it but the version. WHY: it is in the question the user agrees to, and a folder that somebody
    /// changed must not promise another version there than the one that goes in.
    /// </summary>
    private string PlainTitle()
    {
        string rest = Title.Replace(Version, "", StringComparison.Ordinal);
        return Title.Length is > 0 and <= 100 && !rest.Any(c => char.IsDigit(c) || char.IsControl(c)) ? Title
            : Vendor == GpuVendor.Nvidia ? "NVIDIA graphics driver" : "AMD graphics driver";
    }

    /// <summary>The maker's offer again; its address only names where the file came from.</summary>
    /// <exception cref="InvalidDataException">The maker, version, date or address can't be used.</exception>
    public GpuDriverOffer ToOffer()
    {
        bool known = (Vendor, Channel) switch
        {
            (GpuVendor.Nvidia, GpuChannel.GameReady or GpuChannel.Studio) => NvidiaVersion.TryParse(Version, out _),
            (GpuVendor.Amd, GpuChannel.Recommended or GpuChannel.Optional) => DriverVersion.TryParse(Version, out _) && AmdRelease.BuildVersion(InternalBuild) is not null,
            _ => false,
        };
        if (!known)
        {
            throw new InvalidDataException($"'{Vendor} {Channel} {Version}' is not a graphics driver DYDUŚ knows.");
        }

        if (!DateOnly.TryParseExact(Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new InvalidDataException($"'{Date}' is not a date.");
        }

        if (!Uri.TryCreate(DownloadUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidDataException($"'{DownloadUrl}' is not an HTTPS download.");
        }

        return new()
        {
            Vendor = Vendor,
            Channel = Channel,
            Title = PlainTitle(),
            Version = Version,
            InternalBuild = InternalBuild,
            Date = date,
            DownloadUrl = url,
            SizeBytes = Files[0].Bytes,
            ReleaseNotesUrl = Uri.TryCreate(ReleaseNotesUrl, UriKind.Absolute, out var notes) && notes.Scheme == Uri.UriSchemeHttps ? notes : null,
            IsWhql = IsWhql,
        };
    }
}
