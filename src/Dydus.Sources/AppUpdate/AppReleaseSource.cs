using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Dydus.Core;
using Dydus.Core.Background;
using Dydus.Sources.Gpu;

namespace Dydus.Sources.AppUpdate;

/// <summary>A published DYDUŚ release.</summary>
/// <param name="PageUrl">The release page on GitHub (always under the project's releases).</param>
public sealed record AppRelease(AppVersion Version, string Tag, Uri PageUrl, DateTimeOffset? Published)
{
    /// <summary>The release's uploaded files that passed the checks in <see cref="GitHubRelease.Parse"/>.</summary>
    public IReadOnlyList<ReleaseAsset> Assets { get; init; } = [];
}

/// <summary>A file attached to a release.</summary>
/// <param name="Url">Always under the release's own download folder on github.com.</param>
/// <param name="Sha256">From GitHub's <c>digest</c> field (<c>sha256:&lt;hex&gt;</c>), or null when GitHub gave none.</param>
public sealed record ReleaseAsset(string Name, Uri Url, long Size, byte[]? Sha256);

/// <summary>
/// GitHub's "latest release" answer for the DYDUŚ repository (REST API <c>GET /repos/{owner}/{repo}/releases/latest</c>:
/// "the most recent non-prerelease, non-draft release"; 404 when there is none).
/// </summary>
public static class GitHubRelease
{
    public const string Host = "api.github.com";

    /// <summary>The answer is one release with its notes and asset list: a few KB to tens of KB.</summary>
    public const int MaxResponseBytes = 1024 * 1024;

    /// <summary><c>https://api.github.com/repos/xNexon501/dydus/releases/latest</c>, from <see cref="ProductInfo.RepositoryUrl"/>.</summary>
    public static Uri LatestUri { get; } = new($"https://{Host}/repos{new Uri(ProductInfo.RepositoryUrl).AbsolutePath}/releases/latest");

    /// <summary>
    /// WHY checked: the link is opened in the browser from a notification. Only a page of this project's releases
    /// is accepted, never another site.
    /// </summary>
    private static readonly string _pagePrefix = ProductInfo.RepositoryUrl + "/releases/";

    /// <summary>The latest release, or null when the repository has none yet (404) or GitHub marked it draft or prerelease.</summary>
    /// <exception cref="SourceException">The answer isn't the format GitHub documents.</exception>
    public static AppRelease? Parse(HttpStatusCode status, string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (status == HttpStatusCode.NotFound)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new SourceException("GitHub release answer is not a JSON object.");
            }

            // "latest" never returns either, per the docs; still, a draft or prerelease is never offered.
            if (Bool(root, "draft") || Bool(root, "prerelease"))
            {
                return null;
            }

            string tag = String(root, "tag_name");
            var version = AppVersion.Parse(tag) ?? throw new SourceException($"GitHub release tag '{tag}' is not a version.");
            if (version.IsPrerelease)
            {
                return null;
            }

            string page = String(root, "html_url");
            if (!page.StartsWith(_pagePrefix, StringComparison.Ordinal)
                || !Uri.TryCreate(page, UriKind.Absolute, out var pageUrl)
                || pageUrl.Scheme != Uri.UriSchemeHttps
                || pageUrl.Host != "github.com")
            {
                throw new SourceException($"GitHub release page '{page}' is not under {_pagePrefix}");
            }

            DateTimeOffset? published = root.TryGetProperty("published_at", out var date) && date.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(date.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed
                : null;

            return new AppRelease(version, tag, pageUrl, published) { Assets = Assets(root, tag) };
        }
        catch (JsonException ex)
        {
            throw new SourceException("GitHub release answer is not valid JSON.", ex);
        }
    }

    /// <summary>
    /// The uploaded assets whose download address is this release's own folder. WHY skipped, not thrown: the release
    /// check only needs the version; an odd asset must not hide a new release. Whoever downloads an asset still checks
    /// its name and hash.
    /// </summary>
    private static List<ReleaseAsset> Assets(JsonElement root, string tag)
    {
        var assets = new List<ReleaseAsset>();
        if (!root.TryGetProperty("assets", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return assets;
        }

        string folder = $"{ProductInfo.RepositoryUrl}/releases/download/{Uri.EscapeDataString(tag)}/";
        foreach (var asset in list.EnumerateArray())
        {
            // WHY every kind checked first: GetString and TryGetInt64 throw for another JSON kind, not JsonException.
            if (asset.ValueKind != JsonValueKind.Object
                || Text(asset, "state") != "uploaded"
                || Text(asset, "name") is not { Length: > 0 } name
                || Text(asset, "browser_download_url") is not { } url
                || url != folder + Uri.EscapeDataString(name)
                || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || !asset.TryGetProperty("size", out var sizeValue) || sizeValue.ValueKind != JsonValueKind.Number
                || !sizeValue.TryGetInt64(out long size) || size <= 0)
            {
                continue;
            }

            assets.Add(new ReleaseAsset(name, uri, size, Sha256(asset)));
        }

        return assets;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>GitHub's <c>digest</c>: <c>sha256:</c> and 64 hex digits; anything else counts as no hash.</summary>
    private static byte[]? Sha256(JsonElement asset)
    {
        const string prefix = "sha256:";
        if (Text(asset, "digest") is not { } digest
            || digest.Length != prefix.Length + 64
            || !digest.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            return Convert.FromHexString(digest.AsSpan(prefix.Length));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string String(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : throw new SourceException($"GitHub release answer has no {name}.");

    private static bool Bool(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}

/// <summary>Asks GitHub for the latest DYDUŚ release. Read-only: nothing is downloaded or installed.</summary>
public sealed class AppReleaseSource : IDisposable
{
    private static readonly IReadOnlySet<string> _hosts =
        new HashSet<string>([GitHubRelease.Host], StringComparer.OrdinalIgnoreCase);

    private readonly VendorHttpClient _client;

    public AppReleaseSource(Action<string>? log = null)
        : this(handler: null, log)
    {
    }

    internal AppReleaseSource(HttpMessageHandler? handler, Action<string>? log = null) =>
        _client = new VendorHttpClient("GitHub", _hosts, GitHubRelease.MaxResponseBytes, handler, log: log);

    /// <summary>The latest release, or null when there is none yet.</summary>
    /// <exception cref="SourceException">Network error, an unexpected status (e.g. 403 when GitHub's hourly limit is used up), or an unexpected answer.</exception>
    public Task<AppRelease?> GetLatestAsync(CancellationToken cancellationToken) =>
        _client.GetBytesAsync(
            GitHubRelease.LatestUri,
            (status, body) => GitHubRelease.Parse(status, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetString(body)),
            cancellationToken,
            parseNotFound: true);

    public void Dispose() => _client.Dispose();
}
