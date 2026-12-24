using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Dydus.Windows;

/// <summary>
/// Decodes raw DEVPROPTYPE buffers returned by <c>SetupDiGetDevicePropertyW</c> / <c>SetupDiGetClassPropertyW</c>.
/// Pure functions, so they are unit-tested without touching real devices.
/// </summary>
internal static class PropertyDecoder
{
    /// <summary>DEVPROP_TYPE_STRING: NUL-terminated UTF-16.</summary>
    public static string? DecodeString(ReadOnlySpan<byte> raw)
    {
        var chars = MemoryMarshal.Cast<byte, char>(raw);
        var nul = chars.IndexOf('\0');
        var text = (nul >= 0 ? chars[..nul] : chars).ToString().Trim();
        return text.Length == 0 ? null : text;
    }

    /// <summary>DEVPROP_TYPE_STRING_LIST: REG_MULTI_SZ style, strings separated by NUL, ended by an empty string.</summary>
    public static IReadOnlyList<string> DecodeStringList(ReadOnlySpan<byte> raw)
    {
        var chars = MemoryMarshal.Cast<byte, char>(raw);
        var result = new List<string>();
        foreach (var range in chars.Split('\0'))
        {
            var item = chars[range].Trim();
            if (!item.IsEmpty)
            {
                result.Add(item.ToString());
            }
        }

        return result;
    }

    /// <summary>DEVPROP_TYPE_UINT32, little-endian.</summary>
    public static uint? DecodeUInt32(ReadOnlySpan<byte> raw) =>
        raw.Length >= sizeof(uint) ? BinaryPrimitives.ReadUInt32LittleEndian(raw) : null;

    /// <summary>
    /// DEVPROP_TYPE_FILETIME. WHY UTC: the INF <c>DriverVer</c> date is stored as midnight UTC of that day,
    /// so converting to local time would shift it to the previous day west of Greenwich.
    /// </summary>
    public static DateOnly? DecodeFileTimeDate(ReadOnlySpan<byte> raw) =>
        DecodeFileTime(raw) is { } time ? DateOnly.FromDateTime(time.UtcDateTime) : null;

    /// <summary>DEVPROP_TYPE_FILETIME, a moment in UTC.</summary>
    public static DateTimeOffset? DecodeFileTime(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < sizeof(long))
        {
            return null;
        }

        var ticks = BinaryPrimitives.ReadInt64LittleEndian(raw);
        if (ticks <= 0 || ticks > DateTime.MaxValue.ToFileTimeUtc())
        {
            return null;
        }

        return new DateTimeOffset(DateTime.FromFileTimeUtc(ticks));
    }

    /// <summary>DEVPROP_TYPE_GUID.</summary>
    public static Guid? DecodeGuid(ReadOnlySpan<byte> raw) =>
        raw.Length >= 16 ? new Guid(raw[..16]) : null;

    /// <summary>DEVPROP_TYPE_BOOLEAN: one byte, DEVPROP_TRUE is 0xFF, DEVPROP_FALSE is 0.</summary>
    public static bool? DecodeBoolean(ReadOnlySpan<byte> raw) =>
        raw.Length >= 1 ? raw[0] != 0 : null;
}
