using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Dydus.Core;
using Dydus.Core.Drivers;

namespace Dydus.Sources.Download;

/// <param name="TotalBytes">From the response's Content-Length, when the server sent one.</param>
public readonly record struct DownloadProgress(long Bytes, long? TotalBytes);

/// <summary>
/// Downloads driver packages: HTTPS only, allowlisted hosts only (also for redirects), a size limit, an idle and a
/// total timeout, enough free disk space, and the file must hash to what the source said (each of SHA-256, SHA-512
/// and SHA-1 that it gave). A file that fails any check is deleted. It does not judge the content: signatures are
/// checked after the download.
/// </summary>
public sealed class PackageDownloader : IDisposable
{
    /// <summary>
    /// WHY 1 GiB: catalog driver CABs seen so far are well under 100 MB. Anything larger is not a catalog driver package.
    /// </summary>
    public const long DefaultMaxBytes = 1L << 30;

    /// <summary>
    /// NVIDIA's and AMD's installers were about 1 GB in November 2026 (NVIDIA 621.40: 1,035,795,016 bytes; AMD 26.11.2:
    /// 1,002,407,496 bytes) and AMD's combined package 1.7 GB. WHY so far above that: they grow every year, and the limit is only
    /// there against an answer without an end. The free space on the disk is checked apart from it.
    /// </summary>
    public const long VendorMaxBytes = 8L << 30;

    private const int MaxRedirects = 3;

    /// <summary>
    /// WHY two limits: an attempt that brought new bytes is resumed and does not count as a failure (a 1 GB download
    /// over a flaky connection can drop several times), but two attempts in a row without a single new byte end it,
    /// and so does the overall cap.
    /// </summary>
    private const int MaxAttempts = 10;

    private const int MaxAttemptsWithoutProgress = 2;

    /// <summary>WHY 1 MiB: often enough for a smooth bar, rare enough not to flood the UI thread.</summary>
    private const long ProgressStep = 1L << 20;

    /// <summary>
    /// How long nothing may come while a check waits for the file. WHY shorter than in an install: there are two tries, and the results
    /// of all other sources wait for this one.
    /// </summary>
    public static readonly TimeSpan CheckIdleTimeout = TimeSpan.FromSeconds(12);

    private static readonly TimeSpan _defaultIdleTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _defaultTotalTimeout = TimeSpan.FromMinutes(30);

    private readonly HttpClient _http;
    private readonly IReadOnlySet<string> _allowedHosts;
    private readonly long _maxBytes;
    private readonly TimeSpan _idleTimeout;
    private readonly TimeSpan _totalTimeout;
    private readonly long _reserveBytes;
    private readonly Func<string, long> _freeSpace;

    /// <param name="totalTimeout">For the whole download, resumes included.</param>
    /// <param name="reserveBytes">Free space that must be left on the target drive after the file is complete, e.g. for an installer to unpack itself.</param>
    /// <param name="freeSpace">Free bytes for the caller on the drive of a folder (tests replace it).</param>
    public PackageDownloader(
        IReadOnlySet<string> allowedHosts,
        HttpMessageHandler? handler = null,
        long maxBytes = DefaultMaxBytes,
        TimeSpan? idleTimeout = null,
        TimeSpan? totalTimeout = null,
        long reserveBytes = 0,
        Func<string, long>? freeSpace = null)
    {
        ArgumentNullException.ThrowIfNull(allowedHosts);
        ArgumentOutOfRangeException.ThrowIfNegative(reserveBytes);
        _allowedHosts = allowedHosts;

        // WHY no automatic redirects: every hop has to pass the same HTTPS + allowlist check (done below).
        handler ??= new SocketsHttpHandler { AllowAutoRedirect = false };
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"{ProductInfo.AsciiName}/{ProductInfo.Version}");
        _maxBytes = maxBytes;
        _idleTimeout = idleTimeout ?? _defaultIdleTimeout;
        _totalTimeout = totalTimeout ?? _defaultTotalTimeout;
        _reserveBytes = reserveBytes;
        _freeSpace = freeSpace ?? FreeSpaceOnDrive;
    }

    /// <summary>
    /// Downloads into <paramref name="directory"/> (which must already be a folder only admins can change) as
    /// <see cref="PackageDownload.FileName"/> and returns the full path. A network error is retried; when the server
    /// supports ranges, the download goes on from where it stopped.
    /// </summary>
    /// <param name="progress">Bytes written so far, about every MiB and once at the end. Falls back to 0 only when the server sends the whole file again.</param>
    /// <exception cref="PackageDownloadException">Refused URL, missing hash, HTTP error, too large, not enough disk space, timeout or wrong hash.</exception>
    public async Task<string> DownloadAsync(PackageDownload download, string directory, CancellationToken cancellationToken, IProgress<DownloadProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(download);
        ArgumentException.ThrowIfNullOrEmpty(directory);
        if (download.Sha256 is { Length: not 32 }
            || download.Sha512 is { Length: not 64 }
            || download.Sha1 is { Length: not 20 }
            || download.Md5 is { Length: not 16 }
            || (download.Sha256 is null && download.Sha512 is null && download.Md5 is null && !download.SignerOnly))
        {
            throw new PackageDownloadException($"No usable hash for {download.Url}: refusing to download it.");
        }

        if (download.FileName.Length == 0
            || download.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || download.FileName.Trim('.').Length == 0)
        {
            throw new PackageDownloadException($"Refusing the file name '{download.FileName}'.");
        }

        CheckUrl(download.Url);
        string path = Path.Combine(directory, download.FileName);
        using var total = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        total.CancelAfter(_totalTimeout);
        Transfer? transfer = null;
        try
        {
            // CreateNew: never write into a file that is already there (the folder is fresh for every run).
            transfer = new Transfer(path, download);
            for (int attempt = 1, withoutProgress = 0; ; attempt++)
            {
                long before = transfer.Written;
                try
                {
                    await DownloadOnceAsync(download, directory, transfer, progress, total.Token).ConfigureAwait(false);
                    break;
                }
                catch (Exception ex) when (ex is not PackageDownloadException && IsTransient(ex, total.Token))
                {
                    withoutProgress = transfer.Written > before ? 0 : withoutProgress + 1;
                    if (withoutProgress >= MaxAttemptsWithoutProgress || attempt >= MaxAttempts)
                    {
                        throw new PackageDownloadException($"Download failed: {download.Url} ({ex.Message})", ex);
                    }
                }
            }

            transfer.Finish(download);
            return path;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            Discard(transfer, path);
            throw new PackageDownloadException($"Download took longer than {_totalTimeout.TotalMinutes:0} minutes: {download.Url}", ex);
        }
        catch
        {
            Discard(transfer, path);
            throw;
        }
        finally
        {
            transfer?.Dispose();
        }
    }

    private static void Discard(Transfer? transfer, string path)
    {
        transfer?.Dispose();
        File.Delete(path);
    }

    private async Task DownloadOnceAsync(PackageDownload download, string directory, Transfer transfer, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idle.CancelAfter(_idleTimeout);

        // WHY only with a validator: If-Range makes the server send the whole file again when it changed since the
        // first attempt, so two versions are never glued together. A mixed file would fail the signature check
        // anyway, but it would have cost a full download to find out.
        bool resume = transfer.Written > 0 && transfer.Validator is not null && transfer.TotalLength is not null;
        if (transfer.Written > 0 && !resume)
        {
            transfer.Restart();
        }

        using var response = await GetFollowingAllowedRedirectsAsync(download, resume ? transfer : null, idle.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            if (response.Content.Headers.ContentRange is not { Unit: "bytes", From: { } from, To: { } to, Length: { } length }
                || from != transfer.Written
                || to != length - 1
                || length != transfer.TotalLength)
            {
                throw new PackageDownloadException($"Resuming {download.Url} answered an unexpected range ({response.Content.Headers.ContentRange}).");
            }

            transfer.ResumeAt(from);
        }
        else
        {
            transfer.Restart();
            transfer.TotalLength = response.Content.Headers.ContentLength;
            transfer.Validator = Validator(response);
        }

        if (transfer.TotalLength > _maxBytes)
        {
            throw new PackageDownloadException($"{download.Url} is larger than {_maxBytes} bytes: not a driver package.");
        }

        long needed = (transfer.TotalLength ?? 0) - transfer.Written + _reserveBytes;
        long free = _freeSpace(directory);
        if (free < needed)
        {
            throw new PackageDownloadException(
                $"Not enough free disk space for {download.FileName}: {ToMiB(needed)} MB needed, {ToMiB(free)} MB free on the drive of {directory}.");
        }

        long reported = transfer.Written;
        await using var body = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
        byte[] buffer = new byte[81920];
        while (true)
        {
            idle.CancelAfter(_idleTimeout);
            int read = await body.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
            if (read == 0)
            {
                progress?.Report(new DownloadProgress(transfer.Written, transfer.TotalLength));
                return;
            }

            if (transfer.Written + read > _maxBytes)
            {
                throw new PackageDownloadException($"{download.Url} is larger than {_maxBytes} bytes: not a driver package.");
            }

            await transfer.AppendAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
            if (transfer.Written - reported >= ProgressStep)
            {
                reported = transfer.Written;
                progress?.Report(new DownloadProgress(transfer.Written, transfer.TotalLength));
            }
        }
    }

    /// <summary>A strong ETag, else Last-Modified; null when the server gives neither (then a retry starts over).</summary>
    private static RangeConditionHeaderValue? Validator(HttpResponseMessage response)
    {
        if (response.Headers.ETag is { IsWeak: false } etag)
        {
            return new RangeConditionHeaderValue(etag);
        }

        return response.Content.Headers.LastModified is { } modified ? new RangeConditionHeaderValue(modified) : null;
    }

    /// <param name="resume">The partial download to continue, or null for the whole file.</param>
    private async Task<HttpResponseMessage> GetFollowingAllowedRedirectsAsync(PackageDownload download, Transfer? resume, CancellationToken cancellationToken)
    {
        var url = download.Url;
        for (int hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Referrer = download.Referer;
            if (resume is not null)
            {
                request.Headers.Range = new RangeHeaderValue(resume.Written, null);
                request.Headers.IfRange = resume.Validator;
            }

            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK || (response.StatusCode == HttpStatusCode.PartialContent && resume is not null))
            {
                return response;
            }

            using (response)
            {
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location && hop < MaxRedirects)
                {
                    url = new Uri(url, location);
                    CheckUrl(url);
                    continue;
                }

                throw new PackageDownloadException($"Download answered HTTP {(int)response.StatusCode}: {url}") { Status = response.StatusCode };
            }
        }
    }

    private void CheckUrl(Uri url)
    {
        if (!url.IsAbsoluteUri
            || url.Scheme != Uri.UriSchemeHttps
            || !url.IsDefaultPort
            || url.UserInfo.Length > 0
            || !_allowedHosts.Contains(url.Host))
        {
            throw new PackageDownloadException($"Refusing to download from a URL that is not allowed: {url}");
        }
    }

    /// <summary>A network error or the idle timeout; not the caller's cancellation and not the total timeout.</summary>
    private static bool IsTransient(Exception ex, CancellationToken total) =>
        ex is HttpRequestException or HttpIOException
        || (ex is OperationCanceledException && !total.IsCancellationRequested);

    private static long FreeSpaceOnDrive(string directory) =>
        new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directory))!).AvailableFreeSpace;

    private static long ToMiB(long bytes) => Math.Max(0, bytes) >> 20;

    public void Dispose() => _http.Dispose();

    /// <summary>The file being written and the running hashes of what is in it, kept across resumed attempts.</summary>
    private sealed class Transfer : IDisposable
    {
        private readonly FileStream _file;
        private IncrementalHash? _sha256;
        private IncrementalHash? _sha512;
        private IncrementalHash? _sha1;
        private IncrementalHash? _md5;

        public Transfer(string path, PackageDownload download)
        {
            _file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            _sha256 = download.Sha256 is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            _sha512 = download.Sha512 is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            _sha1 = download.Sha1 is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            _md5 = download.Md5 is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        }

        public long Written { get; private set; }

        public long? TotalLength { get; set; }

        public RangeConditionHeaderValue? Validator { get; set; }

        /// <summary>
        /// WHY no cancellation token: a write cancelled halfway would leave bytes in the file that are not in the
        /// hashes. Writing to the local disk is short; the network read is what the timeouts are for.
        /// </summary>
        public async Task AppendAsync(ReadOnlyMemory<byte> data)
        {
            await _file.WriteAsync(data, CancellationToken.None).ConfigureAwait(false);
            _sha256?.AppendData(data.Span);
            _sha512?.AppendData(data.Span);
            _sha1?.AppendData(data.Span);
            _md5?.AppendData(data.Span);
            Written += data.Length;
        }

        /// <summary>Continue after <paramref name="offset"/> bytes, dropping anything past it.</summary>
        public void ResumeAt(long offset)
        {
            _file.SetLength(offset);
            _file.Position = offset;
        }

        /// <summary>Empty the file and the hashes: the server sends the whole file again.</summary>
        public void Restart()
        {
            ResumeAt(0);
            Written = 0;
            TotalLength = null;
            Validator = null;
            _sha256 = Fresh(_sha256);
            _sha512 = Fresh(_sha512);
            _sha1 = Fresh(_sha1);
            _md5 = Fresh(_md5);
        }

        public void Finish(PackageDownload download)
        {
            _file.Flush(flushToDisk: true);
            _file.Dispose();
            Check(_sha256, download.Sha256, "SHA-256", download.Url);
            Check(_sha512, download.Sha512, "SHA-512", download.Url);
            Check(_sha1, download.Sha1, "SHA-1", download.Url);
            Check(_md5, download.Md5, "MD5", download.Url);
        }

        public void Dispose()
        {
            _file.Dispose();
            _sha256?.Dispose();
            _sha512?.Dispose();
            _sha1?.Dispose();
            _md5?.Dispose();
        }

        private static IncrementalHash? Fresh(IncrementalHash? hash)
        {
            if (hash is null)
            {
                return null;
            }

            var algorithm = hash.AlgorithmName;
            hash.Dispose();
            return IncrementalHash.CreateHash(algorithm);
        }

        private static void Check(IncrementalHash? hash, byte[]? expected, string name, Uri url)
        {
            if (hash is not null && expected is not null && !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), expected))
            {
                throw new PackageDownloadException($"{name} of {url} does not match what the source published.");
            }
        }
    }
}

/// <summary>A package could not be downloaded or did not match its published hash. Nothing of it is kept.</summary>
public sealed class PackageDownloadException : Exception
{
    public PackageDownloadException()
    {
    }

    public PackageDownloadException(string message)
        : base(message)
    {
    }

    public PackageDownloadException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The HTTP error the server answered with; null when it is not about one.</summary>
    public HttpStatusCode? Status { get; init; }
}
