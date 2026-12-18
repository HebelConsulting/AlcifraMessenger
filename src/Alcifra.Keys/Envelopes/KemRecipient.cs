using System.Formats.Asn1;
using System.Security.Cryptography.X509Certificates;

namespace Alcifra.Keys.Envelopes;

/// <summary>
/// One RFC 9629 <c>KEMRecipientInfo</c> addressed to a certificate (core #2623, ADR 1139), read from the envelope's
/// raw DER — the platform's <c>EnvelopedCms</c> does not surface the <c>OtherRecipientInfo</c> arm it travels in.
/// </summary>
/// <remarks>
/// The shapes are read with <see cref="AsnReader"/> exactly as RFC 5652 and RFC 9629 define them; nothing here is
/// decoded into the wrong type ("the value that skips it is how the next unescaped document ships", ADR 1114's
/// spirit for every machine format read by hand).
/// </remarks>
internal sealed class KemRecipient
{
    private static readonly string IdOriKem = "1.2.840.113549.1.9.16.13.3";

    private static readonly Asn1Tag ContentTag = new(TagClass.ContextSpecific, 0, isConstructed: true);
    private static readonly Asn1Tag RecipientArmOri = new(TagClass.ContextSpecific, 4, isConstructed: true);
    private static readonly Asn1Tag UkmTag = new(TagClass.ContextSpecific, 0, isConstructed: true);

    private KemRecipient(string kemOid, byte[] ciphertext, byte[] wrapAlgorithm, int kekLength, byte[] encryptedKey)
    {
        KemOid = kemOid;
        Ciphertext = ciphertext;
        WrapAlgorithm = wrapAlgorithm;
        KekLength = kekLength;
        EncryptedKey = encryptedKey;
    }

    /// <summary>The recipient's KEM algorithm (the certificate's key algorithm: pure ML-KEM or the composite).</summary>
    public string KemOid { get; }

    /// <summary>The KEM ciphertext: ML-KEM's 1088-octet output, or the composite's ML-KEM ciphertext followed by the
    /// sender's ephemeral X25519 public key.</summary>
    public byte[] Ciphertext { get; }

    /// <summary>The encoded key-encryption AlgorithmIdentifier — the wrap entry of the HKDF info, byte for byte.</summary>
    public byte[] WrapAlgorithm { get; }

    /// <summary>The KEK length in octets (RFC 9629's kekLength).</summary>
    public int KekLength { get; }

    /// <summary>The content key under the KEK (RFC 3394).</summary>
    public byte[] EncryptedKey { get; }

    /// <summary>
    /// The <c>id-ori-kem</c> recipient of <paramref name="envelope"/> addressed to <paramref name="certificate"/>, or
    /// null — by issuer and serial number, or by subject key identifier, the same two forms a platform recipient may
    /// name.
    /// </summary>
    public static KemRecipient? Find(byte[] envelope, X509Certificate2 certificate)
    {
        try
        {
            var contentInfo = new AsnReader(envelope, AsnEncodingRules.BER).ReadSequence();
            contentInfo.ReadObjectIdentifier();   // id-envelopedData
            var enveloped = contentInfo
                .ReadSequence(ContentTag)
                .ReadSequence();
            enveloped.ReadInteger();   // version

            // originatorInfo [0] IMPLICIT, optional: skip whatever the first tag is when it is not the recipients set.
            if (enveloped.PeekTag().TagValue == 0 && enveloped.PeekTag().TagClass == TagClass.ContextSpecific)
            {
                enveloped.ReadEncodedValue();
            }

            return FindIn(recipients: enveloped.ReadSetOf(), certificate);
        }
        catch (AsnContentException)
        {
            // Not a shape this reader knows: the platform path, or the refusal below, says so.
        }

        return null;
    }

    /// <summary>The KEM recipient in an already-extracted recipientInfos SET TLV (the range opener's prefix).</summary>
    internal static KemRecipient? FindInSet(byte[] recipientSet, X509Certificate2 certificate)
    {
        try
        {
            return FindIn(new AsnReader(recipientSet, AsnEncodingRules.BER).ReadSetOf(), certificate);
        }
        catch (AsnContentException)
        {
            return null;
        }
    }

    private static KemRecipient? FindIn(AsnReader recipients, X509Certificate2 certificate)
    {
        while (recipients.HasData)
        {
            var arm = recipients.PeekTag();
            if (arm.TagClass != TagClass.ContextSpecific || arm.TagValue != RecipientArmOri.TagValue)
            {
                recipients.ReadEncodedValue();
                continue;
            }

            if (FromOtherRecipient(recipients.ReadSequence(RecipientArmOri), certificate) is { } kem)
            {
                return kem;
            }
        }

        return null;
    }

    private static KemRecipient? FromOtherRecipient(AsnReader other, X509Certificate2 certificate)
    {
        if (other.ReadObjectIdentifier() != IdOriKem)
        {
            return null;
        }

        var info = other.ReadSequence();
        info.ReadInteger();   // version, always 0
        if (!RecipientIdentifierMatch.Matches(info.ReadEncodedValue().Span, certificate))
        {
            return null;
        }

        var kem = info.ReadSequence();   // KEMAlgorithmIdentifier
        var kemOid = kem.ReadObjectIdentifier();
        if (kem.HasData)
        {
            kem.ReadEncodedValue();   // parameters, absent in both pinned profiles
        }

        var ciphertext = info.ReadOctetString();
        var kdf = info.ReadSequence();   // KeyDerivationAlgorithmIdentifier: read to skip, its info is rebuilt from the wrap
        kdf.ReadEncodedValue();
        var kekLength = (int)info.ReadInteger();

        if (info.PeekTag().HasSameClassAndValue(UkmTag))
        {
            info.ReadEncodedValue();   // ukm: never written by our sealer; a sender's value would join the HKDF info
        }

        // KeyEncryptionAlgorithmIdentifier — kept ENCODED, exactly as written, for the HKDF info.
        var wrapAlgorithm = info.ReadEncodedValue().ToArray();
        var encryptedKey = info.ReadOctetString();
        return new KemRecipient(kemOid, ciphertext, wrapAlgorithm, kekLength, encryptedKey);
    }

}
