using System.Globalization;
using Dydus.Core.DriverPackages;
using Dydus.Core.Hardware;

namespace Dydus.App;

/// <summary>One old driver package on the Tools tab, with a checkbox.</summary>
public sealed class CleanupRow
{
    public CleanupRow(CleanupCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        Candidate = candidate;
        var package = candidate.Package;
        var inf = package.Inf;

        Selected = candidate.ChosenByDefault;
        Name = NameOf(package);
        Reason = candidate.Reason switch
        {
            CleanupReason.OlderVersion => Strings.Format("Cleanup_ReasonOlder", candidate.Newer!.Inf.DriverVersion?.ToString() ?? ""),
            CleanupReason.OlderForThisPc => Strings.Format("Cleanup_ReasonOlderForThisPc", candidate.Newer!.Inf.DriverVersion?.ToString() ?? ""),
            _ => Strings.Format("Cleanup_ReasonNotConnected", string.Join(", ", candidate.NotConnectedNames().Select(d =>
                d.Last is { } last ? Strings.Format("Cleanup_LastConnected", d.Name, last.ToLocalTime().ToString("d", CultureInfo.CurrentCulture)) : d.Name))),
        };
        if (candidate.IsExtension)
        {
            Reason += " " + Strings.Get("Cleanup_ExtensionNote");
        }
        Details = string.Join("  |  ", new[]
        {
            package.OriginalName,
            inf.DriverDate?.ToString("d", CultureInfo.CurrentCulture),
            package.PublishedName,
        }.Where(s => !string.IsNullOrWhiteSpace(s)));
        Size = package.Size is { } bytes ? StoreCleanup.FormatSize(bytes, CultureInfo.CurrentCulture) : Strings.Get("Cleanup_SizeUnknown");
    }

    public CleanupCandidate Candidate { get; }

    /// <summary>e.g. "Intel - network card, 24.30.1.1": who made it and what it is for. The file name says neither.</summary>
    internal static string NameOf(StorePackage package)
    {
        var inf = package.Inf;
        var kind = DeviceKinds.Of(inf.ClassGuid);
        string what = kind == DeviceKind.Other ? package.OriginalName : Strings.Get($"Kind_{kind}");
        string name = string.IsNullOrWhiteSpace(inf.Provider) ? what : $"{inf.Provider} - {what}";
        return inf.DriverVersion is { } version ? $"{name}, {version}" : name;
    }

    /// <summary>Bound two-way to the row's checkbox.</summary>
    public bool? Selected { get; set; }

    public string Name { get; }

    public string Reason { get; }

    public string Details { get; }

    public string Size { get; }
}
