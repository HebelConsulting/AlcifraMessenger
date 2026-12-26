using System.Text;

namespace Alcifra.Keys.Envelopes;

/// <summary>
/// The layout of a MIME part whose body is either base64 text or raw bytes, read from the fetched prefix and tail
/// (#3024): the inner part of a stored CMS envelope and the outer S/MIME message of a strict-tier .p7m share this
/// parser, so both map a range without fetching or decrypting the whole entity.
/// </summary>
internal sealed record MimeBase64Layout(
    int HeaderLength,
    int LineLength,
    int NewlineLength,
    long Base64Length,
    long PlaintextLength,
    string? ContentType,
    bool IsBase64)
{
    /// <summary>
    /// Reads the layout for a MIME part whose payload is <paramref name="payloadLength"/> bytes long (header and
    /// body), from the part's first bytes (<paramref name="prefixPlain"/>) and its last bytes
    /// (<paramref name="payloadTail"/>). <paramref name="requireBase64"/> refuses a raw-body part, which the outer
    /// S/MIME body must never be.
    /// </summary>
    public static MimeBase64Layout Read(
        byte[] prefixPlain, long payloadLength, ReadOnlySpan<byte> payloadTail, bool requireBase64 = false)
    {
        var visible = (int)Math.Min(prefixPlain.Length, payloadLength);
        var headerEnd = FindHeaderEnd(prefixPlain, visible)
            ?? throw new EnvelopeRangeUnsupportedException("its MIME header is not in the fetched prefix or is malformed");
        var headerText = Encoding.ASCII.GetString(prefixPlain, 0, headerEnd);
        var headers = ParseHeaders(headerText);
        var mediaType = MediaTypeOf(headers);
        if (mediaType is not null && mediaType.StartsWith("multipart/", StringComparison.Ordinal))
        {
            throw new EnvelopeRangeUnsupportedException("its MIME payload is multipart");
        }

        var bodyLength = payloadLength - headerEnd;
        if (bodyLength < 0)
        {
            throw new EnvelopeRangeUnsupportedException("its MIME header runs past the payload");
        }

        var encoding = headers.TryGetValue("Content-Transfer-Encoding", out var rawEncoding)
            ? rawEncoding.Trim()
            : string.Empty;
        if (encoding.Length == 0
            || encoding.Equals("binary", StringComparison.OrdinalIgnoreCase)
            || encoding.Equals("8bit", StringComparison.OrdinalIgnoreCase)
            || encoding.Equals("7bit", StringComparison.OrdinalIgnoreCase))
        {
            if (requireBase64)
            {
                throw new EnvelopeRangeUnsupportedException("its S/MIME body is not base64-encoded");
            }

            return new MimeBase64Layout(headerEnd, 0, 0, 0, bodyLength, mediaType, IsBase64: false);
        }

        if (!encoding.Equals("base64", StringComparison.OrdinalIgnoreCase))
        {
            throw new EnvelopeRangeUnsupportedException("its MIME part is not base64-encoded");
        }

        if (bodyLength == 0)
        {
            return new MimeBase64Layout(headerEnd, 76, 0, 0, 0, mediaType, IsBase64: true);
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

        return new MimeBase64Layout(headerEnd, lineLength, newlineLength, base64Length, plaintextLength, mediaType, IsBase64: true);
    }

    /// <summary>The media type (without parameters) of a parsed header block, lowercased; null when absent.</summary>
    public static string? MediaTypeOf(IReadOnlyDictionary<string, string> headers)
    {
        headers.TryGetValue("Content-Type", out var contentType);
        var mediaType = contentType?.Split(';')[0].Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(mediaType) ? null : mediaType;
    }

    public static int? FindHeaderEnd(byte[] data, int length)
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

    public static Dictionary<string, string> ParseHeaders(string headerText)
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

    /// <summary>The outer byte range in base64 text that carries a decoded range, aligned to whole base64 groups.</summary>
    public (long TextStart, int TextLength, long AlignedStart) TextSpanFor(long offset, int length)
    {
        var alignedStart = offset / 3 * 3;
        var alignedEnd = (offset + length + 2) / 3 * 3;
        var base64Start = alignedStart / 3 * 4;
        var base64End = Math.Min(Base64Length, alignedEnd / 3 * 4);
        if (base64End <= base64Start)
        {
            return (0, 0, alignedStart);
        }

        var textStart = TextOffset(base64Start);
        var textEnd = TextOffset(base64End - 1) + 1;
        var textLength = textEnd - textStart;
        if (textLength > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "The requested range is too large for one read.");
        }

        return (textStart, (int)textLength, alignedStart);
    }

    /// <summary>Strips line breaks from a base64 text range and returns its decoded bytes for [offset, offset+length).</summary>
    public static byte[] DecodeRange(byte[] text, long offset, long alignedStart, int length)
    {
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

    private long TextOffset(long base64Index) =>
        HeaderLength + base64Index + (base64Index / LineLength) * NewlineLength;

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
