using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Alcifra.Messenger.ReadModel;
using Alcifra.ModuleAbi;

namespace Alcifra.Messenger;

/// <summary>
/// The Messenger's part of a caller's offline copy (#2646 slice 2, ABI 2.6): under <see cref="Prefix"/> in the archive,
/// an index of the caller's conversations and, per conversation, the caller's epoch-key rows and the conversation's
/// message rows, exactly as the server holds them.
/// </summary>
/// <remarks>
/// <para>
/// The archive carries the SEALED data itself (owner decision 2026-12-09): message ciphertext is all the server holds,
/// and each key copy is already wrapped to the caller's own certificates — so a client reads offline exactly as online,
/// with its own key, and ADR 0931's "sealed stays sealed in a client's cache" holds by construction.
/// </para>
/// <para>
/// The transcript is the module's own online rule: the caller's conversations, the last <see cref="Window"/> of each,
/// inside the epochs the caller holds a key for, the caller's "delete for me" rows left out. Attachments travel by
/// document reference — the files are ordinary documents under the export's own selection rules, so one not in the copy
/// is simply absent offline.
/// </para>
/// </remarks>
public sealed class OfflineTranscripts(Conversations conversations, Messages messages, MessengerReadModelContext db)
{
    /// <summary>The section's prefix inside the archive: the offline responder (slice 3) finds its files under it.</summary>
    public const string Prefix = "messages/";

    /// <summary>How far back a transcript carries (owner decision 2026-12-09).</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(90);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>One index row: a conversation as the caller sees it, without its secrets — those are in keys.json.</summary>
    private sealed record TranscriptConversation(
        Guid Id, bool IsDirect, string Name, Guid? CounterpartUserId, int Epoch, Guid SealedUnder, bool ReadOnly,
        bool HasLeft, IReadOnlyList<TranscriptMember> Members);

    private sealed record TranscriptMember(Guid UserId, string DisplayName, string Email, bool IsAdmin);

    /// <summary>A conversation's keys: only the CALLER's rows, each already sealed to that person's certificates.</summary>
    private sealed record TranscriptKeys(Guid ConversationId, IReadOnlyList<TranscriptKey> Keys);

    /// <summary>One key row as the server holds it: which epoch, the wrapped key, and whether its holder has left.</summary>
    private sealed record TranscriptKey(int Epoch, string WrappedKey, DateTimeOffset? LeftAt);

    /// <summary>One message row: the sealed text and its envelope. The server has no plaintext, so none can travel.</summary>
    private sealed record TranscriptMessage(
        Guid Id, int Epoch, Guid SenderUserId, DateTimeOffset SentAt, DateTimeOffset? EditedAt, DateTimeOffset? DeletedAt,
        Guid? ReplyToId, Guid? RestoredByUserId, string Ciphertext, IReadOnlyList<Guid> Files);

    /// <summary>
    /// Streams the caller's conversations into the section. <c>index.jsonl</c> is written LAST, so an index in the
    /// archive promises every transcript it names was written whole; a section that failed midway records its failure
    /// at the core and names nothing.
    /// </summary>
    public async Task WriteAsync(Guid callerUserId, IModuleOfflineSectionWriter writer, CancellationToken cancellationToken)
    {
        // The copy is the caller's, and the views are built for the request's principal — they must agree, or the
        // section would carry somebody else's conversations. A programming error, never a caller state.
        if (conversations.Me != callerUserId)
        {
            throw new InvalidOperationException(
                "The offline export's caller is not the request's principal; the transcript would carry the wrong conversations.");
        }

        var since = DateTimeOffset.UtcNow - Window;
        var index = new List<TranscriptConversation>();
        foreach (var view in await conversations.MineAsync(cancellationToken))
        {
            // The caller's own key rows, exactly as they lie — a member who left keeps the stretch they were in.
            var keys = (await db.EpochKeys.AsNoTracking()
                    .Where(k => k.ConversationId == view.Id && k.UserId == callerUserId)
                    .Select(k => new { k.Epoch, k.WrappedKey, k.LeftAt })
                    .ToListAsync(cancellationToken))
                .OrderBy(k => k.Epoch)
                .Select(k => new TranscriptKey(k.Epoch, Convert.ToBase64String(k.WrappedKey), k.LeftAt))
                .ToList();

            // The online page's rule (Messages.PageAsync): the epochs the caller holds a key for, minus "delete for me";
            // the window is this section's own narrower cut. Ordered in memory: SQLite cannot order by DateTimeOffset.
            var epochs = keys.Select(k => k.Epoch).ToList();
            var hidden = db.HiddenMessages.Where(h => h.UserId == callerUserId).Select(h => h.MessageId);
            var rows = (await db.Messages.AsNoTracking()
                    .Where(m => m.ConversationId == view.Id && epochs.Contains(m.Epoch) && !hidden.Contains(m.Id))
                    .ToListAsync(cancellationToken))
                .Where(m => m.SentAt >= since)
                .OrderBy(m => m.SentAt).ThenBy(m => m.Id)
                .ToList();
            var files = await messages.FilesOfAsync(rows, cancellationToken);

            await using (var entry = await writer.BeginEntryAsync($"{view.Id}/keys.json", cancellationToken))
            {
                await JsonSerializer.SerializeAsync(entry, new TranscriptKeys(view.Id, keys), Json, cancellationToken);
            }

            await using (var entry = await writer.BeginEntryAsync($"{view.Id}/messages.jsonl", cancellationToken))
            {
                foreach (var message in rows)
                {
                    await WriteLineAsync(entry, new TranscriptMessage(
                        message.Id, message.Epoch, message.SenderUserId, message.SentAt, message.EditedAt,
                        message.DeletedAt, message.ReplyToId, message.RestoredByUserId,
                        Convert.ToBase64String(message.Ciphertext),
                        files.TryGetValue(message.Id, out var carried) ? carried : []), cancellationToken);
                }
            }

            index.Add(new TranscriptConversation(
                view.Id, view.IsDirect, view.Name, view.CounterpartUserId, view.Epoch, view.SealedUnder, view.IsReadOnly,
                view.HasLeft,
                [.. view.Members.Select(member => new TranscriptMember(
                    member, view.Names.GetValueOrDefault(member, string.Empty),
                    view.Emails.GetValueOrDefault(member, string.Empty), view.AdminIds.Contains(member)))]));
        }

        await using (var entry = await writer.BeginEntryAsync("index.jsonl", cancellationToken))
        {
            foreach (var conversation in index)
            {
                await WriteLineAsync(entry, conversation, cancellationToken);
            }
        }
    }

    private static async Task WriteLineAsync<T>(Stream entry, T row, CancellationToken cancellationToken)
    {
        await JsonSerializer.SerializeAsync(entry, row, Json, cancellationToken);
        await entry.WriteAsync("\n"u8.ToArray(), cancellationToken);
    }
}
