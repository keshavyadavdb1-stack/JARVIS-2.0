using JARVIS.Contracts.Tasks;

namespace JARVIS.Contracts.Interfaces;

/// <summary>Why one AI provider could not serve a request.</summary>
public enum AIProviderFailureKind
{
    Unknown, NotConfigured, CredentialsRejected, RateLimited, QuotaExhausted, ModelUnavailable,
    RequestRejected, Unreachable, TimedOut, IncompleteResponse, ServiceUnavailable
}

/// <summary>
/// One provider's reason, kept from the adapter to the reply. It carries no provider text: an error
/// body can quote part of a key or of the request.
/// </summary>
public sealed record AIProviderFailure(string ProviderId, AIProviderFailureKind Kind)
{
    private const string DirectCommands = " Direct commands still work.";

    public string ProviderName => ProviderId switch
    {
        "groq" => "Groq", "gemini" => "Gemini", "openrouter" => "OpenRouter", "" => "The AI provider", _ => ProviderId
    };

    private string Sentence => Kind switch
    {
        AIProviderFailureKind.CredentialsRejected => $"{ProviderName} rejected the configured credentials. Update the API key in JARVIS setup.",
        AIProviderFailureKind.RateLimited         => $"{ProviderName} is limiting requests right now. Try again in a minute.",
        AIProviderFailureKind.QuotaExhausted      => $"The usage quota or credit of the {ProviderName} account is used up. Check its plan or billing.",
        AIProviderFailureKind.ModelUnavailable    => $"{ProviderName} doesn't offer the configured model or endpoint. Check the AI model in JARVIS's settings.",
        AIProviderFailureKind.RequestRejected     => $"{ProviderName} refused that request.",
        AIProviderFailureKind.TimedOut            => $"{ProviderName} took too long to answer.",
        AIProviderFailureKind.IncompleteResponse  => $"{ProviderName} didn't give a complete answer.",
        AIProviderFailureKind.ServiceUnavailable  => $"{ProviderName} is having problems right now.",
        _                                         => $"{ProviderName} couldn't handle the request."
    };

    /// <summary>One plain explanation of a request that no provider served.</summary>
    public static string Describe(AIGatewayError? error, IReadOnlyList<AIProviderFailure>? failures)
    {
        switch (error)
        {
            case AIGatewayError.BudgetExceeded: return AiTurnBudget.ExhaustedMessage;
            case AIGatewayError.ContentPolicyRejected: return "That request can't be sent to a cloud AI provider." + DirectCommands;
        }
        var tried = failures?.Where(f => f.Kind != AIProviderFailureKind.NotConfigured).Distinct().ToArray() ?? [];
        if (tried.Length > 0)
        {
            var unreachable = tried.Where(f => f.Kind == AIProviderFailureKind.Unreachable).Select(f => f.ProviderName).ToArray();
            var sentences = tried.Where(f => f.Kind != AIProviderFailureKind.Unreachable).Select(f => f.Sentence).ToList();
            if (unreachable.Length > 0)
                sentences.Add($"I couldn't reach {string.Join(" or ", unreachable)}. Check the internet connection.");
            return string.Join(" ", sentences) + DirectCommands;
        }
        if (failures is { Count: > 0 })
            return "No AI provider is set up. Add an API key in JARVIS setup." + DirectCommands;
        return error == AIGatewayError.Timeout
            ? "The AI provider took too long to answer. Please try again." + DirectCommands
            : "No AI provider is available to interpret that request right now." + DirectCommands;
    }
}

/// <summary>What a provider said about an API key, without generating anything.</summary>
public enum ApiKeyCheck
{
    Accepted,
    Rejected,
    /// <summary>The provider could not be asked (offline, busy, timed out). Says nothing about the key.</summary>
    NotChecked
}

/// <summary>Checks a key with the provider it belongs to, through a free, read-only request.</summary>
public interface ICheckApiKey
{
    Task<ApiKeyCheck> CheckAsync(string providerId, string apiKey, CancellationToken ct = default);
}
