using System.Formats.Asn1;
using System.Security.Cryptography.X509Certificates;

namespace Alcifra.Keys.Envelopes;

/// <summary>
/// Whether a CMS <c>RecipientIdentifier</c> — at the byte level, whichever recipient arm reads it — names the
/// certificate: by issuer and serial number, or by subject key identifier, the same two forms every recipient arm uses
/// (RFC 5652 §6.2.1).
/// </summary>
/// <remarks>
/// One implementation, because the KEM arm and the raw fallback for the platform arms must judge the SAME envelope the
/// same way — a difference between them would open a recipient for one path and refuse it for the other.
/// </remarks>
internal static class RecipientIdentifierMatch
{
    public static bool Matches(ReadOnlySpan<byte> rid, X509Certificate2 certificate)
    {
        var reader = new AsnReader(rid.ToArray(), AsnEncodingRules.BER);
        var tag = reader.PeekTag();
        if (tag.TagClass == TagClass.ContextSpecific && tag.TagValue == 0)
        {
            var ski = reader.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 0));
            return certificate.Extensions.OfType<X509SubjectKeyIdentifierExtension>().FirstOrDefault() is { } extension
                && extension.SubjectKeyIdentifierBytes.Span.SequenceEqual(ski);
        }

        var issuerAndSerial = reader.ReadSequence();
        var issuer = issuerAndSerial.ReadEncodedValue();
        var serial = issuerAndSerial.ReadIntegerBytes();
        return issuer.Span.SequenceEqual(certificate.IssuerName.RawData)
            && string.Equals(
                Convert.ToHexString(serial.Span).TrimStart('0'),
                certificate.SerialNumber.TrimStart('0'),
                StringComparison.OrdinalIgnoreCase);
    }
}
