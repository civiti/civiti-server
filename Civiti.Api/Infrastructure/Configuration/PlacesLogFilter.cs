using Civiti.Api.Infrastructure.Constants;
using Serilog.Events;

namespace Civiti.Api.Infrastructure.Configuration;

/// <summary>
/// ASP.NET Core logs the start and the end of every request with its query string. For the places
/// endpoints that is what somebody typed and where they are, so those two events are left out;
/// RequestLoggingMiddleware still logs the request, without the query.
/// </summary>
public static class PlacesLogFilter
{
    public static bool HasPrivateQuery(LogEvent logEvent) =>
        logEvent.Properties.TryGetValue("QueryString", out LogEventPropertyValue? query)
        && query is not ScalarValue { Value: null or "" }
        && logEvent.Properties.TryGetValue("Path", out LogEventPropertyValue? path)
        && path is ScalarValue { Value: string text }
        && text.StartsWith(ApiRoutes.Places.Base, StringComparison.OrdinalIgnoreCase);
}
