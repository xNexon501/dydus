using System.Net;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Sources;

/// <summary>
/// An official driver source (Microsoft or the hardware vendor, never a third-party driver pack). Returns what it offers for a device; deciding whether
/// an offer is a safe update is <see cref="DriverRanker"/>'s job, not the source's.
/// </summary>
public interface IDriverSource
{
    string Name { get; }

    /// <exception cref="SourceException">The source is unreachable or its responses can't be parsed.</exception>
    Task<IReadOnlyList<DriverCandidate>> FindCandidatesAsync(Device device, TargetPlatform platform, CancellationToken cancellationToken);
}

/// <summary>A source failed: network error, unexpected response, or a format change on the source's side.</summary>
public class SourceException : Exception
{
    public SourceException()
    {
    }

    public SourceException(string message)
        : base(message)
    {
    }

    public SourceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The HTTP error the source answered with; null when it is not about one.</summary>
    public HttpStatusCode? Status { get; init; }

    /// <summary>The request never got to the server: its name was not found, or nothing answered there.</summary>
    public bool IsUnreachable =>
        InnerException is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError };
}

/// <summary>
/// The source asked to slow down. The device was not checked; it says nothing about whether an update exists.
/// </summary>
public sealed class SourceBusyException : SourceException
{
    public SourceBusyException()
    {
    }

    public SourceBusyException(string message)
        : base(message)
    {
    }

    public SourceBusyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
