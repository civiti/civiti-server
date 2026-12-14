using System.Reflection;
using System.Security.Claims;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Civiti.Mcp.Authorization;

/// <summary>
/// Marks a tool class whose tools are admin tools: hidden from <c>tools/list</c> for callers
/// without an admin scope. Visibility only — every admin tool still calls
/// <see cref="IMcpAdminContext"/>, which is what decides whether a call runs.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class McpAdminToolsAttribute : Attribute;

/// <summary>
/// Removes admin tools from <c>tools/list</c> unless the token carries <c>civiti.admin.read</c> or
/// <c>civiti.admin.write</c>. Citizens and the anonymous mount then never see tools they could not
/// call, and an agent is not invited to try them.
/// <para>
/// The SDK's own <c>[Authorize]</c> filtering is not used: on a call it throws a JSON-RPC error
/// instead of the structured <c>{ok: false}</c> result, so it would be a second gate with a
/// different contract. Here the scope is the only thing checked, with no database read on a list
/// request.
/// </para>
/// <para>
/// A null principal is an anonymous caller: the SDK attaches the user to a message only when the
/// request is authenticated, so that is what <c>/mcp/public</c> looks like. It gets no admin tools.
/// An admin always arrives authenticated, because <c>/mcp</c> requires it.
/// </para>
/// </summary>
public static class McpAdminToolVisibility
{
    /// <summary>Names of every tool declared on a <see cref="McpAdminToolsAttribute"/> class.</summary>
    public static readonly IReadOnlySet<string> AdminToolNames = typeof(McpAdminToolVisibility).Assembly
        .GetTypes()
        .Where(t => t.GetCustomAttribute<McpAdminToolsAttribute>() is not null)
        .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name)
        .OfType<string>()
        .ToHashSet(StringComparer.Ordinal);

    public static McpRequestHandler<ListToolsRequestParams, ListToolsResult> Filter(
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) =>
        async (context, cancellationToken) =>
        {
            ListToolsResult result = await next(context, cancellationToken);
            result.Tools = Visible(result.Tools, context.User);
            return result;
        };

    /// <summary>The tools a caller may see. Public for tests.</summary>
    public static IList<Tool> Visible(IList<Tool> tools, ClaimsPrincipal? user) =>
        user is not null && HasAdminScope(user)
            ? tools
            : tools.Where(tool => !AdminToolNames.Contains(tool.Name)).ToList();

    public static bool HasAdminScope(ClaimsPrincipal user) =>
        user.HasCivitiScope(McpAdminContext.AdminReadScope) || user.HasCivitiScope(McpAdminContext.AdminWriteScope);
}
