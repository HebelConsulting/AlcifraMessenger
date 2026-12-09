namespace Alcifra.Keys.Envelopes;

/// <summary>
/// A KEM holder's P-256 half, for the composite MLKEM768-ECDH-P256 recipient (draft-ietf-lamps-pq-composite-kem-24,
/// core #2710): the one extra private operation such a holder provides beside <see cref="IEnvelopeKeyKem"/>'s.
/// </summary>
/// <remarks>
/// <para>
/// A capability of its own rather than a member of <see cref="IEnvelopeKeyKem"/>: a holder whose composite carries
/// X25519 cannot answer for a P-256 half it does not have, and the opener asks for this interface instead of assuming
/// — a key without it refuses the P-256 recipient by name rather than failing at use.
/// </para>
/// <para>
/// <b>The agreement is returned as exactly 32 octets</b> — the x-coordinate of the shared point, left-padded with zero
/// octets where the encoded coordinate is shorter. The composite combiner hashes these bytes, so the padding is part
/// of the contract: both the sealer and every holder pin it here.
/// </para>
/// </remarks>
public interface IEnvelopeKeyP256
{
    /// <summary>
    /// The ECDH agreement with the sender's ephemeral P-256 point (65 raw octets, the uncompressed X9.62 encoding).
    /// Called after <see cref="IEnvelopeKey.Unlock"/>, once per open.
    /// </summary>
    byte[] AgreeP256(byte[] ephemeralPoint);
}
