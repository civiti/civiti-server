namespace Civiti.Domain.Entities;

/// <summary>
/// A notification produced by a host that cannot deliver it, waiting for Civiti.Api to send it.
/// <para>
/// Email, push and admin-announcement delivery runs only in Civiti.Api, as in-process channel
/// consumers. Civiti.Mcp calls the same services (issue edits, status changes, moderation), and
/// their notifications used to land in channels nobody read. Civiti.Mcp now persists each one
/// here, and Civiti.Api moves it into its own channel; once it is there, delivery is the same as
/// for a notification Civiti.Api raised itself.
/// </para>
/// <para>
/// A handed-over row is marked <see cref="DeliveredAt"/> and removed a day later; keeping it that
/// long lets the producer tell a lost acknowledgement from a lost insert. Rows that keep failing
/// are kept, with the error, for inspection, and removed after a longer retention period.
/// </para>
/// </summary>
public class NotificationOutboxMessage
{
    public Guid Id { get; set; }

    /// <summary>Which channel the payload belongs to, and so how to deserialize it.</summary>
    public NotificationOutboxKind Kind { get; set; }

    /// <summary>The channel message, as JSON.</summary>
    public string Payload { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// Set while a dispatcher is handing the row over, and after a failed attempt as a back-off.
    /// A row is eligible when this is null or in the past.
    /// </summary>
    public DateTime? LockedUntil { get; set; }

    /// <summary>
    /// The current claim's token. Every write that follows a claim requires it, so a dispatcher
    /// whose lease ran out can't touch a row another one has taken over.
    /// </summary>
    public Guid? ClaimToken { get; set; }

    /// <summary>When the message was handed to Civiti.Api's channel (or dropped by design).</summary>
    public DateTime? DeliveredAt { get; set; }

    public int Attempts { get; set; }

    public string? LastError { get; set; }
}

public enum NotificationOutboxKind
{
    Email = 1,
    Push = 2,
    AdminNotify = 3
}
