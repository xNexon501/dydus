using System.Text.Json;
using System.Text.Json.Serialization;
using Dydus.Core.Drivers;
using Dydus.Core.Inf;

namespace Dydus.Sources.MicrosoftCatalog;

/// <summary>What Microsoft's sync service says about one catalog update, without its file (see <see cref="SyncUpdate"/>).</summary>
/// <param name="Drivers">Nearly always one; an update may describe several driver versions for different devices.</param>
internal sealed record DriverMetadata(Guid UpdateId, string Title, IReadOnlyList<DriverMetadata.Driver> Drivers)
{
    /// <param name="Ids">The hardware IDs per architecture, in INF names (<c>amd64</c>, <c>arm64</c>, ...).</param>
    internal sealed record Driver(
        string Version,
        DateOnly Date,
        string? Provider,
        string? Manufacturer,
        string? Class,
        IReadOnlyDictionary<string, IReadOnlyList<string>> Ids);

    /// <summary>
    /// The drivers as the details page would describe them on <paramref name="platform"/>. WHY only the IDs of this
    /// architecture: one update can cover several, and an ID that is only listed for ARM must not match on x64. When
    /// there are none, all of them, so the ranking can say "wrong architecture" instead of "no match".
    /// </summary>
    public IEnumerable<CatalogUpdateDetails> For(TargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        foreach (var driver in Drivers)
        {
            bool fits = driver.Ids.TryGetValue(platform.Architecture, out var ids);
            yield return new CatalogUpdateDetails(
                UpdateId,
                Title,
                driver.Version,
                driver.Date,
                driver.Provider,
                driver.Manufacturer,
                driver.Class,
                fits ? [platform.Architecture] : [.. driver.Ids.Keys],
                fits ? ids! : [.. driver.Ids.Values.SelectMany(v => v).Distinct(StringComparer.OrdinalIgnoreCase)]);
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, DriverMetadataJson.Default.DriverMetadata);

    /// <summary>Null when the text is not the saved description of <paramref name="updateId"/>.</summary>
    public static DriverMetadata? FromJson(string json, Guid updateId)
    {
        try
        {
            return JsonSerializer.Deserialize(json, DriverMetadataJson.Default.DriverMetadata) is { Title: not null, Drivers: not null } saved
                && saved.UpdateId == updateId
                && saved.Drivers.All(d => d is { Version: not null, Ids: not null } && d.Ids.Values.All(v => v is not null && !v.Contains(null!)))
                ? saved
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

[JsonSerializable(typeof(DriverMetadata))]
internal sealed partial class DriverMetadataJson : JsonSerializerContext;

/// <summary>A file of an update as the sync service lists it, not checked yet.</summary>
internal sealed record SyncFile(string? Name, string? Sha1, string? Sha256, string? Url);

/// <summary>
/// One update of a live answer. WHY the files apart from <see cref="DriverMetadata"/>: only that part is cached. The
/// cache is in a folder a standard user can write to, and what gets downloaded must come from the service itself.
/// </summary>
internal sealed record SyncUpdate(DriverMetadata Metadata, IReadOnlyList<SyncFile> Files);
