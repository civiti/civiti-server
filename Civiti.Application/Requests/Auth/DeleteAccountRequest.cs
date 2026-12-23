using System.ComponentModel.DataAnnotations;

namespace Civiti.Application.Requests.Auth;

public class DeleteAccountRequest : IValidatableObject
{
    [Required(ErrorMessage = "Field 'confirmation' is required.")]
    public string? Confirmation { get; set; }

    /// <summary>
    /// For people who use Sign in with Apple: the authorization code of a sign-in made just before
    /// this request. The server uses it to end the app's access to their Apple account.
    /// </summary>
    [MaxLength(1000)]
    public string? AppleAuthorizationCode { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!string.IsNullOrWhiteSpace(Confirmation) && Confirmation != "DELETE")
        {
            yield return new ValidationResult(
                "Field 'confirmation' must be exactly \"DELETE\" to proceed.",
                [nameof(Confirmation)]);
        }
    }
}
