using System.Text.Json;
using Civiti.Api.Infrastructure.Constants;
using Civiti.Api.Infrastructure.Extensions;
using Civiti.Api.Infrastructure.Filters;
using Civiti.Application.Requests.Issues;
using Civiti.Application.Responses.Auth;
using Civiti.Application.Responses.Issues;
using Civiti.Application.Services;
using Civiti.Domain.Constants;
using Civiti.Domain.Exceptions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Civiti.Api.Endpoints;

/// <summary>
/// Drafting a report from photos
/// </summary>
public static class PhotoDraftEndpoints
{
    /// <summary>
    /// Maps the photo draft endpoint to the application
    /// </summary>
    public static void MapPhotoDraftEndpoints(this WebApplication app)
    {
        RouteGroupBuilder group = app.MapGroup(ApiRoutes.Issues.Base)
            .WithTags("Issues");

        // POST /api/issues/draft-from-photos
        group.MapPost(ApiRoutes.Issues.DraftFromPhotos, [Authorize] async Task<IResult> (
            IPhotoDraftService draftService,
            IUserService userService,
            HttpContext httpContext) =>
        {
            var supabaseUserId = httpContext.User.GetSupabaseUserId();

            if (string.IsNullOrEmpty(supabaseUserId))
            {
                return Results.Unauthorized();
            }

            // Only the ID, for the limits: a refused request should cost as little as possible.
            Guid? userId;
            try
            {
                userId = await userService.GetUserIdAsync(supabaseUserId, httpContext.RequestAborted);
            }
            catch (AccountDeletedException)
            {
                return Results.Problem(
                    detail: DomainErrors.AccountDeleted,
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Account Deleted");
            }

            if (userId is not { } userProfileId)
            {
                return Results.Unauthorized();
            }

            // Before the body is read, so a user over the limit cannot make the server read more photos.
            if (draftService.CheckBeforeReading(userProfileId) is { } final)
            {
                return ToResult(final);
            }

            (DraftFromPhotosRequest? request, IResult? failure) = await ReadRequestAsync(httpContext);
            if (request == null)
            {
                return failure!;
            }

            var error = PhotoDraftValidator.FindError(request);
            if (error != null)
            {
                return Results.BadRequest(new { error });
            }

            return ToResult(await draftService.CreateDraftAsync(request, userProfileId, httpContext.RequestAborted));
        })
        .WithMetadata(new RequestSizeLimitAttribute(PhotoDraftLimits.MaxRequestBytes))
        .Accepts<DraftFromPhotosRequest>("application/json")
        .AddEndpointFilter<EnsureUserProfileFilter>()
        .WithName("DraftIssueFromPhotos")
        .WithSummary("Draft a report from photos using AI (requires authentication)")
        .WithDescription("""
            Suggests a problem type, category, urgency and texts in Romanian from 1 to 4 photos and an optional note. Nothing is saved: the user checks and changes the draft, then creates the issue as usual.

            Photos are sent inline as base64: JPEG, PNG or WebP, at most 1 MB each after decoding and 6 MB for the whole body. Copies of about 1024 px are enough. No address, district or coordinates are accepted.

            The AI never blocks a report. When it is not available, too slow or gives no usable answer, the response is still 200, with null fields, usedFallback=true and a warning for the user.

            429 carries a code: PHOTO_DRAFT_RATE_LIMITED (3 requests per minute) or PHOTO_DRAFT_DAILY_LIMIT (20 drafts per day, Romanian time). With either one, go on without a draft.
            """)
        .Produces<PhotoDraftResponse>()
        .Produces(400)
        .Produces(401)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status413PayloadTooLarge)
        .Produces(StatusCodes.Status415UnsupportedMediaType)
        .Produces(429);
    }

    /// <summary>
    /// Reads the body here instead of leaving it to parameter binding. Binding answers a body over the
    /// limit with an empty 413 at best, or with a 500 through the error handler where bad requests are
    /// thrown, and it would read up to 6 MB before the account is checked.
    /// </summary>
    private static async Task<(DraftFromPhotosRequest? Request, IResult? Failure)> ReadRequestAsync(HttpContext httpContext)
    {
        if (!httpContext.Request.HasJsonContentType())
        {
            return (null, Results.StatusCode(StatusCodes.Status415UnsupportedMediaType));
        }

        try
        {
            DraftFromPhotosRequest? request = await httpContext.Request.ReadFromJsonAsync<DraftFromPhotosRequest>(httpContext.RequestAborted);
            return request == null ? (null, InvalidBody()) : (request, null);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, Results.Json(
                new { error = "The request is larger than 6 MB" }, statusCode: StatusCodes.Status413PayloadTooLarge));
        }
        catch (TooManyPhotosException ex)
        {
            return (null, Results.BadRequest(new { error = ex.Message }));
        }
        catch (InvalidOperationException)
        {
            // The content type names a charset that .NET does not know.
            return (null, Results.StatusCode(StatusCodes.Status415UnsupportedMediaType));
        }
        catch (Exception ex) when (ex is JsonException or BadHttpRequestException)
        {
            return (null, InvalidBody());
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            // The client is gone: the app cancels a draft when the user changes the photos. Nobody reads this answer, and
            // it is not an error worth logging.
            return (null, Results.StatusCode(StatusCodes.Status499ClientClosedRequest));
        }
    }

    private static IResult InvalidBody() =>
        Results.BadRequest(new { error = "The body must be valid JSON, with the data of each photo as plain base64" });

    private static IResult ToResult(PhotoDraftResult result) => result.LimitReached switch
    {
        PhotoDraftLimit.PerMinute => TooManyRequests(
            "Too many photo drafts in the last minute", ErrorCodes.PhotoDraftRateLimited),
        PhotoDraftLimit.PerDay => TooManyRequests(
            "The daily number of photo drafts is used up", ErrorCodes.PhotoDraftDailyLimit),
        _ => Results.Ok(result.Draft)
    };

    private static IResult TooManyRequests(string error, string code) =>
        Results.Json(new { error, code }, statusCode: StatusCodes.Status429TooManyRequests);
}
