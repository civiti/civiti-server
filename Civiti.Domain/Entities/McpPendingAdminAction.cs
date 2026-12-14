namespace Civiti.Domain.Entities;

/// <summary>
/// A moderation decision an admin proposed through Civiti.Mcp and has not yet confirmed
/// (tool-inventory.md §3.2, auth-design.md §9).
/// <para>
/// No MCP tool changes an issue in one call. <c>propose_*</c> stores what would happen here and
/// shows it to the admin; <c>confirm_admin_action</c> carries it out, once, for the same admin,
/// within five minutes, and only if the issue is exactly as it was when proposed. The two calls
/// can reach different processes, so the proposal lives in the database, not in memory.
/// </para>
/// </summary>
public class McpPendingAdminAction
{
    public Guid Id { get; set; }

    /// <summary>The admin who proposed it; the only one who can confirm or cancel it.</summary>
    public Guid AdminUserProfileId { get; set; }

    /// <summary>The proposer's Supabase id, which the moderation service takes.</summary>
    public string AdminSupabaseUserId { get; set; } = string.Empty;

    /// <summary>The OAuth client the proposal came from, when the token said.</summary>
    public string? ClientId { get; set; }

    public McpPendingAdminActionType ActionType { get; set; }

    public Guid IssueId { get; set; }

    /// <summary>The rejection reason, or the changes requested. Sent to the author.</summary>
    public string? Reason { get; set; }

    /// <summary>Approval notes, or the internal notes of a rejection.</summary>
    public string? Notes { get; set; }

    /// <summary>The issue's status when proposed. Shown in the summary; the confirm relies on <see cref="ExpectedUpdatedAt"/>.</summary>
    public IssueStatus ExpectedStatus { get; set; }

    /// <summary>
    /// The issue's <c>UpdatedAt</c> when proposed. The confirm passes it to the moderation
    /// service, which acts only if it still matches: every change to the issue's content or status
    /// moves it, so a decision can never land on something the admin did not see.
    /// </summary>
    public DateTime ExpectedUpdatedAt { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime ExpiresAt { get; set; }

    /// <summary>Set by the single successful confirm, whether the decision then succeeded or not.</summary>
    public DateTime? ConfirmedAt { get; set; }

    public DateTime? CanceledAt { get; set; }

    /// <summary>What the confirm led to: <c>applied</c>, <c>issue_changed</c> or <c>failed</c>.</summary>
    public string? Outcome { get; set; }

    public string? OutcomeMessage { get; set; }
}

public enum McpPendingAdminActionType
{
    Approve = 1,
    Reject = 2,
    RequestChanges = 3
}
