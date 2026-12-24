using System.Diagnostics;
using Civiti.Application.Responses.Places;
using Civiti.Application.Services;

namespace Civiti.Infrastructure.Services.Places;

/// <summary>
/// Address search over OpenStreetMap data embedded in this assembly. The data is loaded once, on the
/// first call or by <see cref="PlaceSearchWarmupService"/>, whichever comes first.
/// </summary>
public sealed class OsmPlaceSearch : IPlaceSearch
{
    private readonly ILogger<OsmPlaceSearch> _logger;
    private readonly Func<PlaceData> _load;
    private readonly Lock _gate = new();
    private Task<PlaceIndex>? _index;

    public OsmPlaceSearch(ILogger<OsmPlaceSearch> logger) : this(logger, PlaceData.LoadEmbedded)
    {
    }

    internal OsmPlaceSearch(ILogger<OsmPlaceSearch> logger, Func<PlaceData> load)
    {
        _logger = logger;
        _load = load;
    }

    public async Task<PlaceSuggestionsResponse> SuggestAsync(
        string? query,
        double? latitude = null,
        double? longitude = null,
        int limit = IPlaceSearch.DefaultLimit,
        CancellationToken cancellationToken = default)
    {
        PlaceSuggestionsResponse response = new() { Attribution = PlaceIndex.Attribution };
        // One letter matches half the city, so it is answered without waiting for the data.
        if (query is null || query.Length > IPlaceSearch.MaxQueryLength || query.Count(char.IsLetterOrDigit) < 2)
        {
            return response;
        }

        PlaceIndex index = await GetIndexAsync(cancellationToken);
        GeoPoint? near = latitude is { } lat && longitude is { } lng ? GeoPoint.From(lat, lng) : null;
        response.Items = index.Suggest(query, near, Math.Clamp(limit, 1, IPlaceSearch.MaxLimit));
        return response;
    }

    public async Task<PlaceReverseResponse> ReverseAsync(
        double latitude, double longitude, CancellationToken cancellationToken = default)
    {
        PlaceIndex index = await GetIndexAsync(cancellationToken);
        return index.Reverse(latitude, longitude);
    }

    internal async Task<PlaceIndex> GetIndexAsync(CancellationToken cancellationToken)
    {
        Task<PlaceIndex> loading;
        lock (_gate)
        {
            // A failed load is tried again by the next request instead of being remembered for good.
            if (_index is null || _index.IsFaulted)
            {
                _index = Task.Run(Load, CancellationToken.None);
            }
            loading = _index;
        }

        try
        {
            return await loading.WaitAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PlaceSearchUnavailableException(ex);
        }
    }

    private PlaceIndex Load()
    {
        try
        {
            var started = Stopwatch.GetTimestamp();
            PlaceData data = _load();
            PlaceIndex index = new(data);
            // The first search is ten times slower while the code is being compiled; better here than for a person.
            index.Suggest("bd unirii 1", null, 1);
            _logger.LogInformation(
                "Places data loaded in {ElapsedMilliseconds} ms: {Streets} streets, {Landmarks} landmarks, OSM data from {OsmTimestamp}",
                (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds, data.Streets.Length, data.Landmarks.Length, data.OsmTimestamp);
            return index;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not load the places data; address search is unavailable");
            throw;
        }
    }
}
