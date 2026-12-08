namespace Dotwire.Configuration;

public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    public string Issuer { get; set; } = "";

    public string Audience { get; set; } = "";

    /// <summary>SLH-DSA public keys (SPKI PEM) by <c>kid</c>; the key's variant fixes the accepted <c>alg</c>.</summary>
    public Dictionary<string, string> Keys { get; set; } = new();

    public int ClockSkewSeconds { get; set; } = 30;

    public int MaxTokenLifetimeMinutes { get; set; } = 60;

    public string? TicketSecret { get; set; }

    public bool AllowTokenConnects { get; set; }
}
