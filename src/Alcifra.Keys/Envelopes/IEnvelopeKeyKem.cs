namespace Alcifra.Keys.Envelopes;

/// <summary>
/// A key whose certificate carries an ML-KEM (or composite ML-KEM + X25519) public key, for RFC 9629's
/// <c>KEMRecipientInfo</c> recipient (core #2623, ADR 1139): the one private operation a KEM recipient needs, beside the
/// operations every <see cref="IEnvelopeKey"/> already does.
/// </summary>
/// <remarks>
/// The CMS work — finding the recipient, the hybrid combiner, the HKDF derivation, the key unwrap and the content
/// decryption — stays in <see cref="EnvelopeOpener"/>, ONE implementation for every kind of KEM key. A key only does
/// the KEM operation itself, exactly as a PIV key only does the RSA or ECDH one.
/// </remarks>
public interface IEnvelopeKeyKem : IEnvelopeKey
{
    /// <summary>
    /// The ML-KEM shared secret for <paramref name="ciphertext"/> (for the composite key, the ML-KEM half of the
    /// recipient's ciphertext). Called after <see cref="IEnvelopeKey.Unlock"/>, once per open.
    /// </summary>
    byte[] Decapsulate(byte[] ciphertext);

    /// <summary>
    /// The X25519 agreement with the sender's ephemeral key — the composite key's second half. Only asked where the
    /// recipient names the composite algorithm.
    /// </summary>
    byte[] AgreeX25519(byte[] ephemeralPublicKey);
}
