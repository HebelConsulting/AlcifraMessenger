using Alcifra.Messenger.Client.Api;

namespace Alcifra.Messenger.Client.Display;

/// <summary>
/// A refusal or failure in words a person can act on, shared by the phone screens and the desktop Messages tab
/// (AlcifraMessenger #62, ADR 0967): a stale edit and the last administrator say so plainly. Hosts with a localized
/// sealed-refusal outcome (<c>ISealedRefusal</c>) word that first and delegate the rest here.
/// </summary>
public static class RefusalWording
{
    /// <summary>The sentence shown for <paramref name="exception"/>.</summary>
    public static string Wording(Exception exception) => exception switch
    {
        MessengerApiException { Code: "ETAG_MISMATCH" } => ViewText.Get("ChangedElsewhere"),
        MessengerApiException { Code: "MESSENGER_LAST_ADMIN" } => ViewText.Get("LastAdmin"),
        _ => exception.Message,
    };

    /// <summary>The failures an act in a Messages surface reports rather than throws.</summary>
    public static bool IsReported(Exception e) => e is HttpRequestException or MessengerApiException
        or IOException or UnauthorizedAccessException or TaskCanceledException or ContinuationBlockedException
        or System.Security.Cryptography.CryptographicException;
}
