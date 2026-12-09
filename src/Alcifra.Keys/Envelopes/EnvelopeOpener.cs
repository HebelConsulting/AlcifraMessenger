using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using Alcifra.Keys.Piv;

namespace Alcifra.Keys.Envelopes;

/// <summary>What came out of an envelope, and how it was opened.</summary>
public sealed record OpenedEnvelope(byte[] Content, string Scheme, string Certificate)
{
    /// <summary>SHA-256 of the content, lowercase hex: what a test compares with the original file.</summary>
    public string Sha256 => Convert.ToHexStringLower(SHA256.HashData(Content));
}

/// <summary>
/// Opens a CMS envelope with a key: find the recipient addressed to the key's certificate (on a PIV key, slot 9D, key
/// management), and open it by its type. The key is an <see cref="IEnvelopeKey"/>; the CMS work is all here.
/// </summary>
/// <remarks>
/// <para>
/// <b>RSA key transport</b> goes through the platform's <c>EnvelopedCms.Decrypt</c> with the key as an <see cref="RSA"/>: the key does
/// the private operation, the platform the rest. <b>Elliptic-curve key agreement</b> goes through <see cref="KeyAgreement"/>,
/// because the platform cannot open such a recipient with an external key outside Windows.
/// </para>
/// <para>An envelope addressed to several certificates (one person's several keys) is fine: only this key's recipient is used.</para>
/// </remarks>
public static class EnvelopeOpener
{
    private const string AesCbcOid = "2.16.840.1.101.3.4.1.42";

    /// <summary>Opens <paramref name="envelope"/> with the key behind <paramref name="transport"/>.</summary>
    /// <param name="envelope">The DER-encoded CMS EnvelopedData.</param>
    /// <param name="transport">A connection to the key, from the app's <see cref="IKeyConnector"/>.</param>
    /// <param name="pin">The key's PIN; never stored here.</param>
    /// <returns>The content, and how and for which certificate it was opened.</returns>
    /// <exception cref="PivException">The key refused, or the PIN was wrong.</exception>
    /// <exception cref="EnvelopeException">The envelope is not addressed to this key, or cannot be opened.</exception>
    public static OpenedEnvelope Open(byte[] envelope, IApduTransport transport, string pin)
    {
        using var key = new PivEnvelopeKey(transport, pin);
        return Open(envelope, key);
    }

    /// <summary>
    /// Opens <paramref name="envelope"/> with <paramref name="key"/>, wherever that key lives: the recipient addressed to
    /// its certificate is found first, <see cref="IEnvelopeKey.Unlock"/> is called only then, and the key does the one
    /// private operation its recipient type needs. Every other step is done here, the same for every kind of key.
    /// </summary>
    /// <exception cref="EnvelopeException">The envelope is not addressed to this key, or cannot be opened.</exception>
    public static OpenedEnvelope Open(byte[] envelope, IEnvelopeKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var certificate = key.Certificate;

        // RFC 9629 (core #2623, ADR 1139): a KEM recipient travels in the OtherRecipientInfo arm — which the platform's
        // EnvelopedCms REFUSES TO DECODE at all (measured: an RSA+ORI envelope throws before any recipient is read), so
        // the KEM arm is looked for FIRST, before the platform is asked anything. Only a key that can do the KEM
        // operation takes it.
        if (key is IEnvelopeKeyKem kemKey && KemRecipient.Find(envelope, certificate) is { } kem)
        {
            key.Unlock();
            return OpenKem(envelope, kem, kemKey, certificate);
        }

        var cms = new EnvelopedCms();
        try
        {
            cms.Decode(envelope);
        }
        catch (CryptographicException e)
        {
            // The platform refuses an envelope that also carries an OtherRecipientInfo (measured, core #2623): a CARD
            // reader of a mixed KEM+card envelope still has to open its own recipient, so the standard arms are read
            // from the raw DER instead. When that path does not recognise the envelope either, the original refusal
            // stands.
            return OpenRaw(envelope, key) ?? throw new EnvelopeException("the file is not a CMS envelope", e);
        }

        var index = RecipientIndexOf(cms, certificate);
        if (index < 0)
        {
            throw new EnvelopeException($"it is not addressed to this key's certificate ({certificate.Subject})");
        }

        key.Unlock();
        var recipient = cms.RecipientInfos[index];
        return recipient switch
        {
            KeyTransRecipientInfo => OpenKeyTransport(cms, recipient, key),
            KeyAgreeRecipientInfo => OpenKeyAgreement(envelope, index, recipient, key),
            _ => throw new EnvelopeException($"its recipient type {recipient.Type} is not supported"),
        };
    }

    private static OpenedEnvelope OpenKeyTransport(EnvelopedCms cms, RecipientInfo recipient, IEnvelopeKey key)
    {
        using var publicKey = key.Certificate.GetRSAPublicKey() ?? throw new EnvelopeException("the key's certificate is not an RSA certificate");
        using var keyAsRsa = new EnvelopeKeyRsa(key, publicKey);
        try
        {
            cms.Decrypt(recipient, keyAsRsa);
        }
        catch (CryptographicException e)
        {
            throw new EnvelopeException("the content key did not decrypt with this key", e);
        }

        var padding = recipient.KeyEncryptionAlgorithm.Oid.Value switch
        {
            "1.2.840.113549.1.1.1" => "PKCS#1 v1.5",
            "1.2.840.113549.1.1.7" => "OAEP",
            var other => other,
        };
        return new OpenedEnvelope(cms.ContentInfo.Content, $"RSA key transport ({padding})", key.Certificate.Subject);
    }

    private static OpenedEnvelope OpenKeyAgreement(byte[] envelope, int index, RecipientInfo recipient, IEnvelopeKey key)
    {
        // An X25519 reader (RFC 8418, core #1905) has no platform ECDH type to ask for its size — its scheme label
        // comes from the certificate's algorithm; every other curve reports its size as before.
        var isX25519 = key.Certificate.PublicKey.Oid.Value == KeyAgreement.X25519CertificateOid;
        var scheme = "EC key agreement (X25519)";
        if (!isX25519)
        {
            using var publicKey = key.Certificate.GetECDiffieHellmanPublicKey() ?? throw new EnvelopeException("the key's certificate is not an elliptic-curve certificate");
            scheme = $"EC key agreement (P-{publicKey.KeySize})";
        }

        var contentKey = KeyAgreement.ContentKey(envelope, index, recipient.EncryptedKey, key.Agree);
        var (cipherOid, iv) = KeyAgreement.ReadContentCipher(envelope);
        if (cipherOid != AesCbcOid)
        {
            throw new EnvelopeException($"its content cipher {cipherOid} is not supported");
        }

        using var aes = Aes.Create();
        aes.Key = contentKey;
        var encrypted = EncryptedContent(envelope);
        return new OpenedEnvelope(aes.DecryptCbc(encrypted, iv), scheme, key.Certificate.Subject);
    }

    /// <summary>
    /// Opens the envelope without the platform: every recipient arm read raw (BC's typed ASN.1 — it parses the
    /// OtherRecipientInfo arm the platform refuses), the platform-arm private operations the same as ever — RSA key
    /// transport through the key, elliptic-curve agreement through <see cref="KeyAgreement"/>.
    /// </summary>
    /// <returns>The opened envelope; null when this envelope names no recipient of this key.</returns>
    private static OpenedEnvelope? OpenRaw(byte[] envelope, IEnvelopeKey key)
    {
        Org.BouncyCastle.Asn1.Cms.EnvelopedData enveloped;
        try
        {
            enveloped = Org.BouncyCastle.Asn1.Cms.EnvelopedData.GetInstance(
                Org.BouncyCastle.Asn1.Cms.ContentInfo.GetInstance(Org.BouncyCastle.Asn1.Asn1Object.FromByteArray(envelope)).Content);
        }
        catch (Exception e) when (e is Org.BouncyCastle.Asn1.Asn1Exception or InvalidCastException or ArgumentException)
        {
            return null;
        }

        var certificate = key.Certificate;
        var recipients = enveloped.RecipientInfos;
        for (var i = 0; i < recipients.Count; i++)
        {
            var arm = Org.BouncyCastle.Asn1.Cms.RecipientInfo.GetInstance(recipients[i]);
            if (arm.Info is Org.BouncyCastle.Asn1.Cms.KeyTransRecipientInfo transport)
            {
                if (!RecipientIdentifierMatch.Matches(transport.RecipientIdentifier.ToAsn1Object().GetEncoded(Org.BouncyCastle.Asn1.Asn1Encodable.Der), certificate))
                {
                    continue;
                }

                key.Unlock();
                var contentKey = key.Decrypt(transport.EncryptedKey.GetOctets(), PaddingOf(transport.KeyEncryptionAlgorithm));
                return DecryptContent(envelope, contentKey, "RSA key transport (raw recipient)", certificate.Subject);
            }

            if (arm.Info is Org.BouncyCastle.Asn1.Cms.KeyAgreeRecipientInfo agreement)
            {
                foreach (var encrypted in agreement.RecipientEncryptedKeys)
                {
                    var rek = Org.BouncyCastle.Asn1.Cms.RecipientEncryptedKey.GetInstance(encrypted);

                    // KeyAgreeRecipientIdentifier's two forms: issuer and serial number, or a RecipientKeyIdentifier
                    // whose subjectKeyIdentifier is compared directly (its SEQUENCE is not the [0] rid form).
                    var mine = rek.Identifier.IssuerAndSerialNumber is { } issuerSerial
                        ? RecipientIdentifierMatch.Matches(
                            issuerSerial.ToAsn1Object().GetEncoded(Org.BouncyCastle.Asn1.Asn1Encodable.Der), certificate)
                        : certificate.Extensions.OfType<X509SubjectKeyIdentifierExtension>().FirstOrDefault() is { } ski
                            && rek.Identifier.RKeyID is { } rkeyId
                            && ski.SubjectKeyIdentifierBytes.Span.SequenceEqual(rkeyId.SubjectKeyIdentifier.GetOctets());
                    if (!mine)
                    {
                        continue;
                    }

                    key.Unlock();
                    var contentKey = KeyAgreement.ContentKey(envelope, i, rek.EncryptedKey.GetOctets(), key.Agree);
                    return DecryptContent(envelope, contentKey, AgreementScheme(key), certificate.Subject);
                }
            }

            // ktri/kari arms of other recipients, and kekri/pwri/ori arms: not this key's.
        }

        return null;
    }

    // The scheme label OpenKeyAgreement uses, by the key's certificate.
    private static string AgreementScheme(IEnvelopeKey key)
    {
        if (key.Certificate.PublicKey.Oid.Value == KeyAgreement.X25519CertificateOid)
        {
            return "EC key agreement (X25519)";
        }

        using var publicKey = key.Certificate.GetECDiffieHellmanPublicKey();
        return publicKey is null ? "EC key agreement" : $"EC key agreement (P-{publicKey.KeySize})";
    }

    private static RSAEncryptionPadding PaddingOf(Org.BouncyCastle.Asn1.X509.AlgorithmIdentifier algorithm) => algorithm.Algorithm.Id switch
    {
        "1.2.840.113549.1.1.1" => RSAEncryptionPadding.Pkcs1,
        "1.2.840.113549.1.1.7" => RSAEncryptionPadding.OaepSHA1,
        var other => throw new EnvelopeException($"the key transport {other} is not supported"),
    };

    // The content, once the content key is known: AES-256-CBC, the IV from the algorithm parameters.
    private static OpenedEnvelope DecryptContent(byte[] envelope, byte[] contentKey, string scheme, string subject)
    {
        var (cipherOid, iv) = KeyAgreement.ReadContentCipher(envelope);
        if (cipherOid != AesCbcOid)
        {
            throw new EnvelopeException($"its content cipher {cipherOid} is not supported");
        }

        using var aes = Aes.Create();
        aes.Key = contentKey;
        return new OpenedEnvelope(aes.DecryptCbc(EncryptedContent(envelope), iv), scheme, subject);
    }

    // The KEM profiles pinned by ADR 1139 / #2710: RFC 9935's pure ML-KEM-768, and the composite draft's
    // MLKEM768-X25519 and MLKEM768-ECDH-P256.
    private const string MlKem768Oid = "2.16.840.1.101.3.4.4.2";
    private const string CompositeMlKem768X25519Oid = "1.3.6.1.5.5.7.6.58";
    private const string CompositeMlKem768P256Oid = "1.3.6.1.5.5.7.6.59";
    private const int MlKem768CiphertextLength = 1088;
    private const int P256PointLength = 65;

    /// <summary>The composite draft's X25519 combiner label: six raw bytes, not ASCII.</summary>
    private static readonly byte[] HybridLabel = [0x5c, 0x2e, 0x2f, 0x2f, 0x5e, 0x5c];

    /// <summary>The composite draft's P-256 combiner label: the ASCII name (its table's spelling).</summary>
    private static readonly byte[] P256Label = "MLKEM768-P256"u8.ToArray();

    // RFC 9629 §5: IKM is the KEM secret, info is the DER of CMSORIforKEMOtherInfo (the wrap algorithm as the envelope
    // wrote it, and kekLength; our sealer writes no ukm, and an envelope that carries one is refused below), and the
    // OKM is exactly the KEK.
    private static OpenedEnvelope OpenKem(byte[] envelope, KemRecipient kem, IEnvelopeKeyKem key, X509Certificate2 certificate)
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
        byte[] contentKey;
        try
        {
            contentKey = unwrap.Unwrap(kem.EncryptedKey, 0, kem.EncryptedKey.Length);
        }
        catch (Org.BouncyCastle.Crypto.InvalidCipherTextException e)
        {
            throw new EnvelopeException("the content key did not unwrap with this key", e);
        }

        var (cipherOid, iv) = KeyAgreement.ReadContentCipher(envelope);
        if (cipherOid != AesCbcOid)
        {
            throw new EnvelopeException($"its content cipher {cipherOid} is not supported");
        }

        using var aes = Aes.Create();
        aes.Key = contentKey;
        return new OpenedEnvelope(aes.DecryptCbc(EncryptedContent(envelope), iv), scheme, certificate.Subject);
    }

    // The composite draft's combiner: SHA3-256(mlkemSS || x25519SS || ephemeralPK || recipientPK || label).
    private static byte[] HybridSecret(KemRecipient kem, IEnvelopeKeyKem key, X509Certificate2 certificate)
    {
        var mlKemSecret = key.Decapsulate(kem.Ciphertext[..MlKem768CiphertextLength]);
        var x25519Secret = key.AgreeX25519(kem.Ciphertext[MlKem768CiphertextLength..]);

        // The recipient's X25519 half: the last 32 raw octets of the composite key in the certificate's SPKI.
        var recipientKey = certificate.PublicKey.EncodedKeyValue.RawData;
        var combiner = new Org.BouncyCastle.Crypto.Digests.Sha3Digest(256);
        combiner.BlockUpdate(mlKemSecret, 0, mlKemSecret.Length);
        combiner.BlockUpdate(x25519Secret, 0, x25519Secret.Length);
        combiner.BlockUpdate(kem.Ciphertext, MlKem768CiphertextLength, 32);
        combiner.BlockUpdate(recipientKey, recipientKey.Length - 32, 32);
        combiner.BlockUpdate(HybridLabel, 0, HybridLabel.Length);
        var secret = new byte[32];
        combiner.DoFinal(secret, 0);
        return secret;
    }

    // The composite draft's P-256 combiner: SHA3-256(mlkemSS || ecdhSS || ephemeralPK || recipientPK || label), the
    // P-256 halves as uncompressed points. A key that offers no P-256 half refuses by name instead of failing at use.
    private static byte[] P256Secret(KemRecipient kem, IEnvelopeKeyKem key, X509Certificate2 certificate)
    {
        if (key is not IEnvelopeKeyP256 p256)
        {
            throw new EnvelopeException("its key cannot answer the P-256 half of this composite recipient");
        }

        var mlKemSecret = key.Decapsulate(kem.Ciphertext[..MlKem768CiphertextLength]);
        var ecdhSecret = p256.AgreeP256(kem.Ciphertext[MlKem768CiphertextLength..]);

        // The recipient's P-256 half: the last 65 raw octets of the composite key in the certificate's SPKI.
        var recipientKey = certificate.PublicKey.EncodedKeyValue.RawData;
        var combiner = new Org.BouncyCastle.Crypto.Digests.Sha3Digest(256);
        combiner.BlockUpdate(mlKemSecret, 0, mlKemSecret.Length);
        combiner.BlockUpdate(ecdhSecret, 0, ecdhSecret.Length);
        combiner.BlockUpdate(kem.Ciphertext, MlKem768CiphertextLength, P256PointLength);
        combiner.BlockUpdate(recipientKey, recipientKey.Length - P256PointLength, P256PointLength);
        combiner.BlockUpdate(P256Label, 0, P256Label.Length);
        var secret = new byte[32];
        combiner.DoFinal(secret, 0);
        return secret;
    }

    /// <summary>The encrypted content octets, read raw (the platform hides them until it decrypts).</summary>
    private static byte[] EncryptedContent(byte[] envelope)
    {
        var reader = new System.Formats.Asn1.AsnReader(envelope, System.Formats.Asn1.AsnEncodingRules.BER).ReadSequence();
        reader.ReadObjectIdentifier();
        var enveloped = reader.ReadSequence(new System.Formats.Asn1.Asn1Tag(System.Formats.Asn1.TagClass.ContextSpecific, 0, true)).ReadSequence();
        enveloped.ReadInteger();
        if (enveloped.PeekTag().TagClass == System.Formats.Asn1.TagClass.ContextSpecific)
        {
            enveloped.ReadEncodedValue();
        }

        enveloped.ReadSetOf();
        var info = enveloped.ReadSequence();
        info.ReadObjectIdentifier();
        info.ReadSequence();
        return info.ReadOctetString(new System.Formats.Asn1.Asn1Tag(System.Formats.Asn1.TagClass.ContextSpecific, 0));
    }

    /// <summary>The recipient addressed to <paramref name="certificate"/> by issuer and serial or subject key identifier, or -1.</summary>
    internal static int RecipientIndexOf(EnvelopedCms cms, X509Certificate2 certificate)
    {
        var ski = certificate.Extensions.OfType<X509SubjectKeyIdentifierExtension>().FirstOrDefault()?.SubjectKeyIdentifier;
        for (var i = 0; i < cms.RecipientInfos.Count; i++)
        {
            var id = cms.RecipientInfos[i].RecipientIdentifier;
            var matches = id.Value switch
            {
                X509IssuerSerial issuerSerial => issuerSerial.IssuerName == certificate.Issuer
                    && string.Equals(issuerSerial.SerialNumber, certificate.SerialNumber, StringComparison.OrdinalIgnoreCase),
                string subjectKeyIdentifier => ski is not null && string.Equals(subjectKeyIdentifier, ski, StringComparison.OrdinalIgnoreCase),
                _ => false,
            };
            if (matches)
            {
                return i;
            }
        }

        return -1;
    }
}
