namespace Civiti.Infrastructure.Configuration;

public class AppleSignInConfiguration
{
    /// <summary>The iOS app's bundle ID. Codes from native sign-ins are issued to it.</summary>
    public const string DefaultClientId = "com.sorvas.civiti";

    public string? TeamId { get; set; }
    public string? KeyId { get; set; }

    /// <summary>The .p8 key file from the Apple developer account, base64-encoded.</summary>
    public string? PrivateKey { get; set; }

    public string ClientId { get; set; } = DefaultClientId;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(TeamId) && !string.IsNullOrWhiteSpace(KeyId) && !string.IsNullOrWhiteSpace(PrivateKey);
}
