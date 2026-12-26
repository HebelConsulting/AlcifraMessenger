using System.Text;

namespace Alcifra.Keys.Envelopes;

/// <summary>
/// A ranged source prepared for CMS range decryption (#3024): either the bare CMS envelope as served (an unwrapped
/// stored envelope) or the CMS inside an S/MIME message (a strict-tier .p7m delivery).
/// </summary>
/// <remarks>
/// The S/MIME message is a MIME entity whose base64 body wraps the bare CMS bytes. This class exposes a random-access
/// view of the decoded CMS (<see cref="Cms"/>) and its first <see cref="EnvelopeHeader.PrefixBytes"/> bytes
/// (<see cref="Prefix"/>), so the caller opens the content key and parses the header against the CMS — not against
/// the outer S/MIME text — while <see cref="EnvelopeRangeReader"/> keeps mapping ranges to ciphertext blocks as before.
/// </remarks>
public sealed class EnvelopeRangeSource
{
    private EnvelopeRangeSource(IRandomAccessSource cms, byte[] prefix, bool isSmime)
    {
        Cms = cms;
        Prefix = prefix;
        IsSmime = isSmime;
    }

    /// <summary>The bare CMS bytes: the original source for a bare envelope, or a decoded view of an S/MIME message.</summary>
    public IRandomAccessSource Cms { get; }

    /// <summary>The first <see cref="EnvelopeHeader.PrefixBytes"/> bytes of <see cref="Cms"/> (or all of it when shorter).</summary>
    public byte[] Prefix { get; }

    /// <summary>Whether the source is an S/MIME message wrapping the CMS envelope.</summary>
    public bool IsSmime { get; }

    /// <summary>
    /// Reads enough of <paramref name="source"/> to detect an S/MIME message and, when it is one, returns a decoded
    /// CMS view and its prefix. A bare CMS envelope comes back as the source itself.
    /// </summary>
    /// <exception cref="EnvelopeRangeUnsupportedException">An S/MIME message's base64 layout cannot be read by ranges.</exception>
    public static async Task<EnvelopeRangeSource> PrepareAsync(
        IRandomAccessSource source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Length == 0)
        {
            return new EnvelopeRangeSource(source, [], isSmime: false);
        }

        var initialLength = (int)Math.Min(source.Length, EnvelopeHeader.PrefixBytes);
        var initial = await ReadExactAsync(source, 0, initialLength, cancellationToken).ConfigureAwait(false);

        // A bare CMS ContentInfo is an ASN.1 SEQUENCE (0x30); an S/MIME message begins with RFC-822 text headers.
        if (initial[0] == 0x30)
        {
            return new EnvelopeRangeSource(source, initial, isSmime: false);
        }

        var headerEnd = MimeBase64Layout.FindHeaderEnd(initial, initial.Length);
        if (headerEnd is null)
        {
            return new EnvelopeRangeSource(source, initial, isSmime: false);
        }

        var headers = MimeBase64Layout.ParseHeaders(Encoding.ASCII.GetString(initial, 0, headerEnd.Value));
        if (!string.Equals(MimeBase64Layout.MediaTypeOf(headers), "application/pkcs7-mime", StringComparison.OrdinalIgnoreCase))
        {
            return new EnvelopeRangeSource(source, initial, isSmime: false);
        }

        var tailLength = (int)Math.Min(32, source.Length - headerEnd.Value);
        var tail = tailLength > 0
            ? await ReadExactAsync(source, source.Length - tailLength, tailLength, cancellationToken).ConfigureAwait(false)
            : [];
        var layout = MimeBase64Layout.Read(initial, source.Length, tail, requireBase64: true);
        var cms = new Base64DecodedSource(source, layout);
        var prefixLength = (int)Math.Min(cms.Length, EnvelopeHeader.PrefixBytes);
        var prefix = prefixLength > 0 ? await cms.ReadAsync(0, prefixLength, cancellationToken).ConfigureAwait(false) : [];
        return new EnvelopeRangeSource(cms, prefix, isSmime: true);
    }

    private static async Task<byte[]> ReadExactAsync(
        IRandomAccessSource source, long offset, int length, CancellationToken cancellationToken)
    {
        var bytes = await source.ReadAsync(offset, length, cancellationToken).ConfigureAwait(false);
        if (bytes.Length != length)
        {
            throw new IOException($"The envelope source answered {bytes.Length} bytes for a range of {length}.");
        }

        return bytes;
    }

    // Random access over the base64-encoded S/MIME body: a decoded CMS range maps to whole base64 groups in the
    // outer text, line breaks are stripped, and only those outer bytes are fetched from the underlying source.
    private sealed class Base64DecodedSource(IRandomAccessSource outer, MimeBase64Layout layout) : IRandomAccessSource
    {
        public long Length => layout.PlaintextLength;

        public async Task<byte[]> ReadAsync(long offset, int length, CancellationToken cancellationToken = default)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            if (offset > Length || length > Length - offset)
            {
                throw new ArgumentOutOfRangeException(nameof(length), "The requested range runs past the S/MIME body.");
            }

            if (length == 0)
            {
                return [];
            }

            var (textStart, textLength, alignedStart) = layout.TextSpanFor(offset, length);
            if (textLength == 0)
            {
                return [];
            }

            var text = await ReadExactAsync(outer, textStart, textLength, cancellationToken).ConfigureAwait(false);
            return MimeBase64Layout.DecodeRange(text, offset, alignedStart, length);
        }
    }
}
