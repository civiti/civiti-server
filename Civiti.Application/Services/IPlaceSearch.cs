using Civiti.Application.Responses.Places;

namespace Civiti.Application.Services;

/// <summary>
/// Address search and sector lookup for București. The implementation runs on data shipped with the
/// server, so what people type and where they are never leaves it.
/// </summary>
public interface IPlaceSearch
{
    public const int DefaultLimit = 5;
    public const int MaxLimit = 10;

    /// <summary>Long enough for a full postal address; anything longer is not something typed into a search box.</summary>
    public const int MaxQueryLength = 120;

    /// <summary>
    /// Suggestions for the text typed so far, best first. Text too short to mean anything, or longer
    /// than <see cref="MaxQueryLength"/>, gives an empty list. A position, when given, moves nearer
    /// results up and chooses between houses with the same number.
    /// </summary>
    /// <exception cref="PlaceSearchUnavailableException">The data could not be loaded.</exception>
    Task<PlaceSuggestionsResponse> SuggestAsync(
        string? query,
        double? latitude = null,
        double? longitude = null,
        int limit = DefaultLimit,
        CancellationToken cancellationToken = default);

    /// <summary>The sector and the address of a point on the map.</summary>
    /// <exception cref="PlaceSearchUnavailableException">The data could not be loaded.</exception>
    Task<PlaceReverseResponse> ReverseAsync(double latitude, double longitude, CancellationToken cancellationToken = default);
}

public sealed class PlaceSearchUnavailableException(Exception innerException)
    : Exception("Address search is temporarily unavailable", innerException);
