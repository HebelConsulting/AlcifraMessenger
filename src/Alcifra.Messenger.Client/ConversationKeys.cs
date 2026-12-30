using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.Keys.Envelopes;

namespace Alcifra.Messenger.Client;

/// <summary>
/// Opens a CMS envelope addressed to the member's certificates — a conversation key, or a file sent in a conversation:
/// what the app supplies, with the member's hardware key.
/// </summary>
public interface IConversationKeyOpener
{
    /// <summary>The content of <paramref name="wrappedKey"/>, a CMS envelope addressed to the member's certificates: a
    /// 32-byte conversation key, or a file's bytes.</summary>
    Task<byte[]> OpenAsync(byte[] wrappedKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// The content key of a file envelope opened for range reading, or null when this host cannot range-open it (then
    /// the caller uses <see cref="OpenAsync"/> and opens the file whole, as before).
    /// </summary>
    Task<EnvelopeRangeReader?> OpenRangeAsync(IRandomAccessSource envelope, CancellationToken cancellationToken = default) =>
        Task.FromResult<EnvelopeRangeReader?>(null);
}

/// <summary>
/// Conversation keys: one random 256-bit key per epoch, and for each member a CMS envelope of it addressed to ALL of that
/// member's enrolled certificates, so any of their keys opens it.
/// </summary>
public static class ConversationKeys
{
    /// <summary>A fresh conversation key.</summary>
    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(32);

    /// <summary>
    /// Seals <paramref name="key"/> to every one of <paramref name="certificates"/>: RSA key transport, elliptic-curve
    /// key agreement with the SHA-256 X9.63 KDF and AES-256 key wrap (an originator key per recipient, on its own curve),
    /// or — for an X25519 certificate — an RFC 8418 recipient with the HKDF-SHA256 scheme and AES-256 key wrap (core
    /// #1905); AES-256-CBC content. The shape the key library's <c>EnvelopeOpener</c> opens.
    /// </summary>
    public static byte[] SealTo(byte[] key, IReadOnlyList<X509Certificate2> certificates) =>
        Alcifra.Keys.Envelopes.EnvelopeSealer.SealTo(key, certificates);

    /// <summary>
    /// Whether the wrapped copy names exactly <paramref name="certificates"/> and nobody else (AlcifraMessenger #70):
    /// a member who has since enrolled a new certificate needs the already-opened epoch key re-wrapped to all of them.
    /// </summary>
    public static bool WrapsExactly(byte[] wrappedKey, IReadOnlyList<X509Certificate2> certificates) =>
        KeyEnvelopeRecipients.AddressesExactly(wrappedKey, certificates);
}

/// <summary>
/// The conversation keys a session has opened, in memory only: each is opened once with the hardware key, then reused
/// until <see cref="Clear"/> (the app locks, the key leaves, the app leaves the screen).
/// </summary>
public sealed class KeyRing(IConversationKeyOpener opener)
{
    private readonly Dictionary<(Guid Conversation, int Epoch), byte[]> _keys = [];
    private readonly object _gate = new();

    /// <summary>The key of <paramref name="conversationId"/> at <paramref name="epoch"/>, opened from <paramref name="wrappedKey"/> if not yet held.</summary>
    public async Task<byte[]> KeyAsync(Guid conversationId, int epoch, byte[] wrappedKey, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_keys.TryGetValue((conversationId, epoch), out var held))
            {
                return held;
            }
        }

        var key = await opener.OpenAsync(wrappedKey, cancellationToken);
        if (key.Length != 32)
        {
            throw new CryptographicException("The opened conversation key is not 32 bytes.");
        }

        lock (_gate)
        {
            _keys[(conversationId, epoch)] = key;
        }

        return key;
    }

    /// <summary>Whether the key of <paramref name="conversationId"/> at <paramref name="epoch"/> is held: opening with it asks
    /// for nothing.</summary>
    public bool Holds(Guid conversationId, int epoch)
    {
        lock (_gate)
        {
            return _keys.ContainsKey((conversationId, epoch));
        }
    }

    /// <summary>Forgets every key, overwriting it first.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            foreach (var key in _keys.Values)
            {
                CryptographicOperations.ZeroMemory(key);
            }

            _keys.Clear();
        }
    }
}
