using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Alcifra.Messenger.Client;

/// <summary>
/// Who a wrapped conversation-key envelope is addressed to, read from the CMS without a key (AlcifraMessenger #70):
/// the same raw reading the core uses, so an envelope sealed to a member's current certificates can be told from one
/// that still names only an older set.
/// </summary>
internal static class KeyEnvelopeRecipients
{
    /// <summary>The issuer/serial pairs the envelope is addressed to, or empty if it cannot be read.</summary>
    public static IReadOnlyList<(string Issuer, string Serial)> Of(byte[] cmsBytes)
    {
        var recipients = new List<(string Issuer, string Serial)>();
        ReadArms(cmsBytes, recipients);
        return recipients;
    }

    /// <summary>Whether the envelope names exactly <paramref name="certificates"/> and nobody else.</summary>
    public static bool AddressesExactly(byte[] cmsBytes, IReadOnlyList<X509Certificate2> certificates)
    {
        var recipients = Of(cmsBytes);
        return certificates.Count > 0 && recipients.Count == certificates.Count
            && certificates.All(c => recipients.Any(r =>
                string.Equals(r.Serial, c.SerialNumber, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Issuer, c.Issuer, StringComparison.Ordinal)));
    }

    private static void ReadArms(byte[] cmsBytes, List<(string Issuer, string Serial)> recipients)
    {
        try
        {
            var contentInfo = new AsnReader(cmsBytes, AsnEncodingRules.BER).ReadSequence();
            contentInfo.ReadObjectIdentifier();   // id-envelopedData
            var enveloped = contentInfo
                .ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true))
                .ReadSequence();
            enveloped.ReadInteger();              // version
            if (enveloped.PeekTag().TagClass == TagClass.ContextSpecific && enveloped.PeekTag().TagValue == 0)
            {
                enveloped.ReadEncodedValue();     // originatorInfo
            }

            var infos = enveloped.ReadSetOf();
            while (infos.HasData)
            {
                var arm = infos.PeekTag();
                if (arm.TagClass == TagClass.Universal && arm.TagValue == (int)UniversalTagNumber.Sequence)
                {
                    KeyTransport(infos, recipients);
                }
                else if (arm.TagClass == TagClass.ContextSpecific && arm.TagValue == 1)
                {
                    KeyAgreement(infos, recipients);
                }
                else if (arm.TagClass == TagClass.ContextSpecific && arm.TagValue == 4)
                {
                    Kem(infos, recipients);
                }
                else
                {
                    infos.ReadEncodedValue();     // an arm the product never writes: says nothing about who this is for
                }
            }
        }
        catch (Exception e) when (e is AsnContentException or ArgumentException or CryptographicException or InvalidOperationException)
        {
            // A malformed tail keeps the recipients read so far; a mismatch then re-wraps, never breaks opening.
        }
    }

    private static void KeyTransport(AsnReader infos, List<(string Issuer, string Serial)> recipients)
    {
        var ktri = infos.ReadSequence();
        ktri.ReadInteger();
        var issue = Identify(ktri);
        ktri.ReadSequence();   // key encryption algorithm
        ktri.ReadEncodedValue();   // encrypted key
        Add(recipients, issue);
    }

    private static void KeyAgreement(AsnReader infos, List<(string Issuer, string Serial)> recipients)
    {
        var kari = infos.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true));
        kari.ReadInteger();
        foreach (var optional in (ReadOnlySpan<int>)[0, 1])
        {
            if (kari.PeekTag().TagClass == TagClass.ContextSpecific && kari.PeekTag().TagValue == optional)
            {
                kari.ReadEncodedValue();
            }
        }

        kari.ReadSequence();   // key agreement algorithm
        var encryptedKeys = kari.ReadSequence();
        while (encryptedKeys.HasData)
        {
            var receiver = encryptedKeys.ReadSequence();
            var issue = Identify(receiver);
            receiver.ReadEncodedValue();   // wrapped key
            Add(recipients, issue);
        }
    }

    private static void Kem(AsnReader infos, List<(string Issuer, string Serial)> recipients)
    {
        var ori = infos.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 4, isConstructed: true));
        if (ori.ReadObjectIdentifier() != "1.2.840.113549.1.9.16.13.3")
        {
            return;   // another OtherRecipientInfo type says nothing about who this is for
        }

        var kem = ori.ReadSequence();   // KEMRecipientInfo
        kem.ReadInteger();
        var issue = Identify(kem);
        Add(recipients, issue);
    }

    // A recipient identifier: issuerAndSerialNumber where the arm carries the certificate reference; nothing where it
    // is named by subject key identifier (not written for these keys).
    private static (string? Issuer, string? Serial) Identify(AsnReader arm)
    {
        var next = arm.PeekTag();
        if (next.TagClass != TagClass.Universal || next.TagValue != (int)UniversalTagNumber.Sequence)
        {
            arm.ReadEncodedValue();
            return (null, null);
        }

        var rid = arm.ReadSequence();
        var issuer = new X500DistinguishedName(rid.ReadEncodedValue().ToArray());
        return (issuer.Name, Convert.ToHexString(rid.ReadIntegerBytes().ToArray()));
    }

    private static void Add(List<(string Issuer, string Serial)> recipients, (string? Issuer, string? Serial) issue)
    {
        if (issue.Issuer is not null && issue.Serial is not null)
        {
            recipients.Add((issue.Issuer, issue.Serial));
        }
    }
}
