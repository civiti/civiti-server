using System.Text.Json;
using Civiti.Application.Email.Models;
using Civiti.Application.Notifications;
using Civiti.Application.Push.Models;
using Civiti.Domain.Entities;

namespace Civiti.Infrastructure.Services.NotificationOutbox;

/// <summary>
/// Converts the three channel message types to and from an outbox row's JSON payload. Both ends
/// (Civiti.Mcp writing, Civiti.Api reading) use this one class, so the format can't drift.
/// </summary>
public static class NotificationOutboxPayload
{
    // Fixed options rather than the hosts' HTTP options: the payload is an internal wire format
    // between two hosts and must not change shape when either host tunes its API serializer.
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.General);

    public static string Serialize(EmailNotification message) => JsonSerializer.Serialize(message, Options);

    public static string Serialize(PushNotificationMessage message) => JsonSerializer.Serialize(message, Options);

    public static string Serialize(AdminNotifyRequest message) => JsonSerializer.Serialize(message, Options);

    public static EmailNotification DeserializeEmail(string payload) =>
        JsonSerializer.Deserialize<EmailNotification>(payload, Options)
        ?? throw new JsonException("Email payload deserialized to null.");

    public static PushNotificationMessage DeserializePush(string payload) =>
        JsonSerializer.Deserialize<PushNotificationMessage>(payload, Options)
        ?? throw new JsonException("Push payload deserialized to null.");

    public static AdminNotifyRequest DeserializeAdminNotify(string payload) =>
        JsonSerializer.Deserialize<AdminNotifyRequest>(payload, Options)
        ?? throw new JsonException("Admin-notify payload deserialized to null.");

    public static NotificationOutboxMessage CreateRow(NotificationOutboxKind kind, string payload, DateTime createdAt) => new()
    {
        Id = Guid.NewGuid(),
        Kind = kind,
        Payload = payload,
        CreatedAt = createdAt
    };
}
