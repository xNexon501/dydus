using System.Globalization;
using Dydus.Core.Inf;

namespace Dydus.Core.Gpu;

/// <summary>
/// What a driver's own INF sets, for putting back a change that was made outside DYDUŚ (no history entry knows the old
/// value then). WHY from the INF: it is what Windows wrote when the driver went in, so it is the maker's value for this
/// very driver.
/// </summary>
public static class MakerValues
{
    /// <summary>
    /// A <c>PowerSettings</c> value of the audio driver, from its <c>AddReg</c> line
    /// (<c>HKR,PowerSettings,ConservationIdleTime,1,0A,00,00,00</c> in AMD's <c>AtihdWT6.inf</c>). Null when the INF
    /// doesn't set it: the value is then deleted, as it was before the driver's INF ran.
    /// </summary>
    /// <exception cref="InvalidDataException">The INF sets it in a form we don't read, or to more than one value.</exception>
    public static uint? PowerSetting(InfFile inf, string name)
    {
        ArgumentNullException.ThrowIfNull(inf);
        ArgumentNullException.ThrowIfNull(name);
        var found = inf.AllLines
            .Where(l => l.Key is null && l.Values.Count >= 4
                && Is(l.Values[0], "HKR") && Is(l.Values[1], "PowerSettings") && Is(inf.Expand(l.Values[2]), name))
            .Select(l => Number(l, name))
            .Distinct()
            .ToList();
        return found.Count switch
        {
            0 => null,
            1 => found[0],

            // WHY refuse: the INF may give each kind of device its own time, and guessing which one is this device's could
            // write another device's value.
            _ => throw new InvalidDataException($"the driver's INF sets {name} to more than one value"),
        };
    }

    /// <summary>
    /// The <c>StartType</c> the INF gives a service, from its <c>AddService</c> line and that line's service install section
    /// (<c>StartType = %SERVICE_DEMAND_START%</c> in <c>amdfendr.inf</c>, its Strings section holds the number).
    /// </summary>
    /// <exception cref="InvalidDataException">The INF doesn't install the service, or not with one start type we read.</exception>
    public static int StartType(InfFile inf, string service)
    {
        ArgumentNullException.ThrowIfNull(inf);
        ArgumentNullException.ThrowIfNull(service);
        var types = inf.AllLines
            .Where(l => Is(l.Key, "AddService") && l.Values.Count >= 3 && Is(inf.Expand(l.Values[0]), service))
            .Select(l => inf.GetEntry(inf.Expand(l.Values[2]), "StartType")?.Value(0) is { } raw && ParseNumber(inf.Expand(raw)) is { } start and <= 4
                ? (int)start
                : throw new InvalidDataException($"the INF gives the service {service} no start type we can read"))
            .Distinct()
            .ToList();
        return types.Count == 1 ? types[0]
            : types.Count == 0 ? throw new InvalidDataException($"the INF does not install the service {service}")
            : throw new InvalidDataException($"the INF gives the service {service} more than one start type");
    }

    /// <summary>
    /// The number an <c>AddReg</c> line writes: flags 1 (<c>FLG_ADDREG_BINVALUETYPE</c>) with four bytes, little-endian, or
    /// <c>0x10001</c> (<c>FLG_ADDREG_TYPE_DWORD</c>) with one number.
    /// </summary>
    private static uint Number(InfLine line, string name)
    {
        uint? flags = ParseNumber(line.Values[3]);
        var data = line.Values.Skip(4).ToList();
        if (flags == 1 && data.Count == 4)
        {
            uint value = 0;
            for (int i = 0; i < 4; i++)
            {
                if (!byte.TryParse(data[i].Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
                {
                    break;
                }

                value |= (uint)b << (8 * i);
                if (i == 3)
                {
                    return value;
                }
            }
        }
        else if (flags == 0x10001 && data.Count == 1 && ParseNumber(data[0]) is { } number)
        {
            return number;
        }

        throw new InvalidDataException($"the driver's INF sets {name} in a form DYDUŚ does not read");
    }

    /// <summary>A decimal number or one written as <c>0x...</c>, as INFs use both.</summary>
    private static uint? ParseNumber(string text)
    {
        text = text.Trim();
        return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? uint.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint hex) ? hex : null
            : uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out uint dec) ? dec : null;
    }

    private static bool Is(string? a, string b) => string.Equals(a?.Trim(), b, StringComparison.OrdinalIgnoreCase);
}
