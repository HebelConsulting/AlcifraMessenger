using System.Security.Cryptography;
using System.Text;

namespace Alcifra.Keys.Envelopes;

/// <summary>
/// Reads a plaintext range from a CMS envelope without decrypting the whole content: the content key is unwrapped
/// once, and each read maps the requested plaintext bytes to the ciphertext blocks that carry them, fetches only
/// those from the source, and decrypts them with the previous block as the CBC IV.
/// </summary>
/// <remarks>
/// The content key stays in memory for the reader's lifetime and is zeroed by <see cref="Dispose"/>. Supports what
/// the product writes (AES-256-CBC, RSA/EC/X25519/KEM recipients, raw or base64 MIME payloads); any other envelope
/// framing raises <see cref="EnvelopeRangeUnsupportedException"/> so the caller can open it whole instead.
/// </remarks>
public sealed class EnvelopeRangeReader : IDisposable
{
    private const string AesCbcOid = "2.16.840.1.101.3.4.1.42";
    private const int MimePrefixBytes = 64 * 1024;
    private readonly IRandomAccessSource _source;
    private readonly EnvelopeHeader _header;
    private readonly byte[] _key;
    private readonly bool _mime;
    private readonly int _mimeHeaderLength;
    private readonly int _mimeLineLength;
    private readonly int _mimeNewlineLength;
    private readonly long _base64Length;
    private bool _disposed;

    private EnvelopeRangeReader(
        IRandomAccessSource source, EnvelopeHeader header, byte[] key, bool mime,
        long plaintextLength, int mimeHeaderLength = 0, int mimeLineLength = 0,
        int mimeNewlineLength = 0, long base64Length = 0, string? mimeContentType = null)
    {
        _source = source;
        _header = header;
        _key = key;
        _mime = mime;
        Length = plaintextLength;
        _mimeHeaderLength = mimeHeaderLength;
        _mimeLineLength = mimeLineLength;
        _mimeNewlineLength = mimeNewlineLength;
        _base64Length = base64Length;
        MimeContentType = mimeContentType;
    }

    /// <summary>The plaintext content's length, after removing the PKCS#7 padding (and MIME/base64 framing).</summary>
    public long Length { get; }

    /// <summary>For a MIME payload, the inner part's media type (without parameters), e.g. <c>video/mp4</c>; null for raw.</summary>
    public string? MimeContentType { get; }

    /// <summary>Opens range decryption over <paramref name="source"/> using the content key already unwrapped.</summary>
    /// <exception cref="EnvelopeRangeUnsupportedException">The envelope framing cannot be read by ranges.</exception>
    public static Task<EnvelopeRangeReader> OpenAsync(
        IRandomAccessSource source, EnvelopeContentKey content, EnvelopePayloadKind kind, CancellationToken cancellationToken = default) =>
        OpenAsync(source, content, kind, envelopePrefix: null, cancellationToken);

    /// <summary>
    /// The same opening, reusing <paramref name="envelopePrefix"/> when the caller already fetched it (the first
    /// <see cref="EnvelopeHeader.PrefixBytes"/> of the envelope) to parse the MIME layout without another read.
    /// </summary>
    public static async Task<EnvelopeRangeReader> OpenAsync(
        IRandomAccessSource source, EnvelopeContentKey content, EnvelopePayloadKind kind, byte[]? envelopePrefix,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(content);
        var header = content.Header;
        if (header.CipherOid != AesCbcOid)
        {
            throw new EnvelopeRangeUnsupportedException($"its content cipher {header.CipherOid} is not supported");
        }

        if (header.Iv.Length != 16)
        {
            throw new EnvelopeRangeUnsupportedException("its initialisation vector is not 16 bytes");
        }

        if (content.Key.Length is not (16 or 24 or 32))
        {
            throw new EnvelopeRangeUnsupportedException("its content key is not an AES key");
        }

        if (header.CiphertextLength <= 0 || header.CiphertextLength % 16 != 0
            || header.CiphertextOffset < 0 || header.CiphertextLength > source.Length - header.CiphertextOffset)
        {
            throw new EnvelopeRangeUnsupportedException("its encrypted content does not fit the stored object");
        }

        var key = (byte[])content.Key.Clone();
        try
        {
            var lastPlain = await LastBlocksAsync(source, header, key, cancellationToken).ConfigureAwait(false);
            var padding = lastPlain[^1];
            if (padding is < 1 or > 16 || padding > header.CiphertextLength)
            {
                throw new EnvelopeRangeUnsupportedException("its padding is invalid");
            }

            var payloadLength = header.CiphertextLength - padding;
            if (kind == EnvelopePayloadKind.Raw)
            {
                return new EnvelopeRangeReader(source, header, key, mime: false, payloadLength);
            }

            var prefixLength = (int)Math.Min(header.CiphertextLength, MimePrefixBytes);
            byte[] prefixPlain;
            var available = envelopePrefix is { Length: > 0 }
                && header.CiphertextOffset <= int.MaxValue
                && envelopePrefix.Length > header.CiphertextOffset
                ? (int)Math.Min(prefixLength, envelopePrefix.Length - (int)header.CiphertextOffset)
                : 0;
            available -= available % 16;
            if (available >= 16)
            {
                using var aes = Aes.Create();
                aes.Key = key;
                var cipher = envelopePrefix!.AsSpan((int)header.CiphertextOffset, available).ToArray();
                prefixPlain = aes.DecryptCbc(cipher, header.Iv, PaddingMode.None);
            }
            else
            {
                prefixPlain = await DecryptAsync(source, header, key, 0, prefixLength, cancellationToken).ConfigureAwait(false);
            }

            var layout = MimeLayout.Read(prefixPlain, payloadLength, lastPlain.AsSpan(0, lastPlain.Length - (int)padding));
            return new EnvelopeRangeReader(
                source, header, key, mime: true, layout.PlaintextLength,
                layout.HeaderLength, layout.LineLength, layout.NewlineLength, layout.Base64Length, layout.ContentType);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    /// <summary>The plaintext bytes at <paramref name="offset"/>, exactly <paramref name="length"/> of them.</summary>
    public async Task<byte[]> ReadAsync(long offset, int length, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (offset > Length || length > Length - offset)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "The requested range runs past the content.");
        }

        if (length == 0)
        {
            return [];
        }

        if (!_mime)
        {
            return await DecryptAsync(_source, _header, _key, offset, length, cancellationToken).ConfigureAwait(false);
        }

        var alignedStart = offset / 3 * 3;
        var alignedEnd = (offset + length + 2) / 3 * 3;
        var base64Start = alignedStart / 3 * 4;
        var base64End = Math.Min(_base64Length, alignedEnd / 3 * 4);
        if (base64End <= base64Start)
        {
            return [];
        }

        var mimeStart = MimeOffset(base64Start);
        var mimeEnd = MimeOffset(base64End - 1) + 1;
        var textLength = mimeEnd - mimeStart;
        if (textLength > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "The requested range is too large for one read.");
        }

        var text = await DecryptAsync(_source, _header, _key, mimeStart, (int)textLength, cancellationToken).ConfigureAwait(false);
        var kept = 0;
        foreach (var value in text)
        {
            if (value is not ((byte)'\n' or (byte)'\r'))
            {
                kept++;
            }
        }

        var characters = new byte[kept];
        var at = 0;
        foreach (var value in text)
        {
            if (value is not ((byte)'\n' or (byte)'\r'))
            {
                characters[at++] = value;
            }
        }

        var decoded = Convert.FromBase64String(Encoding.ASCII.GetString(characters));
        var shift = (int)(offset - alignedStart);
        var count = Math.Min(length, decoded.Length - shift);
        return count <= 0 ? [] : decoded.AsSpan(shift, count).ToArray();
    }

    /// <summary>Overwrites the content key in memory; later reads throw <see cref="ObjectDisposedException"/>.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CryptographicOperations.ZeroMemory(_key);
    }

    private long MimeOffset(long base64Index) =>
        _mimeHeaderLength + base64Index + (base64Index / _mimeLineLength) * _mimeNewlineLength;

    // Decrypts the plaintext range [offset, offset + length) of the CMS content (unpadded MIME text for a MIME part,
    // raw file bytes otherwise): aligns the block range, fetches ciphertext from one block earlier for the IV, and
    // decrypts without padding to return exactly the requested slice.
    private static async Task<byte[]> DecryptAsync(
        IRandomAccessSource source, EnvelopeHeader header, byte[] key, long offset, int length, CancellationToken cancellationToken)
    {
        var blockStart = offset - offset % 16;
        var blockEnd = (offset + length + 15) / 16 * 16;
        if (blockEnd > header.CiphertextLength)
        {
            blockEnd = header.CiphertextLength;
        }

        var fetchStart = blockStart == 0 ? 0 : blockStart - 16;
        var fetchLength = blockEnd - fetchStart;
        if (fetchLength <= 0 || fetchLength > int.MaxValue)
        {
            throw new EnvelopeRangeUnsupportedException("the requested content range is not block-aligned");
        }

        var fetched = await ReadEnvelopeAsync(source, header.CiphertextOffset + fetchStart, (int)fetchLength, cancellationToken).ConfigureAwait(false);
        var iv = blockStart == 0 ? header.Iv : fetched[..16];
        var cipher = blockStart == 0 ? fetched : fetched[16..];
        using var aes = Aes.Create();
        aes.Key = key;
        var plain = aes.DecryptCbc(cipher, iv, PaddingMode.None);
        var skip = (int)(offset - blockStart);
        var take = (int)Math.Min(length, plain.Length - skip);
        if (take <= 0)
        {
            return [];
        }

        return plain.AsSpan(skip, take).ToArray();
    }

    // The last 32 plaintext bytes of the ciphertext (or 16 for a single-block envelope), with PKCS#7 padding still
    // in place: enough to read the padding length and the base64 tail.
    private static async Task<byte[]> LastBlocksAsync(
        IRandomAccessSource source, EnvelopeHeader header, byte[] key, CancellationToken cancellationToken)
    {
        var cipherLength = header.CiphertextLength;
        if (cipherLength < 16 || cipherLength % 16 != 0)
        {
            throw new EnvelopeRangeUnsupportedException("its encrypted content is not block-aligned");
        }

        var plainLength = (int)Math.Min(32, cipherLength);
        var blockStart = cipherLength - plainLength;
        var fetchStart = blockStart == 0 ? 0 : blockStart - 16;
        var fetched = await ReadEnvelopeAsync(source, header.CiphertextOffset + fetchStart, (int)(cipherLength - fetchStart), cancellationToken).ConfigureAwait(false);
        var iv = blockStart == 0 ? header.Iv : fetched[..16];
        var cipher = blockStart == 0 ? fetched : fetched[16..];
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(cipher, iv, PaddingMode.None);
    }

    private static async Task<byte[]> ReadEnvelopeAsync(
        IRandomAccessSource source, long offset, int length, CancellationToken cancellationToken)
    {
        var bytes = await source.ReadAsync(offset, length, cancellationToken).ConfigureAwait(false);
        if (bytes.Length != length)
        {
            throw new IOException($"The envelope source answered {bytes.Length} bytes for a range of {length}.");
        }

        return bytes;
    }

    private sealed record MimeLayout(
        int HeaderLength, int LineLength, int NewlineLength, long Base64Length, long PlaintextLength, string? ContentType)
    {
        public static MimeLayout Read(byte[] prefixPlain, long payloadLength, ReadOnlySpan<byte> payloadTail)
        {
            var visible = (int)Math.Min(prefixPlain.Length, payloadLength);
            var headerEnd = FindHeaderEnd(prefixPlain, visible)
                ?? throw new EnvelopeRangeUnsupportedException("its MIME header is not in the fetched prefix or is malformed");
            var headerText = Encoding.ASCII.GetString(prefixPlain, 0, headerEnd);
            var headers = ParseHeaders(headerText);
            if (!headers.TryGetValue("Content-Transfer-Encoding", out var encoding)
                || !encoding.Trim().Equals("base64", StringComparison.OrdinalIgnoreCase))
            {
                throw new EnvelopeRangeUnsupportedException("its MIME part is not base64-encoded");
            }

            headers.TryGetValue("Content-Type", out var contentType);
            var mediaType = contentType?.Split(';')[0].Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(mediaType))
            {
                mediaType = null;
            }

            if (mediaType is not null && mediaType.StartsWith("multipart/", StringComparison.Ordinal))
            {
                throw new EnvelopeRangeUnsupportedException("its MIME payload is multipart");
            }

            var bodyLength = payloadLength - headerEnd;
            if (bodyLength < 0)
            {
                throw new EnvelopeRangeUnsupportedException("its MIME header runs past the payload");
            }

            if (bodyLength == 0)
            {
                return new MimeLayout(headerEnd, 76, 0, 0, 0, mediaType);
            }

            var (lineLength, newlineLength) = LineLayout(prefixPlain, headerEnd, visible, bodyLength);
            var trailingNewline = newlineLength > 0 && payloadTail.Length > 0 && payloadTail[^1] == (byte)'\n';
            var equals = Base64Padding(payloadTail, trailingNewline, newlineLength);
            var base64Length = SolveBase64Length(bodyLength, lineLength, newlineLength, trailingNewline);
            if (base64Length % 4 != 0)
            {
                throw new EnvelopeRangeUnsupportedException("its base64 payload is not a whole number of groups");
            }

            var plaintextLength = base64Length / 4 * 3 - equals;
            if (plaintextLength < 0 || !PaddingMatchesLength(plaintextLength, equals))
            {
                throw new EnvelopeRangeUnsupportedException("its base64 padding does not match the payload length");
            }

            return new MimeLayout(headerEnd, lineLength, newlineLength, base64Length, plaintextLength, mediaType);
        }

        private static int? FindHeaderEnd(byte[] data, int length)
        {
            for (var i = 0; i + 1 < length; i++)
            {
                if (i + 3 < length && data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                {
                    return i + 4;
                }

                if (data[i] == '\n' && data[i + 1] == '\n')
                {
                    return i + 2;
                }
            }

            return null;
        }

        private static Dictionary<string, string> ParseHeaders(string headerText)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string? current = null;
            foreach (var raw in headerText.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.Length == 0)
                {
                    break;
                }

                if (line[0] is ' ' or '\t' && current is not null)
                {
                    headers[current] += " " + line.Trim();
                    continue;
                }

                var colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                current = line[..colon].Trim();
                headers[current] = line[(colon + 1)..].Trim();
            }

            return headers;
        }

        private static (int LineLength, int NewlineLength) LineLayout(byte[] data, int bodyStart, int visible, long bodyLength)
        {
            var newline = Array.IndexOf(data, (byte)'\n', bodyStart, Math.Max(0, visible - bodyStart));
            if (newline < 0)
            {
                if (bodyLength > visible - bodyStart)
                {
                    throw new EnvelopeRangeUnsupportedException("its base64 line breaks are not in the fetched prefix");
                }

                return ((int)bodyLength, 0);
            }

            var width = newline > bodyStart && data[newline - 1] == '\r' ? 2 : 1;
            var lineLength = newline - bodyStart - (width == 2 ? 1 : 0);
            if (lineLength is <= 0 or > 1024)
            {
                throw new EnvelopeRangeUnsupportedException("its base64 line length is not supported");
            }

            return (lineLength, width);
        }

        private static long SolveBase64Length(long bodyLength, int lineLength, int newlineLength, bool trailingNewline)
        {
            if (newlineLength == 0)
            {
                return bodyLength;
            }

            var approximate = bodyLength / (lineLength + newlineLength);
            for (var lines = Math.Max(1, approximate - 4); lines <= approximate + 5; lines++)
            {
                var breaks = trailingNewline ? lines : lines - 1;
                if (breaks < 0)
                {
                    continue;
                }

                var candidate = bodyLength - breaks * newlineLength;
                if (candidate <= 0 || candidate > lines * lineLength || (candidate + lineLength - 1) / lineLength != lines)
                {
                    continue;
                }

                if (lines > 1 && candidate <= (lines - 1) * lineLength)
                {
                    continue;
                }

                return candidate;
            }

            throw new EnvelopeRangeUnsupportedException("its base64 line layout could not be determined");
        }

        private static int Base64Padding(ReadOnlySpan<byte> payloadTail, bool trailingNewline, int newlineLength)
        {
            var end = payloadTail.Length - 1;
            if (trailingNewline && end >= 0 && payloadTail[end] == '\n')
            {
                end--;
                if (newlineLength == 2 && end >= 0 && payloadTail[end] == '\r')
                {
                    end--;
                }
            }

            var equals = 0;
            while (end >= 0 && payloadTail[end] == (byte)'=')
            {
                equals++;
                end--;
            }

            return equals > 2 ? throw new EnvelopeRangeUnsupportedException("its base64 padding is malformed") : equals;
        }

        private static bool PaddingMatchesLength(long plaintextLength, int equals) => (plaintextLength % 3, equals) switch
        {
            (0, 0) => true,
            (1, 2) => true,
            (2, 1) => true,
            _ => false,
        };
    }
}
