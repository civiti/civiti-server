using System.Security.Claims;
using Civiti.Api.Infrastructure.Constants;
using Civiti.Domain.Constants;
using Civiti.Api.Infrastructure.Extensions;
using Civiti.Domain.Entities;
using Civiti.Application.Requests.Admin;
using Civiti.Application.Responses.Admin;
using Civiti.Application.Responses.Common;
using Civiti.Application.Services;

namespace Civiti.Api.Endpoints;

/// <summary>
/// Administrative endpoints for issue moderation and system management
/// </summary>
public static class AdminEndpoints
{
    /// <summary>
    /// Maps admin-related endpoints to the application
    /// </summary>
    /// <param name="app">The web application to map endpoints to</param>
    /// <remarks>
    /// All endpoints in this group require admin authentication and authorization.
    /// Admin role is validated through JWT claims.
    /// </remarks>
    public static void MapAdminEndpoints(this WebApplication app)
    {
        RouteGroupBuilder group = app.MapGroup(ApiRoutes.Admin.Base)
            .WithTags("Admin")
            .RequireAuthorization(AuthorizationPolicies.AdminOnly);

        // GET /api/admin/pending-issues
        group.MapGet(ApiRoutes.Admin.PendingIssues, async (
            IAdminService adminService,
            int page = 1,
            int pageSize = 20,
            string? category = null,
            string? urgency = null,
            string? searchTerm = null,
            DateTime? submittedAfter = null,
            DateTime? submittedBefore = null,
            string sortBy = "CreatedAt",
            bool sortDescending = true) =>
        {
            // Validate pagination parameters
            var actualPage = Math.Max(page, 1);
            var actualPageSize = Math.Clamp(pageSize, 1, 100);

            GetPendingIssuesRequest request = new()
            {
                Page = actualPage,
                PageSize = actualPageSize,
                SearchTerm = searchTerm,
                SubmittedAfter = submittedAfter,
                SubmittedBefore = submittedBefore,
                SortBy = sortBy,
                SortDescending = sortDescending
            };

            if (!string.IsNullOrEmpty(category) && Enum.TryParse(category, out IssueCategory categoryEnum))
            {
                request.Category = categoryEnum;
            }

            if (!string.IsNullOrEmpty(urgency) && Enum.TryParse(urgency, out UrgencyLevel urgencyEnum))
            {
                request.Urgency = urgencyEnum;
            }

            PagedResult<AdminIssueResponse> result = await adminService.GetPendingIssuesAsync(request);
            return Results.Ok(result);
        })
        .WithName("GetPendingIssues")
        .WithSummary("Get issues pending admin review")
        .WithDescription("Retrieves a paginated list of issues awaiting admin approval. Supports advanced filtering by category, urgency, date range, and search terms. This endpoint is critical for the moderation workflow and only accessible to administrators.")
        .Produces<PagedResult<AdminIssueResponse>>()
        .Produces(StatusCodes.Status401Unauthorized)
        .Produces(StatusCodes.Status403Forbidden);

        // GET /api/admin/issues/{id}
        group.MapGet(ApiRoutes.Admin.IssueById, async (
            Guid id,
            IAdminService adminService) =>
        {
            AdminIssueDetailResponse? issue = await adminService.GetIssueDetailsForAdminAsync(id);
            return issue == null 
                ? Results.NotFound(new { message = DomainErrors.IssueNotFound })
                : Results.Ok(issue);
        })
        .WithName("GetIssueDetailsForAdmin")
        .WithSummary("Get detailed issue information for admin review")
        .WithDescription("Retrieves comprehensive issue details including user information, full content, photos, and moderation history. This provides all information needed for admins to make informed moderation decisions.")
        .Produces<AdminIssueDetailResponse>()
        .Produces(StatusCodes.Status401Unauthorized)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound);

        // PUT /api/admin/issues/{id}/approve
        group.MapPut(ApiRoutes.Admin.Approve, async (
            Guid id,
            ApproveIssueRequest request,
            IAdminService adminService,
            ClaimsPrincipal user) =>
        {
            var adminUserId = user.GetSupabaseUserId()
                ?? throw new UnauthorizedAccessException("Admin user ID not found");

            IssueActionResponse result = await adminService.ApproveIssueAsync(id, request, adminUserId);
            return result.Success 
                ? Results.Ok(result)
                : Results.BadRequest(result);
        })
        .WithName("ApproveIssue")
        .WithSummary("Approve an issue")
        .Produces<IssueActionResponse>()
        .Produces<IssueActionResponse>(StatusCodes.Status400BadRequest);

        // PUT /api/admin/issues/{id}/reject
        group.MapPut(ApiRoutes.Admin.Reject, async (
            Guid id,
            RejectIssueRequest request,
            IAdminService adminService,
            ClaimsPrincipal user) =>
        {
            var adminUserId = user.GetSupabaseUserId()
                ?? throw new UnauthorizedAccessException("Admin user ID not found");

            IssueActionResponse result = await adminService.RejectIssueAsync(id, request, adminUserId);
            return result.Success 
                ? Results.Ok(result)
                : Results.BadRequest(result);
        })
        .WithName("RejectIssue")
        .WithSummary("Reject an issue with reason")
        .Produces<IssueActionResponse>()
        .Produces<IssueActionResponse>(StatusCodes.Status400BadRequest);

        // PUT /api/admin/issues/{id}/request-changes
        group.MapPut(ApiRoutes.Admin.RequestChanges, async (
            Guid id,
            RequestChangesRequest request,
            IAdminService adminService,
            ClaimsPrincipal user) =>
        {
            var adminUserId = user.GetSupabaseUserId()
                ?? throw new UnauthorizedAccessException("Admin user ID not found");

            IssueActionResponse result = await adminService.RequestChangesAsync(id, request, adminUserId);
            return result.Success 
                ? Results.Ok(result)
                : Results.BadRequest(result);
        })
        .WithName("RequestChanges")
        .WithSummary("Request changes on an issue")
        .Produces<IssueActionResponse>()
        .Produces<IssueActionResponse>(StatusCodes.Status400BadRequest);

        // GET /api/admin/statistics
        group.MapGet(ApiRoutes.Admin.Statistics, async (
            IAdminService adminService,
            string period = "30d") =>
        {
            AdminStatisticsResponse stats = await adminService.GetStatisticsAsync(period);
            return Results.Ok(stats);
        })
        .WithName("GetAdminStatistics")
        .WithSummary("Get admin dashboard statistics")
        .Produces<AdminStatisticsResponse>();

        // POST /api/admin/bulk-approve
        group.MapPost(ApiRoutes.Admin.BulkApprove, async (
            BulkApproveRequest request,
            IAdminService adminService,
            ClaimsPrincipal user) =>
        {
            var adminUserId = user.GetSupabaseUserId()
                ?? throw new UnauthorizedAccessException("Admin user ID not found");

            BulkApproveResponse result = await adminService.BulkApproveIssuesAsync(request, adminUserId);
            return Results.Ok(result);
        })
        .WithName("BulkApproveIssues")
        .WithSummary("Bulk approve multiple issues")
        .Produces<BulkApproveResponse>();

        // GET /api/admin/moderation-stats
        group.MapGet(ApiRoutes.Admin.ModerationStats, async (
            IAdminService adminService,
            ClaimsPrincipal user) =>
        {
            var adminUserId = user.GetSupabaseUserId()
                ?? throw new UnauthorizedAccessException("Admin user ID not found");

            GetModerationStatsResponse stats = await adminService.GetModerationStatsAsync(adminUserId);
            return Results.Ok(stats);
        })
        .WithName("GetModerationStats")
        .WithSummary("Get moderation statistics for the current admin")
        .Produces<GetModerationStatsResponse>();

        // GET /api/admin/actions
        group.MapGet(ApiRoutes.Admin.Actions, async (
            IAdminService adminService,
            int page = 1,
            int pageSize = 50,
            Guid? issueId = null,
            Guid? adminUserId = null,
            string? actionType = null,
            DateTime? startDate = null,
            DateTime? endDate = null,
            string sortBy = "CreatedAt",
            bool sortDescending = true) =>
        {
            // Validate pagination parameters
            var actualPage = Math.Max(page, 1);
            var actualPageSize = Math.Clamp(pageSize, 1, 100);

            GetAdminActionsRequest request = new()
            {
                Page = actualPage,
                PageSize = actualPageSize,
                IssueId = issueId,
                AdminUserId = adminUserId,
                StartDate = startDate,
                EndDate = endDate,
                SortBy = sortBy,
                SortDescending = sortDescending
            };

            if (!string.IsNullOrEmpty(actionType) && Enum.TryParse(actionType, out AdminActionType actionTypeEnum))
            {
                request.ActionType = actionTypeEnum;
            }

            PagedResult<AdminActionResponse> result = await adminService.GetAdminActionsAsync(request);
            return Results.Ok(result);
        })
        .WithName("GetAdminActions")
        .WithSummary("Get admin action audit log")
        .Produces<PagedResult<AdminActionResponse>>();

        // GET /api/admin/users/{supabaseUserId}/mcp-admin-access
        group.MapGet(ApiRoutes.Admin.McpAdminAccess, async (
            string supabaseUserId,
            IMcpAdminAccessService accessService,
            CancellationToken cancellationToken) =>
        {
            bool? enabled = await accessService.GetAsync(supabaseUserId, cancellationToken);
            return enabled is null
                ? Results.NotFound(new { error = DomainErrors.UserProfileNotFound })
                : Results.Ok(new { enabled });
        })
        .WithName("GetMcpAdminAccess")
        .WithSummary("Show whether a user may use the admin tools on Civiti MCP")
        .Produces(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        // PUT /api/admin/users/{supabaseUserId}/mcp-admin-access
        group.MapPut(ApiRoutes.Admin.McpAdminAccess, async (
            string supabaseUserId,
            SetMcpAdminAccessRequest request,
            IMcpAdminAccessService accessService,
            ClaimsPrincipal user,
            CancellationToken cancellationToken) =>
        {
            var actorId = user.GetSupabaseUserId();
            if (string.IsNullOrEmpty(actorId))
            {
                return Results.Unauthorized();
            }

            McpAdminAccessChange change = await accessService.SetAsync(
                actorId, supabaseUserId, request.Enabled!.Value, cancellationToken);

            return change.Outcome switch
            {
                McpAdminAccessChangeOutcome.Success =>
                    Results.Ok(new
                    {
                        enabled = change.Enabled,
                        revokedSessions = change.RevokedSessions,
                        revokedAuthorizations = change.RevokedAuthorizations
                    }),
                McpAdminAccessChangeOutcome.TargetNotFound =>
                    Results.NotFound(new { error = DomainErrors.UserProfileNotFound }),
                McpAdminAccessChangeOutcome.CannotEnableForAnotherUser => Results.Problem(
                    detail: "An admin can switch MCP admin access on only for themselves. Switching it off works for anyone.",
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Forbidden"),
                _ => Results.Problem(
                    detail: DomainErrors.UserProfileNotFound,
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Forbidden")
            };
        })
        .WithName("SetMcpAdminAccess")
        .WithSummary("Switch a user's access to the admin tools on Civiti MCP")
        .WithDescription(
            "Opt-in for agent-driven moderation through Civiti MCP (Civiti.Mcp/docs/auth-design.md §9.1). "
            + "An admin can switch it on only for themselves. Any admin can switch anyone's off, which also revokes "
            + "every active admin-scoped MCP session that user holds. Switching it on from off first revokes the same, "
            + "and the MCP admin tools then refuse any admin token issued before the switch-on, so every admin "
            + "connection made earlier stops working at once; connect again afterwards. Switching it on when it is "
            + "already on changes nothing. The MCP admin tools read this value on every call, "
            + "so switching it off takes effect on the next call even for an access token that is still valid.")
        .Produces(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound);
    }
}
