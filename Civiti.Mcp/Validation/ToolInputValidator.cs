using System.ComponentModel.DataAnnotations;
using Civiti.Application.Requests.Issues;

namespace Civiti.Mcp.Validation;

/// <summary>
/// Runs a request DTO's own DataAnnotations and <see cref="IValidatableObject"/> rules before a
/// tool hands it to a service.
/// <para>
/// Civiti.Api gets this for free: <c>AddValidation()</c> checks every bound body before the
/// handler runs. MCP tools build their request objects by hand, so without this the length,
/// range and count limits declared on <see cref="IssueContentRequest"/> were never checked on
/// the MCP path. The rules stay on the DTOs; this only executes them.
/// </para>
/// </summary>
public static class ToolInputValidator
{
    /// <summary>
    /// Validates an issue body, including each authority entry: the framework validator does
    /// not descend into collections, and <c>AddValidation()</c> does. Returns one
    /// "field: message" line per failure, or an empty list.
    /// </summary>
    public static IReadOnlyList<string> ValidateIssueContent(IssueContentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var errors = Validate(request, prefix: null);
        if (request.Authorities is { } authorities)
        {
            for (var i = 0; i < authorities.Count; i++)
            {
                // The tool schema allows a null element, and the framework validator throws on one.
                if (authorities[i] is null)
                {
                    errors.Add($"authorities[{i}]: an entry is required; remove it or fill it in.");
                    continue;
                }

                errors.AddRange(Validate(authorities[i], prefix: $"authorities[{i}]"));
            }
        }

        return errors;
    }

    /// <summary>Validates any request DTO's own attributes. Returns "field: message" lines, or an empty list.</summary>
    public static IReadOnlyList<string> Validate(object request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Validate(request, prefix: null);
    }

    /// <summary>The structured tool result for a failed validation.</summary>
    public static object InvalidInput(IReadOnlyList<string> errors) => new
    {
        ok = false,
        reason = "invalid_input",
        message = string.Join(" ", errors)
    };

    private static List<string> Validate(object instance, string? prefix)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(instance, new ValidationContext(instance), results, validateAllProperties: true);

        return results
            .Select(r =>
            {
                var member = r.MemberNames.FirstOrDefault();
                var field = (prefix, member) switch
                {
                    (null, null) => null,
                    (null, _) => ToCamelCase(member),
                    (_, null) => prefix,
                    _ => $"{prefix}.{ToCamelCase(member)}"
                };
                return field is null ? r.ErrorMessage ?? "Invalid value." : $"{field}: {r.ErrorMessage}";
            })
            .ToList();
    }

    // Tool parameters are camelCase, so the messages name fields the way the agent sent them.
    private static string ToCamelCase(string name) =>
        string.IsNullOrEmpty(name) || char.IsLower(name[0]) ? name : char.ToLowerInvariant(name[0]) + name[1..];
}
