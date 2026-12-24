using Civiti.Api.Infrastructure.Constants;
using Civiti.Domain.Constants;
using Civiti.Domain.Entities;
using Civiti.Application.Mapping;
using Civiti.Application.Responses.Authority;
using Civiti.Application.Services;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Civiti.Api.Endpoints;

/// <summary>
/// Authority management endpoints
/// </summary>
public static class AuthorityEndpoints
{
    /// <summary>
    /// Maps authority-related endpoints to the application
    /// </summary>
    public static void MapAuthorityEndpoints(this WebApplication app)
    {
        RouteGroupBuilder group = app.MapGroup(ApiRoutes.Authorities.Base)
            .WithTags("Authorities");

        // GET /api/authorities - List active authorities with optional filtering (public)
        group.MapGet("/", async (
            IAuthorityService authorityService,
            string? city,
            string? district,
            string? search) =>
        {
            List<AuthorityListResponse> authorities = await authorityService
                .GetActiveAuthoritiesAsync(city, district, search);
            return Results.Ok(authorities);
        })
        .WithName("GetAuthorities")
        .WithSummary("Get list of active authorities with optional filtering")
        .WithDescription("""
            Retrieves active authorities that can be selected when creating an issue.

            Filter options:
            - city: Filter by city name (e.g., 'București', 'Cluj-Napoca')
            - district: Filter by district within city (e.g., 'Sector 1'). When specified with city, returns both district-specific and city-wide authorities.
            - search: Search by authority name (case-insensitive, partial match)

            This is a public endpoint, no authentication required.
            """)
        .Produces<List<AuthorityListResponse>>();

        // GET /api/authorities/suggested - Authorities to suggest for a problem (public)
        // The filters are strings so that a value this version does not know is ignored, not refused.
        group.MapGet(ApiRoutes.Authorities.Suggested, async (
            IAuthorityService authorityService,
            string? district,
            string? problemType,
            string? category) =>
        {
            List<SuggestedAuthorityResponse> authorities = await authorityService.GetSuggestedAuthoritiesAsync(
                district,
                EnumNames.Find<IssueProblemType>(problemType),
                EnumNames.Find<IssueCategory>(category));
            return Results.Ok(authorities);
        })
        .WithName("GetSuggestedAuthorities")
        .WithSummary("Get the authorities to suggest for a problem")
        .WithDescription("""
            Returns at most 5 active authorities for a problem in a sector of Bucharest, in the order to show them. preselected says which ones to select for the user from the start; the user can change the selection.

            - district: The sector, e.g. 'Sector 3'. When missing or unknown, only Primăria Municipiului București is suggested.
            - problemType: illegalParking, abandonedVehicle, pothole, sidewalk, lighting, waste, greenSpace, strayAnimals, illegalConstruction, trafficSign, waterSewer or other.
            - category: An issue category, used only when problemType is missing or unknown.

            Unknown values are ignored and never give an error. The city hall of the sector is always suggested.

            This is a public endpoint, no authentication required.
            """)
        .Produces<List<SuggestedAuthorityResponse>>();

        // GET /api/authorities/{id} - Get authority details (public)
        group.MapGet(ApiRoutes.Authorities.ById, async Task<Results<Ok<AuthorityResponse>, NotFound>> (
            IAuthorityService authorityService,
            Guid id) =>
        {
            AuthorityResponse? authority = await authorityService.GetAuthorityByIdAsync(id);

            return authority == null
                ? TypedResults.NotFound()
                : TypedResults.Ok(authority);
        })
        .WithName("GetAuthorityById")
        .WithSummary("Get authority details by ID")
        .WithDescription("Retrieves detailed information about a specific authority.")
        .Produces<AuthorityResponse>()
        .Produces(404);
    }
}
