using System.ComponentModel;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Devices.DeviceAndDriverInstallation;

namespace Dydus.Windows.Trust;

/// <summary>
/// Extracts a CAB with SetupAPI's <c>SetupIterateCabinetW</c> (no <c>expand.exe</c>, no command line).
/// Every name in the cabinet is checked before anything is written: no absolute paths, no <c>..</c>, no drive or
/// stream syntax, no duplicates, and the result must stay inside the target folder. Also bounded in file count and
/// total size, since the CAB comes from the internet (its signature is checked first, but limits cost nothing).
/// </summary>
public static unsafe class CabinetExtractor
{
    public const int MaxFiles = 10_000;

    /// <summary>Uncompressed. WHY 4 GiB: large display driver packages unpack to a little over 1 GB.</summary>
    public const long MaxTotalBytes = 4L << 30;

    /// <summary>
    /// Extracts <paramref name="cabinetPath"/> into <paramref name="targetDirectory"/> (an existing, empty folder)
    /// and returns the extracted files as paths relative to it.
    /// </summary>
    /// <exception cref="PackageVerificationException">A bad name, a limit exceeded, or SetupAPI failed.</exception>
    public static IReadOnlyList<string> Extract(string cabinetPath, string targetDirectory) =>
        ExtractSome(cabinetPath, targetDirectory, _ => true, MaxTotalBytes, CancellationToken.None, out _);

    /// <summary>
    /// Extracts only the files <paramref name="include"/> accepts (given the path relative to the target folder) and
    /// returns them; <paramref name="allFiles"/> lists every file in the cabinet. Every name is checked, extracted or
    /// not. WHY: a whole-model driver pack unpacks to more than 5 GB, most of which (graphics, firmware, applications)
    /// is never installed, so only what is needed is written.
    /// </summary>
    /// <param name="maxTotalBytes">Limit on the uncompressed size of the extracted files.</param>
    /// <param name="maxFiles">Limit on the number of files in the cabinet, extracted or not.</param>
    /// <exception cref="PackageVerificationException">A bad name, a limit exceeded, or SetupAPI failed.</exception>
    /// <exception cref="IOException">The disk is full.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public static IReadOnlyList<string> ExtractSome(
        string cabinetPath,
        string targetDirectory,
        Func<string, bool> include,
        long maxTotalBytes,
        CancellationToken ct,
        out IReadOnlyList<string> allFiles,
        int maxFiles = MaxFiles)
    {
        ArgumentNullException.ThrowIfNull(include);
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory)) + Path.DirectorySeparatorChar;
        if (Directory.EnumerateFileSystemEntries(root).Any())
        {
            throw new PackageVerificationException($"Extraction folder is not empty: {root}");
        }

        var state = new State(root, include, maxTotalBytes, maxFiles, ct);
        PSP_FILE_CALLBACK_W callback = state.Callback;
        bool ok;
        try
        {
            ok = PInvoke.SetupIterateCabinet(Path.GetFullPath(cabinetPath), callback, null);
        }
        finally
        {
            GC.KeepAlive(callback);
        }

        int lastError = Marshal.GetLastPInvokeError();
        ct.ThrowIfCancellationRequested();
        if (state.Error is { } error)
        {
            throw new PackageVerificationException($"Refusing {Path.GetFileName(cabinetPath)}: {error}");
        }

        // WHY apart from a bad package: that one is left out for a week, and here nothing is wrong with it.
        if (!ok && lastError is ERROR_DISK_FULL or ERROR_HANDLE_DISK_FULL)
        {
            throw new IOException(new Win32Exception(lastError).Message);
        }

        if (!ok)
        {
            throw new PackageVerificationException($"Could not extract {Path.GetFileName(cabinetPath)}.", new Win32Exception(lastError));
        }

        ExtractionPath.CheckOnDisk(root, state.Files, Path.GetFileName(cabinetPath));
        allFiles = [.. state.All.Order(StringComparer.OrdinalIgnoreCase)];
        return [.. state.Files.Order(StringComparer.OrdinalIgnoreCase)];
    }

    private const int ERROR_HANDLE_DISK_FULL = 39;
    private const int ERROR_DISK_FULL = 112;

    private sealed class State(string root, Func<string, bool> include, long maxTotalBytes, int maxFiles, CancellationToken ct)
    {
        private long _totalBytes;

        /// <summary>Every file in the cabinet.</summary>
        public HashSet<string> All { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The files extracted.</summary>
        public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? Error { get; private set; }

        public uint Callback(void* context, uint notification, nuint param1, nuint param2)
        {
            // WHY catch everything: this runs inside SetupIterateCabinetW. A managed exception can't unwind
            // through the native frames, so letting one escape would end the whole process.
            try
            {
                return Handle(notification, param1);
            }
#pragma warning disable CA1031 // Any failure must turn into a refused package, never cross the native boundary.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Error ??= $"extracting the cabinet failed: {ex.Message}";
                return notification == PInvoke.SPFILENOTIFY_FILEINCABINET ? PInvoke.FILEOP_SKIP : (uint)WIN32_ERROR_CANCELLED;
            }
        }

        private uint Handle(uint notification, nuint param1)
        {
            switch (notification)
            {
                case PInvoke.SPFILENOTIFY_FILEINCABINET:
                    return FileInCabinet((FILE_IN_CABINET_INFO_W*)param1);

                case PInvoke.SPFILENOTIFY_FILEEXTRACTED:
                    // Param1 is FILEPATHS_W; its Win32Error is the result of writing that file.
                    return ((FILEPATHS_W*)param1)->Win32Error;

                case PInvoke.SPFILENOTIFY_NEEDNEWCABINET:
                    // WHY: a package spread over several cabinets is not something a source should send.
                    Error ??= "the cabinet continues in another cabinet file";
                    return (uint)WIN32_ERROR_CANCELLED;

                default:
                    return 0;
            }
        }

        private const int WIN32_ERROR_CANCELLED = 1223;

        private uint FileInCabinet(FILE_IN_CABINET_INFO_W* info)
        {
            if (ct.IsCancellationRequested)
            {
                Error ??= "cancelled";
            }

            if (Error is not null)
            {
                // WHY skip instead of abort: skipping is documented for this notification; the error is raised
                // after SetupIterateCabinet returns, and nothing of the package is used.
                return PInvoke.FILEOP_SKIP;
            }

            string name = info->NameInCabinet.ToString();
            string? target = ExtractionPath.Resolve(root, name, out string? reason);
            string relative = target is null ? "" : target[root.Length..];
            if (target is null)
            {
                Error = reason;
            }
            else if (!All.Add(relative))
            {
                Error = $"the cabinet lists '{name}' twice";
            }
            else if (All.Count > maxFiles)
            {
                Error = $"more than {maxFiles} files";
            }
            else if (!include(relative))
            {
                return PInvoke.FILEOP_SKIP;
            }
            else if ((_totalBytes += info->FileSize) > maxTotalBytes)
            {
                Error = $"more than {maxTotalBytes} bytes uncompressed";
            }
            else if (File.Exists(target) || Directory.Exists(target))
            {
                Error = $"'{name}' already exists in the package folder";
            }

            if (Error is not null)
            {
                return PInvoke.FILEOP_SKIP;
            }

            Files.Add(relative);

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var span = info->FullTargetName.AsSpan();
            target.AsSpan().CopyTo(span);
            span[target!.Length] = '\0';
            return PInvoke.FILEOP_DOIT;
        }
    }
}

/// <summary>A downloaded package failed a check (signature, catalog, extraction, INF). Nothing of it is installed.</summary>
public sealed class PackageVerificationException : Exception
{
    public PackageVerificationException()
    {
    }

    public PackageVerificationException(string message)
        : base(message)
    {
    }

    public PackageVerificationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
