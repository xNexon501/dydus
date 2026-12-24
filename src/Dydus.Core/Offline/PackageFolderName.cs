using System.Globalization;
using System.Text;

namespace Dydus.Core.Offline;

/// <summary>
/// The name of a package's folder in an offline folder or a driver backup: a number and what is inside, e.g.
/// <c>packages/1-Network-Intel-Wi-Fi-6E-AX211</c>. WHY: DYDUŚ finds a package through the manifest, but Windows' own setup asks
/// the user to pick the network driver on the stick, and a folder called "1" says nothing.
/// </summary>
public static class PackageFolderName
{
    /// <summary>WHY: long enough for a device's name, short enough to read in a file dialog.</summary>
    private const int MaxLabel = 40;

    /// <param name="number">Unique in the folder; it makes the name unique.</param>
    /// <param name="kind">Put before the name, e.g. <c>Network</c>; null for nothing.</param>
    /// <param name="name">The device or driver inside, in any script.</param>
    /// <param name="files">The package's files. WHY: the folder's name and a file's path share one length limit, and a long name
    /// must not be the reason why a package can't be kept.</param>
    public static string For(string parent, int number, string? kind, string name, IEnumerable<string> files)
    {
        ArgumentException.ThrowIfNullOrEmpty(parent);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(files);
        string plain = string.Create(CultureInfo.InvariantCulture, $"{parent}/{number}");
        int room = OfflineManifestSerializer.MaxPathLength - plain.Length - "-/".Length - files.Select(f => f.Length).DefaultIfEmpty(0).Max();
        string label = Label(kind is null ? name : $"{kind} {name}", Math.Min(MaxLabel, room));
        return label.Length == 0 ? plain : $"{plain}-{label}";
    }

    /// <summary>The number a folder name starts with; 0 for a name that is not one of these.</summary>
    public static int NumberOf(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        string name = folder[(folder.LastIndexOf('/') + 1)..];
        int end = name.IndexOf('-', StringComparison.Ordinal);
        return int.TryParse(end < 0 ? name : name[..end], NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number : 0;
    }

    /// <summary>
    /// Letters, digits and dots, with one hyphen for anything else. WHY ASCII only: FAT32 sticks, and a Windows setup that has no
    /// font for the name yet. Whole words are left out at the end when it gets too long.
    /// </summary>
    private static string Label(string text, int max)
    {
        // "(R)", "(TM)" and "(C)" are in half of all device names and say nothing.
        foreach (string mark in (string[])["(R)", "(TM)", "(C)"])
        {
            text = text.Replace(mark, " ", StringComparison.OrdinalIgnoreCase);
        }

        // WHY through UTF-8: a name that was cut in the middle of a character can't be normalized, and one bad name must not end a
        // whole backup. The half character becomes a replacement character, which is left out below.
        text = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));
        var label = new StringBuilder();
        foreach (char c in text.Normalize(NormalizationForm.FormD))
        {
            if (char.IsAsciiLetterOrDigit(c) || (c == '.' && label.Length > 0 && label[^1] != '-'))
            {
                label.Append(c);
            }
            else if (label.Length > 0 && label[^1] != '-' && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                label.Append('-');
            }
        }

        string all = label.ToString().TrimEnd('-', '.');
        if (all.Length <= max)
        {
            return all;
        }

        int cut = max <= 0 ? -1 : all.LastIndexOf('-', max);
        return cut <= 0 ? "" : all[..cut].TrimEnd('-', '.');
    }
}
