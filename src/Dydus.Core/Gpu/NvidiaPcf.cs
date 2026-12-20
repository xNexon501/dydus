using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.Gpu;

/// <summary>Whether NVIDIA's setup gets the component name <c>NVPCF</c>, and why.</summary>
/// <param name="Reason">For the log, e.g. which INF section asked for it.</param>
public sealed record NvidiaPcfDecision(bool Pass, string Reason);

/// <summary>
/// NVIDIA Platform Controllers and Framework (<c>NVPCF</c>): a laptop driver for the ACPI device <c>NVDA0820</c>
/// (Dynamic Boost, power shared between CPU and GPU). WHY it needs its own rule: with only <c>Display.Driver</c> and
/// <c>HDAudio.Driver</c> named, NVIDIA's setup leaves that device without a driver; named on a card whose INF section
/// doesn't support it, the whole install fails (0xE4000002 after two minutes, nothing installed; seen in a VM with the
/// 621.47 package). NVIDIA decides per laptop model: the card's install section in its display INF says
/// <c>NVSupportPCF = 1</c>. So the name is passed only when the PC has the device AND that section asks for it.
/// </summary>
public static class NvidiaPcf
{
    public const string AcpiHardwareId = @"ACPI\NVDA0820";

    /// <summary>The component name for NVIDIA's setup.</summary>
    public const string Component = "NVPCF";

    /// <summary>The package folder that holds the display INFs (one per laptop maker plus <c>nv_dispi.inf</c>).</summary>
    public const string InfFolder = "Display.Driver";

    private const string Flag = "NVSupportPCF";

    /// <summary>Whether one of the present devices is NVIDIA's platform controller.</summary>
    public static bool PcHasDevice(IEnumerable<Device> present)
    {
        ArgumentNullException.ThrowIfNull(present);
        return present.Any(d => d.HardwareIds.Contains(AcpiHardwareId, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Finds the card's model lines in the package's display INFs the way Windows ranks a match: the card's most
    /// specific ID that any INF names wins (hardware IDs first, then compatible IDs), on the models section Windows
    /// picks for <paramref name="platform"/>. Every install section matched there must set the flag. WHY every one:
    /// a wrong "yes" fails the whole install, a wrong "no" only leaves the platform controller without a driver,
    /// as before this rule.
    /// </summary>
    /// <param name="infs">The display INFs, each with its file name for the log.</param>
    public static NvidiaPcfDecision Decide(Device card, IEnumerable<(string Name, DriverInf Inf)> infs, TargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentNullException.ThrowIfNull(infs);
        ArgumentNullException.ThrowIfNull(platform);
        var models = infs.SelectMany(i => i.Inf.GetModels(platform).Select(m => (i.Name, i.Inf, Model: m))).ToList();
        foreach (string id in card.HardwareIds.Concat(card.CompatibleIds))
        {
            var matched = models.Where(m => m.Model.DeviceIds.Contains(id, StringComparer.OrdinalIgnoreCase)).ToList();
            if (matched.Count == 0)
            {
                continue;
            }

            var sections = matched
                .Select(m => (m.Name, Section: InstallSection(m.Inf.File, m.Model.InstallSection, platform), m.Inf))
                .ToList();
            var without = sections.Where(s => !SetsFlag(s.Inf.File, s.Section)).ToList();
            string where = string.Join(", ", sections.Select(s => $"{s.Name} [{s.Section}]").Distinct(StringComparer.OrdinalIgnoreCase));
            return without.Count == 0
                ? new(true, $"the card's section {where} for {id} supports it")
                : new(false, $"the card's section {where} for {id} does not support it");
        }

        return new(false, "the card is not in the package's display INFs");
    }

    /// <summary>
    /// The install section Windows uses for a model line: the one decorated with the architecture
    /// (<c>Section005.NTamd64</c>), else <c>.NT</c>, else the name as written (INF DDInstall section, Microsoft Learn).
    /// </summary>
    internal static string InstallSection(InfFile file, string name, TargetPlatform platform)
    {
        foreach (string candidate in (string[])[$"{name}.NT{platform.Architecture}", $"{name}.NT"])
        {
            if (file.HasSection(candidate))
            {
                return candidate;
            }
        }

        return name;
    }

    private static bool SetsFlag(InfFile file, string section) =>
        file.GetEntry(section, Flag)?.Value(0)?.Trim() == "1";
}
