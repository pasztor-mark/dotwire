namespace Dotwire.Configuration;

public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    public string Issuer { get; set; } = "";

    public string Audience { get; set; } = "";

    /// <summary>RSA NO LONGER SUPPORTED!</summary>
    public Dictionary<string, string> Keys { get; set; } = new();

    public int ClockSkewSeconds { get; set; } = 30;

    public int MaxTokenLifetimeMinutes { get; set; } = 60;
}
