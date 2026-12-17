using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Alcifra.Messenger.Client.Api;
using Alcifra.Messenger.Client.Display;
using Alcifra.Messenger.Client.Offline;

namespace Alcifra.Messenger.Client.Tests;

// The Messenger's read-only source over an offline archive's messages/ section (#2646 slice 3): the same IMessengerApi
// the screens and ChatSession use online, reading the exported transcripts, keys and message ciphertext.
public sealed class MessengerArchiveTests
{
    private static readonly Guid ConversationId = Guid.NewGuid();
    private static readonly Guid Anna = Guid.NewGuid();
    private static readonly Guid Tom = Guid.NewGuid();
    private static readonly Guid FirstMessage = Guid.NewGuid();
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class Source : IDisposable
    {
        public Dictionary<string, byte[]> Entries { get; } = [];

        public Guid DocumentId { get; } = Guid.NewGuid();

        public byte[]? Document { get; set; }

        public MessengerArchive Archive(string email = "anna@x.io") => new(
            (path, _) => Task.FromResult(Entries.TryGetValue(path.StartsWith(MessengerArchive.Prefix, StringComparison.Ordinal) ? path[MessengerArchive.Prefix.Length..] : path, out var bytes) ? bytes : null),
            (id, _) => Task.FromResult(id == DocumentId ? Document : null),
            email);

        public void Dispose()
        {
        }
    }

    private static Source SealedConversation(bool withFile = false)
    {
        var source = new Source { Document = "attachment bytes"u8.ToArray() };
        source.Entries["index.jsonl"] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            id = ConversationId,
            isDirect = true,
            name = "Direct",
            counterpartUserId = Tom,
            epoch = 1,
            sealedUnder = ConversationId,
            readOnly = false,
            hasLeft = false,
            members = new[]
            {
                new { userId = Anna, displayName = "Anna", email = "anna@x.io", isAdmin = false },
                new { userId = Tom, displayName = "Tom", email = "tom@x.io", isAdmin = false },
            },
        }) + "\n");
        source.Entries[$"{ConversationId}/keys.json"] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            conversationId = ConversationId,
            keys = new[] { new { epoch = 1, wrappedKey = Convert.ToBase64String([1, 2, 3]), leftAt = (DateTimeOffset?)null } },
        }));
        var body = withFile
            ? JsonSerializer.SerializeToUtf8Bytes(new { text = "see the file", name = "note.txt", type = "text/plain" })
            : Encoding.UTF8.GetBytes("hello from the road");
        var ciphertext = MessageFormat.Seal(Key, new MessageContext(ConversationId, 1, FirstMessage, Tom), body);
        source.Entries[$"{ConversationId}/messages.jsonl"] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            id = FirstMessage,
            epoch = 1,
            senderUserId = Tom,
            sentAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            editedAt = (DateTimeOffset?)null,
            deletedAt = (DateTimeOffset?)null,
            replyToId = (Guid?)null,
            restoredByUserId = (Guid?)null,
            ciphertext = Convert.ToBase64String(ciphertext),
            files = withFile ? new[] { source.DocumentId } : Array.Empty<Guid>(),
        }) + "\n");
        return source;
    }

    private sealed class FixedOpener(byte[] key) : IConversationKeyOpener
    {
        public Task<byte[]> OpenAsync(byte[] wrappedKey, CancellationToken cancellationToken = default) => Task.FromResult(key);
    }

    [Fact]
    public async Task The_archive_answers_conversations_messages_and_opens_them_with_the_key()
    {
        using var source = SealedConversation();
        var archive = source.Archive();
        IMessengerApi api = archive;
        Assert.True(await api.DiscoverAsync());
        Assert.Equal(Anna, archive.Me);

        var list = await api.ConversationsAsync();
        var conversation = Assert.Single(list.Items);
        Assert.Equal(ConversationId, conversation.Id);
        Assert.Equal(Tom, conversation.CounterpartUserId);
        Assert.Equal("Tom", conversation.CounterpartName);
        Assert.True(conversation.IsDirect);
        Assert.True(conversation.IsReadOnly);
        Assert.Equal(Anna, conversation.MyUserId);
        Assert.Empty(conversation.Links);
        Assert.Empty(list.Links);

        var page = await api.MessagesAsync(conversation);
        var message = Assert.Single(page.Items);
        Assert.Equal(FirstMessage, message.Id);
        Assert.Equal(Tom, message.SenderUserId);
        Assert.Null(message.AttachmentDocumentId);

        var session = new ChatSession(api, new FixedOpener(Key), archive.Me, "anna@x.io");
        var opened = await session.OpenAsync(conversation, message);
        Assert.Equal(MessageState.Readable, opened.State);
        Assert.Equal("hello from the road", opened.Text);

        var row = Assert.Single(ThreadRows.Build(conversation, [opened], session.Me));
        Assert.False(row.IsMine);
        Assert.False(row.CanReply);
        Assert.False(row.CanEdit);
    }

    [Fact]
    public async Task An_attachment_travels_by_document_and_an_outside_one_is_named()
    {
        using var source = SealedConversation(withFile: true);
        IMessengerApi api = source.Archive();
        await api.DiscoverAsync();
        var conversation = Assert.Single((await api.ConversationsAsync()).Items);
        var message = Assert.Single((await api.MessagesAsync(conversation)).Items);

        Assert.Equal(source.DocumentId, message.AttachmentDocumentId);
        Assert.Equal(source.Document, await api.DownloadFileAsync(message));

        source.Document = null;
        var missing = await Assert.ThrowsAsync<MessengerApiException>(() => api.DownloadFileAsync(message));
        Assert.Equal("MESSENGER_NOT_OFFERED", missing.Code);
        Assert.Equal(ViewText.Get("FileNotInCopy"), missing.Message);
    }

    [Fact]
    public async Task A_write_is_refused_and_a_receipt_or_typing_is_a_silent_no_op()
    {
        using var source = SealedConversation();
        IMessengerApi api = source.Archive();
        await api.DiscoverAsync();
        var conversation = Assert.Single((await api.ConversationsAsync()).Items);
        var message = Assert.Single((await api.MessagesAsync(conversation)).Items);

        var refused = await Assert.ThrowsAsync<MessengerApiException>(() => api.DeleteForEveryoneAsync(message));
        Assert.Equal("MESSENGER_NOT_OFFERED", refused.Code);
        await api.MarkReadAsync(conversation, DateTimeOffset.UtcNow);
        await api.TypingAsync(conversation, true);
    }

    [Fact]
    public async Task Without_a_section_discovery_answers_false()
    {
        using var source = new Source();
        Assert.False(await source.Archive().DiscoverAsync());
    }
}
