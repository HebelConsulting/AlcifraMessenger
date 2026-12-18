using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Alcifra.Keys.Envelopes;

public static partial class EnvelopeOpener
{
    private static readonly Asn1Tag Context0 = new(TagClass.ContextSpecific, 0, isConstructed: true);
    private static readonly Asn1Tag Context1 = new(TagClass.ContextSpecific, 1, isConstructed: true);

    /// <summary>
    /// Unwraps the content key of <paramref name="envelopePrefix"/> with <paramref name="key"/>, without decrypting
    /// the content. The prefix must hold the CMS header (the first 64 KiB is plenty); the returned key and ciphertext
    /// location feed <see cref="EnvelopeRangeReader"/>.
    /// </summary>
    /// <exception cref="EnvelopeRangeUnsupportedException">The envelope's header cannot be read by ranges.</exception>
    /// <exception cref="EnvelopeException">The envelope is not addressed to this key, or the content key did not open.</exception>
    public static EnvelopeContentKey OpenContentKey(byte[] envelopePrefix, IEnvelopeKey key)
    {
        ArgumentNullException.ThrowIfNull(envelopePrefix);
        ArgumentNullException.ThrowIfNull(key);
        var parsed = EnvelopeHeader.ParseEnvelope(envelopePrefix);
        var header = parsed.Header;
        var certificate = key.Certificate;

        if (key is IEnvelopeKeyKem kemKey && KemRecipient.FindInSet(parsed.RecipientInfos, certificate) is { } kem)
        {
            key.Unlock();
            var (contentKey, kemScheme) = KemContentKey(kem, kemKey, certificate);
            return new EnvelopeContentKey(contentKey, header, kemScheme, certificate.Subject);
        }

        try
        {
            var recipients = new AsnReader(parsed.RecipientInfos, AsnEncodingRules.BER).ReadSetOf();
            while (recipients.HasData)
            {
                var tag = recipients.PeekTag();
                if (tag.TagClass == TagClass.Universal && tag.TagValue == (int)UniversalTagNumber.Sequence)
                {
                    var arm = recipients.ReadSequence();
                    arm.ReadInteger();
                    var rid = arm.ReadEncodedValue();
                    if (RecipientIdentifierMatch.Matches(rid.Span, certificate))
                    {
                        var algorithm = arm.ReadSequence();
                        var keyEncryptionOid = algorithm.ReadObjectIdentifier();
                        if (algorithm.HasData)
                        {
                            algorithm.ReadEncodedValue();
                        }

                        var encryptedKey = arm.ReadOctetString();
                        key.Unlock();
                        var contentKey = key.Decrypt(encryptedKey, PaddingOf(keyEncryptionOid));
                        var scheme = $"RSA key transport ({PaddingName(keyEncryptionOid)})";
                        return new EnvelopeContentKey(contentKey, header, scheme, certificate.Subject);
                    }
                }
                else if (tag.TagClass == TagClass.ContextSpecific && tag.TagValue == 1)
                {
                    var arm = recipients.ReadSequence(Context1);
                    arm.ReadInteger();
                    var (point, ukm, kdfOid, wrapOid) = KeyAgreement.ReadAgreementFields(arm);
                    var encryptedKeys = arm.ReadSequence();
                    while (encryptedKeys.HasData)
                    {
                        var rek = encryptedKeys.ReadSequence();
                        var rid = rek.ReadEncodedValue();
                        var encryptedKey = rek.ReadOctetString();
                        if (!MatchesKeyAgreeRid(rid.Span, certificate))
                        {
                            continue;
                        }

                        key.Unlock();
                        var contentKey = KeyAgreement.ContentKey(point, ukm, kdfOid, wrapOid, encryptedKey, key.Agree);
                        return new EnvelopeContentKey(contentKey, header, AgreementScheme(key), certificate.Subject);
                    }
                }
                else
                {
                    recipients.ReadEncodedValue();
                }
            }
        }
        catch (AsnContentException e)
        {
            throw new EnvelopeRangeUnsupportedException($"its recipient list could not be read ({e.Message})");
        }

        throw new EnvelopeException($"it is not addressed to this key's certificate ({certificate.Subject})");
    }

    // KeyAgreeRecipientIdentifier's two forms: issuerAndSerial (the common one, read by RecipientIdentifierMatch) or
    // rKeyId [0] IMPLICIT RecipientKeyIdentifier, whose first field is the subject key identifier.
    private static bool MatchesKeyAgreeRid(ReadOnlySpan<byte> rid, X509Certificate2 certificate)
    {
        if (RecipientIdentifierMatch.Matches(rid, certificate))
        {
            return true;
        }

        try
        {
            var reader = new AsnReader(rid.ToArray(), AsnEncodingRules.BER);
            var tag = reader.PeekTag();
            if (tag.TagClass != TagClass.ContextSpecific || tag.TagValue != 0)
            {
                return false;
            }

            var keyIdentifier = reader.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)).ReadOctetString();
            return certificate.Extensions.OfType<X509SubjectKeyIdentifierExtension>().FirstOrDefault() is { } extension
                && extension.SubjectKeyIdentifierBytes.Span.SequenceEqual(keyIdentifier);
        }
        catch (AsnContentException)
        {
            return false;
        }
    }

    private static (byte[] ContentKey, string Scheme) KemContentKey(KemRecipient kem, IEnvelopeKeyKem key, X509Certificate2 certificate)
    {
        var (secret, scheme) = kem.KemOid switch
        {
            MlKem768Oid => (key.Decapsulate(kem.Ciphertext), "ML-KEM-768 (RFC 9629)"),
            CompositeMlKem768X25519Oid when kem.Ciphertext.Length == MlKem768CiphertextLength + 32
                => (HybridSecret(kem, key, certificate), "composite ML-KEM768-X25519 (draft-ietf-lamps-pq-composite-kem)"),
            CompositeMlKem768P256Oid when kem.Ciphertext.Length == MlKem768CiphertextLength + P256PointLength
                => (P256Secret(kem, key, certificate), "composite ML-KEM768-ECDH-P256 (draft-ietf-lamps-pq-composite-kem)"),
            var other => throw new EnvelopeException($"its KEM algorithm {other} is not supported"),
        };

        var info = new Org.BouncyCastle.Asn1.DerSequence(
            Org.BouncyCastle.Asn1.Asn1Object.FromByteArray(kem.WrapAlgorithm),
            Org.BouncyCastle.Asn1.DerInteger.ValueOf(kem.KekLength));
        var hkdf = new Org.BouncyCastle.Crypto.Generators.HkdfBytesGenerator(new Org.BouncyCastle.Crypto.Digests.Sha256Digest());
        hkdf.Init(new Org.BouncyCastle.Crypto.Parameters.HkdfParameters(secret, null, info.GetEncoded(Org.BouncyCastle.Asn1.Asn1Encodable.Der)));
        var kek = new byte[kem.KekLength];
        hkdf.GenerateBytes(kek, 0, kek.Length);

        var unwrap = new Org.BouncyCastle.Crypto.Engines.AesWrapEngine();
        unwrap.Init(false, new Org.BouncyCastle.Crypto.Parameters.KeyParameter(kek));
        try
        {
            return (unwrap.Unwrap(kem.EncryptedKey, 0, kem.EncryptedKey.Length), scheme);
        }
        catch (Org.BouncyCastle.Crypto.InvalidCipherTextException e)
        {
            throw new EnvelopeException("the content key did not unwrap with this key", e);
        }
    }

    private static RSAEncryptionPadding PaddingOf(string keyEncryptionOid) => keyEncryptionOid switch
    {
        "1.2.840.113549.1.1.1" => RSAEncryptionPadding.Pkcs1,
        "1.2.840.113549.1.1.7" => RSAEncryptionPadding.OaepSHA1,
        var other => throw new EnvelopeException($"the key transport {other} is not supported"),
    };

    private static string PaddingName(string keyEncryptionOid) => keyEncryptionOid switch
    {
        "1.2.840.113549.1.1.1" => "PKCS#1 v1.5",
        "1.2.840.113549.1.1.7" => "OAEP",
        var other => other,
    };
}
