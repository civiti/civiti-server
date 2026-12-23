using Civiti.Api.Infrastructure.Constants;
using Civiti.Domain.Constants;
using Civiti.Domain.Exceptions;
using Civiti.Api.Infrastructure.Extensions;
using Civiti.Api.Infrastructure.Filters;
using Civiti.Domain.Entities;
using Civiti.Application.Requests.Issues;
using Civiti.Application.Responses.Auth;
using Civiti.Application.Responses.Common;
using Civiti.Application.Responses.Issues;
using Civiti.Application.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Civiti.Api.Endpoints;

/// <summary>
/// Issue management and tracking endpoints
/// </summary>
public static class IssueEndpoints
{
    /// <summary>
    /// Maps issue-related endpoints to the application
    /// </summary>
    /// <param name="app">The web application to map endpoints to</param>
    public static void MapIssueEndpoints(this WebApplication app)
    {
        RouteGroupBuilder group = app.MapGroup(ApiRoutes.Issues.Base)
            .WithTags("Issues");

        // GET /api/issues
        group.MapGet("/", async (
            IIssueService issueService,
            IUserService userService,
            HttpContext httpContext,
            int? page,
            int? pageSize,
            string? category,
            string? urgency,
            string? status,
            string? district,
            string? address,
            string? sortBy,
            bool? sortDescending) =>
        {
            // Validate pagination parameters
            var actualPage = Math.Max(page ?? 1, 1);
            var actualPageSize = Math.Clamp(pageSize ?? 12, 1, 100);

            GetIssuesRequest request = new()
            {
                Page = actualPage,
                PageSize = actualPageSize,
                District = district,
                Address = address,
                SortBy = sortBy ?? "date",
                SortDescending = sortDescending ?? true
            };

            // Parse category enum
            if (!string.IsNullOrEmpty(category) && Enum.TryParse(category, true, out IssueCategory parsedCategory))
            {
                request.Category = parsedCategory;
            }

            // Parse urgency enum
            if (!string.IsNullOrEmpty(urgency) && Enum.TryParse(urgency, true, out UrgencyLevel parsedUrgency))
            {
                request.Urgency = parsedUrgency;
            }

            // Parse status enum(s) - supports comma-separated values (e.g., "Active,Resolved")
            if (!string.IsNullOrEmpty(status))
            {
                var statusParts = status.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                List<IssueStatus> parsedStatuses = [];

                foreach (var statusPart in statusParts)
                {
                    if (Enum.TryParse(statusPart, true, out IssueStatus parsedStatus))
                    {
                        parsedStatuses.Add(parsedStatus);
                    }
                }

                if (parsedStatuses.Count > 0)
                {
                    request.Statuses = parsedStatuses;
                }
            }

            // Get current user ID if authenticated (for HasVoted field)
            Guid? currentUserId = null;
            var supabaseUserId = httpContext.User.GetSupabaseUserId();
            if (!string.IsNullOrEmpty(supabaseUserId))
            {
                try
                {
                    UserProfileResponse? userProfile = await userService.GetUserProfileAsync(supabaseUserId);
                    currentUserId = userProfile?.Id;
                }
                catch (AccountDeletedException)
                {
                    // Deleted user with a still-valid JWT — treat as unauthenticated
                }
            }

            PagedResult<IssueListResponse> result = await issueService.GetAllIssuesAsync(request, currentUserId);
            return Results.Ok(result);
        })
        .WithName("GetIssues")
        .WithSummary("Get paginated list of approved issues")
        .WithDescription("Retrieves a paginated list of civic issues. By default, returns only Active issues. Use the status filter to include Resolved issues. Supports filtering by category, urgency level, status, district, and address. Results can be sorted by date, popularity (email count), votes, or urgency. Only publicly visible issues are returned. If authenticated, includes HasVoted field indicating if the current user has voted on each issue.")
        .Produces<PagedResult<IssueListResponse>>();

        // GET /api/issues/{id}
        group.MapGet(ApiRoutes.Issues.ById, async Task<Results<Ok<IssueDetailResponse>, NotFound>> (
            IIssueService issueService,
            IUserService userService,
            HttpContext httpContext,
            Guid id) =>
        {
            // Get current user ID if authenticated (for HasVoted field)
            Guid? currentUserId = null;
            var supabaseUserId = httpContext.User.GetSupabaseUserId();
            if (!string.IsNullOrEmpty(supabaseUserId))
            {
                try
                {
                    UserProfileResponse? userProfile = await userService.GetUserProfileAsync(supabaseUserId);
                    currentUserId = userProfile?.Id;
                }
                catch (AccountDeletedException)
                {
                    // Deleted user with a still-valid JWT — treat as unauthenticated
                }
            }

            IssueDetailResponse? issue = await issueService.GetIssueByIdAsync(id, currentUserId);

            return issue == null
                ? TypedResults.NotFound()
                : TypedResults.Ok(issue);
        })
        .WithName("GetIssueById")
        .WithSummary("Get issue details by ID")
        .WithDescription("Retrieves detailed information about a specific issue including full description, location data, photos, email tracking statistics, community votes, and related user information. If authenticated, includes HasVoted field indicating if the current user has voted on this issue. Returns 404 if the issue doesn't exist or hasn't been approved yet.")
        .Produces<IssueDetailResponse>()
        .Produces(404);

        // POST /api/issues — untyped async lambda (matches CommentEndpoints / UserEndpoints
        // pattern) so the BadRequest return shape can be `{ error: "..." }` (anonymous type)
        // alongside TypedResults.Created<CreateIssueResponse> on the success path. The
        // explicit .Produces<>() declarations below carry the OpenAPI contract; the typed
        // lambda return was redundant.
        group.MapPost("/", [Authorize] async (
            IIssueService issueService,
            CreateIssueRequest request,
            HttpContext httpContext) =>
        {
            var supabaseUserId = httpContext.User.GetSupabaseUserId();

            if (string.IsNullOrEmpty(supabaseUserId))
            {
                return Results.Unauthorized();
            }

            try
            {
                CreateIssueResponse result = await issueService.CreateIssueAsync(request, supabaseUserId);
                return TypedResults.Created($"/api/issues/{result.Id}", result);
            }
            catch (AccountDeletedException)
            {
                return TypedResults.Problem(
                    detail: DomainErrors.AccountDeleted,
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Account Deleted");
            }
            catch (ContentModerationException ex)
            {
                // Distinct from the InvalidOperationException catch below so a moderation
                // block never falls through to the generic 400 with a misleading "Issue
                // creation failed" feel — clients see the BlockReason verbatim. Wrapped in
                // { error } via Results.BadRequest (not TypedResults) to match the response
                // shape used by UserEndpoints and CommentEndpoints; clients reading the
                // `error` field across endpoints get a uniform contract.
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex) when (ex.Message is DomainErrors.UserNotFound or DomainErrors.UserProfileNotFound)
            {
                return TypedResults.Problem(
                    detail: ex.Message,
                    statusCode: StatusCodes.Status404NotFound,
                    title: "User Not Found");
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .AddEndpointFilter<EnsureUserProfileFilter>()
        .WithName("CreateIssue")
        .WithSummary("Create a new issue (requires authentication)")
        .WithDescription("Creates a new civic issue report. The issue will be placed in pending status and requires admin approval before becoming publicly visible. Users earn gamification points for creating issues. Rate limited to 10 issues per hour per user to prevent spam.")
        .Produces<CreateIssueResponse>(201)
        .Produces(400)
        .Produces(401)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(404)
        .Produces(429);

        // POST /api/issues/{id}/email-sent
        group.MapPost(ApiRoutes.Issues.EmailSent, async Task<Results<NoContent, BadRequest<string>, NotFound, StatusCodeHttpResult>> (
            IIssueService issueService,
            Guid id,
            HttpContext httpContext) =>
        {
            // Get client IP for rate limiting
            // Note: ForwardedHeaders middleware handles X-Forwarded-For, so RemoteIpAddress is already correct
            string? clientIp = httpContext.Connection.RemoteIpAddress?.ToString();

            var (success, error) = await issueService.IncrementEmailCountAsync(id, clientIp);

            if (!success)
            {
                return error switch
                {
                    DomainErrors.IssueNotFound => TypedResults.NotFound(),
                    IIssueService.RateLimitedError => TypedResults.StatusCode(429),
                    _ => TypedResults.BadRequest(error)
                };
            }

            return TypedResults.NoContent();
        })
        .WithName("ConfirmEmailSent")
        .WithSummary("Confirm that an email was sent about an issue")
        .WithDescription("Increments the email counter for this issue. This is a public endpoint (no authentication required) with rate limiting - each IP can only confirm once per issue per hour to prevent abuse.")
        .Produces(StatusCodes.Status204NoContent)
        .Produces(400)
        .Produces(404)
        .Produces(429);

        // POST /api/issues/enhance-text
        group.MapPost(ApiRoutes.Issues.EnhanceText, [Authorize] async Task<Results<Ok<EnhanceTextResponse>, BadRequest<string>, UnauthorizedHttpResult, ProblemHttpResult, StatusCodeHttpResult>> (
            IClaudeEnhancementService enhancementService,
            IUserService userService,
            EnhanceTextRequest request,
            HttpContext httpContext) =>
        {
            var supabaseUserId = httpContext.User.GetSupabaseUserId();

            if (string.IsNullOrEmpty(supabaseUserId))
            {
                return TypedResults.Unauthorized();
            }

            // Get internal user ID for rate limiting
            UserProfileResponse? userProfile;
            try
            {
                userProfile = await userService.GetUserProfileAsync(supabaseUserId);
            }
            catch (AccountDeletedException)
            {
                return TypedResults.Problem(
                    detail: DomainErrors.AccountDeleted,
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Account Deleted");
            }

            if (userProfile == null)
            {
                return TypedResults.Unauthorized();
            }

            EnhanceTextResponse response = await enhancementService.EnhanceTextAsync(request, userProfile.Id);

            // Return 429 if rate limited (handled atomically in service)
            if (response.IsRateLimited)
            {
                return TypedResults.StatusCode(429);
            }

            return TypedResults.Ok(response);
        })
        .AddEndpointFilter<EnsureUserProfileFilter>()
        .WithName("EnhanceText")
        .WithSummary("Enhance civic issue text using AI (requires authentication)")
        .WithDescription("Uses Claude AI to improve the quality, clarity, and professionalism of civic issue descriptions while preserving all original information. Returns enhanced text in Romanian. If AI enhancement fails, returns the original text with a warning. Rate limited to 10 requests per user per minute.")
        .Produces<EnhanceTextResponse>()
        .Produces(400)
        .Produces(401)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(429);

        // POST /api/issues/{id}/petition-body
        group.MapPost(ApiRoutes.Issues.PetitionBody, [Authorize] async Task<Results<Ok<PetitionBodyResponse>, NotFound, UnauthorizedHttpResult, ProblemHttpResult, StatusCodeHttpResult>> (
            IClaudeEnhancementService enhancementService,
            IIssueService issueService,
            IUserService userService,
            HttpContext httpContext,
            Guid id,
            PetitionBodyOptions? options) =>
        {
            var supabaseUserId = httpContext.User.GetSupabaseUserId();

            if (string.IsNullOrEmpty(supabaseUserId))
            {
                return TypedResults.Unauthorized();
            }

            UserProfileResponse? userProfile;
            try
            {
                userProfile = await userService.GetUserProfileAsync(supabaseUserId);
            }
            catch (AccountDeletedException)
            {
                return TypedResults.Problem(
                    detail: DomainErrors.AccountDeleted,
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Account Deleted");
            }

            if (userProfile == null)
            {
                return TypedResults.Unauthorized();
            }

            // Load the issue server-side (do not trust client-submitted text). Passing the
            // caller's id applies the block-list filter, same as GET /api/issues/{id}.
            IssueDetailResponse? issue = await issueService.GetIssueByIdAsync(id, userProfile.Id);
            if (issue == null)
            {
                return TypedResults.NotFound();
            }

            var request = new PetitionBodyRequest
            {
                IssueId = issue.Id,
                Title = issue.Title,
                Category = issue.Category,
                Address = issue.Address,
                District = issue.District,
                Description = issue.Description,
                DesiredOutcome = issue.DesiredOutcome,
                CommunityImpact = issue.CommunityImpact,
                PhotoCount = issue.Photos.Count,
                Regenerate = options?.Regenerate ?? false
            };

            PetitionBodyResponse response = await enhancementService.GeneratePetitionBodyAsync(request, userProfile.Id);

            if (response.IsRateLimited)
            {
                return TypedResults.StatusCode(429);
            }

            return TypedResults.Ok(response);
        })
        .AddEndpointFilter<EnsureUserProfileFilter>()
        .WithName("GeneratePetitionBody")
        .WithSummary("Compose a ready-to-copy petition email body for an issue (requires authentication)")
        .WithDescription("Uses Claude AI to compose a concise, coherent petition argument (problem → impact → demand), wrapped in the legally-required O.G. 27/2002 scaffold with bracketed placeholders the citizen fills in from their own email client. If AI is unavailable, returns a deterministic but still-compliant body. Rate limited per user per minute.")
        .Produces<PetitionBodyResponse>()
        .Produces(401)
        .Produces(404)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(429);

        // GET /api/issues/{id}/poster
        group.MapGet(ApiRoutes.Issues.Poster, async Task<Results<FileContentHttpResult, NotFound>> (
            IPosterService posterService,
            Guid id) =>
        {
            (byte[] PdfBytes, string FileName)? result = await posterService.GeneratePosterAsync(id);

            if (result == null)
            {
                return TypedResults.NotFound();
            }

            return TypedResults.File(
                result.Value.PdfBytes,
                contentType: "application/pdf",
                fileDownloadName: result.Value.FileName);
        })
        .WithName("GenerateIssuePoster")
        .WithSummary("Generate printable PDF poster with QR code")
        .WithDescription("Generates a printable A4 PDF poster featuring a QR code that links to the specified civic issue. The poster includes the Civiti branding, a large QR code, a Romanian call-to-action, and the issue title. Only available for publicly visible, active issues. No authentication required.")
        .Produces(200, contentType: "application/pdf")
        .Produces(404);

        // POST /api/issues/{id}/vote
        group.MapPost(ApiRoutes.Issues.Vote, [Authorize] async Task<Results<NoContent, BadRequest<string>, NotFound, UnauthorizedHttpResult, ProblemHttpResult>> (
            IIssueService issueService,
            HttpContext httpContext,
            Guid id) =>
        {
            var supabaseUserId = httpContext.User.GetSupabaseUserId();

            if (string.IsNullOrEmpty(supabaseUserId))
            {
                return TypedResults.Unauthorized();
            }

            var (success, error) = await issueService.VoteForIssueAsync(id, supabaseUserId);

            if (!success)
            {
                return error switch
                {
                    DomainErrors.IssueNotFound => TypedResults.NotFound(),
                    DomainErrors.UserNotFound or DomainErrors.UserProfileNotFound => TypedResults.NotFound(),
                    DomainErrors.AccountDeleted => TypedResults.Problem(
                        detail: DomainErrors.AccountDeleted,
                        statusCode: StatusCodes.Status403Forbidden,
                        title: "Account Deleted"),
                    _ => TypedResults.BadRequest(error)
                };
            }

            return TypedResults.NoContent();
        })
        .AddEndpointFilter<EnsureUserProfileFilter>()
        .WithName("VoteForIssue")
        .WithSummary("Vote for an issue (requires authentication)")
        .WithDescription("Registers a community upvote for the specified issue. Users can only vote once per issue and cannot vote on their own issues. Only active issues can be voted on. Awards points to the issue author.")
        .Produces(StatusCodes.Status204NoContent)
        .Produces(400)
        .Produces(401)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(404);

        // DELETE /api/issues/{id}/vote
        group.MapDelete(ApiRoutes.Issues.Vote, [Authorize] async Task<Results<NoContent, BadRequest<string>, NotFound, UnauthorizedHttpResult, ProblemHttpResult>> (
            IIssueService issueService,
            HttpContext httpContext,
            Guid id) =>
        {
            var supabaseUserId = httpContext.User.GetSupabaseUserId();

            if (string.IsNullOrEmpty(supabaseUserId))
            {
                return TypedResults.Unauthorized();
            }

            var (success, error) = await issueService.RemoveVoteAsync(id, supabaseUserId);

            if (!success)
            {
                return error switch
                {
                    DomainErrors.IssueNotFound => TypedResults.NotFound(),
                    DomainErrors.UserNotFound or DomainErrors.UserProfileNotFound => TypedResults.NotFound(),
                    DomainErrors.AccountDeleted => TypedResults.Problem(
                        detail: DomainErrors.AccountDeleted,
                        statusCode: StatusCodes.Status403Forbidden,
                        title: "Account Deleted"),
                    _ => TypedResults.BadRequest(error)
                };
            }

            return TypedResults.NoContent();
        })
        .WithName("RemoveVoteFromIssue")
        .WithSummary("Remove vote from an issue (requires authentication)")
        .WithDescription("Removes a previously registered community upvote from the specified issue. Deducts points from the issue author.")
        .Produces(StatusCodes.Status204NoContent)
        .Produces(400)
        .Produces(401)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(404);
    }
}
