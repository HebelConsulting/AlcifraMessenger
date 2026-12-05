using System.Text.Json;

namespace Alcifra.Messenger.Client.Display;

/// <summary>
/// A message changed in a conversation, as the module announces it (owner report, 2026-12-05): a member sent, edited or
/// deleted a message, and the other members' OPEN screens read again over the core's live hub — the same road the
/// "is typing" event takes (core ABI 1.25). Ephemeral and best effort: a closed app hears of it through its push
/// instead, and an event the hub refuses is dropped.
/// </summary>
public sealed record MessageEvent(Guid Conversation, Guid User, Guid Message)
{
    /// <summary>The module's event name.</summary>
    public const string Name = "message";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The event in <paramref name="payload"/> when <paramref name="name"/> is a message event and it reads; else
    /// null — a newer module's other events, or a malformed one, are ignored.</summary>
    public static MessageEvent? Parse(string name, string payload)
    {
        if (name != Name)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<MessageEvent>(payload, Json) is { Conversation: var c, User: var u } e && c != Guid.Empty && u != Guid.Empty
                ? e : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
