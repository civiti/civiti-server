using System.Text.Json;
using System.Text.Json.Serialization;

namespace Civiti.Api.Infrastructure.Configuration;

public static class JsonConfiguration
{
    /// <summary>
    /// How the API reads and writes JSON: camelCase names, and enums as camelCase strings (read
    /// case-insensitively). Shared with the endpoint tests, so they see the real wire format.
    /// </summary>
    public static IServiceCollection ConfigureApiJson(this IServiceCollection services) =>
        services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: true));
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            options.SerializerOptions.NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals;
        });
}
