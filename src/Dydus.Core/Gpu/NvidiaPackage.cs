using System.Globalization;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.Gpu;

/// <summary>
/// Whether an NVIDIA installer is the release it is said to be. WHY needed for a file from a USB stick: NVIDIA signs every release
/// with the same name and publishes no hashes, and the file's own version is that of the self-extractor, so an old package put
/// in the place of the downloaded one would pass every other check.
/// </summary>
public static class NvidiaPackage
{
    /// <param name="card">With the driver it has now.</param>
    /// <param name="infs">The package's display INFs (<see cref="NvidiaPcf.InfFolder"/>), each with its file name.</param>
    /// <param name="version">The promised release, e.g. <c>621.47</c>.</param>
    /// <returns>Null when every INF with a driver for the card is of that release and not older than its driver; otherwise what is wrong.</returns>
    public static string? Mismatch(Device card, IEnumerable<(string Name, DriverInf Inf)> infs, TargetPlatform platform, string version)
    {
        var (_, matched) = NvidiaPcf.Match(card, infs, platform);
        if (matched.Count == 0)
        {
            return "the NVIDIA package has no driver for this card";
        }

        foreach (var (name, inf, _) in matched)
        {
            var release = inf.DriverVersion is { } driver ? NvidiaVersion.FromDriverVersion(driver) : null;
            if (release?.ToString() != version)
            {
                return $"the NVIDIA package is release {release?.ToString() ?? "?"} ({name}), not {version}";
            }

            // WHY the date from the INF too: a higher number on an older date is an old branch that must not replace a newer driver
            // (GpuUpdateRule), and the date the folder's manifest names is not signed by anyone.
            if (!GpuUpdateRule.HasNoVendorDriver(card) && inf.DriverDate < card.Driver!.Date)
            {
                return string.Create(CultureInfo.InvariantCulture, $"the NVIDIA package is from {inf.DriverDate:yyyy-MM-dd}, older than the card's driver ({card.Driver.Date:yyyy-MM-dd})");
            }
        }

        return null;
    }
}
