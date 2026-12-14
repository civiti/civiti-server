using Civiti.Application.Requests.Admin;
using Civiti.Application.Responses.Admin;
using Civiti.Application.Services;
using Civiti.Domain.Constants;
using Civiti.Domain.Entities;
using Civiti.Domain.Policies;
using Civiti.Domain.Time;
using Civiti.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Civiti.Infrastructure.Services.McpAdmin;

/// <inheritdoc />
public sealed class McpPendingAdminActionService(
    CivitiDbContext context,
    IAdminService adminService,
    ILogger<McpPendingAdminActionService> logger) : IMcpPendingAdminActionService
{
    public const string Source = "mcp";
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>How long a settled or expired proposal is kept for reference before it is deleted.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    public async Task<PendingAdminActionResult> ProposeAsync(
        PendingAdminActor actor,
        McpPendingAdminActionType actionType,
        Guid issueId,
        string? reason,
        string? notes,
        CancellationToken cancellationToken = default)
    {
        var issue = await context.Issues
            .AsNoTracking()
            .Where(i => i.Id == issueId)
            .Select(i => new
            {
                i.Title,
                i.Status,
                i.UpdatedAt,
                IsReReview = context.IssueApprovedSnapshots.Any(s => s.IssueId == i.Id)
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (issue is null)
        {
            return new PendingAdminActionResult(PendingAdminActionOutcome.IssueNotFound, DomainErrors.IssueNotFound);
        }

        // Approving and rejecting need an issue that is waiting for review; requesting changes
        // can also pull a published issue back. Checked here only so the summary never promises
        // what the confirm would refuse; AdminService enforces it again.
        if (actionType != McpPendingAdminActionType.RequestChanges && !IssueReviewPolicy.IsAwaitingReview(issue.Status))
        {
            return new PendingAdminActionResult(PendingAdminActionOutcome.IssueNotReviewable,
                $"The issue is {issue.Status}, not waiting for review, so it can't be {(actionType == McpPendingAdminActionType.Approve ? "approved" : "rejected")}.");
        }

        DateTime now = UtcTimestamp.Now();

        // Housekeeping: this admin's proposals that settled or expired more than a day ago.
        await context.McpPendingAdminActions
            .Where(a => a.AdminUserProfileId == actor.UserProfileId && a.ExpiresAt < now - Retention)
            .ExecuteDeleteAsync(cancellationToken);

        var pending = new McpPendingAdminAction
        {
            Id = Guid.NewGuid(),
            AdminUserProfileId = actor.UserProfileId,
            AdminSupabaseUserId = actor.SupabaseUserId,
            ClientId = Truncate(actor.ClientId, 200),
            ActionType = actionType,
            IssueId = issueId,
            Reason = reason,
            Notes = notes,
            ExpectedStatus = issue.Status,
            ExpectedUpdatedAt = issue.UpdatedAt,
            CreatedAt = now,
            ExpiresAt = now + Lifetime
        };
        context.McpPendingAdminActions.Add(pending);
        await context.SaveChangesAsync(cancellationToken);

        var summary = new PendingAdminActionSummary
        {
            PendingActionId = pending.Id,
            Action = actionType,
            IssueId = issueId,
            IssueTitle = issue.Title,
            IssueStatus = issue.Status,
            IssueUpdatedAt = issue.UpdatedAt,
            IsReReview = issue.IsReReview,
            Reason = reason,
            Notes = notes,
            WhatHappens = DescribeEffect(actionType, issue.Status, issue.IsReReview),
            ExpiresAt = pending.ExpiresAt
        };

        return new PendingAdminActionResult(PendingAdminActionOutcome.Proposed, "Proposed. Nothing has changed yet.", summary);
    }

    public async Task<PendingAdminActionResult> ConfirmAsync(
        PendingAdminActor actor,
        Guid pendingActionId,
        CancellationToken cancellationToken = default)
    {
        DateTime now = UtcTimestamp.Now();

        // Single use: of any number of confirms racing on one proposal, exactly one matches this
        // row while ConfirmedAt is still null. The others block on the row lock, re-evaluate
        // against the committed value and update nothing.
        var claimed = await context.McpPendingAdminActions
            .Where(a => a.Id == pendingActionId
                && a.AdminUserProfileId == actor.UserProfileId
                && a.ConfirmedAt == null
                && a.CanceledAt == null
                && a.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.ConfirmedAt, now), cancellationToken);

        if (claimed == 0)
        {
            return await ExplainUnclaimableAsync(actor, pendingActionId, now, cancellationToken);
        }

        McpPendingAdminAction pending = await context.McpPendingAdminActions
            .AsNoTracking()
            .FirstAsync(a => a.Id == pendingActionId, cancellationToken);

        var origin = new AdminActionOriginInfo(Source, Truncate(actor.ClientId, 200), pending.Id);
        IssueActionResponse response;
        try
        {
            response = pending.ActionType switch
            {
                McpPendingAdminActionType.Approve => await adminService.ApproveIssueAsync(pending.IssueId,
                    new ApproveIssueRequest { AdminNotes = pending.Notes, ExpectedUpdatedAt = pending.ExpectedUpdatedAt },
                    actor.SupabaseUserId, origin),
                McpPendingAdminActionType.Reject => await adminService.RejectIssueAsync(pending.IssueId,
                    new RejectIssueRequest { Reason = pending.Reason ?? string.Empty, InternalNotes = pending.Notes, ExpectedUpdatedAt = pending.ExpectedUpdatedAt },
                    actor.SupabaseUserId, origin),
                McpPendingAdminActionType.RequestChanges => await adminService.RequestChangesAsync(pending.IssueId,
                    new RequestChangesRequest { RequestedChanges = pending.Reason ?? string.Empty, ExpectedUpdatedAt = pending.ExpectedUpdatedAt },
                    actor.SupabaseUserId, origin),
                _ => throw new InvalidOperationException($"Unknown pending action type {pending.ActionType}.")
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RecordOutcomeAsync(pendingActionId, "failed", "The decision could not be saved.", cancellationToken);
            logger.LogError(ex, "Confirming MCP admin action {PendingActionId} failed", pendingActionId);
            throw;
        }

        PendingAdminActionResult result;
        if (response.Success)
        {
            result = new PendingAdminActionResult(PendingAdminActionOutcome.Applied, response.Message ?? "Done.", NewStatus: response.NewStatus);
            await RecordOutcomeAsync(pendingActionId, "applied", response.Message, cancellationToken);
        }
        else if (response.Code is ErrorCodes.IssueChangedSinceReview or ErrorCodes.IssueNotReviewable)
        {
            // It was reviewable at the proposal, so either way the issue moved on.
            result = new PendingAdminActionResult(PendingAdminActionOutcome.IssueChanged,
                "The issue changed after the proposal (an owner edit or another admin's decision), so nothing was done. Read it again and propose afresh.");
            await RecordOutcomeAsync(pendingActionId, "issue_changed", response.Message, cancellationToken);
        }
        else
        {
            result = new PendingAdminActionResult(PendingAdminActionOutcome.Failed, response.Message ?? "The decision was refused.");
            await RecordOutcomeAsync(pendingActionId, "failed", response.Message, cancellationToken);
        }

        logger.LogInformation(
            "MCP admin action {PendingActionId} ({Action} on issue {IssueId}) confirmed by {Admin} via {ClientId}: {Outcome}",
            pendingActionId, pending.ActionType, pending.IssueId, actor.SupabaseUserId, actor.ClientId ?? "unknown client", result.Outcome);

        return result;
    }

    public async Task<PendingAdminActionResult> CancelAsync(
        PendingAdminActor actor,
        Guid pendingActionId,
        CancellationToken cancellationToken = default)
    {
        DateTime now = UtcTimestamp.Now();
        var cancelled = await context.McpPendingAdminActions
            .Where(a => a.Id == pendingActionId
                && a.AdminUserProfileId == actor.UserProfileId
                && a.ConfirmedAt == null
                && a.CanceledAt == null
                && a.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.CanceledAt, now), cancellationToken);

        return cancelled == 1
            ? new PendingAdminActionResult(PendingAdminActionOutcome.Cancelled, "Cancelled. Nothing was changed.")
            : await ExplainUnclaimableAsync(actor, pendingActionId, now, cancellationToken);
    }

    /// <summary>Why a proposal could not be claimed, read after the claim failed.</summary>
    private async Task<PendingAdminActionResult> ExplainUnclaimableAsync(
        PendingAdminActor actor, Guid pendingActionId, DateTime now, CancellationToken cancellationToken)
    {
        McpPendingAdminAction? pending = await context.McpPendingAdminActions
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == pendingActionId, cancellationToken);

        // Someone else's proposal reads as missing: its existence is none of this admin's business.
        if (pending is null || pending.AdminUserProfileId != actor.UserProfileId)
        {
            return new PendingAdminActionResult(PendingAdminActionOutcome.NotFound, "No pending action with this id for this admin.");
        }

        if (pending.ConfirmedAt is not null || pending.CanceledAt is not null)
        {
            return new PendingAdminActionResult(PendingAdminActionOutcome.AlreadyResolved,
                pending.ConfirmedAt is not null ? "This action was already confirmed." : "This action was cancelled.");
        }

        return new PendingAdminActionResult(PendingAdminActionOutcome.Expired,
            $"This proposal expired {Math.Max(0, (int)(now - pending.ExpiresAt).TotalMinutes)} minute(s) ago. Propose it again.");
    }

    private Task<int> RecordOutcomeAsync(Guid pendingActionId, string outcome, string? message, CancellationToken cancellationToken)
    {
        var truncated = Truncate(message, 500);
        return context.McpPendingAdminActions
            .Where(a => a.Id == pendingActionId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.Outcome, outcome)
                .SetProperty(a => a.OutcomeMessage, truncated), CancellationToken.None);
    }

    /// <summary>Server-written; never includes user-supplied text.</summary>
    private static string DescribeEffect(McpPendingAdminActionType actionType, IssueStatus status, bool isReReview)
    {
        var effect = actionType switch
        {
            McpPendingAdminActionType.Approve =>
                "Approving publishes the issue on Civiti, where anyone can see, support and petition it, and emails and notifies its author.",
            McpPendingAdminActionType.Reject =>
                "Rejecting keeps the issue off the public site and emails its author the reason above. The author can edit it and resubmit.",
            McpPendingAdminActionType.RequestChanges => IssueEditPolicy.IsPubliclyViewable(status)
                ? $"Requesting changes takes this {status} issue off the public site, moves it to UnderReview and emails its author the changes above."
                : "Requesting changes moves the issue to UnderReview and emails its author the changes above.",
            _ => string.Empty
        };

        return isReReview && actionType == McpPendingAdminActionType.Approve
            ? effect + " This is an edit of an issue that was already published: compare it with the approved version (get_pending_issue) before approving."
            : effect;
    }

    private static string? Truncate(string? value, int max) =>
        value is null || value.Length <= max ? value : value[..max];
}
