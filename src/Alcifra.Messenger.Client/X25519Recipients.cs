using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Cms;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Cms;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace Alcifra.Messenger.Client;

/// <summary>
/// X25519 recipients for CMS envelopes (core #1905, RFC 8418): a reader whose only key is an X25519 key in a PIV key's
/// slot 9D receives the conversation key like any other reader — the CMS writers could not address it before, because
/// the platform's CMS (and Bouncy Castle's key-agreement helper) knows only the NIST curves.
/// </summary>
/// <remarks>
/// <para>
/// RFC 8418's shape, and the one this emits: a <c>KeyAgreeRecipientInfo</c> with version 3; the originator an
/// <c>originatorKey</c> whose algorithm is <c>id-X25519</c> (1.3.101.110, parameters absent) and whose public key is the
/// 32-octet ephemeral key in an OCTET STRING; no ukm; the <c>keyEncryptionAlgorithm</c> the HKDF scheme
/// <c>dhSinglePass-stdDH-hkdf-sha256-scheme</c> (1.2.840.113549.1.9.16.3.19) PARAMETERIZED by the key-wrap algorithm
/// (AES-256 wrap); and the content key wrapped with the derived key-encryption key per RFC 3394.
/// </para>
/// <para>
/// The key-encryption key: K = X25519(ephemeral private, recipient public), rejected if all-zero; PRK =
/// HKDF-Extract(salt = the ukm when present, else none, K); KEK = HKDF-Expand-SHA256(PRK, DER(ECC-CMS-SharedInfo),
/// 32) — the shared info naming the wrap algorithm and the KEK length in bits (256, a 32-bit number in network byte
/// order), both exactly as the opener's <c>KeyAgreement</c> rebuilds them.
/// </para>
/// </remarks>
public static class X25519Recipients
{
    /// <summary>The X25519 subject-public-key algorithm identifier (RFC 8410).</summary>
    public const string CertificateAlgorithmOid = "1.3.101.110";

    internal static readonly DerObjectIdentifier IdX25519 = new(CertificateAlgorithmOid);

    /// <summary><c>dhSinglePass-stdDH-hkdf-sha256-scheme</c> (RFC 8418 §7).</summary>
    internal static readonly DerObjectIdentifier HkdfSha256Scheme = new("1.2.840.113549.1.9.16.3.19");

    /// <summary>AES-256 key wrap (RFC 3565), the wrap the AES-256-CBC content cipher's 32-byte key needs.</summary>
    internal static readonly DerObjectIdentifier Aes256Wrap = new("2.16.840.1.101.3.4.1.45");

    /// <summary>Whether this certificate's key is an X25519 key — the reader a shipped CMS library cannot address.</summary>
    public static bool IsX25519(X509Certificate2 certificate) =>
        string.Equals(certificate.PublicKey.Oid.Value, CertificateAlgorithmOid, StringComparison.Ordinal);
}

/// <summary>
/// One RFC 8418 recipient for <c>CmsEnvelopedDataGenerator.AddRecipientInfoGenerator</c>: an ephemeral X25519 pair per
/// envelope (fresh per recipient, discarded after), the content key wrapped to it (RFC 8418 §3).
/// </summary>
internal sealed class X25519RecipientInfoGenerator : RecipientInfoGenerator
{
    private readonly Org.BouncyCastle.X509.X509Certificate _recipient;
    private readonly X25519PublicKeyParameters _recipientKey;

    public X25519RecipientInfoGenerator(Org.BouncyCastle.X509.X509Certificate recipient)
    {
        _recipient = recipient;

        // The recipient's raw X25519 key, read from the SPKI here rather than through GetPublicKey(): an RFC 8410
        // certificate carries the key in an OCTET STRING inside the BIT STRING, and Bouncy Castle's key factory
        // accepts only the bare 32 bytes — a real reader's certificate (a PIV key's, from the vendor) must not be
        // the one spelling that throws.
        var root = Asn1Sequence.GetInstance(Org.BouncyCastle.Asn1.Asn1Object.FromByteArray(recipient.GetEncoded()));
        var tbs = Org.BouncyCastle.Asn1.X509.TbsCertificateStructure.GetInstance(root[0]);
        var bits = tbs.SubjectPublicKeyInfo.PublicKey.GetBytes();
        var raw = bits.Length == 32
            ? bits
            : Asn1OctetString.GetInstance(Org.BouncyCastle.Asn1.Asn1Object.FromByteArray(bits)).GetOctets();
        _recipientKey = new X25519PublicKeyParameters(raw);
    }

    public RecipientInfo Generate(KeyParameter contentKey, SecureRandom random)
    {
        // The ephemeral pair is per recipient and per envelope (RFC 8418 §2): never reused.
        var generator = new X25519KeyPairGenerator();
        generator.Init(new X25519KeyGenerationParameters(random));
        var ephemeral = generator.GenerateKeyPair();
        var ephemeralPrivate = (X25519PrivateKeyParameters)ephemeral.Private;
        var ephemeralPublic = (X25519PublicKeyParameters)ephemeral.Public;

        var agreement = new X25519Agreement();
        agreement.Init(ephemeralPrivate);
        var shared = new byte[agreement.AgreementSize];
        try
        {
            agreement.CalculateAgreement(_recipientKey, shared, 0);
        }
        catch (InvalidOperationException e)
        {
            // RFC 7748 §6: the all-zero shared secret MUST be rejected (a low-order recipient key).
            throw new InvalidOperationException("the X25519 agreement produced the all-zero shared secret; the recipient key is not usable.", e);
        }

        if (shared.All(static b => b == 0))
        {
            throw new InvalidOperationException("the X25519 agreement produced the all-zero shared secret; the recipient key is not usable.");
        }

        var keyWrap = new AlgorithmIdentifier(X25519Recipients.Aes256Wrap);
        var kekLength = contentKey.GetKey().Length;   // AES-256 wrap: the KEK is the CEK's size; 32 with AES-256-CBC
        var kek = DeriveKey(shared, ukm: null, keyWrap, kekLength);

        var wrap = new AesWrapEngine();
        wrap.Init(true, new KeyParameter(kek));
        var wrapped = wrap.Wrap(contentKey.GetKey(), 0, contentKey.GetKey().Length);

        var keyAgree = new KeyAgreeRecipientInfo(
            new OriginatorIdentifierOrKey(
                new OriginatorPublicKey(
                    new AlgorithmIdentifier(X25519Recipients.IdX25519),
                    // RFC 8418: the ephemeral public key is "encoded as an OCTET STRING" inside the BIT STRING.
                    new DerBitString(new DerOctetString(ephemeralPublic.GetEncoded())))),
            ukm: null,
            new AlgorithmIdentifier(X25519Recipients.HkdfSha256Scheme, keyWrap),
            new DerSequence(new RecipientEncryptedKey(
                new KeyAgreeRecipientIdentifier(IssuerAndSerialNumber(_recipient)),
                new DerOctetString(wrapped))));
        return RecipientInfo.GetInstance(new DerTaggedObject(false, 1, keyAgree));
    }

    private static IssuerAndSerialNumber IssuerAndSerialNumber(Org.BouncyCastle.X509.X509Certificate certificate) =>
        new(certificate.IssuerDN, certificate.SerialNumber);

    /// <summary>
    /// RFC 8418 §2.2: KEK = HKDF-SHA256(salt = ukm when present else none, IKM = K, info = DER(ECC-CMS-SharedInfo)).
    /// The shared info is the sequence the opener rebuilds: the wrap algorithm (parameters absent), the ukm as [0] when
    /// present, and the KEK length in bits as [2].
    /// </summary>
    private static byte[] DeriveKey(byte[] shared, byte[]? ukm, AlgorithmIdentifier keyWrap, int kekLength)
    {
        var sharedInfo = new DerSequence(
            keyWrap,
            new DerTaggedObject(isExplicit: true, 2, new DerOctetString(
                [(byte)(kekLength * 8 >> 24), (byte)(kekLength * 8 >> 16), (byte)(kekLength * 8 >> 8), (byte)(kekLength * 8)])));

        var hkdf = new HkdfBytesGenerator(new Org.BouncyCastle.Crypto.Digests.Sha256Digest());
        hkdf.Init(new HkdfParameters(shared, ukm, sharedInfo.GetEncoded(Asn1Encodable.Der)));
        var kek = new byte[kekLength];
        hkdf.GenerateBytes(kek, 0, kek.Length);
        return kek;
    }
}
