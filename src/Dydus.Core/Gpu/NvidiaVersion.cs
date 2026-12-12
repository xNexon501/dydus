using System.Globalization;
using Dydus.Core.Drivers;

namespace Dydus.Core.Gpu;

/// <summary>
/// An NVIDIA driver release as NVIDIA names it, e.g. <c>621.40</c>, stored as the five digits <c>62140</c>.
/// </summary>
public readonly record struct NvidiaVersion(int Value) : IComparable<NvidiaVersion>
{
    /// <summary>Parses <c>ddd.dd</c> (three digits, a dot, two digits), as NVIDIA's lookup service returns it.</summary>
    public static bool TryParse(string? text, out NvidiaVersion version)
    {
        version = default;
        if (text is not { Length: 6 } || text[3] != '.'
            || !int.TryParse(text.AsSpan(0, 3), NumberStyles.None, CultureInfo.InvariantCulture, out int major)
            || !int.TryParse(text.AsSpan(4, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int minor))
        {
            return false;
        }

        version = new NvidiaVersion((major * 100) + minor);
        return true;
    }

    /// <summary>
    /// The NVIDIA release of an installed driver from its Windows version: the last digit of the third part followed by
    /// the fourth part as four digits (<c>32.0.15.6636</c> -> <c>566.36</c>). WHY this rule: it is how NVIDIA's
    /// Windows driver versions have been numbered for years. No NVIDIA document stating it could be read (the release
    /// notes PDF only gives the NVIDIA number), but two real packages follow it (621.40 installs 32.0.16.2140, 621.47
    /// installs 32.0.16.2147). Null when the fourth part has more than four digits, which this rule can't come from.
    /// </summary>
    public static NvidiaVersion? FromDriverVersion(DriverVersion driverVersion) =>
        driverVersion.Revision > 9999 ? null : new NvidiaVersion(((driverVersion.Build % 10) * 10000) + driverVersion.Revision);

    public int CompareTo(NvidiaVersion other) => Value.CompareTo(other.Value);

    public static bool operator <(NvidiaVersion left, NvidiaVersion right) => left.Value < right.Value;

    public static bool operator >(NvidiaVersion left, NvidiaVersion right) => left.Value > right.Value;

    public static bool operator <=(NvidiaVersion left, NvidiaVersion right) => left.Value <= right.Value;

    public static bool operator >=(NvidiaVersion left, NvidiaVersion right) => left.Value >= right.Value;

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Value / 100}.{Value % 100:D2}");
}
