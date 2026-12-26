using System.Formats.Asn1;
using System.Security.Cryptography;

namespace Alcifra.Keys.Envelopes;

/// <summary>How the content inside a CMS envelope is framed, which decides how a plaintext range maps to ciphertext.</summary>
public enum EnvelopePayloadKind
{
    /// <summary>The bare file bytes (a Messages file): ciphertext offset equals plaintext offset.</summary>
    Raw,

    /// <summary>
    /// A MIME part (a sealed document, or a strict-tier delivery's inner part): offsets map through its MIME headers;
    /// the body is base64 or raw bytes as its Content-Transfer-Encoding declares (#3024).
    /// </summary>
    MimeBase64,
}

/// <summary>
/// Random access to an envelope's stored bytes — a presigned storage address, a local file, an in-memory test copy.
/// The reader asks for exactly the envelope ranges it needs; it never reads the whole object.
/// </summary>
public interface IRandomAccessSource
{
    /// <summary>The envelope's total length in bytes.</summary>
    long Length { get; }

    /// <summary>The bytes at <paramref name="offset"/>, exactly <paramref name="length"/> of them.</summary>
    Task<byte[]> ReadAsync(long offset, int length, CancellationToken cancellationToken = default);
}

/// <summary>Where an envelope's encrypted content sits and how it is encrypted, read from the CMS header.</summary>
public sealed record EnvelopeHeader(string CipherOid, byte[] Iv, long CiphertextOffset, long CiphertextLength)
{
    /// <summary>The prefix a caller must have to parse the header and open the content key (64 KiB).</summary>
    public const int PrefixBytes = 64 * 1024;

    /// <summary>
    /// The header of <paramref name="envelopePrefix"/>, or null when the prefix is too short for the header, the
    /// bytes are not an EnvelopedData structure, or the shape cannot be read by ranges (for example an indefinite or
    /// constructed encryptedContent). A null asks the caller to fall back to opening the envelope whole.
    /// </summary>
    public static EnvelopeHeader? TryParse(byte[] envelopePrefix, long? envelopeLength = null)
    {
        if (envelopePrefix is null)
        {
            return null;
        }

        try
        {
            return ParseEnvelope(envelopePrefix, envelopeLength).Header;
        }
        catch (EnvelopeRangeUnsupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// The envelope's complete <c>recipientInfos</c> SET (its full TLV) read from <paramref name="envelopePrefix"/>,
    /// or null when the header cannot be read. Lets a caller see who the envelope is addressed to without fetching
    /// the whole object: the SET always lies inside the prefix, while the outer indefinite-length sequences may not.
    /// </summary>
    public static byte[]? RecipientInfosOf(byte[] envelopePrefix, long? envelopeLength = null)
    {
        if (envelopePrefix is null)
        {
            return null;
        }

        try
        {
            return ParseEnvelope(envelopePrefix, envelopeLength).RecipientInfos;
        }
        catch (EnvelopeRangeUnsupportedException)
        {
            return null;
        }
    }

    internal sealed record ParsedEnvelope(EnvelopeHeader Header, byte[] RecipientInfos);

    internal static ParsedEnvelope ParseEnvelope(byte[] data, long? envelopeLength = null)
    {
        var pos = 0;
        var contentInfo = ReadTlv(data, ref pos);
        Require(contentInfo.Tag == 0x30 && contentInfo.Constructed, "it is not a ContentInfo sequence");
        pos = contentInfo.ContentOffset;

        var contentType = ReadTlv(data, ref pos);
        Require(contentType.Tag == 0x06, "its ContentInfo carries no content type");
        Require(OidOf(data, contentType) == "1.2.840.113549.1.7.3", "it is not EnvelopedData");
        pos = EndOf(data, contentType);

        var tagged = ReadTlv(data, ref pos);
        Require(tagged.Tag == 0xA0 && tagged.Constructed, "its EnvelopedData is not wrapped in [0]");
        pos = tagged.ContentOffset;

        var enveloped = ReadTlv(data, ref pos);
        Require(enveloped.Tag == 0x30 && enveloped.Constructed, "its EnvelopedData is not a sequence");
        pos = enveloped.ContentOffset;

        var version = ReadTlv(data, ref pos);
        Require(version.Tag == 0x02, "its EnvelopedData has no version");
        pos = EndOf(data, version);

        var next = ReadTlv(data, ref pos);
        if (next.Tag == 0xA0 && next.Constructed)
        {
            pos = next.Start; // originatorInfo [0] IMPLICIT — skip, it is not needed for the content key
            SkipTlv(data, ref pos);
        }
        else
        {
            pos = next.Start;
        }

        var recipients = ReadTlv(data, ref pos);
        Require(recipients.Tag == 0x31 && recipients.Constructed, "its recipientInfos is not a set");
        var recipientsEnd = recipients.Start;
        SkipTlv(data, ref recipientsEnd);
        var recipientInfos = data.AsSpan(recipients.Start, recipientsEnd - recipients.Start).ToArray();
        pos = recipientsEnd;

        var encryptedContentInfo = ReadTlv(data, ref pos);
        Require(encryptedContentInfo.Tag == 0x30 && encryptedContentInfo.Constructed, "its encryptedContentInfo is not a sequence");
        pos = encryptedContentInfo.ContentOffset;

        var contentEncryptionType = ReadTlv(data, ref pos);
        Require(contentEncryptionType.Tag == 0x06, "its encrypted content names no type");
        pos = EndOf(data, contentEncryptionType);

        var algorithm = ReadTlv(data, ref pos);
        Require(algorithm.Tag == 0x30 && algorithm.Constructed, "its content cipher is not a sequence");
        var algorithmEnd = EndOf(data, algorithm);
        var algorithmReader = new AsnReader(data.AsSpan(algorithm.ContentOffset, algorithmEnd - algorithm.ContentOffset).ToArray(), AsnEncodingRules.BER);
        var cipherOid = algorithmReader.ReadObjectIdentifier();
        var iv = algorithmReader.ReadOctetString();
        pos = algorithmEnd;

        var encryptedContent = ReadTlv(data, ref pos);
        Require(encryptedContent.Tag == 0x80, "its encryptedContent is not a primitive [0] value");
        Require(!encryptedContent.Indefinite, "its encryptedContent is indefinite-length (BER chunked)");
        Require(encryptedContent.ContentLength > 0, "its encryptedContent is empty");
        if (envelopeLength is { } total)
        {
            Require(encryptedContent.ContentOffset + encryptedContent.ContentLength <= total, "its encrypted content runs past the envelope's length");
        }

        return new ParsedEnvelope(
            new EnvelopeHeader(cipherOid, iv, encryptedContent.ContentOffset, encryptedContent.ContentLength),
            recipientInfos);
    }

    private readonly record struct Tlv(byte Tag, int Start, int HeaderLength, int ContentOffset, long ContentLength, bool Indefinite)
    {
        public bool Constructed => (Tag & 0x20) != 0;
    }

    // Reads one TLV HEADER and leaves pos at its content start; definite content is NOT required to be in `data`
    // (the encrypted content is the rest of a large file), so callers that need to step past it use SkipTlv/EndOf.
    private static Tlv ReadTlv(byte[] data, ref int pos)
    {
        Require(pos < data.Length, "its header is truncated");
        var start = pos;
        var tag = data[pos++];
        Require((tag & 0x1F) != 0x1F, "it uses a high-tag-number form");
        Require(pos < data.Length, "its header is truncated");
        var firstLength = data[pos++];
        long length;
        var indefinite = false;
        if (firstLength == 0x80)
        {
            indefinite = true;
            length = -1;
        }
        else if ((firstLength & 0x80) != 0)
        {
            var count = firstLength & 0x7F;
            Require(count is > 0 and <= 8, "it has a malformed length");
            Require(pos + count <= data.Length, "its header is truncated");
            length = 0;
            for (var i = 0; i < count; i++)
            {
                Require(length <= (long.MaxValue >> 8), "it has a length that overflows");
                length = (length << 8) | data[pos++];
            }
        }
        else
        {
            length = firstLength;
        }

        var contentOffset = pos;
        if (!indefinite)
        {
            Require(length >= 0 && contentOffset + length <= long.MaxValue, "it has a length that overflows");
        }

        return new Tlv(tag, start, contentOffset - start, contentOffset, length, indefinite);
    }

    private static int EndOf(byte[] data, Tlv tlv)
    {
        Require(!tlv.Indefinite, "the header field is indefinite-length");
        var end = tlv.ContentOffset + tlv.ContentLength;
        Require(end <= data.Length, "the envelope header is longer than the fetched prefix");
        return (int)end;
    }

    private static void SkipTlv(byte[] data, ref int pos)
    {
        var tlv = ReadTlv(data, ref pos);
        if (!tlv.Indefinite)
        {
            pos = EndOf(data, tlv);
            return;
        }

        pos = tlv.ContentOffset;
        while (true)
        {
            Require(pos + 2 <= data.Length, "its indefinite-length value is truncated");
            if (data[pos] == 0 && data[pos + 1] == 0)
            {
                pos += 2;
                return;
            }

            SkipTlv(data, ref pos);
        }
    }

    private static string OidOf(byte[] data, Tlv tlv)
    {
        var end = EndOf(data, tlv);
        var encoded = data.AsSpan(tlv.Start, end - tlv.Start).ToArray();
        return new AsnReader(encoded, AsnEncodingRules.BER).ReadObjectIdentifier();
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition)
        {
            throw new EnvelopeRangeUnsupportedException(reason);
        }
    }
}

/// <summary>An envelope's content key and where its ciphertext lies, opened for range decryption.</summary>
public sealed class EnvelopeContentKey(byte[] key, EnvelopeHeader header, string scheme, string certificate) : IDisposable
{
    /// <summary>The AES content-encryption key. Zeroed by <see cref="Dispose"/>.</summary>
    public byte[] Key { get; } = key;

    /// <summary>Where the encrypted content sits in the envelope.</summary>
    public EnvelopeHeader Header { get; } = header;

    /// <summary>How it was opened, e.g. "RSA key transport (PKCS#1 v1.5)".</summary>
    public string Scheme { get; } = scheme;

    /// <summary>For which certificate it was opened.</summary>
    public string Certificate { get; } = certificate;

    /// <summary>Overwrites the content key in memory.</summary>
    public void Dispose() => CryptographicOperations.ZeroMemory(Key);
}

/// <summary>An envelope whose framing this range reader does not support; the caller should open it whole.</summary>
public sealed class EnvelopeRangeUnsupportedException(string reason)
    : Exception($"The envelope cannot be read by ranges: {reason}.");
