using Alcifra.Messenger.Client.Api;
using Alcifra.Messenger.Client.Display;

namespace Alcifra.Messenger.Client.Tests;

/// <summary>
/// The host-independent opener policy (AlcifraMessenger #62): the phone and the desktop both delegate the candidate
/// order, the advisory recipient list and the shared refusal wording here, so the two hosts cannot drift apart again.
/// </summary>
public sealed class ConversationKeyPolicyTests
{
    // Ported from the mobile ContentTests (#495): the phone's recipient list under-listed an envelope sealed to three
    // keys, so matching alone refused a file that opens. The list is ADVISORY: it decides WHICH admitted key is tried
    // first, never whether admitted keys may be tried at all.
    [Fact]
    public void An_unmatched_recipient_list_still_tries_the_admitted_keys_and_a_match_narrows_to_it()
    {
        IReadOnlyList<string> admitted = ["phone", "card"];
        IReadOnlyList<string> matched = ["card"];

        var noneListed = ConversationKeyPolicy.KeysToTry<string>([], admitted);
        Assert.Equal(2, noneListed.Count);
        Assert.Equal(["phone", "card"], noneListed);

        Assert.Same("card", Assert.Single(ConversationKeyPolicy.KeysToTry(matched, admitted)));
        Assert.Empty(ConversationKeyPolicy.KeysToTry<string>([], []));
    }

    // Owner decision #1500: a PIN is never asked for a key that is not an addressee of the envelope, nor for one the
    // signed-in user does not have enrolled (ADR 0969).
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void A_key_may_be_asked_for_its_PIN_only_when_named_and_enrolled(bool named, bool admitted, bool expected) =>
        Assert.Equal(expected, ConversationKeyPolicy.MayAskForKey(named, admitted));

    [Fact]
    public void The_shared_sealed_refusal_sentences_name_the_certificate_and_the_reason()
    {
        Assert.Equal("the keys enrolled for you could not be checked", ConversationKeyWording.EnrolledKeysUnknown);
        Assert.Equal("it is not addressed to this key's certificate (CN=Reader)",
            ConversationKeyWording.NotAddressedToCertificate("CN=Reader"));
        Assert.Equal("the key's certificate (CN=Reader) is not enrolled for you",
            ConversationKeyWording.CertificateNotEnrolled("CN=Reader"));
    }

    [Fact]
    public void A_stale_edit_and_the_last_admin_say_so_plainly_and_other_errors_keep_their_message()
    {
        Assert.Equal(ViewText.Get("ChangedElsewhere"),
            RefusalWording.Wording(new MessengerApiException("ETAG_MISMATCH", 412, "etag mismatch")));
        Assert.Equal(ViewText.Get("LastAdmin"),
            RefusalWording.Wording(new MessengerApiException("MESSENGER_LAST_ADMIN", 409, "last admin")));
        Assert.Equal("no key here",
            RefusalWording.Wording(new MessengerApiException("MESSENGER_FORBIDDEN", 403, "no key here")));
        Assert.Equal("plain failure", RefusalWording.Wording(new InvalidOperationException("plain failure")));
    }

    [Fact]
    public void The_reported_failures_are_the_ones_the_screens_show()
    {
        Assert.True(RefusalWording.IsReported(new HttpRequestException("offline")));
        Assert.True(RefusalWording.IsReported(new MessengerApiException("MESSENGER_NO_KEY", 409, "no key")));
        Assert.True(RefusalWording.IsReported(new IOException("disk full")));
        Assert.True(RefusalWording.IsReported(new TaskCanceledException("timed out")));
        Assert.False(RefusalWording.IsReported(new OperationCanceledException("the user cancelled")));
        Assert.False(RefusalWording.IsReported(new InvalidOperationException("a bug")));
    }
}
