using System.Security.Cryptography.X509Certificates;
using Alcifra.Keys.Envelopes;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Cms;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;

namespace Alcifra.Messenger.Client.Tests;

// RFC 9629 / ADR 1139 (core #2623): a reader whose certificate carries an ML-KEM key receives the conversation key as
// a KEMRecipientInfo inside OtherRecipientInfo (id-ori-kem) — pure ML-KEM-768 (RFC 9935), and the composite
// MLKEM768-X25519-SHA3-256 key (draft-ietf-lamps-pq-composite-kem-24). This proves the SEALER's output opens: the test
// decapsulates exactly as the opener must, and asserts the recipient's shape. The production opener (Alcifra.Keys)
// follows in the same slice.
public sealed class MlKemRecipientTests
{
    private const string IdOriKem = "1.2.840.113549.1.9.16.13.3";
    private const string IdMlKem768 = "2.16.840.1.101.3.4.4.2";
    private const string IdHybrid = "1.3.6.1.5.5.7.6.58";
    private const string IdP256 = "1.3.6.1.5.5.7.6.59";
    private const string IdHkdfSha256 = "1.2.840.113549.1.9.16.3.28";
    private const string IdAes256Wrap = "2.16.840.1.101.3.4.1.45";

    [Fact]
    public void An_ML_KEM_reader_receives_the_conversation_key_and_the_recipient_has_the_RFC_9629_shape()
    {
        using var member = MlKemMember.Create();
        var key = ConversationKeys.NewKey();

        var wrapped = ConversationKeys.SealTo(key, [member.Certificate]);

        var kemRi = KemRecipientOf(wrapped);
        Assert.Equal(IdMlKem768, kemRi.Kem.Algorithm.Id);
        Assert.Null(kemRi.Kem.Parameters);
        Assert.Equal(IdHkdfSha256, kemRi.Kdf.Algorithm.Id);
        Assert.Equal(IdAes256Wrap, kemRi.Wrap.Algorithm.Id);
        Assert.Null(kemRi.Ukm);
        Assert.Equal(32, KemFields.KekLength(kemRi));                       // the KEK is the 32-byte content key's size
        Assert.Equal(1088, kemRi.Kemct.GetOctets().Length);        // ML-KEM-768's ciphertext
        Assert.Equal(40, kemRi.EncryptedKey.GetOctets().Length);   // 32-byte key + RFC 3394 overhead
        Assert.Equal(key, member.Open(wrapped));
    }

    [Fact]
    public void The_hybrid_reader_opens_with_the_drafts_combiner()
    {
        using var member = MlKemMember.Create(hybrid: true);
        var key = ConversationKeys.NewKey();

        var wrapped = ConversationKeys.SealTo(key, [member.Certificate]);

        var kemRi = KemRecipientOf(wrapped);
        Assert.Equal(IdHybrid, kemRi.Kem.Algorithm.Id);
        Assert.Equal(1120, kemRi.Kemct.GetOctets().Length);   // ML-KEM ct || ephemeral X25519 key
        Assert.Equal(key, member.Open(wrapped));
    }

    [Fact]
    public void The_P256_composite_reader_opens_with_the_drafts_combiner_through_the_production_opener()
    {
        using var member = MlKemMember.Create(p256: true);
        var key = ConversationKeys.NewKey();

        var wrapped = ConversationKeys.SealTo(key, [member.Certificate]);

        var kemRi = KemRecipientOf(wrapped);
        Assert.Equal(IdP256, kemRi.Kem.Algorithm.Id);
        Assert.Equal(1153, kemRi.Kemct.GetOctets().Length);   // ML-KEM ct || ephemeral P-256 point (uncompressed)

        // Both the replicated recipe and the REAL opener (Alcifra.Keys) reach the same content key.
        Assert.Equal(key, member.Open(wrapped));
        Assert.Equal(key, EnvelopeOpener.Open(wrapped, member).Content);
    }

    [Fact]
    public void A_key_without_a_P256_half_refuses_the_P256_recipient_by_name()
    {
        using var member = MlKemMember.Create(p256: true);
        var wrapped = ConversationKeys.SealTo(ConversationKeys.NewKey(), [member.Certificate]);

        var withoutHalf = new KemWithoutP256(member);
        var refused = Assert.Throws<EnvelopeException>(() => EnvelopeOpener.Open(wrapped, withoutHalf));
        Assert.Contains("P-256 half", refused.Message);
    }

    [Fact]
    public async Task A_composite_KEM_recipient_opens_the_content_key_for_range_reading()
    {
        using var member = MlKemMember.Create(p256: true);
        var payload = new byte[4097];
        new Random(7).NextBytes(payload);
        var wrapped = ConversationKeys.SealTo(payload, [member.Certificate]);
        var source = new MemorySource(wrapped);
        var prefix = await source.ReadAsync(0, (int)Math.Min(source.Length, EnvelopeHeader.PrefixBytes));
        using var opened = EnvelopeOpener.OpenContentKey(prefix, member);
        using var reader = await EnvelopeRangeReader.OpenAsync(source, opened, EnvelopePayloadKind.Raw, prefix);

        Assert.Equal(payload, await reader.ReadAsync(0, payload.Length));
        Assert.Equal(payload.AsSpan(1000, 512).ToArray(), await reader.ReadAsync(1000, 512));
    }

    private sealed class MemorySource(byte[] content) : IRandomAccessSource
    {
        public long Length => content.LongLength;

        public Task<byte[]> ReadAsync(long offset, int length, CancellationToken cancellationToken = default) =>
            Task.FromResult(content.AsSpan((int)offset, length).ToArray());
    }

    /// <summary>An ML-KEM holder that does NOT offer <see cref="IEnvelopeKeyP256"/> — the refusal this pins.</summary>
    private sealed class KemWithoutP256(MlKemMember inner) : IEnvelopeKeyKem
    {
        public System.Security.Cryptography.X509Certificates.X509Certificate2 Certificate => inner.Certificate;

        public void Unlock() => inner.Unlock();

        public byte[] Decapsulate(byte[] ciphertext) => inner.Decapsulate(ciphertext);

        public byte[] AgreeX25519(byte[] ephemeralPublicKey) => throw new NotSupportedException();

        public byte[] Agree(byte[] originatorPoint) => throw new NotSupportedException();

        public byte[] Decrypt(byte[] encryptedKey, System.Security.Cryptography.RSAEncryptionPadding padding) =>
            throw new NotSupportedException();
    }

    [Fact]
    public void A_mixed_envelope_addresses_the_ML_KEM_reader_beside_the_RSA_and_EC_readers()
    {
        using var member = MlKemMember.Create();
        using var rsaKey = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=Test RSA member", rsaKey, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var rsa = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        var key = ConversationKeys.NewKey();

        var wrapped = ConversationKeys.SealTo(key, [member.Certificate, X509CertificateLoader.LoadCertificate(rsa.RawData)]);

        var contentInfo = ContentInfo.GetInstance(Asn1Object.FromByteArray(wrapped));
        var recipients = EnvelopedData.GetInstance(contentInfo.Content).RecipientInfos;
        Assert.Equal(2, recipients.Count);   // the KEM one in the ORI arm, the RSA one exactly as before
        Assert.Equal(key, member.Open(wrapped));
    }

    [Fact]
    public void A_mixed_KEM_and_card_envelope_still_opens_for_the_card_key()
    {
        // The platform refuses ANY envelope carrying an OtherRecipientInfo (pinned below); a card reader of a mixed
        // envelope must still open its own recipient, which is what the raw fallback is for (core #2623).
        using var kemMember = MlKemMember.Create();
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=Card reader", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(
            System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyEncipherment, critical: false));
        using var rsaCertificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        using var card = new SoftwareRsaKey(X509CertificateLoader.LoadCertificate(rsaCertificate.RawData), rsa);

        var key = ConversationKeys.NewKey();
        var wrapped = ConversationKeys.SealTo(key, [kemMember.Certificate, card.Certificate]);

        // The platform's own refusal, pinned: this is WHY the fallback exists.
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => new System.Security.Cryptography.Pkcs.EnvelopedCms().Decode(wrapped));

        var opened = EnvelopeOpener.Open(wrapped, card);
        Assert.Equal(key, opened.Content);
        Assert.StartsWith("RSA key transport", opened.Scheme);
        Assert.Equal(key, kemMember.Open(wrapped));   // the KEM reader still opens its own recipient
    }

    [Fact]
    public void The_librarys_opener_opens_the_pure_recipient()
    {
        using var member = MlKemMember.Create();
        var key = ConversationKeys.NewKey();

        var opened = EnvelopeOpener.Open(ConversationKeys.SealTo(key, [member.Certificate]), member);

        Assert.Equal(key, opened.Content);
        Assert.Equal("ML-KEM-768 (RFC 9629)", opened.Scheme);
    }

    [Fact]
    public void The_librarys_opener_opens_the_hybrid_recipient()
    {
        using var member = MlKemMember.Create(hybrid: true);
        var key = ConversationKeys.NewKey();

        var opened = EnvelopeOpener.Open(ConversationKeys.SealTo(key, [member.Certificate]), member);

        Assert.Equal(key, opened.Content);
        Assert.StartsWith("composite ML-KEM768-X25519", opened.Scheme);
    }

    private static KemRecipientInfo KemRecipientOf(byte[] wrapped)
    {
        var contentInfo = ContentInfo.GetInstance(Asn1Object.FromByteArray(wrapped));
        var recipients = EnvelopedData.GetInstance(contentInfo.Content).RecipientInfos;
        foreach (var entry in recipients)
        {
            if (RecipientInfo.GetInstance(entry).Info is OtherRecipientInfo other && other.OriType.Id == IdOriKem)
            {
                return KemRecipientInfo.GetInstance(other.OriValue);
            }
        }

        throw new Xunit.Sdk.XunitException("The envelope carries no id-ori-kem recipient.");
    }

    /// <summary>A software card key: the certificate and the one private operation an RSA recipient needs.</summary>
    private sealed class SoftwareRsaKey(X509Certificate2 certificate, System.Security.Cryptography.RSA key) : IEnvelopeKey, IDisposable
    {
        public X509Certificate2 Certificate { get; } = certificate;

        public void Unlock()
        {
            // No PIN in software.
        }

        public byte[] Agree(byte[] originatorPoint) => throw new NotSupportedException("an RSA key does no key agreement.");

        public byte[] Decrypt(byte[] encryptedKey, System.Security.Cryptography.RSAEncryptionPadding padding) =>
            key.Decrypt(encryptedKey, padding);

        public void Dispose() => Certificate.Dispose();
    }

    /// <summary>RFC 9629's kekLength: BC 2.7 has no getter, so field [5] of the sequence is read directly.</summary>
    private static class KemFields
    {
        public static int KekLength(KemRecipientInfo recipient) =>
            DerInteger.GetInstance(Asn1Sequence.GetInstance(recipient.ToAsn1Object())[5]).IntValueExact;
    }

    /// <summary>An ML-KEM "card": the certificate, and the one private operation its recipient needs, in software.</summary>
    private sealed class MlKemMember : IEnvelopeKeyKem, IEnvelopeKeyP256, IDisposable
    {
        private readonly MLKemPrivateKeyParameters _private;
        private readonly X25519PrivateKeyParameters? _x25519;
        private readonly Org.BouncyCastle.Crypto.Parameters.ECPrivateKeyParameters? _p256;

        private MlKemMember(X509Certificate2 certificate, MLKemPrivateKeyParameters @private,
            X25519PrivateKeyParameters? x25519, Org.BouncyCastle.Crypto.Parameters.ECPrivateKeyParameters? p256 = null)
        {
            Certificate = certificate;
            _private = @private;
            _x25519 = x25519;
            _p256 = p256;
        }

        public X509Certificate2 Certificate { get; }

        public void Unlock()
        {
            // No PIN in software.
        }

        public byte[] Agree(byte[] originatorPoint) =>
            throw new NotSupportedException("an ML-KEM key does no key agreement recipient.");

        public byte[] Decrypt(byte[] encryptedKey, System.Security.Cryptography.RSAEncryptionPadding padding) =>
            throw new NotSupportedException("an ML-KEM key does no key transport.");

        public byte[] Decapsulate(byte[] ciphertext)
        {
            var kem = new MLKemDecapsulator(MLKemParameters.ml_kem_768);
            kem.Init(_private);
            var secret = new byte[kem.SecretLength];
            kem.Decapsulate(ciphertext, 0, ciphertext.Length, secret, 0, secret.Length);
            return secret;
        }

        public byte[] AgreeX25519(byte[] ephemeralPublicKey)
        {
            var agreement = new Org.BouncyCastle.Crypto.Agreement.X25519Agreement();
            agreement.Init(_x25519 ?? throw new NotSupportedException("this member holds no X25519 key."));
            var shared = new byte[agreement.AgreementSize];
            agreement.CalculateAgreement(new X25519PublicKeyParameters(ephemeralPublicKey), shared, 0);
            return shared;
        }

        public byte[] AgreeP256(byte[] ephemeralPoint)
        {
            var key = _p256 ?? throw new NotSupportedException("this member holds no P-256 key.");
            var agreement = new Org.BouncyCastle.Crypto.Agreement.ECDHBasicAgreement();
            agreement.Init(key);
            var shared = agreement.CalculateAgreement(new ECPublicKeyParameters(
                key.Parameters.Curve.DecodePoint(ephemeralPoint), key.Parameters));
            var raw = shared.ToByteArrayUnsigned();
            var fixed32 = new byte[32];
            raw.CopyTo(fixed32, 32 - raw.Length);
            return fixed32;
        }

        /// <summary>Opens the envelope the way the production opener must: decapsulate, derive, unwrap, decrypt.</summary>
        public byte[] Open(byte[] wrapped)
        {
            var enveloped = EnvelopedData.GetInstance(ContentInfo.GetInstance(Asn1Object.FromByteArray(wrapped)).Content);
            var recipient = KemRecipientOf(wrapped);
            var contentKey = ContentKey(recipient);
            var content = enveloped.EncryptedContentInfo;
            var iv = Asn1OctetString.GetInstance(content.ContentEncryptionAlgorithm.Parameters).GetOctets();
            using var aes = System.Security.Cryptography.Aes.Create();
            aes.Key = contentKey;
            return aes.DecryptCbc(content.EncryptedContent.GetOctets(), iv);
        }

        // The content key: decapsulate, then (hybrid) agree, then recompute the combiner, then derive and unwrap.
        private byte[] ContentKey(KemRecipientInfo recipient)
        {
            var ciphertext = recipient.Kemct.GetOctets();
            var kem = new MLKemDecapsulator(MLKemParameters.ml_kem_768);
            kem.Init(_private);
            if (_x25519 is null && _p256 is null)
            {
                var secret = new byte[kem.SecretLength];
                kem.Decapsulate(ciphertext, 0, ciphertext.Length, secret, 0, secret.Length);
                return Unwrap(recipient, secret);
            }

            var mlKemSecret = new byte[kem.SecretLength];
            if (_p256 is not null)
            {
                kem.Decapsulate(ciphertext, 0, 1088, mlKemSecret, 0, mlKemSecret.Length);
                var ecdhSecret = AgreeP256(ciphertext[1088..]);
                var combinerP = new Org.BouncyCastle.Crypto.Digests.Sha3Digest(256);
                combinerP.BlockUpdate(mlKemSecret, 0, mlKemSecret.Length);
                combinerP.BlockUpdate(ecdhSecret, 0, ecdhSecret.Length);
                combinerP.BlockUpdate(ciphertext, 1088, 65);
                var bcP = new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(Certificate.RawData);
                var spkiP = TbsCertificateStructure.GetInstance(Asn1Sequence.GetInstance(Asn1Object.FromByteArray(bcP.GetEncoded()))[0])
                    .SubjectPublicKeyInfo.PublicKey.GetBytes();
                combinerP.BlockUpdate(spkiP, spkiP.Length - 65, 65);
                var labelP = System.Text.Encoding.ASCII.GetBytes("MLKEM768-P256");
                combinerP.BlockUpdate(labelP, 0, labelP.Length);
                var secretP = new byte[32];
                combinerP.DoFinal(secretP, 0);
                return Unwrap(recipient, secretP);
            }

            kem.Decapsulate(ciphertext, 0, 1088, mlKemSecret, 0, mlKemSecret.Length);
            var ephemeral = new X25519PublicKeyParameters(ciphertext, 1088);
            var agreement = new Org.BouncyCastle.Crypto.Agreement.X25519Agreement();
            agreement.Init(_x25519);
            var x25519Secret = new byte[agreement.AgreementSize];
            agreement.CalculateAgreement(ephemeral, x25519Secret, 0);
            var combiner = new Org.BouncyCastle.Crypto.Digests.Sha3Digest(256);
            combiner.BlockUpdate(mlKemSecret, 0, mlKemSecret.Length);
            combiner.BlockUpdate(x25519Secret, 0, x25519Secret.Length);
            combiner.BlockUpdate(ciphertext, 1088, 32);
            // The combiner's tradPK is the recipient's X25519 HALF: the last 32 raw octets of the composite SPKI.
            var bc = new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(Certificate.RawData);
            var spkiRaw = TbsCertificateStructure.GetInstance(Asn1Sequence.GetInstance(Asn1Object.FromByteArray(bc.GetEncoded()))[0])
                .SubjectPublicKeyInfo.PublicKey.GetBytes();
            combiner.BlockUpdate(spkiRaw, spkiRaw.Length - 32, 32);
            byte[] label = [0x5c, 0x2e, 0x2f, 0x2f, 0x5e, 0x5c];
            combiner.BlockUpdate(label, 0, label.Length);
            var secret2 = new byte[32];
            combiner.DoFinal(secret2, 0);
            return Unwrap(recipient, secret2);
        }

        private static byte[] Unwrap(KemRecipientInfo recipient, byte[] secret)
        {
            var otherInfo = new DerSequence(recipient.Wrap, DerInteger.ValueOf(KemFields.KekLength(recipient)));
            var hkdf = new HkdfBytesGenerator(new Org.BouncyCastle.Crypto.Digests.Sha256Digest());
            hkdf.Init(new HkdfParameters(secret, null, otherInfo.GetEncoded(Asn1Encodable.Der)));
            var kek = new byte[32];
            hkdf.GenerateBytes(kek, 0, kek.Length);
            var unwrap = new Org.BouncyCastle.Crypto.Engines.AesWrapEngine();
            unwrap.Init(false, new KeyParameter(kek));
            return unwrap.Unwrap(recipient.EncryptedKey.GetOctets(), 0, recipient.EncryptedKey.GetOctets().Length);
        }

        public void Dispose()
        {
            Certificate.Dispose();
        }

        public static MlKemMember Create(bool hybrid = false, bool p256 = false)
        {
            var random = new SecureRandom();
            var kemPair = new MLKemKeyPairGenerator();
            kemPair.Init(new MLKemKeyGenerationParameters(random, MLKemParameters.ml_kem_768));
            var kem = kemPair.GenerateKeyPair();
            var kemPublic = ((MLKemPublicKeyParameters)kem.Public).GetEncoded();

            byte[] raw = kemPublic;
            X25519PrivateKeyParameters? x25519 = null;
            Org.BouncyCastle.Crypto.Parameters.ECPrivateKeyParameters? p256Key = null;
            string algorithm = IdMlKem768;
            if (hybrid)
            {
                var generator = new X25519KeyPairGenerator();
                generator.Init(new Org.BouncyCastle.Crypto.KeyGenerationParameters(random, 255));
                var pair = generator.GenerateKeyPair();
                x25519 = (X25519PrivateKeyParameters)pair.Private;
                raw = [.. kemPublic, .. ((X25519PublicKeyParameters)pair.Public).GetEncoded()];
                algorithm = IdHybrid;
            }
            else if (p256)
            {
                var curve = Org.BouncyCastle.Asn1.Sec.SecNamedCurves.GetByName("secp256r1");
                var domain = new Org.BouncyCastle.Crypto.Parameters.ECDomainParameters(curve.Curve, curve.G, curve.N, curve.H);
                var generator = new ECKeyPairGenerator();
                generator.Init(new Org.BouncyCastle.Crypto.Parameters.ECKeyGenerationParameters(domain, random));
                var pair = generator.GenerateKeyPair();
                p256Key = (Org.BouncyCastle.Crypto.Parameters.ECPrivateKeyParameters)pair.Private;
                raw = [.. kemPublic, .. ((ECPublicKeyParameters)pair.Public).Q.GetEncoded(false)];
                algorithm = IdP256;
            }

            return new MlKemMember(CertificateFor(algorithm, raw), (MLKemPrivateKeyParameters)kem.Private, x25519, p256Key);
        }

        // A CA-signed leaf whose SubjectPublicKeyInfo carries the RAW key bytes (RFC 9935 / the composite draft), the
        // X25519 member's own shape — a key-agreement/KEM-only key cannot sign its certificate.
        private static X509Certificate2 CertificateFor(string algorithm, byte[] raw)
        {
            var random = new SecureRandom();
            var caKey = new RsaKeyPairGenerator();
            caKey.Init(new RsaKeyGenerationParameters(BigInteger.ValueOf(0x10001), random, 2048, 25));
            var caPair = caKey.GenerateKeyPair();
            var caName = new X509Name("CN=Test ML-KEM CA");
            var caCertificate = SelfSigned(caName, caPair);

            var leaf = new Org.BouncyCastle.X509.X509V3CertificateGenerator();
            leaf.SetSerialNumber(BigInteger.ValueOf(2));
            leaf.SetIssuerDN(caCertificate.SubjectDN);
            leaf.SetSubjectDN(new X509Name("CN=Test ML-KEM member"));
            leaf.SetNotBefore(DateTime.UtcNow.AddDays(-1));
            leaf.SetNotAfter(DateTime.UtcNow.AddYears(1));
            leaf.SetSubjectPublicKeyInfo(new SubjectPublicKeyInfo(
                new AlgorithmIdentifier(new DerObjectIdentifier(algorithm)),
                new DerBitString(raw)));
            var certificate = leaf.Generate(new Org.BouncyCastle.Crypto.Operators.Asn1SignatureFactory("SHA256withRSA", caPair.Private));
            return X509CertificateLoader.LoadCertificate(certificate.GetEncoded());
        }

        private static Org.BouncyCastle.X509.X509Certificate SelfSigned(X509Name name, Org.BouncyCastle.Crypto.AsymmetricCipherKeyPair pair)
        {
            var generator = new Org.BouncyCastle.X509.X509V3CertificateGenerator();
            generator.SetSerialNumber(BigInteger.ValueOf(1));
            generator.SetIssuerDN(name);
            generator.SetSubjectDN(name);
            generator.SetNotBefore(DateTime.UtcNow.AddDays(-2));
            generator.SetNotAfter(DateTime.UtcNow.AddYears(2));
            generator.SetPublicKey(pair.Public);
            generator.AddExtension(X509Extensions.BasicConstraints, true, new BasicConstraints(true));
            return generator.Generate(new Org.BouncyCastle.Crypto.Operators.Asn1SignatureFactory("SHA256withRSA", pair.Private));
        }
    }
}
