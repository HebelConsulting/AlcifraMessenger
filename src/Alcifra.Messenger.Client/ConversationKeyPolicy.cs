namespace Alcifra.Messenger.Client;

/// <summary>
/// The host-independent policy for opening a Messenger member's sealed copy of a conversation key or a sent file
/// (AlcifraMessenger #62): which admitted keys may be tried and in what order, and when a key may be asked for its PIN.
/// Hosts supply their key sources — the phone's key, the desktop's certificate store, a card reader behind the key
/// dialog — and delegate the decision here, so the rule lives once.
/// </summary>
public static class ConversationKeyPolicy
{
    /// <summary>
    /// The admitted keys a read may try, in order: the keys the recipient list names first, then — where the list names
    /// none of the admitted keys — the remaining admitted keys anyway. The recipient list is ADVISORY, never the verdict
    /// (Mobile #495 / core #2767, the #461 walk): whether a key OPENS the envelope is what decides, and a key that cannot
    /// changes nothing.
    /// </summary>
    public static IReadOnlyList<TKey> KeysToTry<TKey>(IReadOnlyList<TKey> matched, IReadOnlyList<TKey> admitted) =>
        matched.Count > 0 ? matched : admitted;

    /// <summary>
    /// Whether a key may be asked for its PIN: only when the envelope names it as a recipient and the signed-in user has
    /// it enrolled (owner #1500, core ADR 0969). A prompt whose answer is going to be no is how people learn to click
    /// through prompts.
    /// </summary>
    public static bool MayAskForKey(bool namedByEnvelope, bool admitted) => namedByEnvelope && admitted;
}

/// <summary>
/// The invariant wording of the sealed-key refusals the host openers construct (#62). The text a person reads is the
/// localized <c>SealedOutcome</c> the exception carries; these sentences explain the refusal in logs and tests.
/// </summary>
public static class ConversationKeyWording
{
    /// <summary>The signed-in user's enrolled keys are unknown, so no key is used.</summary>
    public const string EnrolledKeysUnknown = "the keys enrolled for you could not be checked";

    /// <summary>The key at hand is not named by the envelope as a recipient.</summary>
    public static string NotAddressedToCertificate(string subject) =>
        $"it is not addressed to this key's certificate ({subject})";

    /// <summary>The key at hand is named by the envelope, but is not enrolled for the signed-in user.</summary>
    public static string CertificateNotEnrolled(string subject) =>
        $"the key's certificate ({subject}) is not enrolled for you";
}
