using System.Security.Cryptography.X509Certificates;

namespace Alcifra.Keys.Envelopes;

/// <summary>
/// The ONE CMS writer for sealed keys (core ADR 0961's rule): a key is sealed to every one of a recipient set —
/// RSA key transport, elliptic-curve key agreement (RFC 8418 X25519 with the HKDF-SHA256 scheme, or the SHA-256 X9.63
/// KDF), or an RFC 9629 <c>KEMRecipientInfo</c> for ML-KEM and the composite MLKEM768-X25519 certificate — with
/// AES-256-CBC content and AES-256 key wrap. The shape <see cref="EnvelopeOpener"/> opens.
/// </summary>
/// <remarks>
/// Lifted here from the Messenger client when the Encryption Service needed to SEAL as well as open (AlcifraPrivate
/// #2710): the service wraps its generation's composite key material with it, so the writer and the opener now live
/// together and no second writer can drift.
/// </remarks>
public static class EnvelopeSealer
{
    /// <summary>Seals <paramref name="key"/> to every one of <paramref name="certificates"/>.</summary>
    public static byte[] SealTo(byte[] key, IReadOnlyList<X509Certificate2> certificates)
    {
        if (certificates.Count == 0)
        {
            throw new ArgumentException("A key is sealed to at least one certificate.", nameof(certificates));
        }

        var parser = new Org.BouncyCastle.X509.X509CertificateParser();
        var generator = new Org.BouncyCastle.Cms.CmsEnvelopedDataGenerator();
        var random = new Org.BouncyCastle.Security.SecureRandom();
        foreach (var certificate in certificates)
        {
            var recipient = parser.ReadCertificate(certificate.RawData);
            if (X25519Recipients.IsX25519(certificate))
            {
                // RFC 8418 (core #1905): the platform's CMS has no X25519 recipient, so one is built here — an
                // X25519-only reader receives nothing otherwise.
                generator.AddRecipientInfoGenerator(new X25519RecipientInfoGenerator(recipient));
            }
            else if (MlKemRecipients.IsMlKem(certificate) || MlKemRecipients.IsMlKemHybrid(certificate) || MlKemRecipients.IsMlKemP256(certificate))
            {
                // RFC 9629 (core #2623, ADR 1139): a KEM recipient, as OtherRecipientInfo — no CMS library generator
                // has one; pure ML-KEM-768 and both composites (MLKEM768-X25519, MLKEM768-ECDH-P256) take this arm.
                generator.AddRecipientInfoGenerator(new MlKemRecipientInfoGenerator(recipient));
            }
            else if (recipient.GetPublicKey() is Org.BouncyCastle.Crypto.Parameters.ECPublicKeyParameters ec)
            {
                var originator = new Org.BouncyCastle.Crypto.Generators.ECKeyPairGenerator();
                originator.Init(new Org.BouncyCastle.Crypto.Parameters.ECKeyGenerationParameters(ec.Parameters, random));
                var pair = originator.GenerateKeyPair();
                generator.AddKeyAgreementRecipient(
                    Org.BouncyCastle.Cms.CmsEnvelopedGenerator.ECDHSha256Kdf, pair.Private, pair.Public, recipient,
                    Org.BouncyCastle.Cms.CmsEnvelopedGenerator.Aes256Wrap);
            }
            else
            {
                generator.AddKeyTransRecipient(recipient);
            }
        }

        return generator.Generate(
            new Org.BouncyCastle.Cms.CmsProcessableByteArray(key),
            new Org.BouncyCastle.Asn1.DerObjectIdentifier(Org.BouncyCastle.Cms.CmsEnvelopedGenerator.Aes256Cbc)).GetEncoded();
    }
}
