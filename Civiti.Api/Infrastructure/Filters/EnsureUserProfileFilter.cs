using Civiti.Api.Infrastructure.Extensions;
using Civiti.Application.Services;
using Civiti.Domain.Exceptions;

namespace Civiti.Api.Infrastructure.Filters;

/// <summary>
/// Creates the caller's profile when it does not exist yet, as GET /api/user/profile does.
/// Someone who signs in with Google or Apple gets a profile only once a client asks for it, so
/// without this their first issue, vote or comment fails with "User profile not found".
/// </summary>
public sealed class EnsureUserProfileFilter(IUserService userService) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        HttpContext httpContext = context.HttpContext;
        var supabaseUserId = httpContext.User.GetSupabaseUserId();
        var email = httpContext.User.GetEmail();

        if (!string.IsNullOrEmpty(supabaseUserId) && !string.IsNullOrEmpty(email))
        {
            try
            {
                if (await userService.GetUserIdAsync(supabaseUserId, httpContext.RequestAborted) == null)
                {
                    await userService.GetOrCreateUserProfileAsync(
                        supabaseUserId,
                        email,
                        httpContext.User.GetDisplayName(email),
                        httpContext.User.GetPhotoUrl(),
                        httpContext.User.GetSignupMetadata());
                }
            }
            catch (AccountDeletedException)
            {
                // Left to the endpoint, which already answers for deleted accounts.
            }
        }

        return await next(context);
    }
}
