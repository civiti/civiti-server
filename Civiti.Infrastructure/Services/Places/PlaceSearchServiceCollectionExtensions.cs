using Civiti.Application.Services;

namespace Civiti.Infrastructure.Services.Places;

public static class PlaceSearchServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IPlaceSearch"/>. A singleton, because it holds the whole index in memory.
    /// </summary>
    public static IServiceCollection AddPlaceSearch(this IServiceCollection services)
    {
        services.AddSingleton<OsmPlaceSearch>();
        services.AddSingleton<IPlaceSearch>(provider => provider.GetRequiredService<OsmPlaceSearch>());
        services.AddHostedService<PlaceSearchWarmupService>();
        return services;
    }
}

/// <summary>
/// Loads the places data right after start-up, so the first person to search does not wait for it.
/// A failure is logged and leaves the rest of the API running.
/// </summary>
internal sealed class PlaceSearchWarmupService(OsmPlaceSearch places) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await places.GetIndexAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is PlaceSearchUnavailableException or OperationCanceledException)
        {
            // Already logged by the loader; the next request tries again.
        }
    }
}
