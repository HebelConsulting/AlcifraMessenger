using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Alcifra.Keys.Envelopes;

/// <summary>
/// A software certificate with its private key, as an <see cref="IEnvelopeKey"/> for range decryption: RSA key
/// transport and NIST-curve ECDH. A key whose certificate is neither (for example an X25519 or KEM certificate) is not
/// supported here; its range open declines and the caller opens the envelope whole as before.
/// </summary>
public sealed class CertificateEnvelopeKey : IEnvelopeKey, IDisposable
{
    private readonly RSA? _rsa;
    private readonly ECDiffieHellman? _ecdh;

    /// <summary>Wraps <paramref name="certificate"/>'s private key, or throws <see cref="NotSupportedException"/>.</summary>
    public CertificateEnvelopeKey(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        Certificate = certificate;
        _rsa = certificate.GetRSAPrivateKey();
        _ecdh = _rsa is null ? certificate.GetECDiffieHellmanPrivateKey() : null;
        if (_rsa is null && _ecdh is null)
        {
            throw new NotSupportedException("The certificate holds no RSA or NIST-curve ECDH private key.");
        }

        if (_ecdh is not null && _ecdh.KeySize is not (256 or 384 or 521))
        {
            _ecdh.Dispose();
            _ecdh = null;
            throw new NotSupportedException($"An ECDH key of {Certificate.PublicKey.Oid.Value} is not supported for range decryption.");
        }
    }

    /// <inheritdoc />
    public X509Certificate2 Certificate { get; }

    /// <inheritdoc />
    public void Unlock()
    {
        // Software key: no PIN, no hardware.
    }

    /// <inheritdoc />
    public byte[] Decrypt(byte[] encryptedKey, RSAEncryptionPadding padding) =>
        _rsa is not null
            ? _rsa.Decrypt(encryptedKey, padding)
            : throw new EnvelopeException("this key's certificate is not an RSA certificate");

    /// <inheritdoc />
    public byte[] Agree(byte[] originatorPoint)
    {
        if (_ecdh is null)
        {
            throw new EnvelopeException("this key's certificate is not an elliptic-curve certificate");
        }

        var size = (_ecdh.KeySize + 7) / 8;
        if (originatorPoint.Length != 1 + 2 * size || originatorPoint[0] != 0x04)
        {
            throw new EnvelopeException("the originator's public point is not an uncompressed point on this curve");
        }

        var curve = _ecdh.KeySize switch
        {
            256 => ECCurve.NamedCurves.nistP256,
            384 => ECCurve.NamedCurves.nistP384,
            521 => ECCurve.NamedCurves.nistP521,
            _ => throw new EnvelopeException($"a P-{_ecdh.KeySize} key is not supported"),
        };
        var peerParameters = new ECParameters
        {
            Curve = curve,
            Q = new ECPoint
            {
                X = originatorPoint.AsSpan(1, size).ToArray(),
                Y = originatorPoint.AsSpan(1 + size, size).ToArray(),
            },
        };
        using var peer = ECDiffieHellman.Create(peerParameters);
        return _ecdh.DeriveRawSecretAgreement(peer.PublicKey);
    }

    /// <summary>Releases the private key handles (the certificate stays the caller's).</summary>
    public void Dispose()
    {
        _rsa?.Dispose();
        _ecdh?.Dispose();
    }
}
