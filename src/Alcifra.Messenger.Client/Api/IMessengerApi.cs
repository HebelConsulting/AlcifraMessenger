using Alcifra.Keys.Envelopes;
using Alcifra.Messenger.Client.Display;

namespace Alcifra.Messenger.Client.Api;

/// <summary>
/// The Messenger operations a session and its screens depend on (#2646 slice 3): reads and actions alike. The HTTP
/// <see cref="MessengerApi"/> implements it against a live installation; the archive-backed <c>MessengerArchive</c>
/// implements it over an offline copy's <c>messages/…</c> section. Everything a read-only copy cannot do is refused by
/// default (<see cref="MessengerApiException"/> with <c>MESSENGER_NOT_OFFERED</c>); the two no-ops — a read receipt and
/// typing — succeed silently, because an offline surface must not report a failure for them.
/// </summary>
public interface IMessengerApi
{
    /// <summary>Whether this source offers the Messenger at all.</summary>
    Task<bool> DiscoverAsync(CancellationToken cancellationToken = default);

    /// <summary>The caller's conversations.</summary>
    Task<ConversationList> ConversationsAsync(CancellationToken cancellationToken = default);

    /// <summary>People with an enrolled key whose name or e-mail contains the term.</summary>
    Task<PeopleList> PeopleAsync(string term, CancellationToken cancellationToken = default) =>
        throw NotOffered();

    /// <summary>The certificates a person's — or a member's — conversation keys are sealed to.</summary>
    Task<Certificates> CertificatesAsync(Resource personOrMember, CancellationToken cancellationToken = default) =>
        throw NotOffered();

    /// <summary>The one conversation with a person, created on first use.</summary>
    Task<Conversation> OpenDirectAsync(ConversationList list, Person person, IReadOnlyList<WrappedKey> keys, CancellationToken cancellationToken = default) =>
        throw NotOffered();

    /// <summary>A named group.</summary>
    Task<Conversation> CreateGroupAsync(ConversationList list, string name, IReadOnlyList<WrappedKey> keys, CancellationToken cancellationToken = default) =>
        throw NotOffered();

    /// <summary>The conversation as it is now.</summary>
    Task<Conversation> RefreshAsync(Conversation conversation, CancellationToken cancellationToken = default);

    /// <summary>An administrator adds someone.</summary>
    Task AddMemberAsync(Conversation conversation, Guid userId, IReadOnlyList<WrappedKey> keys, CancellationToken cancellationToken = default) =>
        throw NotOffered();

    /// <summary>An administrator removes a member, or the caller leaves with no keys.</summary>
    Task RemoveMemberAsync(Member member, IReadOnlyList<WrappedKey> nextKeys, CancellationToken cancellationToken = default) =>
        throw NotOffered();

    /// <summary>The caller leaves.</summary>
    Task LeaveAsync(Member myself, CancellationToken cancellationToken = default) => throw NotOffered();

    /// <summary>After somebody left: a new key for every member.</summary>
    Task PublishEpochAsync(Conversation conversation, IReadOnlyList<WrappedKey> keys, CancellationToken cancellationToken = default) =>
        throw NotOffered();

    /// <summary>Replaces the caller's own wrapped copies of epoch keys (a new certificate re-wraps them).</summary>
    Task ReplaceOwnKeysAsync(Conversation conversation, IReadOnlyList<EpochKey> keys, CancellationToken cancellationToken = default) =>
        throw NotOffered();

    /// <summary>An administrator makes a member an administrator.</summary>
    Task MakeAdminAsync(Member member, CancellationToken cancellationToken = default) => throw NotOffered();

    /// <summary>An administrator takes that back.</summary>
    Task RevokeAdminAsync(Member member, CancellationToken cancellationToken = default) => throw NotOffered();

    /// <summary>Moves the caller's read marker forward; offline it succeeds without changing anything.</summary>
    Task MarkReadAsync(Conversation conversation, DateTimeOffset readUpTo, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    /// <summary>Tells the others whether the caller is typing; offline it succeeds without sending.</summary>
    Task TypingAsync(Conversation conversation, bool typing, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    /// <summary>The caller's preferences.</summary>
    Task<MessengerPreferences> PreferencesAsync(ConversationList list, CancellationToken cancellationToken = default) =>
        throw NotOffered();

    /// <summary>Replaces the caller's preferences.</summary>
    Task<MessengerPreferences> ReplacePreferencesAsync(MessengerPreferences read, bool typingIndicator, CancellationToken cancellationToken = default) =>
        throw NotOffered();

    /// <summary>The first page of messages, oldest first.</summary>
    Task<MessagePage> MessagesAsync(Conversation conversation, CancellationToken cancellationToken = default);

    /// <summary>The page after the given one, or null when none follows.</summary>
    Task<MessagePage?> NextAsync(MessagePage page, CancellationToken cancellationToken = default);

    /// <summary>Posts a message sealed under the given epoch.</summary>
    Task<Message> SendAsync(
        MessagePage page, Guid messageId, int epoch, byte[] ciphertext, Guid? replyToId = null, Guid? attachmentDocumentId = null,
        CancellationToken cancellationToken = default) => throw NotOffered();

    /// <summary>Posts a message carrying several files.</summary>
    Task<Message> SendAsync(
        MessagePage page, Guid messageId, int epoch, byte[] ciphertext, Guid? replyToId, IReadOnlyList<Guid> attachmentDocumentIds,
        CancellationToken cancellationToken = default) => throw NotOffered();

    /// <summary>Replaces the text of the caller's own message.</summary>
    Task<Message> EditAsync(Message message, int epoch, byte[] ciphertext, CancellationToken cancellationToken = default) =>
        throw NotOffered();

    /// <summary>Deletes the caller's own message for everyone.</summary>
    Task DeleteForEveryoneAsync(Message message, CancellationToken cancellationToken = default) => throw NotOffered();

    /// <summary>Hides a message for the caller only.</summary>
    Task HideForMeAsync(Message message, CancellationToken cancellationToken = default) => throw NotOffered();

    /// <summary>Files a sealed file in the conversation.</summary>
    Task<FiledFile> UploadFileAsync(Conversation conversation, byte[] sealedFile, CancellationToken cancellationToken = default) =>
        throw NotOffered();

    /// <summary>The sealed file a message carries.</summary>
    Task<byte[]> DownloadFileAsync(Message message, CancellationToken cancellationToken = default);

    /// <summary>The message's file at the given index.</summary>
    Task<byte[]> DownloadFileAsync(Message message, int index, CancellationToken cancellationToken = default);

    /// <summary>
    /// The message's file at <paramref name="index"/> as a ranged source when the installation serves it from ranged
    /// storage (an unwrapped presigned object); null when it is served whole (strict, at-rest encrypted, or an offline
    /// archive), in which case the caller downloads it whole as before.
    /// </summary>
    Task<IRandomAccessSource?> OpenFileSourceAsync(Message message, int index, CancellationToken cancellationToken = default) =>
        Task.FromResult<IRandomAccessSource?>(null);

    /// <summary>Restores one conversation of a backup.</summary>
    Task<Conversation> RestoreAsync(
        ConversationList list, Guid originConversationId, string originInstance, string name, IReadOnlyList<BackupMember> members,
        Guid myUserId, IReadOnlyDictionary<int, byte[]> myKeys, CancellationToken cancellationToken = default) => throw NotOffered();

    /// <summary>Restores one conversation of a backup, saying whether it was a one-to-one chat.</summary>
    Task<Conversation> RestoreAsync(
        ConversationList list, Guid originConversationId, string originInstance, string name, bool isDirect, IReadOnlyList<BackupMember> members,
        Guid myUserId, IReadOnlyDictionary<int, byte[]> myKeys, CancellationToken cancellationToken = default) => throw NotOffered();

    /// <summary>Imports a batch of a restored conversation's messages.</summary>
    Task<ImportResult> ImportAsync(Conversation restored, IReadOnlyList<BackupMessage> messages, CancellationToken cancellationToken = default) =>
        throw NotOffered();

    /// <summary>Who a restored conversation's members are here.</summary>
    Task<Continuation> ContinuationAsync(Conversation restored, CancellationToken cancellationToken = default) => throw NotOffered();

    /// <summary>Continues restored history as a live conversation.</summary>
    Task<Conversation> ContinueAsync(Continuation continuation, IReadOnlyList<WrappedKey> keys, CancellationToken cancellationToken = default) =>
        throw NotOffered();

    /// <summary>The restored history shown above a live conversation.</summary>
    Task<ConversationList> EarlierAsync(Conversation live, CancellationToken cancellationToken = default);

    private static MessengerApiException NotOffered() =>
        new("MESSENGER_NOT_OFFERED", 405, ViewText.Get("NotAvailable"));
}
