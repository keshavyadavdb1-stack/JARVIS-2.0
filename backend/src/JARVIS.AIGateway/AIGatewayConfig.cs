namespace JARVIS.AIGateway;

/// <summary>
/// Configuration for the AI Gateway — loaded from appsettings.json AI section.
///<br/>
/// Configuration precedence (highest to lowest):
///   Trusted environment or deployment overrides, validated profile settings,
///   application settings, then the defaults below.
/// </summary>
public sealed class AIGatewayConfig
{
    public string PreferredProvider  { get; init; } = "groq";
    public string[] FallbackProviders { get; init; } = ["gemini", "openrouter"];
    public int DefaultMaxTokens      { get; init; } = 1024;
    public int MaxInputTokens        { get; init; } = 3000;
    public double Temperature        { get; init; } = 0.7;
    public decimal MaxCostPerTurnUsd { get; init; } = 0.05m;  // 5 cents per turn ceiling
    public bool EnableTokenLogging   { get; init; } = true;

    // Model IDs — override via appsettings if needed
    public string GroqModel        { get; init; } = "openai/gpt-oss-120b";  // Current Groq model (llama-3.3-70b-versatile retired Aug 2026)
    public string GeminiModel      { get; init; } = "gemini-3.8-flash";  // Keep in sync with appsettings.json AI:GeminiModel
    public string OpenRouterModel  { get; init; } = "google/gemini-flash-1.5";
}
