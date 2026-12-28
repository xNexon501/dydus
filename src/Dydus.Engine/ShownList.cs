using System.Collections.ObjectModel;

namespace Dydus.Engine;

/// <summary>Brings a list that is on the screen up to date.</summary>
public static class ShownList
{
    /// <summary>
    /// Makes <paramref name="shown"/> the same as <paramref name="next"/>, and touches only what differs. WHY: a list that is filled
    /// again loses its place, the keyboard focus and the rows the user opened.
    /// </summary>
    /// <param name="key">Items with the same key look the same, so the shown one stays.</param>
    public static void Update<T>(ObservableCollection<T> shown, IReadOnlyList<T> next, Func<T, string> key)
    {
        ArgumentNullException.ThrowIfNull(shown);
        ArgumentNullException.ThrowIfNull(next);
        var keys = shown.Select(key).ToList();
        var wanted = next.Select(key).ToList();
        var stays = wanted.ToHashSet(StringComparer.Ordinal);

        // WHY first: what is left then is in order already, and the rest is only put in between.
        for (int i = keys.Count - 1; i >= 0; i--)
        {
            if (!stays.Contains(keys[i]))
            {
                shown.RemoveAt(i);
                keys.RemoveAt(i);
            }
        }

        for (int i = 0; i < wanted.Count; i++)
        {
            int at = keys.IndexOf(wanted[i], i);
            if (at == i)
            {
                continue;
            }

            var item = at < 0 ? next[i] : shown[at];
            if (at > i)
            {
                shown.RemoveAt(at);
                keys.RemoveAt(at);
            }

            shown.Insert(i, item);
            keys.Insert(i, wanted[i]);
        }

        while (shown.Count > next.Count)
        {
            shown.RemoveAt(shown.Count - 1);
        }
    }
}
