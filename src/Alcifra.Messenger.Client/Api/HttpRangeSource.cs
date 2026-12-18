using System.Net;
using System.Net.Http.Headers;
using Alcifra.Keys.Envelopes;

namespace Alcifra.Messenger.Client.Api;

/// <summary>
/// Random access over a presigned store address that answers HTTP ranges. The request carries only the presigned
/// credential: the storage client has no bearer token, and never receives one.
/// </summary>
internal sealed class HttpRangeSource(HttpClient storage, Uri address, long length) : IRandomAccessSource
{
    public long Length { get; } = length;

    public async Task<byte[]> ReadAsync(long offset, int length, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address)
        {
            Headers = { Range = new RangeHeaderValue(offset, offset + length - 1) },
        };
        using var response = await storage.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            throw new IOException($"The store answered {(int)response.StatusCode} for a range request.");
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (bytes.Length != length)
        {
            throw new IOException($"The store answered {bytes.Length} bytes for a range of {length}.");
        }

        return bytes;
    }
}
