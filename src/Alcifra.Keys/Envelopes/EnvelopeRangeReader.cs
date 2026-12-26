using System.Security.Cryptography;

namespace Alcifra.Keys.Envelopes;

/// <summary>
/// Reads a plaintext range from a CMS envelope without decrypting the whole content: the content key is unwrapped
/// once, and each read maps the requested plaintext bytes to the ciphertext blocks that carry them, fetches only
/// those from the source, and decrypts them with the previous block as the CBC IV.
/// </summary>
/// <remarks>
/// The content key stays in memory for the reader's lifetime and is zeroed by <see cref="Dispose"/>. Supports what
/// the product writes (AES-256-CBC, RSA/EC/X25519/KEM recipients, raw payloads and MIME parts carrying base64 or raw
/// bytes); any other envelope framing raises <see cref="EnvelopeRangeUnsupportedException"/> so the caller can open it
/// whole instead.
/// </remarks>
public sealed class EnvelopeRangeReader : IDisposable
{
    private const string AesCbcOid = "2.16.840.1.101.3.4.1.42";
    private const int MimePrefixBytes = 64 * 1024;
    private readonly IRandomAccessSource _source;
    private readonly EnvelopeHeader _header;
    private readonly byte[] _key;
    private readonly MimeBase64Layout? _mimeLayout;
    private bool _disposed;

    private EnvelopeRangeReader(
        IRandomAccessSource source, EnvelopeHeader header, byte[] key, long plaintextLength,
        MimeBase64Layout? mimeLayout = null)
    {
        _source = source;
        _header = header;
        _key = key;
        _mimeLayout = mimeLayout;
        Length = plaintextLength;
        MimeContentType = mimeLayout?.ContentType;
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
                return new EnvelopeRangeReader(source, header, key, payloadLength);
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

            var layout = MimeBase64Layout.Read(prefixPlain, payloadLength, lastPlain.AsSpan(0, lastPlain.Length - (int)padding));
            return new EnvelopeRangeReader(source, header, key, layout.PlaintextLength, layout);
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

        if (_mimeLayout is null)
        {
            return await DecryptAsync(_source, _header, _key, offset, length, cancellationToken).ConfigureAwait(false);
        }

        if (!_mimeLayout.IsBase64)
        {
            return await DecryptAsync(
                _source, _header, _key, _mimeLayout.HeaderLength + offset, length, cancellationToken).ConfigureAwait(false);
        }

        var (mimeStart, textLength, alignedStart) = _mimeLayout.TextSpanFor(offset, length);
        if (textLength == 0)
        {
            return [];
        }

        var text = await DecryptAsync(_source, _header, _key, mimeStart, textLength, cancellationToken).ConfigureAwait(false);
        return MimeBase64Layout.DecodeRange(text, offset, alignedStart, length);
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
}
