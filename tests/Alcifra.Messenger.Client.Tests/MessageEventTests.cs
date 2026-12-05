using System.Text.Json;
using Alcifra.Messenger.Client.Display;

namespace Alcifra.Messenger.Client.Tests;

// The module's "message" live event (owner report, 2026-12-05): a member sent, edited or deleted a message, and the
// other members' open screens read again — what a phone reads from it, and what it ignores.
public sealed class MessageEventTests
{
    [Fact]
    public void A_message_event_reads_its_conversation_sender_and_message()
    {
        var (conversation, user, message) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var payload = JsonSerializer.Serialize(new { conversation, user, message });

        var heard = MessageEvent.Parse("message", payload);

        Assert.Equal(new MessageEvent(conversation, user, message), heard);
    }

    [Fact]
    public void Another_event_and_a_malformed_one_are_ignored()
    {
        var (conversation, user) = (Guid.NewGuid(), Guid.NewGuid());

        Assert.Null(MessageEvent.Parse("typing", JsonSerializer.Serialize(new { conversation, user, typing = true })));
        Assert.Null(MessageEvent.Parse("message", "not json"));
        Assert.Null(MessageEvent.Parse("message", JsonSerializer.Serialize(new { conversation = Guid.Empty, user, message = Guid.NewGuid() })));
        Assert.Null(MessageEvent.Parse("message", JsonSerializer.Serialize(new { conversation, user = Guid.Empty, message = Guid.NewGuid() })));
    }
}
