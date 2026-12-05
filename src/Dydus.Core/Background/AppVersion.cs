using System.Globalization;

namespace Dydus.Core.Background;

/// <summary>
/// A DYDUŚ version as Semantic Versioning 2.0.0 writes it (<c>1.2.3</c>, <c>1.2.3-beta.1</c>), compared by SemVer
/// precedence. Release tags may start with "v"; build metadata ("+...") is ignored, as SemVer says.
/// </summary>
public sealed record AppVersion(int Major, int Minor, int Patch, IReadOnlyList<string> Prerelease) : IComparable<AppVersion>
{
    /// <summary>The version, or null when <paramref name="text"/> is not a SemVer version (with an optional leading "v").</summary>
    public static AppVersion? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 100)
        {
            return null;
        }

        var span = text.AsSpan().Trim();
        if (span.Length > 0 && span[0] is 'v' or 'V')
        {
            span = span[1..];
        }

        int plus = span.IndexOf('+');
        if (plus >= 0)
        {
            span = span[..plus];
        }

        string? prerelease = null;
        int dash = span.IndexOf('-');
        if (dash >= 0)
        {
            prerelease = span[(dash + 1)..].ToString();
            span = span[..dash];
        }

        string[] core = span.ToString().Split('.');
        if (core.Length != 3 || !TryNumber(core[0], out int major) || !TryNumber(core[1], out int minor) || !TryNumber(core[2], out int patch))
        {
            return null;
        }

        if (prerelease is null)
        {
            return new AppVersion(major, minor, patch, []);
        }

        string[] identifiers = prerelease.Split('.');
        return identifiers.All(IsIdentifier) ? new AppVersion(major, minor, patch, identifiers) : null;
    }

    public bool IsPrerelease => Prerelease.Count > 0;

    public int CompareTo(AppVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        int result = Major.CompareTo(other.Major);
        if (result == 0)
        {
            result = Minor.CompareTo(other.Minor);
        }

        if (result == 0)
        {
            result = Patch.CompareTo(other.Patch);
        }

        return result != 0 ? result : ComparePrerelease(Prerelease, other.Prerelease);
    }

    public bool IsNewerThan(AppVersion other) => CompareTo(other) > 0;

    public static bool operator <(AppVersion? left, AppVersion? right) => Compare(left, right) < 0;

    public static bool operator <=(AppVersion? left, AppVersion? right) => Compare(left, right) <= 0;

    public static bool operator >(AppVersion? left, AppVersion? right) => Compare(left, right) > 0;

    public static bool operator >=(AppVersion? left, AppVersion? right) => Compare(left, right) >= 0;

    private static int Compare(AppVersion? left, AppVersion? right) =>
        left is null ? (right is null ? 0 : -1) : left.CompareTo(right);

    public override string ToString() =>
        IsPrerelease ? $"{Major}.{Minor}.{Patch}-{string.Join('.', Prerelease)}" : $"{Major}.{Minor}.{Patch}";

    public bool Equals(AppVersion? other) => other is not null && CompareTo(other) == 0;

    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, ToString());

    /// <summary>SemVer 11.3/11.4: a version without a prerelease is higher; identifiers compare one by one.</summary>
    private static int ComparePrerelease(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return Math.Sign(b.Count.CompareTo(a.Count));
        }

        for (int i = 0; i < Math.Min(a.Count, b.Count); i++)
        {
            bool aNumber = TryNumber(a[i], out int an);
            bool bNumber = TryNumber(b[i], out int bn);
            int result = (aNumber, bNumber) switch
            {
                (true, true) => an.CompareTo(bn),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(a[i], b[i]),
            };

            if (result != 0)
            {
                return Math.Sign(result);
            }
        }

        return a.Count.CompareTo(b.Count);
    }

    /// <summary>A SemVer numeric identifier: digits, no leading zero.</summary>
    private static bool TryNumber(string text, out int value)
    {
        value = 0;
        return text.Length > 0
            && (text.Length == 1 || text[0] != '0')
            && text.All(char.IsAsciiDigit)
            && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool IsIdentifier(string text) =>
        text.Length > 0
        && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
        && (!text.All(char.IsAsciiDigit) || TryNumber(text, out _));
}
