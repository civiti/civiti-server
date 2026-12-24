using Civiti.Api.Infrastructure.Constants;
using Civiti.Application.Responses.Places;
using Civiti.Application.Services;

namespace Civiti.Api.Endpoints;

/// <summary>
/// Address search and sector lookup endpoints
/// </summary>
public static class PlacesEndpoints
{
    /// <summary>
    /// Maps address search and sector lookup endpoints to the application
    /// </summary>
    public static void MapPlacesEndpoints(this WebApplication app)
    {
        // Signed-in users only, but without EnsureUserProfileFilter: this is called on every pause in
        // typing and does not need the database.
        RouteGroupBuilder group = app.MapGroup(ApiRoutes.Places.Base)
            .WithTags("Places")
            .RequireAuthorization();

        // GET /api/places/suggest - Suggestions for a partly typed address
        group.MapGet(ApiRoutes.Places.Suggest, async (
            IPlaceSearch places,
            CancellationToken cancellationToken,
            string? q,
            double? lat,
            double? lng,
            int? limit) =>
        {
            if (q?.Length > IPlaceSearch.MaxQueryLength)
            {
                return Results.BadRequest(new { error = $"q must be at most {IPlaceSearch.MaxQueryLength} characters" });
            }
            if ((lat is not null || lng is not null) && !IsPosition(lat, lng))
            {
                return Results.BadRequest(new { error = InvalidPosition });
            }

            return await AnswerAsync(() => places.SuggestAsync(
                q, lat, lng, Math.Clamp(limit ?? IPlaceSearch.DefaultLimit, 1, IPlaceSearch.MaxLimit), cancellationToken));
        })
        .WithName("SuggestPlaces")
        .WithSummary("Suggest addresses, streets and landmarks in București")
        .WithDescription("""
            Returns suggestions for a partly typed address, best first. Made to be called while the user types.

            Query parameters:
            - q: The text typed so far, at most 120 characters. Diacritics, capitals, word order and common abbreviations do not matter. Fewer than 2 letters or digits give an empty list.
            - lat, lng: Optional position (e.g., the pin). Nearer results move up, and of a house number that exists twice on a street the nearer one is taken; give both or neither.
            - limit: Number of suggestions, 1 to 10 (default: 5). Values outside the range are moved to its ends.

            Each suggestion has a kind: 'address' (street and number), 'street' (the position is the middle of the street) or 'place' (landmark).
            isExact is false when the position may be off, e.g. a house number that is not in the map data or is in it in two places far apart: let the user check the pin.
            Show the attribution wherever the suggestions are shown.
            """)
        .Produces<PlaceSuggestionsResponse>()
        .Produces(400)
        .Produces(401)
        .Produces(503);

        // GET /api/places/reverse - Sector and address of a point
        group.MapGet(ApiRoutes.Places.Reverse, async (
            IPlaceSearch places,
            CancellationToken cancellationToken,
            double? lat,
            double? lng) =>
        {
            if (!IsPosition(lat, lng))
            {
                return Results.BadRequest(new { error = InvalidPosition });
            }

            return await AnswerAsync(() => places.ReverseAsync(lat!.Value, lng!.Value, cancellationToken));
        })
        .WithName("ReversePlace")
        .WithSummary("Get the sector and address of a point on the map")
        .WithDescription("""
            Returns the sector a point is in, from the official ANCPI borders, and its address: the street the point is on and the nearest number on that street.

            - Outside the six sectors inServiceArea is false and there is no district or address.
            - street and houseNumber are null when the point is in a park, cemetery or lake; the address is then its name.
            - nearDistrictBorder is true when another sector is within about 30 m; nearbyDistricts lists those sectors, so the user can be asked.
            Show the attribution wherever the address is shown.
            """)
        .Produces<PlaceReverseResponse>()
        .Produces(400)
        .Produces(401)
        .Produces(503);
    }

    private const string InvalidPosition =
        "lat and lng must be given together, lat between -90 and 90 and lng between -180 and 180";

    // NaN fails every comparison and infinity is out of range, so neither needs a check of its own.
    private static bool IsPosition(double? lat, double? lng) => lat is >= -90 and <= 90 && lng is >= -180 and <= 180;

    private static async Task<IResult> AnswerAsync<T>(Func<Task<T>> search)
    {
        try
        {
            return Results.Ok(await search());
        }
        catch (PlaceSearchUnavailableException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
