using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Alcifra.Messenger.ReadModel;
using Alcifra.ModuleAbi;

namespace Alcifra.Messenger.Tests;

// The Messenger's part of an offline copy (#2646 slice 2): the SEALED data itself — the caller's epoch-key rows and each
// conversation's message ciphertext, exactly as the server holds them — for the last 90 days, inside the epochs the caller
// holds a key for, minus the caller's "delete for me" rows. The client opens it offline with its own key (core ADR 0931).
public sealed class OfflineTranscriptTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Filename=:memory:");
    private readonly MessengerReadModelContext _db;
    private readonly FakeArchive _archive = new();
    private readonly FakeCaller _caller = new(Guid.NewGuid());
    private readonly Conversations _conversations;
    private readonly Messages _messages;
    private readonly OfflineTranscripts _transcripts;
    private readonly Guid _anna = Guid.NewGuid(), _tom = Guid.NewGuid(), _eve = Guid.NewGuid();
    private readonly Guid _repository = Guid.NewGuid();

    public OfflineTranscriptTests()
    {
        _connection.Open();
        _db = new MessengerReadModelContext(new DbContextOptionsBuilder<MessengerReadModelContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _archive.Settings[MessengerModule.RepositorySetting] = _repository.ToString();
        foreach (var (id, name) in new[] { (_anna, "Anna"), (_tom, "Tom"), (_eve, "Eve") })
        {
            var email = $"{name.ToLowerInvariant()}@x.io";
            _archive.Users.Add(new ModuleUser(id, name, email));
            _caller.People[id] = (name, email);
            _archive.Certificates[id] = ["pem"];
            _archive.MyMessages[id] = Guid.NewGuid();
        }

        _conversations = new Conversations(_db, _archive, _caller);
        _messages = new Messages(_db, _conversations, new Files(_archive, _conversations), new FakeNotices(), new FakeLiveEvents(),
            NullLogger<Messages>.Instance);
        _transcripts = new OfflineTranscripts(_conversations, _messages, _db);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private static WrappedKey Key(Guid user) => new(user, [1, 2, 3]);

    private ModuleUser User(Guid id) => _archive.Users.Single(u => u.Id == id);

    private void As(Guid user) => _caller.UserId = user;

    [Fact]
    public async Task A_chat_travels_sealed_with_its_index_the_callers_keys_and_its_messages()
    {
        As(_anna);
        var id = await _conversations.OpenDirectAsync(User(_tom), [Key(_anna), Key(_tom)], default);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var message = SeedMessage(id, sender: _tom, epoch: 1, sentAt: DateTimeOffset.UtcNow, ciphertext: [9, 9, 9]);
        message.AttachmentDocumentId = first;
        _db.MessageFiles.Add(new MessageFile { MessageId = message.Id, Position = 1, TenantId = _caller.TenantId, DocumentId = second });
        await _db.SaveChangesAsync();

        var writer = await Transcribe(_tom);

        // The index lists the conversation as Tom sees it, without any secret.
        var row = Assert.Single(Lines(writer.Entries["index.jsonl"]));
        Assert.Equal(id, row.GetProperty("id").GetGuid());
        Assert.True(row.GetProperty("isDirect").GetBoolean());
        Assert.Equal(_archive.Documents[id].Name, row.GetProperty("name").GetString());
        Assert.Equal(_anna, row.GetProperty("counterpartUserId").GetGuid());
        Assert.Equal(1, row.GetProperty("epoch").GetInt32());
        Assert.False(row.GetProperty("readOnly").GetBoolean());
        Assert.Equal(new[] { _anna, _tom }.Order(), row.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("userId").GetGuid()).Order());
        Assert.Equal("Anna", row.GetProperty("members").EnumerateArray().Single(m => m.GetProperty("userId").GetGuid() == _anna)
            .GetProperty("displayName").GetString());

        // keys.json holds TOM's rows only — one copy, already wrapped to his certificates, as the server stores it.
        using var keys = JsonDocument.Parse(writer.Entries[$"{id}/keys.json"]);
        var key = Assert.Single(keys.RootElement.GetProperty("keys").EnumerateArray().ToList());
        Assert.Equal(1, key.GetProperty("epoch").GetInt32());
        Assert.Equal(Convert.ToBase64String([1, 2, 3]), key.GetProperty("wrappedKey").GetString());

        // The message travels as ciphertext, with its envelope and its files in order — never a plaintext.
        var stored = Assert.Single(Lines(writer.Entries[$"{id}/messages.jsonl"]));
        Assert.Equal(message.Id, stored.GetProperty("id").GetGuid());
        Assert.Equal(_tom, stored.GetProperty("senderUserId").GetGuid());
        Assert.Equal(1, stored.GetProperty("epoch").GetInt32());
        Assert.Equal(Convert.ToBase64String([9, 9, 9]), stored.GetProperty("ciphertext").GetString());
        Assert.Equal([first, second], stored.GetProperty("files").EnumerateArray().Select(f => f.GetGuid()));
    }

    [Fact]
    public async Task The_clients_archive_source_reads_the_written_section_back()
    {
        As(_tom);
        var id = await _conversations.OpenDirectAsync(User(_anna), [Key(_anna), Key(_tom)], default);
        var message = SeedMessage(id, sender: _anna, epoch: 1, sentAt: DateTimeOffset.UtcNow, ciphertext: [9, 9, 9]);
        await _db.SaveChangesAsync();
        var writer = await Transcribe(_tom);

        var archive = new Alcifra.Messenger.Client.Offline.MessengerArchive(
            (path, _) => Task.FromResult(path.StartsWith("messages/", StringComparison.Ordinal)
                && writer.Entries.TryGetValue(path["messages/".Length..], out var bytes) ? bytes : null),
            readDocument: null, "tom@x.io");

        Assert.True(await archive.DiscoverAsync());
        Assert.Equal(_tom, archive.Me);
        var conversation = Assert.Single((await archive.ConversationsAsync()).Items);
        Assert.Equal(id, conversation.Id);
        Assert.Equal(_anna, conversation.CounterpartUserId);
        Assert.Equal("Anna", conversation.CounterpartName);
        Assert.Equal(_tom, conversation.MyUserId);
        Assert.True(conversation.IsReadOnly);
        Assert.Equal([1], conversation.MyKeys.Select(k => k.Epoch));
        var read = Assert.Single((await archive.MessagesAsync(conversation)).Items);
        Assert.Equal(message.Id, read.Id);
        Assert.Equal(_anna, read.SenderUserId);
        Assert.Equal([9, 9, 9], read.Ciphertext);
    }

    [Fact]
    public async Task Nothing_from_before_the_callers_first_epoch_travels()
    {
        // Eve joined at epoch 2: she holds a key from then on, and nothing earlier is hers to carry.
        var id = SeedConversation((_anna, 1, null), (_tom, 1, null), (_anna, 2, null), (_tom, 2, null), (_eve, 2, null));
        SeedMessage(id, sender: _anna, epoch: 1, sentAt: DateTimeOffset.UtcNow);
        var joined = SeedMessage(id, sender: _anna, epoch: 2, sentAt: DateTimeOffset.UtcNow);
        await _db.SaveChangesAsync();

        var writer = await Transcribe(_eve);

        using var keys = JsonDocument.Parse(writer.Entries[$"{id}/keys.json"]);
        Assert.Equal([2], keys.RootElement.GetProperty("keys").EnumerateArray().Select(k => k.GetProperty("epoch").GetInt32()));
        Assert.Equal([joined.Id], Lines(writer.Entries[$"{id}/messages.jsonl"]).Select(m => m.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task Older_than_ninety_days_is_left_out()
    {
        var id = SeedConversation((_anna, 1, null));
        SeedMessage(id, sender: _anna, epoch: 1, sentAt: DateTimeOffset.UtcNow.AddDays(-100));
        var fresh = SeedMessage(id, sender: _anna, epoch: 1, sentAt: DateTimeOffset.UtcNow.AddDays(-1));
        await _db.SaveChangesAsync();

        var writer = await Transcribe(_anna);

        Assert.Equal([fresh.Id], Lines(writer.Entries[$"{id}/messages.jsonl"]).Select(m => m.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task The_callers_delete_for_me_rows_are_left_out()
    {
        var id = SeedConversation((_anna, 1, null));
        var kept = SeedMessage(id, sender: _anna, epoch: 1, sentAt: DateTimeOffset.UtcNow);
        var hidden = SeedMessage(id, sender: _anna, epoch: 1, sentAt: DateTimeOffset.UtcNow);
        _db.HiddenMessages.Add(new HiddenMessage { TenantId = _caller.TenantId, MessageId = hidden.Id, UserId = _anna });
        await _db.SaveChangesAsync();

        var writer = await Transcribe(_anna);

        Assert.Equal([kept.Id], Lines(writer.Entries[$"{id}/messages.jsonl"]).Select(m => m.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task A_message_deleted_for_everyone_keeps_its_place_with_an_empty_ciphertext()
    {
        var id = SeedConversation((_anna, 1, null));
        var deleted = SeedMessage(id, sender: _anna, epoch: 1, sentAt: DateTimeOffset.UtcNow, ciphertext: [], deletedAt: DateTimeOffset.UtcNow);
        await _db.SaveChangesAsync();

        var writer = await Transcribe(_anna);

        var row = Assert.Single(Lines(writer.Entries[$"{id}/messages.jsonl"]));
        Assert.Equal(deleted.Id, row.GetProperty("id").GetGuid());
        Assert.Equal(string.Empty, row.GetProperty("ciphertext").GetString());
        Assert.NotEqual(JsonValueKind.Null, row.GetProperty("deletedAt").ValueKind);
    }

    [Fact]
    public async Task A_member_who_left_still_carries_the_stretch_they_held_read_only()
    {
        // Eve left under epoch 1: her rows stay, with LeftAt, so her own history travels and nothing after it does.
        var leftAt = DateTimeOffset.UtcNow.AddDays(-10);
        var id = SeedConversation((_anna, 1, null), (_tom, 1, null), (_eve, 1, leftAt), (_anna, 2, null), (_tom, 2, null));
        var hers = SeedMessage(id, sender: _anna, epoch: 1, sentAt: DateTimeOffset.UtcNow.AddDays(-20));
        SeedMessage(id, sender: _anna, epoch: 2, sentAt: DateTimeOffset.UtcNow);
        await _db.SaveChangesAsync();

        var writer = await Transcribe(_eve);

        var row = Assert.Single(Lines(writer.Entries["index.jsonl"]));
        Assert.True(row.GetProperty("readOnly").GetBoolean());
        Assert.True(row.GetProperty("hasLeft").GetBoolean());
        using var keys = JsonDocument.Parse(writer.Entries[$"{id}/keys.json"]);
        var key = Assert.Single(keys.RootElement.GetProperty("keys").EnumerateArray().ToList());
        Assert.Equal(1, key.GetProperty("epoch").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, key.GetProperty("leftAt").ValueKind);
        Assert.Equal([hers.Id], Lines(writer.Entries[$"{id}/messages.jsonl"]).Select(m => m.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task The_write_refuses_a_caller_whose_conversations_were_not_asked_for()
    {
        As(_anna);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _transcripts.WriteAsync(Guid.NewGuid(), new CollectingWriter(), default));
    }

    private async Task<CollectingWriter> Transcribe(Guid caller)
    {
        As(caller);
        var writer = new CollectingWriter();
        await _transcripts.WriteAsync(caller, writer, default);
        return writer;
    }

    private Guid SeedConversation(params (Guid User, int Epoch, DateTimeOffset? LeftAt)[] keyRows)
    {
        var id = Guid.NewGuid();
        foreach (var epoch in keyRows.Select(k => k.Epoch).Distinct())
        {
            _db.KeyEpochs.Add(new KeyEpoch
            {
                TenantId = _caller.TenantId, ConversationId = id, Epoch = epoch, CreatedAt = DateTimeOffset.UtcNow, CreatedByUserId = keyRows[0].User,
            });
        }

        foreach (var (user, epoch, leftAt) in keyRows)
        {
            _db.EpochKeys.Add(new EpochKey
            {
                TenantId = _caller.TenantId, ConversationId = id, Epoch = epoch, UserId = user,
                WrappedKey = [user == _anna ? (byte)1 : user == _tom ? (byte)2 : (byte)3], LeftAt = leftAt,
            });
        }

        _db.SaveChanges();
        return id;
    }

    private Message SeedMessage(Guid conversationId, Guid sender, int epoch, DateTimeOffset sentAt, byte[]? ciphertext = null, DateTimeOffset? deletedAt = null)
    {
        var message = new Message
        {
            Id = Guid.NewGuid(), TenantId = _caller.TenantId, ConversationId = conversationId, Epoch = epoch,
            SenderUserId = sender, SentAt = sentAt, DeletedAt = deletedAt, Ciphertext = ciphertext ?? [4, 5, 6],
            ConcurrencyToken = Guid.NewGuid(),
        };
        _db.Messages.Add(message);
        return message;
    }

    private static List<JsonElement> Lines(byte[] entry) =>
        [.. Encoding.UTF8.GetString(entry).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())];

    /// <summary>The core's writer, in memory: each entry's bytes, captured when the module closes it.</summary>
    private sealed class CollectingWriter : IModuleOfflineSectionWriter
    {
        public Dictionary<string, byte[]> Entries { get; } = [];

        public Task<Stream> BeginEntryAsync(string relativePath, CancellationToken cancellationToken = default)
        {
            Assert.DoesNotContain("..", relativePath);
            return Task.FromResult<Stream>(new Capture(bytes => Entries[relativePath] = bytes));
        }

        private sealed class Capture(Action<byte[]> closed) : MemoryStream
        {
            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    closed(ToArray());
                }

                base.Dispose(disposing);
            }
        }
    }
}
