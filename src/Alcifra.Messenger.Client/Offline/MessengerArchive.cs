using System.Text;
using System.Text.Json;
using Alcifra.Messenger.Client.Api;
using Alcifra.Messenger.Client.Display;

namespace Alcifra.Messenger.Client.Offline;

/// <summary>
/// The Messenger's read-only source over an offline archive (#2646 slice 3): the archive exporter's
/// <c>messages/…</c> section — <c>index.jsonl</c>, each conversation's <c>keys.json</c> (the caller's wrapped epoch
/// keys, already sealed to their certificates) and <c>messages.jsonl</c> (ciphertext and attachment references). One
/// format, read here for every app; the screens and <see cref="ChatSession"/> see the same <see cref="IMessengerApi"/>
/// they see online.
/// </summary>
/// <remarks>
/// Nothing here decrypts: <c>ChatSession</c> opens each message with the key the user's hardware key opens, exactly as
/// online (ADR 0931). Every write is the interface's refusal; a copy is read, never written to.
/// </remarks>
/// <param name="read">Reads one archive entry's bytes, or null when the archive has no such entry.</param>
/// <param name="readDocument">Reads one attachment document's content (the archive's own document store); null where the
/// host cannot supply attachments.</param>
/// <param name="myEmail">The signed-in person's e-mail: matched against the transcript's members to name the caller
/// (the archive section carries the id bound into messages, not a separate "me").</param>
public sealed class MessengerArchive(
    Func<string, CancellationToken, Task<byte[]?>> read,
    Func<Guid, CancellationToken, Task<byte[]?>>? readDocument,
    string myEmail) : IMessengerApi
{
    /// <summary>The section's directory inside an offline archive (the exporter's prefix).</summary>
    public const string Prefix = "messages/";

    private readonly string _myEmail = myEmail.Trim();

    /// <summary>The caller's user id as the transcript names them, once <see cref="DiscoverAsync"/> found a section.</summary>
    public Guid Me { get; private set; }

    /// <inheritdoc />
    public async Task<bool> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        var rows = await IndexAsync(cancellationToken);
        if (rows is null)
        {
            return false;
        }

        Me = CallerOf(rows);
        return true;
    }

    /// <inheritdoc />
    public async Task<ConversationList> ConversationsAsync(CancellationToken cancellationToken = default)
    {
        var rows = await IndexAsync(cancellationToken) ?? throw NotOffered();
        var list = new ConversationList();
        foreach (var row in rows)
        {
            list.Items.Add(await ConversationAsync(row, cancellationToken));
        }

        return list;
    }

    /// <inheritdoc />
    public async Task<Conversation> RefreshAsync(Conversation conversation, CancellationToken cancellationToken = default)
    {
        var rows = await IndexAsync(cancellationToken) ?? throw NotOffered();
        var row = rows.Where(r => r.TryGetProperty("id", out var id) && id.TryGetGuid(out var value) && value == conversation.Id)
            .Select(r => (JsonElement?)r).FirstOrDefault() ?? throw NotOffered();
        return await ConversationAsync(row, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<MessagePage> MessagesAsync(Conversation conversation, CancellationToken cancellationToken = default)
    {
        var bytes = await read($"{Prefix}{conversation.Id}/messages.jsonl", cancellationToken) ?? throw NotOffered();
        var page = new MessagePage();
        try
        {
            foreach (var line in Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                using var document = JsonDocument.Parse(line);
                page.Items.Add(MessageOf(document.RootElement));
            }
        }
        catch (JsonException)
        {
            throw Detailed();
        }

        return page;
    }

    /// <inheritdoc />
    public Task<MessagePage?> NextAsync(MessagePage page, CancellationToken cancellationToken = default) =>
        Task.FromResult<MessagePage?>(null);

    /// <inheritdoc />
    public Task<ConversationList> EarlierAsync(Conversation live, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ConversationList());

    /// <inheritdoc />
    public Task<byte[]> DownloadFileAsync(Message message, CancellationToken cancellationToken = default) =>
        DownloadAsync(FileId(message, 0), cancellationToken);

    /// <inheritdoc />
    public Task<byte[]> DownloadFileAsync(Message message, int index, CancellationToken cancellationToken = default) =>
        DownloadAsync(FileId(message, index), cancellationToken);

    private async Task<byte[]> DownloadAsync(Guid? documentId, CancellationToken cancellationToken)
    {
        if (documentId is null)
        {
            throw new MessengerApiException("MESSENGER_NOT_OFFERED", 404, "The message carries no file.");
        }

        if (readDocument is null)
        {
            throw new MessengerApiException("MESSENGER_NOT_OFFERED", 404, ViewText.Get("FileNotInCopy"));
        }

        return await readDocument(documentId.Value, cancellationToken)
            ?? throw new MessengerApiException("MESSENGER_NOT_OFFERED", 404, ViewText.Get("FileNotInCopy"));
    }

    private static Guid? FileId(Message message, int index) =>
        message.Files.Count == 0 && index == 0 ? message.AttachmentDocumentId
        : index >= 0 && index < message.Files.Count ? message.Files[index].DocumentId
        : null;

    private async Task<List<JsonElement>?> IndexAsync(CancellationToken cancellationToken)
    {
        var bytes = await read($"{Prefix}index.jsonl", cancellationToken);
        if (bytes is null)
        {
            return null;
        }

        return Lines(bytes);
    }

    private List<JsonElement> Lines(byte[] bytes)
    {
        try
        {
            var rows = new List<JsonElement>();
            foreach (var line in Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                using var document = JsonDocument.Parse(line);
                rows.Add(document.RootElement.Clone());
            }

            return rows;
        }
        catch (JsonException)
        {
            throw Detailed();
        }
    }

    private Guid CallerOf(IReadOnlyList<JsonElement> rows)
    {
        foreach (var row in rows)
        {
            if (!row.TryGetProperty("members", out var members) || members.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var member in members.EnumerateArray())
            {
                if (Email(member) is { Length: > 0 } email && string.Equals(email, _myEmail, StringComparison.OrdinalIgnoreCase)
                    && member.TryGetProperty("userId", out var userId) && userId.TryGetGuid(out var id))
                {
                    return id;
                }
            }
        }

        return Guid.Empty;
    }

    private async Task<Conversation> ConversationAsync(JsonElement row, CancellationToken cancellationToken)
    {
        var id = row.TryGetProperty("id", out var idElement) && idElement.TryGetGuid(out var parsedId) ? parsedId : Guid.Empty;
        var members = new List<Member>();
        if (row.TryGetProperty("members", out var memberArray) && memberArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var member in memberArray.EnumerateArray())
            {
                if (!member.TryGetProperty("userId", out var userId) || !userId.TryGetGuid(out var memberId))
                {
                    continue;
                }

                members.Add(new Member
                {
                    UserId = memberId,
                    DisplayName = Text(member, "displayName"),
                    Email = Email(member),
                    IsAdmin = member.TryGetProperty("isAdmin", out var admin) && admin.ValueKind == JsonValueKind.True,
                    Links = [],
                });
            }
        }

        var keys = await KeysAsync(id, cancellationToken);
        var epoch = row.TryGetProperty("epoch", out var epochElement) && epochElement.TryGetInt32(out var parsedEpoch)
            ? parsedEpoch
            : keys.Count > 0 ? keys.Max(k => k.Epoch) : 0;
        var myKey = keys.FirstOrDefault(k => k.Epoch == epoch)?.Key ?? keys.LastOrDefault()?.Key ?? [];
        var caller = members.FirstOrDefault(m => m.Email.Length > 0 && string.Equals(m.Email, _myEmail, StringComparison.OrdinalIgnoreCase))?.UserId ?? Me;
        var counterpart = row.TryGetProperty("counterpartUserId", out var counterpartElement) && counterpartElement.ValueKind == JsonValueKind.String
            && counterpartElement.TryGetGuid(out var counterpartId)
            ? counterpartId
            : (Guid?)null;

        return new Conversation
        {
            Id = id,
            IsDirect = row.TryGetProperty("isDirect", out var direct) && direct.ValueKind == JsonValueKind.True,
            Name = Text(row, "name"),
            CounterpartUserId = counterpart,
            CounterpartName = counterpart is { } other ? members.FirstOrDefault(m => m.UserId == other)?.DisplayName : null,
            Epoch = epoch,
            MyKey = myKey,
            MyKeys = keys,
            Members = members,
            Admins = [.. members.Where(m => m.IsAdmin).Select(m => m.Email)],
            SealedUnderId = row.TryGetProperty("sealedUnder", out var sealedUnder) && sealedUnder.TryGetGuid(out var sealedUnderId) ? sealedUnderId : id,
            MyUserId = caller,
            Left = row.TryGetProperty("hasLeft", out var left) && left.ValueKind == JsonValueKind.True,
            IsReadOnly = true,
            Unread = 0,
            Links = [],
        };
    }

    private async Task<List<EpochKey>> KeysAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        var bytes = await read($"{Prefix}{conversationId}/keys.json", cancellationToken);
        if (bytes is null)
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (!document.RootElement.TryGetProperty("keys", out var keys) || keys.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var result = new List<EpochKey>();
            foreach (var key in keys.EnumerateArray())
            {
                if (key.TryGetProperty("epoch", out var epoch) && epoch.TryGetInt32(out var number)
                    && key.TryGetProperty("wrappedKey", out var wrapped) && wrapped.ValueKind == JsonValueKind.String)
                {
                    result.Add(new EpochKey { Epoch = number, Key = Convert.FromBase64String(wrapped.GetString() ?? string.Empty) });
                }
            }

            return result;
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            throw Detailed();
        }
    }

    private static Message MessageOf(JsonElement row)
    {
        var files = Files(row).ToList();
        return new Message
        {
            Id = row.TryGetProperty("id", out var id) && id.TryGetGuid(out var messageId) ? messageId : Guid.Empty,
            Epoch = row.TryGetProperty("epoch", out var epoch) && epoch.TryGetInt32(out var epochNumber) ? epochNumber : 0,
            SenderUserId = row.TryGetProperty("senderUserId", out var sender) && sender.TryGetGuid(out var senderId) ? senderId : Guid.Empty,
            SentAt = When(row, "sentAt") ?? default,
            EditedAt = When(row, "editedAt"),
            DeletedAt = When(row, "deletedAt"),
            ReplyToId = row.TryGetProperty("replyToId", out var reply) && reply.ValueKind == JsonValueKind.String && reply.TryGetGuid(out var replyId) ? replyId : null,
            AttachmentDocumentId = files.Count > 0 ? files[0] : null,
            Files = [.. files.Select(file => new MessageFile { DocumentId = file })],
            Ciphertext = row.TryGetProperty("ciphertext", out var cipher) && cipher.ValueKind == JsonValueKind.String
                ? Convert.FromBase64String(cipher.GetString() ?? string.Empty)
                : [],
            Restored = row.TryGetProperty("restoredByUserId", out var restored) && restored.ValueKind == JsonValueKind.String,
            Links = [],
        };
    }

    private static IEnumerable<Guid> Files(JsonElement row) =>
        row.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array
            ? [.. files.EnumerateArray().Select(f => f.ValueKind == JsonValueKind.String && f.TryGetGuid(out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty)]
            : [];

    private static DateTimeOffset? When(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var time) ? time : null;

    private static string Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private static string Email(JsonElement member) => Text(member, "email");

    private static MessengerApiException NotOffered() =>
        new("MESSENGER_NOT_OFFERED", 404, ViewText.Get("NotAvailable"));

    private static MessengerApiException Detailed() =>
        new("MESSENGER_OFFLINE_DAMAGED", 500, ViewText.Get("OfflineDamaged"));
}
