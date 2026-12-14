using System.ComponentModel;
using Civiti.Application.Requests.Issues;
using Civiti.Application.Responses.Issues;
using Civiti.Application.Services;
using Civiti.Domain.Constants;
using Civiti.Domain.Entities;
using Civiti.Domain.Exceptions;
using Civiti.Mcp.Authorization;
using Civiti.Mcp.Validation;
using ModelContextProtocol.Server;

namespace Civiti.Mcp.Tools;

/// <summary>
/// §2.2 write tools for issues. See Civiti.Mcp/docs/tool-inventory.md.
/// </summary>
[McpServerToolType]
public sealed class MyIssueWriteTools(IIssueService issues, IMcpCitizenContext citizenContext)
{
    [McpServerTool(Name = "create_issue")]
    [Description("Create a new civic issue authored by the authenticated user. Mirrors POST /api/issues. Title (≤200), description (≤2000), category (Infrastructure | Environment | Transportation | PublicServices | Safety | Other), address (≤500), district (≤50), latitude / longitude required. Optional urgency, desiredOutcome, communityImpact. Requires civiti.write scope.")]
    public async Task<object> CreateIssue(
        [Description("Brief, descriptive title (max 200 characters).")] string title,
        [Description("Detailed description of the issue (max 2000 characters).")] string description,
        [Description("Category: Infrastructure | Environment | Transportation | PublicServices | Safety | Other.")] IssueCategory category,
        [Description("Street address or location description (max 500 characters).")] string address,
        [Description("District or sector name (max 50 characters).")] string district,
        [Description("GPS latitude, -90 to 90.")] double latitude,
        [Description("GPS longitude, -180 to 180.")] double longitude,
        [Description("Urgency: Unspecified | Low | Medium | High | Urgent. Default Medium.")] UrgencyLevel urgency = UrgencyLevel.Medium,
        [Description("Optional: desired outcome or solution (max 1000 characters).")] string? desiredOutcome = null,
        [Description("Optional: community impact narrative (max 1000 characters).")] string? communityImpact = null,
        CancellationToken cancellationToken = default)
    {
        var auth = await citizenContext.RequireCitizenWriteAsync(cancellationToken);
        if (!auth.Authorized)
        {
            return auth.ErrorPayload;
        }

        var request = new CreateIssueRequest
        {
            Title = title,
            Description = description,
            Category = category,
            Address = address,
            District = district,
            Latitude = latitude,
            Longitude = longitude,
            Urgency = urgency,
            DesiredOutcome = desiredOutcome,
            CommunityImpact = communityImpact
        };

        // Civiti.Api checks these limits before its handler runs; a tool has to ask.
        var invalid = ToolInputValidator.ValidateIssueContent(request);
        if (invalid.Count > 0)
        {
            return ToolInputValidator.InvalidInput(invalid);
        }

        try
        {
            return await issues.CreateIssueAsync(request, auth.Context.SupabaseUserId);
        }
        catch (ContentModerationException ex)
        {
            // Typed exception — only fires when the OpenAI moderation gate blocks one of the
            // free-text fields (Title / Description / Address / District / DesiredOutcome /
            // CommunityImpact). InvalidOperationException family (user not found, account
            // deleted, etc.) is left to bubble so the MCP framework returns a transport-level
            // error rather than a misleading {reason: "moderation_rejected"} payload.
            return new { ok = false, reason = "moderation_rejected", message = ex.Message };
        }
    }

    [McpServerTool(Name = "update_issue")]
    [Description("Edit one of the authenticated user's own issues and send it back for admin approval. Mirrors PUT /api/user/issues/{id}, but only the fields you pass change: every omitted field keeps its current value. "
        + "Before calling, read the issue with get_issue, show the user exactly what will change, and get their confirmation. "
        + "Editing an Active issue REMOVES it from public view until an admin approves it again; its votes and petition count are kept. A Rejected issue goes back to the approval queue, and one already awaiting review stays there. "
        + "Editable statuses: Rejected, Submitted, UnderReview, Active. "
        + "Pass expectedUpdatedAt exactly as get_issue returned it. If the issue changed since, nothing is saved and reason is edit_conflict: read it again and re-apply the change. "
        + "Location changes as a unit: pass address, district, latitude and longitude together, or none of them. "
        + "photoUrls can only reorder or remove the issue's current photos; new photos are added in the Civiti app. authorities replaces the whole list. "
        + "A call that would change nothing is refused, because saving always sends the issue back for approval. "
        + "No email is sent to the authorities. Requires civiti.write scope.")]
    public async Task<object> UpdateIssue(
        [Description("Issue id (uuid).")] Guid issueId,
        [Description("The issue's updatedAt exactly as get_issue last returned it. Never substitute another value.")] DateTimeOffset expectedUpdatedAt,
        [Description("New title (max 200 characters). Omit to keep the current one.")] string? title = null,
        [Description("New description (10 to 2000 characters). Omit to keep the current one.")] string? description = null,
        [Description("New category: Infrastructure | Environment | Transportation | PublicServices | Safety | Other. Omit to keep.")] IssueCategory? category = null,
        [Description("New street address (max 500 characters). Pass with district, latitude and longitude, or omit all four.")] string? address = null,
        [Description("New district or sector (max 50 characters). Pass with address, latitude and longitude, or omit all four.")] string? district = null,
        [Description("New GPS latitude, -90 to 90. Pass with address, district and longitude, or omit all four.")] double? latitude = null,
        [Description("New GPS longitude, -180 to 180. Pass with address, district and latitude, or omit all four.")] double? longitude = null,
        [Description("New urgency: Unspecified | Low | Medium | High | Urgent. Omit to keep.")] UrgencyLevel? urgency = null,
        [Description("New desired outcome (max 1000 characters). An empty string clears it; omit to keep.")] string? desiredOutcome = null,
        [Description("New community impact (max 1000 characters). An empty string clears it; omit to keep.")] string? communityImpact = null,
        [Description("The photos to keep, in order, as URLs from get_issue's photos; the first becomes the primary photo. Only the issue's current photo URLs are accepted. An empty list removes every photo; omit to keep them as they are.")] List<string>? photoUrls = null,
        [Description("The complete list of authorities to petition, at most 5. Each entry is either { authorityId } for a listed authority (see list_authorities) or { customName, customEmail }. An empty list removes them all; omit to keep.")] List<IssueAuthorityInput>? authorities = null,
        CancellationToken cancellationToken = default)
    {
        var auth = await citizenContext.ResolveCitizenWriteAsync(cancellationToken);
        if (!auth.Authorized)
        {
            return auth.ErrorPayload;
        }

        // Saving always sends the issue back for approval, so an edit that changes nothing would
        // still take an Active issue off the public site. Refuse it rather than resubmit.
        var anyFieldSupplied = new object?[]
        {
            title, description, category, address, district, latitude, longitude,
            urgency, desiredOutcome, communityImpact, photoUrls, authorities
        }.Any(v => v is not null);
        if (!anyFieldSupplied)
        {
            return ToolInputValidator.InvalidInput(["Nothing to change: pass at least one field to edit."]);
        }

        // Changing the address without the pin (or the reverse) leaves the map and the text
        // describing two different places.
        var locationFieldsSupplied = new object?[] { address, district, latitude, longitude }.Count(v => v is not null);
        if (locationFieldsSupplied is > 0 and < 4)
        {
            return ToolInputValidator.InvalidInput(
                ["Location changes as a unit: pass address, district, latitude and longitude together, or none of them."]);
        }

        // The owner's own issue is visible to them in any status. Someone else's non-public
        // issue reads as missing, which is also what the caller is told.
        IssueDetailResponse? current = await issues.GetIssueByIdAsync(issueId, auth.Context.InternalUserId);
        if (current is null)
        {
            return new { ok = false, reason = "not_found", message = DomainErrors.IssueNotFound };
        }

        if (photoUrls is not null)
        {
            // There is no upload path over MCP, and images are not moderated, so a URL that is not
            // already one of the issue's photos would put arbitrary third-party content on it.
            var currentUrls = current.Photos.Select(p => p.Url).ToHashSet(StringComparer.Ordinal);
            if (photoUrls.Any(url => !currentUrls.Contains(url))
                || photoUrls.Distinct(StringComparer.Ordinal).Count() != photoUrls.Count)
            {
                return ToolInputValidator.InvalidInput(
                    ["photoUrls can only reorder or remove the issue's current photos, each at most once. New photos are added in the Civiti app."]);
            }
        }

        // Start from what is stored, then apply only what the caller sent. The concurrency token
        // is the caller's own: the service rejects the edit if the issue moved on since they read it,
        // so a merge built from fresher data can never be saved over a change they did not see.
        UpdateIssueRequest request = UpdateIssueRequest.FromCurrent(current, expectedUpdatedAt.UtcDateTime);
        if (title is not null) request.Title = title;
        if (description is not null) request.Description = description;
        if (category is not null) request.Category = category;
        if (address is not null) request.Address = address;
        if (district is not null) request.District = district;
        if (latitude is not null) request.Latitude = latitude;
        if (longitude is not null) request.Longitude = longitude;
        if (urgency is not null) request.Urgency = urgency.Value;
        if (desiredOutcome is not null) request.DesiredOutcome = desiredOutcome.Length == 0 ? null : desiredOutcome;
        if (communityImpact is not null) request.CommunityImpact = communityImpact.Length == 0 ? null : communityImpact;
        if (photoUrls is not null) request.PhotoUrls = photoUrls;
        if (authorities is not null) request.Authorities = authorities;

        var invalid = ToolInputValidator.ValidateIssueContent(request);
        if (invalid.Count > 0)
        {
            return ToolInputValidator.InvalidInput(invalid);
        }

        if (request.HasSameContentAs(UpdateIssueRequest.FromCurrent(current, expectedUpdatedAt.UtcDateTime)))
        {
            return ToolInputValidator.InvalidInput(
                ["Nothing would change: every value passed is what the issue already has. Saving anyway would send it back for approval."]);
        }

        UpdateIssueResult result;
        try
        {
            result = await issues.UpdateIssueAsync(issueId, request, auth.Context.SupabaseUserId);
        }
        catch (ContentModerationException ex)
        {
            return new { ok = false, reason = "moderation_rejected", message = ex.Message };
        }

        return result.Outcome switch
        {
            UpdateIssueOutcome.Success => new { ok = true, issue = result.Issue },
            UpdateIssueOutcome.IssueNotFound => Failure("not_found", result.Error),
            UpdateIssueOutcome.UserProfileNotFound => Failure("user_profile_missing", result.Error),
            UpdateIssueOutcome.AccountDeleted => Failure("account_deleted", result.Error),
            UpdateIssueOutcome.NotOwner => Failure("not_owner", "Only the issue's creator can edit it."),
            UpdateIssueOutcome.StatusNotEditable => Failure("not_editable", result.Error),
            UpdateIssueOutcome.ConcurrencyConflict => Failure("edit_conflict",
                "The issue changed since you read it, so nothing was saved. Read it again with get_issue and re-apply the change."),
            UpdateIssueOutcome.ValidationFailed => Failure("invalid_input", result.Error),
            _ => Failure("service_error", result.Error)
        };
    }

    [McpServerTool(Name = "update_issue_status")]
    [Description("Change the status of one of the authenticated user's own issues. Mirrors PUT /api/user/issues/{id}/status. "
        + "Allowed changes: Cancelled from any non-terminal status, Resolved only from Active, and Active only from Resolved (re-opening). "
        + "Cancelled is terminal: a cancelled issue can never be re-opened or edited, so confirm with the user before cancelling. "
        + "Proof photos for a resolution are added in the Civiti app. Requires civiti.write scope.")]
    public async Task<object> UpdateIssueStatus(
        [Description("Issue id (uuid).")] Guid issueId,
        [Description("New status: Cancelled | Resolved | Active.")] IssueStatus status,
        CancellationToken cancellationToken = default)
    {
        var auth = await citizenContext.RequireCitizenWriteAsync(cancellationToken);
        if (!auth.Authorized)
        {
            return auth.ErrorPayload;
        }

        // isAdmin is fixed: an MCP citizen token never carries admin authority over another
        // user's issue, whatever role its holder has in the web app.
        var (success, error) = await issues.UpdateIssueStatusAsync(
            issueId, new UpdateIssueStatusRequest { Status = status }, auth.Context.SupabaseUserId, isAdmin: false);
        if (success)
        {
            return new { ok = true, issueId, status };
        }

        // The service reports failures as DomainErrors constants, so this mirrors the REST
        // endpoint's mapping; anything else is a refused transition whose message says why.
        return error switch
        {
            DomainErrors.IssueNotFound => Failure("not_found", error),
            DomainErrors.UserProfileNotFound => Failure("user_profile_missing", error),
            DomainErrors.AccountDeleted => Failure("account_deleted", error),
            DomainErrors.ChangeOwnIssueStatusOnly => Failure("not_owner", error),
            DomainErrors.IssueStatusConflict => Failure("status_conflict", error),
            _ => Failure("invalid_transition", error)
        };
    }

    [McpServerTool(Name = "vote_on_issue")]
    [Description("Cast or remove the authenticated user's supporter vote on an issue. direction='up' adds the vote (mirrors POST /api/issues/{id}/vote); direction='remove' removes it (mirrors DELETE /api/issues/{id}/vote). Requires civiti.write scope.")]
    public async Task<object> VoteOnIssue(
        [Description("Issue identifier (Guid).")] Guid issueId,
        [Description("'up' to vote in support, 'remove' to retract a previously-cast vote.")] string direction,
        CancellationToken cancellationToken = default)
    {
        var auth = await citizenContext.RequireCitizenWriteAsync(cancellationToken);
        if (!auth.Authorized)
        {
            return auth.ErrorPayload;
        }

        if (string.IsNullOrWhiteSpace(direction) || !ToolInputVocabularies.VoteDirections.Contains(direction))
        {
            return new { ok = false, reason = "invalid_input", message = $"direction must be one of: {string.Join(", ", ToolInputVocabularies.VoteDirections)}." };
        }

        var (success, error) = string.Equals(direction, "up", StringComparison.OrdinalIgnoreCase)
            ? await issues.VoteForIssueAsync(issueId, auth.Context.SupabaseUserId)
            : await issues.RemoveVoteAsync(issueId, auth.Context.SupabaseUserId);
        if (!success)
        {
            return new { ok = false, reason = "service_error", message = error ?? "Vote operation failed." };
        }
        return new { ok = true, issueId, direction = direction.ToLowerInvariant() };
    }

    private static object Failure(string reason, string? message) =>
        new { ok = false, reason, message = message ?? reason };
}
