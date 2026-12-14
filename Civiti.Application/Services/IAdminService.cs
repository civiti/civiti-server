using Civiti.Application.Requests.Admin;
using Civiti.Application.Responses.Admin;
using Civiti.Application.Responses.Common;

namespace Civiti.Application.Services;

public interface IAdminService
{
    Task<PagedResult<AdminIssueResponse>> GetPendingIssuesAsync(GetPendingIssuesRequest request);
    Task<AdminIssueDetailResponse?> GetIssueDetailsForAdminAsync(Guid issueId);
    Task<IssueActionResponse> ApproveIssueAsync(Guid issueId, ApproveIssueRequest request, string adminUserId, AdminActionOriginInfo? origin = null);
    Task<IssueActionResponse> RejectIssueAsync(Guid issueId, RejectIssueRequest request, string adminUserId, AdminActionOriginInfo? origin = null);
    Task<IssueActionResponse> RequestChangesAsync(Guid issueId, RequestChangesRequest request, string adminUserId, AdminActionOriginInfo? origin = null);
    Task<AdminStatisticsResponse> GetStatisticsAsync(string period = "30d");
    Task<BulkApproveResponse> BulkApproveIssuesAsync(BulkApproveRequest request, string adminUserId);
    Task<GetModerationStatsResponse> GetModerationStatsAsync(string adminUserId);
    Task<PagedResult<AdminActionResponse>> GetAdminActionsAsync(GetAdminActionsRequest request);
}

/// <summary>
/// Where a moderation decision came from, when not the web admin. Recorded as an
/// <c>AdminActionOrigins</c> row next to the <c>AdminAction</c> it describes.
/// <para>
/// A method parameter rather than a request property on purpose: request bodies are bound from
/// REST callers, and an audit trail a caller can write into is not an audit trail.
/// </para>
/// </summary>
/// <param name="Source"><c>mcp</c>.</param>
/// <param name="ClientId">The OAuth client that carried out the decision, when known.</param>
/// <param name="PendingActionId">The confirmed MCP proposal.</param>
public sealed record AdminActionOriginInfo(string Source, string? ClientId, Guid? PendingActionId);
