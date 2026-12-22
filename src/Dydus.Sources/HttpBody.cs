namespace Dydus.Sources;

/// <summary>Reads an HTTP answer up to a size limit.</summary>
internal static class HttpBody
{
    /// <summary>
    /// The whole body. WHY not HttpClient's own buffer limit: it fails with an <see cref="HttpRequestException"/>, which
    /// looks like a network error and would be retried, for an answer that will be just as large again.
    /// </summary>
    /// <exception cref="SourceException">Larger than <paramref name="maxBytes"/>.</exception>
    public static async Task<MemoryStream> ReadAsync(HttpContent content, int maxBytes, string what, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Headers.ContentLength > maxBytes)
        {
            throw TooLarge(what, maxBytes);
        }

        using var body = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new MemoryStream();
        byte[] chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                throw TooLarge(what, maxBytes);
            }

            buffer.Write(chunk, 0, read);
        }

        buffer.Position = 0;
        return buffer;
    }

    private static SourceException TooLarge(string what, int maxBytes) =>
        new($"{what} answered with more than {maxBytes} bytes, which is not an answer it normally gives.");
}
