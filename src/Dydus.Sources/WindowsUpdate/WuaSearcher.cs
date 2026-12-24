using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Windows.Win32.Foundation;
using Windows.Win32.System.UpdateAgent;

namespace Dydus.Sources.WindowsUpdate;

/// <summary>
/// Thin COM glue over the Windows Update Agent API: one search for driver updates that Windows Update offers this PC, and
/// the mark that hides one of them there. Nothing is downloaded or installed here.
/// </summary>
internal static class WuaSearcher
{
    /// <summary>
    /// WHY no device filter: WUA has no hardware ID criterion, it matches the PC's devices itself. WHY hidden ones too (no
    /// "IsHidden=0"): hiding keeps Windows Update from installing a driver by itself, and it must be possible to show it again.
    /// </summary>
    private const string Criteria = "IsInstalled=0 and Type='Driver'";

    /// <summary>A search took 14 s on the dev PC; a stalled Windows Update service must not hang the check.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    public static Task<IReadOnlyList<WuaDriverUpdate>> SearchAsync(CancellationToken cancellationToken) =>
        RunAsync(() => Search(Criteria, online: true, Read), cancellationToken);

    /// <summary>Hides these updates in Windows Update, or shows them there again. Needs an elevated process.</summary>
    /// <returns>The IDs of the updates that have the mark now as asked; one that Windows Update no longer has is missing.</returns>
    public static async Task<IReadOnlyList<string>> SetHiddenAsync(IReadOnlyList<string> updateIds, bool hidden, CancellationToken cancellationToken)
    {
        string criteria = CriteriaOf(updateIds);

        // WHY collected here: a search that breaks off after some of them has changed those, and the caller must know.
        var done = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Mark(IWindowsDriverUpdate4 update)
        {
            update.IsHidden = hidden;
            return done.TryAdd(Take(update.Identity.UpdateID) ?? "", true);
        }

        // WHY offline first: the check has just asked Windows Update, and its answer is still on the PC; asking again takes
        // up to half a minute.
        foreach (bool online in (bool[])[false, true])
        {
            try
            {
                await RunAsync(() => Search(criteria, online, Mark), cancellationToken).ConfigureAwait(false);
            }
            catch (SourceException) when (!online || !done.IsEmpty)
            {
            }

            if (done.Count >= updateIds.Count)
            {
                break;
            }
        }

        return [.. done.Keys];
    }

    /// <summary>WHY only GUIDs: the text becomes part of a search expression.</summary>
    internal static string CriteriaOf(IReadOnlyList<string> updateIds)
    {
        ArgumentNullException.ThrowIfNull(updateIds);
        return updateIds.Count > 0
            ? string.Join(" or ", updateIds.Select(id => $"UpdateID='{Guid.Parse(id):D}'"))
            : throw new ArgumentException("No update named.", nameof(updateIds));
    }

    private static async Task<IReadOnlyList<T>> RunAsync<T>(Func<List<T>> work, CancellationToken cancellationToken)
    {
        // WHY a dedicated task: IUpdateSearcher.Search is synchronous and can't be cancelled. On cancel or
        // timeout the search is abandoned and its result dropped.
        var search = Task.Run(work, CancellationToken.None);
        try
        {
            return await search.WaitAsync(Timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new SourceException($"Windows Update did not answer within {Timeout.TotalMinutes:0} minutes.", ex);
        }
    }

    private static List<T> Search<T>(string criteriaText, bool online, Func<IWindowsDriverUpdate4, T> each)
    {
        try
        {
            var session = (IUpdateSession)new UpdateSession();
            var searcher = session.CreateUpdateSearcher();

            // WHY Windows Update explicitly: the default follows group policy, which on managed PCs points
            // at a WSUS server that usually carries no drivers.
            searcher.ServerSelection = ServerSelection.ssWindowsUpdate;
            searcher.Online = online;

            // WHY superseded ones too: once a newer driver is hidden, Windows Update offers the older one it had replaced
            // (Microsoft Learn, IUpdateSearcher.Search), so hiding only the newest would not keep it away.
            searcher.IncludePotentiallySupersededUpdates = true;

            ISearchResult result;
            var criteria = new BSTR(Marshal.StringToBSTR(criteriaText));
            try
            {
                result = searcher.Search(criteria);
            }
            finally
            {
                Marshal.FreeBSTR(criteria);
            }

            if (result.ResultCode is not (OperationResultCode.orcSucceeded or OperationResultCode.orcSucceededWithErrors))
            {
                throw new SourceException($"Windows Update search ended with {result.ResultCode}.");
            }

            var updates = result.Updates;
            var list = new List<T>(updates.Count);
            for (int i = 0; i < updates.Count; i++)
            {
                if (updates.get_Item(i) is IWindowsDriverUpdate4 driver)
                {
                    list.Add(each(driver));
                }
            }

            return list;
        }
        catch (COMException ex)
        {
            // Typical: 0x8024402C (no connection), 0x80070422 (Windows Update service disabled).
            throw new SourceException($"Windows Update search failed (0x{ex.HResult:X8}): {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is InvalidCastException or UnauthorizedAccessException)
        {
            // InvalidCastException: the Windows Update Agent on this system lacks an interface DYDUŚ uses.
            throw new SourceException($"Windows Update search failed: {ex.Message}", ex);
        }
    }

    private static WuaDriverUpdate Read(IWindowsDriverUpdate4 driver)
    {
        var ids = new List<string>();
        var entries = driver.WindowsDriverUpdateEntries;
        for (int i = 0; i < entries.Count; i++)
        {
            AddId(ids, Take(entries.get_Item(i).DriverHardwareID));
        }

        AddId(ids, Take(driver.DriverHardwareID));

        double verDate = driver.DriverVerDate;
        return new WuaDriverUpdate
        {
            UpdateId = Take(driver.Identity.UpdateID) ?? "",
            Title = Take(driver.Title) ?? "",
            HardwareIds = ids,
            // DriverVerDate is an OLE automation date (days since 1899-12-30); 0 means not set.
            Date = verDate > 0 ? DateOnly.FromDateTime(DateTime.FromOADate(verDate)) : null,
            Provider = Take(driver.DriverProvider),
            Manufacturer = Take(driver.DriverManufacturer),
            Class = Take(driver.DriverClass),
            IsHidden = driver.IsHidden,
            Replaces = Read(driver.SupersededUpdateIDs),
        };
    }

    private static List<string> Read(IStringCollection texts)
    {
        var list = new List<string>();
        for (int i = 0; i < texts.Count; i++)
        {
            AddId(list, Take(texts.get_Item(i)));
        }

        return list;
    }

    private static void AddId(List<string> ids, string? id)
    {
        if (!string.IsNullOrWhiteSpace(id) && !ids.Contains(id, StringComparer.OrdinalIgnoreCase))
        {
            ids.Add(id);
        }
    }

    /// <summary>Copies a BSTR the API handed over and frees it (the caller owns returned BSTRs).</summary>
    private static unsafe string? Take(BSTR value)
    {
        if (value.Value is null)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringBSTR((IntPtr)value.Value);
        }
        finally
        {
            Marshal.FreeBSTR((IntPtr)value.Value);
        }
    }
}
