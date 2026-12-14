using Civiti.Domain.Attributes;
using Civiti.Domain.Entities;

namespace Civiti.Application.Services;

/// <summary>
/// The propose-then-confirm lifecycle of a moderation decision made through Civiti.Mcp
/// (tool-inventory.md §3.2). Holds no moderation rules of its own: confirming calls
/// <see cref="IAdminService"/>, which decides exactly as it does for the web admin.
/// <para>
/// Callers must have passed the MCP admin gate; this service trusts the actor it is given.
/// </para>
/// </summary>
public interface IMcpPendingAdminActionService
{
    /// <summary>
    /// Records what the decision would do and returns a summary for the admin to read. Changes
    /// nothing else. <paramref name="expectedUpdatedAt"/> is the issue's <c>updatedAt</c> as the
    /// admin read it: the proposal is refused if the issue has changed since, so a decision is
    /// always tied to the version that was actually reviewed. <paramref name="reason"/> is the
    /// rejection reason or the requested changes; <paramref name="notes"/> the approval notes or the
    /// rejection's internal notes.
    /// </summary>
    Task<PendingAdminActionResult> ProposeAsync(
        PendingAdminActor actor,
        McpPendingAdminActionType actionType,
        Guid issueId,
        DateTime expectedUpdatedAt,
        string? reason,
        string? notes,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Carries out a proposal: once, for the admin who made it, before it expires, and only if
    /// the issue is still the version that was proposed on. The proposal is used up by the first
    /// confirm that claims it, even if the decision then fails; the admin proposes again after
    /// re-reading the issue.
    /// </summary>
    Task<PendingAdminActionResult> ConfirmAsync(
        PendingAdminActor actor,
        Guid pendingActionId,
        CancellationToken cancellationToken = default);

    /// <summary>Drops a proposal that has not been confirmed.</summary>
    Task<PendingAdminActionResult> CancelAsync(
        PendingAdminActor actor,
        Guid pendingActionId,
        CancellationToken cancellationToken = default);
}

/// <param name="SupabaseUserId">The admin's Supabase id, which <see cref="IAdminService"/> takes.</param>
/// <param name="UserProfileId">The admin's <c>UserProfile.Id</c>.</param>
/// <param name="ClientId">The OAuth client of the current call, when known.</param>
public sealed record PendingAdminActor(string SupabaseUserId, Guid UserProfileId, string? ClientId);

public enum PendingAdminActionOutcome
{
    Proposed,
    Applied,
    Cancelled,

    /// <summary>No issue has this id.</summary>
    IssueNotFound,

    /// <summary>The issue can't take this decision now (not awaiting review).</summary>
    IssueNotReviewable,

    /// <summary>No such proposal for this admin. Another admin's proposal reads the same.</summary>
    NotFound,

    Expired,

    /// <summary>Already confirmed or cancelled.</summary>
    AlreadyResolved,

    /// <summary>The issue changed after it was read; nothing was done.</summary>
    IssueChanged,

    /// <summary>The moderation service refused for another reason; see the message.</summary>
    Failed
}

public sealed record PendingAdminActionResult(
    PendingAdminActionOutcome Outcome,
    string Message,
    PendingAdminActionSummary? Proposal = null,
    string? NewStatus = null);

/// <summary>
/// What a proposal will do, for the admin to read before confirming. <see cref="WhatHappens"/> is
/// written by the server from fixed text and never contains user content; everything a user or an
/// agent supplied is in its own untrusted field.
/// </summary>
public sealed class PendingAdminActionSummary
{
    public Guid PendingActionId { get; init; }
    public McpPendingAdminActionType Action { get; init; }
    public Guid IssueId { get; init; }
    [Untrusted] public string IssueTitle { get; init; } = string.Empty;
    public IssueStatus IssueStatus { get; init; }
    public DateTime IssueUpdatedAt { get; init; }

    /// <summary>The issue was published before: this decision is on an edit of approved content.</summary>
    public bool IsReReview { get; init; }

    [Untrusted] public string? Reason { get; init; }
    [Untrusted] public string? Notes { get; init; }
    public string WhatHappens { get; init; } = string.Empty;
    public DateTime ExpiresAt { get; init; }
}
