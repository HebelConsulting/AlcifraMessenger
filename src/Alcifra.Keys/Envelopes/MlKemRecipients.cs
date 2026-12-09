using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Cms;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Cms;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Asn1.Sec;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace Alcifra.Keys.Envelopes;

/// <summary>
/// ML-KEM recipients for CMS envelopes (core #2623, ADR 1139): a reader whose certificate carries a post-quantum KEM
/// key receives the conversation key as an RFC 9629 <c>KEMRecipientInfo</c>, in the <c>OtherRecipientInfo</c> arm
/// (<c>id-ori-kem</c>) — the platform's CMS has no such recipient, and neither does Bouncy Castle's generator helper,
/// so the recipient is built here the way the X25519 one is (core #1905).
/// </summary>
/// <remarks>
/// <para>
/// <b>Pure ML-KEM-768</b> (RFC 9935): the certificate's subject public key is the 1184-octet encapsulation key, raw in
/// the BIT STRING, parameters absent; the <c>kem</c> algorithm is <c>id-alg-ml-kem-768</c>.
/// </para>
/// <para>
/// <b>Composite MLKEM768-X25519-SHA3-256</b> (draft-ietf-lamps-pq-composite-kem-24): the subject public key is the ML-KEM
/// key followed by the 32-octet X25519 key (1216 raw octets); the ciphertext is the ML-KEM ciphertext followed by the
/// sender's ephemeral X25519 public key (1120); the shared secret is
/// <c>SHA3-256(mlkemSS || x25519SS || ephemeralPK || recipientPK || 5c2e2f2f5e5c)</c> — the draft's combiner and label,
/// no length prefixes.
/// </para>
/// <para>
/// The content key is wrapped as RFC 9629 requires: HKDF-SHA256 over the KEM secret, with the DER of
/// <c>CMSORIforKEMOtherInfo</c> (the wrap algorithm and the KEK length) as the info, then RFC 3394 AES-256 key wrap.
/// </para>
/// </remarks>
public static class MlKemRecipients
{
    /// <summary>id-alg-ml-kem-768 (RFC 9935 / NIST OID).</summary>
    public const string PureAlgorithmOid = "2.16.840.1.101.3.4.4.2";

    /// <summary>id-MLKEM768-X25519-SHA3-256 (draft-ietf-lamps-pq-composite-kem-24).</summary>
    public const string HybridAlgorithmOid = "1.3.6.1.5.5.7.6.58";

    /// <summary>id-MLKEM768-ECDH-P256-SHA3-256 (draft-ietf-lamps-pq-composite-kem-24, core #2710).</summary>
    public const string P256AlgorithmOid = "1.3.6.1.5.5.7.6.59";

    /// <summary>The raw encapsulation-key length of ML-KEM-768, and of the composite's added X25519 half.</summary>
    internal const int MlKem768PublicKeyLength = 1184;
    private const int X25519PublicKeyLength = 32;

    /// <summary>The P-256 half's public key: the X9.62 UNCOMPRESSED point (0x04 || X || Y), 65 raw octets.</summary>
    internal const int P256PublicKeyLength = 65;

    /// <summary>The composite draft's X25519 combiner label: six raw bytes, not ASCII.</summary>
    internal static readonly byte[] HybridLabel = [0x5c, 0x2e, 0x2f, 0x2f, 0x5e, 0x5c];

    /// <summary>The composite draft's P-256 combiner label: the ASCII name, fourteen bytes (its table's spelling).</summary>
    internal static readonly byte[] P256Label = "MLKEM768-P256"u8.ToArray();

    internal static readonly DerObjectIdentifier IdOriKem = new("1.2.840.113549.1.9.16.13.3");
    internal static readonly DerObjectIdentifier IdHkdfSha256 = new("1.2.840.113549.1.9.16.3.28");
    internal static readonly DerObjectIdentifier Aes256Wrap = new("2.16.840.1.101.3.4.1.45");

    /// <summary>Whether this certificate's key is a pure ML-KEM key.</summary>
    public static bool IsMlKem(X509Certificate2 certificate) =>
        string.Equals(certificate.PublicKey.Oid.Value, PureAlgorithmOid, StringComparison.Ordinal);

    /// <summary>Whether this certificate's key is the composite ML-KEM + X25519 key.</summary>
    public static bool IsMlKemHybrid(X509Certificate2 certificate) =>
        string.Equals(certificate.PublicKey.Oid.Value, HybridAlgorithmOid, StringComparison.Ordinal);

    /// <summary>Whether this certificate's key is the composite ML-KEM + P-256 key (core #2710).</summary>
    public static bool IsMlKemP256(X509Certificate2 certificate) =>
        string.Equals(certificate.PublicKey.Oid.Value, P256AlgorithmOid, StringComparison.Ordinal);
}

/// <summary>
/// One RFC 9629 recipient for <c>CmsEnvelopedDataGenerator.AddRecipientInfoGenerator</c>: the content key is wrapped,
/// and the recipient travels as <c>OtherRecipientInfo(id-ori-kem, KEMRecipientInfo)</c>.
/// </summary>
internal sealed class MlKemRecipientInfoGenerator : RecipientInfoGenerator
{
    private readonly Org.BouncyCastle.X509.X509Certificate _recipient;
    private readonly bool _hybrid;
    private readonly bool _p256;
    private readonly byte[] _mlKemKey;
    private readonly X25519PublicKeyParameters? _x25519Key;
    private readonly ECPublicKeyParameters? _p256Key;

    public MlKemRecipientInfoGenerator(Org.BouncyCastle.X509.X509Certificate recipient)
    {
        _recipient = recipient;

        // The subject public key RAW, as RFC 9935 and the composite draft define it: BC's key factory expects only
        // the bare key bytes, and a real reader's certificate must not be the spelling that throws.
        var root = Asn1Sequence.GetInstance(Asn1Object.FromByteArray(recipient.GetEncoded()));
        var tbs = TbsCertificateStructure.GetInstance(root[0]);
        var raw = tbs.SubjectPublicKeyInfo.PublicKey.GetBytes();
        var algorithm = tbs.SubjectPublicKeyInfo.Algorithm.Algorithm.Id;
        _hybrid = string.Equals(algorithm, MlKemRecipients.HybridAlgorithmOid, StringComparison.Ordinal);
        _p256 = string.Equals(algorithm, MlKemRecipients.P256AlgorithmOid, StringComparison.Ordinal);
        if (_hybrid)
        {
            if (raw.Length < MlKemRecipients.MlKem768PublicKeyLength + 32)
            {
                throw new InvalidOperationException("the composite key is shorter than an ML-KEM-768 key and an X25519 key.");
            }

            _mlKemKey = raw[..1184];
            _x25519Key = new X25519PublicKeyParameters(raw, 1184);
        }
        else if (_p256)
        {
            if (raw.Length != MlKemRecipients.MlKem768PublicKeyLength + MlKemRecipients.P256PublicKeyLength)
            {
                throw new InvalidOperationException("the P-256 composite key is not an ML-KEM-768 key and an uncompressed P-256 point.");
            }

            _mlKemKey = raw[..MlKemRecipients.MlKem768PublicKeyLength];
            var curve = SecNamedCurves.GetByName("secp256r1");
            _p256Key = new ECPublicKeyParameters(
                curve.Curve.DecodePoint(raw[MlKemRecipients.MlKem768PublicKeyLength..]),
                new ECDomainParameters(curve.Curve, curve.G, curve.N, curve.H));
        }
        else if (string.Equals(algorithm, MlKemRecipients.PureAlgorithmOid, StringComparison.Ordinal))
        {
            _mlKemKey = raw;
        }
        else
        {
            throw new InvalidOperationException("the recipient's certificate does not carry an ML-KEM key.");
        }
    }

    public RecipientInfo Generate(KeyParameter contentKey, SecureRandom random)
    {
        var (kemCiphertext, secret) = _hybrid ? EncapsulateHybrid(random) : _p256 ? EncapsulateP256(random) : EncapsulatePure();
        var wrapAlg = new AlgorithmIdentifier(MlKemRecipients.Aes256Wrap);
        var kek = DeriveKey(secret, wrapAlg, contentKey.GetKey().Length);
        var wrap = new AesWrapEngine();
        wrap.Init(true, new KeyParameter(kek));
        var wrapped = wrap.Wrap(contentKey.GetKey(), 0, contentKey.GetKey().Length);

        var kem = new KemRecipientInfo(
            new RecipientIdentifier(new IssuerAndSerialNumber(_recipient.IssuerDN, _recipient.SerialNumber)),
            new AlgorithmIdentifier(new DerObjectIdentifier(
                _hybrid ? MlKemRecipients.HybridAlgorithmOid
                : _p256 ? MlKemRecipients.P256AlgorithmOid
                : MlKemRecipients.PureAlgorithmOid)),
            new DerOctetString(kemCiphertext),
            new AlgorithmIdentifier(MlKemRecipients.IdHkdfSha256),
            DerInteger.ValueOf(contentKey.GetKey().Length),   // the KEK length in octets (RFC 9629)
            ukm: null,
            wrapAlg,
            new DerOctetString(wrapped));
        return new RecipientInfo(new OtherRecipientInfo(MlKemRecipients.IdOriKem, kem));
    }

    private (byte[] Ciphertext, byte[] Secret) EncapsulatePure()
    {
        var kem = new MLKemEncapsulator(MLKemParameters.ml_kem_768);
        kem.Init(MLKemPublicKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, _mlKemKey));
        var ciphertext = new byte[kem.EncapsulationLength];
        var secret = new byte[kem.SecretLength];
        kem.Encapsulate(ciphertext, 0, ciphertext.Length, secret, 0, secret.Length);
        return (ciphertext, secret);
    }

    private (byte[] Ciphertext, byte[] Secret) EncapsulateHybrid(SecureRandom random)
    {
        var (mlKemCiphertext, mlKemSecret) = EncapsulatePure();

        var ephemeral = new X25519KeyPairGenerator();
        ephemeral.Init(new Org.BouncyCastle.Crypto.KeyGenerationParameters(random, 255));
        var pair = ephemeral.GenerateKeyPair();
        var agreement = new X25519Agreement();
        agreement.Init(pair.Private);
        var x25519Secret = new byte[agreement.AgreementSize];
        agreement.CalculateAgreement(_x25519Key!, x25519Secret, 0);

        // The draft's combiner: SHA3-256(mlkemSS || x25519SS || ephemeralPK || recipientPK || label), no separators.
        var ephemeralKey = ((X25519PublicKeyParameters)pair.Public).GetEncoded();
        var combiner = new Sha3Digest(256);
        combiner.BlockUpdate(mlKemSecret, 0, mlKemSecret.Length);
        combiner.BlockUpdate(x25519Secret, 0, x25519Secret.Length);
        combiner.BlockUpdate(ephemeralKey, 0, ephemeralKey.Length);
        combiner.BlockUpdate(_x25519Key!.GetEncoded(), 0, 32);
        combiner.BlockUpdate(MlKemRecipients.HybridLabel, 0, MlKemRecipients.HybridLabel.Length);
        var secret = new byte[32];
        combiner.DoFinal(secret, 0);

        var ciphertext = new byte[mlKemCiphertext.Length + ephemeralKey.Length];
        mlKemCiphertext.CopyTo(ciphertext, 0);
        ephemeralKey.CopyTo(ciphertext, mlKemCiphertext.Length);
        return (ciphertext, secret);
    }

    private (byte[] Ciphertext, byte[] Secret) EncapsulateP256(SecureRandom random)
    {
        var (mlKemCiphertext, mlKemSecret) = EncapsulatePure();

        var generator = new ECKeyPairGenerator();
        generator.Init(new ECKeyGenerationParameters(_p256Key!.Parameters, random));
        var pair = generator.GenerateKeyPair();
        var agreement = new ECDHBasicAgreement();
        agreement.Init(pair.Private);
        var ecdhSecret = Pad32(agreement.CalculateAgreement(_p256Key).ToByteArrayUnsigned());

        // The draft's combiner: SHA3-256(mlkemSS || ecdhSS || ephemeralPK || recipientPK || label) — the P-256 halves
        // are the UNCOMPRESSED points (65 octets each), and the label is the table's ASCII name.
        var ephemeralKey = ((ECPublicKeyParameters)pair.Public).Q.GetEncoded(false);
        var recipientKey = _p256Key.Q.GetEncoded(false);
        var combiner = new Sha3Digest(256);
        combiner.BlockUpdate(mlKemSecret, 0, mlKemSecret.Length);
        combiner.BlockUpdate(ecdhSecret, 0, ecdhSecret.Length);
        combiner.BlockUpdate(ephemeralKey, 0, ephemeralKey.Length);
        combiner.BlockUpdate(recipientKey, 0, recipientKey.Length);
        combiner.BlockUpdate(MlKemRecipients.P256Label, 0, MlKemRecipients.P256Label.Length);
        var secret = new byte[32];
        combiner.DoFinal(secret, 0);

        var ciphertext = new byte[mlKemCiphertext.Length + ephemeralKey.Length];
        mlKemCiphertext.CopyTo(ciphertext, 0);
        ephemeralKey.CopyTo(ciphertext, mlKemCiphertext.Length);
        return (ciphertext, secret);
    }

    private static byte[] Pad32(byte[] value)
    {
        if (value.Length >= 32)
        {
            return value;
        }

        var padded = new byte[32];
        value.CopyTo(padded, 32 - value.Length);
        return padded;
    }

    // RFC 9629 §5: IKM is the KEM secret, info is the DER of CMSORIforKEMOtherInfo (the wrap algorithm and the KEK
    // length; no ukm), and the OKM is exactly the wrap key.
    private static byte[] DeriveKey(byte[] secret, AlgorithmIdentifier wrap, int kekLength)
    {
        var otherInfo = new DerSequence(wrap, DerInteger.ValueOf(kekLength));
        var hkdf = new HkdfBytesGenerator(new Sha256Digest());
        hkdf.Init(new HkdfParameters(secret, salt: null, otherInfo.GetEncoded(Asn1Encodable.Der)));
        var kek = new byte[kekLength];
        hkdf.GenerateBytes(kek, 0, kek.Length);
        return kek;
    }
}
