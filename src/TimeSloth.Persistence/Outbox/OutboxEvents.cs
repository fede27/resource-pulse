using System.Text.Json;
using TimeSloth.Domain.Events;

namespace TimeSloth.Persistence.Outbox;

/// <summary>
/// The domain events that somebody acts on, and the name each is stored under.
/// </summary>
/// <remarks>
/// Explicit on purpose (ADR-0041): every aggregate records events, almost none has a
/// consumer, and an event nobody reads must not leave a row behind. The name is what
/// the stored rows carry, so renaming the class must not change it.
/// </remarks>
public static class OutboxEvents
{
    public const string MembershipInvited = "membership-invited";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly Dictionary<string, Type> TypeByName = new()
    {
        [MembershipInvited] = typeof(MembershipInvited)
    };

    private static readonly Dictionary<Type, string> NameByType = TypeByName.ToDictionary(p => p.Value, p => p.Key);

    /// <summary>The row of an event, or null when it has no consumer.</summary>
    public static OutboxMessage? ToMessage(IDomainEvent e) =>
        NameByType.TryGetValue(e.GetType(), out var name)
            ? OutboxMessage.Create(name, JsonSerializer.Serialize(e, e.GetType(), Json), e.OccurredAt.UtcDateTime)
            : null;

    public static IDomainEvent Read(OutboxMessage message) =>
        TypeByName.TryGetValue(message.Type, out var type)
            ? (IDomainEvent)JsonSerializer.Deserialize(message.Payload, type, Json)!
            : throw new InvalidOperationException($"No event is called '{message.Type}'.");
}
