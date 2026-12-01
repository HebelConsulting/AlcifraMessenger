using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.Keys.Envelopes;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;
using Alcifra.Keys.Tests;

namespace Alcifra.Messenger.Client.Tests;

// RFC 8418 (core #1905, slice 1): an X25519-only reader receives the conversation key, sealed by the SAME writer as
// every other reader type, and opens it through the SAME opener — the derivation, the unwrap and the content decode
// are the key library's one implementation; only the X25519 agreement is the key's own operation.
//
// No platform X25519 exists in .NET, so the test's "card" is a software IEnvelopeKey over Bouncy Castle's X25519, and
// its certificate is issued by a Bouncy Castle CA (a key-agreement key cannot sign its own certificate).
public sealed class X25519RecipientTests
{
    [Fact]
    public void An_X25519_only_reader_opens_the_key_sealed_to_it()
    {
        using var member = X25519Member.Create();
        var key = ConversationKeys.NewKey();

        var wrapped = ConversationKeys.SealTo(key, [member.Certificate]);

        var opened = EnvelopeOpener.Open(wrapped, member.EnvelopeKey);
        Assert.Equal(key, opened.Content);
        Assert.Equal("EC key agreement (X25519)", opened.Scheme);
    }

    [Fact]
    public void A_mixed_envelope_addresses_the_X25519_reader_beside_the_others()
    {
        using var member = X25519Member.Create();
        using var rsa = Rsa();
        using var ec = Ec();
        var key = ConversationKeys.NewKey();

        var wrapped = ConversationKeys.SealTo(key, [rsa.Certificate, ec.Certificate, member.Certificate]);

        // Every reader of the one envelope opens it: the X25519 member through the RFC 8418 recipient, the others
        // exactly as before — adding the new recipient type changed nothing for them.
        Assert.Equal(key, EnvelopeOpener.Open(wrapped, member.EnvelopeKey).Content);
        Assert.Equal(key, EnvelopeOpener.Open(wrapped, rsa.Card(), "123456").Content);
        Assert.Equal(key, EnvelopeOpener.Open(wrapped, ec.Card(), "123456").Content);
    }

    [Fact]
    public void The_recipient_has_the_RFC_8418_shape()
    {
        using var member = X25519Member.Create();
        var wrapped = ConversationKeys.SealTo(ConversationKeys.NewKey(), [member.Certificate]);

        var contentInfo = Org.BouncyCastle.Asn1.Cms.ContentInfo.GetInstance(Asn1Object.FromByteArray(wrapped));
        var enveloped = Org.BouncyCastle.Asn1.Cms.EnvelopedData.GetInstance(contentInfo.Content);
        var recipients = enveloped.RecipientInfos;
        Assert.Single(recipients);

        // The RecipientInfo CHOICE: the kari alternative is [1].
        var kari = Org.BouncyCastle.Asn1.Cms.KeyAgreeRecipientInfo.GetInstance(
            Asn1TaggedObject.GetInstance(recipients[0]).GetBaseObject());
        Assert.Equal(3, kari.Version.IntValueExact);                                    // RFC 8418 §3.2: version 3

        // The originator is the ephemeral key: id-X25519 with parameters ABSENT, the 32-octet key in an OCTET STRING.
        var originatorChoice = Asn1TaggedObject.GetInstance(kari.Originator.ToAsn1Object());
        Assert.Equal(1, originatorChoice.TagNo);   // originatorKey is the [1] alternative (RFC 5652 §6.2.2)
        var originatorKey = Org.BouncyCastle.Asn1.Cms.OriginatorPublicKey.GetInstance(originatorChoice.GetBaseObject());
        Assert.Equal(X25519Recipients.CertificateAlgorithmOid, originatorKey.Algorithm.Algorithm.Id);
        Assert.Null(originatorKey.Algorithm.Parameters);
        var octets = Asn1OctetString.GetInstance(Asn1Object.FromByteArray(originatorKey.PublicKey.GetBytes()));
        Assert.Equal(32, octets.GetOctets().Length);

        // No ukm; the HKDF-SHA256 scheme PARAMETERIZED by the key-wrap algorithm.
        Assert.Null(kari.UserKeyingMaterial);
        Assert.Equal("1.2.840.113549.1.9.16.3.19", kari.KeyEncryptionAlgorithm.Algorithm.Id);
        var wrap = AlgorithmIdentifier.GetInstance(kari.KeyEncryptionAlgorithm.Parameters);
        Assert.Equal("2.16.840.1.101.3.4.1.45", wrap.Algorithm.Id);
        Assert.Null(wrap.Parameters);

        // One recipient-encrypted-key: the 32-byte content key under AES-256 wrap (8 bytes of RFC 3394 overhead).
        var encrypted = Org.BouncyCastle.Asn1.Cms.RecipientEncryptedKey.GetInstance(kari.RecipientEncryptedKeys[0]);
        Assert.Equal(40, encrypted.EncryptedKey.GetOctets().Length);
    }

    [Fact]
    public void Another_X25519_key_does_not_open_it()
    {
        using var member = X25519Member.Create();
        using var stranger = X25519Member.Create();
        var wrapped = ConversationKeys.SealTo(ConversationKeys.NewKey(), [member.Certificate]);

        Assert.Throws<EnvelopeException>(() => EnvelopeOpener.Open(wrapped, stranger.EnvelopeKey));
    }

    [Fact]
    public void The_card_opens_it_through_its_own_X25519_agreement()
    {
        using var member = X25519Member.Create();
        var key = ConversationKeys.NewKey();
        var wrapped = ConversationKeys.SealTo(key, [member.Certificate]);

        // The same envelope down the phone's path: SELECT, VERIFY, then GENERAL AUTHENTICATE with algorithm 0xE1 over
        // the originator's raw 32 octets. The card performs the one private operation; the recipient lookup, the HKDF
        // derivation, the unwrap and the content decode are the shared opener's, exactly as for every other key.
        var opened = EnvelopeOpener.Open(wrapped, member.Card(), "123456");

        Assert.Equal(key, opened.Content);
        Assert.Equal("EC key agreement (X25519)", opened.Scheme);
    }

    /// <summary>An X25519 "card": the certificate, and the one private operation its recipient needs, in software.</summary>
    private sealed class X25519Member : IDisposable
    {
        private readonly X25519PrivateKeyParameters _privateKey;

        private X25519Member(X509Certificate2 certificate, X25519PrivateKeyParameters privateKey)
        {
            Certificate = certificate;
            _privateKey = privateKey;
            EnvelopeKey = new SoftwareX25519Key(this, privateKey);
        }

        public X509Certificate2 Certificate { get; }

        public IEnvelopeKey EnvelopeKey { get; }

        /// <summary>The same key reached as a PIV card, the agreement arriving as an APDU (firmware 5.7's algorithm 0xE1).</summary>
        public FakePivCard Card() => new(Certificate, x25519Agree: point =>
        {
            var agreement = new X25519Agreement();
            agreement.Init(_privateKey);
            var shared = new byte[agreement.AgreementSize];
            agreement.CalculateAgreement(new X25519PublicKeyParameters(point), shared, 0);
            return shared;
        });

        public static X25519Member Create()
        {
            var random = new SecureRandom();

            // A CA, because a key-agreement-only key cannot sign its own certificate — the Ec() helper's reason.
            var caKey = new RsaKeyPairGenerator();
            caKey.Init(new RsaKeyGenerationParameters(BigInteger.ValueOf(0x10001), random, 2048, 25));
            var caPair = caKey.GenerateKeyPair();
            var caName = new X509Name("CN=Test X25519 CA");
            var ca = new X509V3CertificateGenerator();
            ca.SetSerialNumber(BigInteger.ValueOf(1));
            ca.SetIssuerDN(caName);
            ca.SetSubjectDN(caName);
            ca.SetNotBefore(DateTime.UtcNow.AddDays(-2));
            ca.SetNotAfter(DateTime.UtcNow.AddYears(2));
            ca.SetPublicKey(caPair.Public);
            ca.AddExtension(X509Extensions.BasicConstraints, true, new BasicConstraints(true));
            var caCertificate = ca.Generate(new Org.BouncyCastle.Crypto.Operators.Asn1SignatureFactory("SHA256withRSA", caPair.Private));

            var pair = new X25519KeyPairGenerator();
            pair.Init(new X25519KeyGenerationParameters(random));
            var keyPair = pair.GenerateKeyPair();
            var publicKey = (X25519PublicKeyParameters)keyPair.Public;
            var privateKey = (X25519PrivateKeyParameters)keyPair.Private;

            var leaf = new X509V3CertificateGenerator();
            leaf.SetSerialNumber(BigInteger.ValueOf(2));
            leaf.SetIssuerDN(caCertificate.SubjectDN);
            leaf.SetSubjectDN(new X509Name("CN=Test X25519 member"));
            leaf.SetNotBefore(DateTime.UtcNow.AddDays(-1));
            leaf.SetNotAfter(DateTime.UtcNow.AddYears(1));
            // RFC 8410: the raw 32-octet key in an OCTET STRING inside the SubjectPublicKeyInfo's BIT STRING.
            leaf.SetSubjectPublicKeyInfo(new SubjectPublicKeyInfo(
                new AlgorithmIdentifier(new DerObjectIdentifier(X25519Recipients.CertificateAlgorithmOid)),
                new DerBitString(new DerOctetString(publicKey.GetEncoded()))));
            leaf.AddExtension(X509Extensions.KeyUsage, true, new KeyUsage(KeyUsage.KeyAgreement));
            var certificate = leaf.Generate(new Org.BouncyCastle.Crypto.Operators.Asn1SignatureFactory("SHA256withRSA", caPair.Private));

            return new X25519Member(X509CertificateLoader.LoadCertificate(certificate.GetEncoded()), privateKey);
        }

        public void Dispose() => Certificate.Dispose();

        private sealed class SoftwareX25519Key(X25519Member member, X25519PrivateKeyParameters privateKey) : IEnvelopeKey
        {
            public X509Certificate2 Certificate => member.Certificate;

            public void Unlock()
            {
                // No PIN in software.
            }

            public byte[] Agree(byte[] originatorPoint)
            {
                var agreement = new X25519Agreement();
                agreement.Init(privateKey);
                var shared = new byte[agreement.AgreementSize];
                agreement.CalculateAgreement(new X25519PublicKeyParameters(originatorPoint), shared, 0);
                return shared;
            }

            public byte[] Decrypt(byte[] encryptedKey, RSAEncryptionPadding padding) =>
                throw new NotSupportedException("an X25519 key does no key transport.");
        }
    }

    /// <summary>RSA/EC members as FormatTests builds them: the fake PIV card opens their recipients.</summary>
    private sealed class Member(X509Certificate2 certificate, AsymmetricAlgorithm privateKey) : IDisposable
    {
        public X509Certificate2 Certificate { get; } = certificate;

        public FakePivCard Card() => new(Certificate, privateKey);

        public void Dispose()
        {
            Certificate.Dispose();
            privateKey.Dispose();
        }
    }

    private static Member Rsa()
    {
        var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Test RSA member", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyEncipherment, critical: false));
        using var withKey = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return new Member(X509CertificateLoader.LoadCertificate(withKey.RawData), key);
    }

    private static Member Ec()
    {
        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest("CN=Test EC CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var ca = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(2));

        var agreement = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(new X500DistinguishedName("CN=Test EC member"), new PublicKey(agreement), HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyAgreement, critical: false));
        var issued = request.Create(ca.SubjectName, X509SignatureGenerator.CreateForRSA(caKey, RSASignaturePadding.Pkcs1),
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1), [5, 6, 7, 8]);
        return new Member(issued, agreement);
    }
}
