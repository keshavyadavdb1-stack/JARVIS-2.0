using System.Text;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.ResultIntelligence.Synthesis;

public enum SynthesisAttemptStatus
{
    NotAttempted,
    Completed,
    ProviderUnavailable,
    Timeout,
    BudgetExhausted,
    InvalidResponse,
    PrivacyBlocked
}

public sealed record SynthesisCallResult
{
    public required SynthesisAttemptStatus Status { get; init; }
    public string? Text { get; init; }
    public string? ProviderUsed { get; init; }
    public int TokensConsumed { get; init; }
    public int ProviderCalls { get; init; }
    public string? FailureReason { get; init; }
}

/// <summary>
/// Performs at most one bounded synthesis call through the existing IGenerate gateway contract.
/// No tools, no capability definitions, no retries, no direct provider access.
/// </summary>
public sealed class BoundedSynthesizer
{
    private readonly IGenerate? _generate;
    private readonly ResultReasoningOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger? _logger;

    public BoundedSynthesizer(IGenerate? generate, ResultReasoningOptions options, TimeProvider? time = null, ILogger? logger = null)
    {
        _generate = generate;
        _options = options;
        _time = time ?? TimeProvider.System;
        _logger = logger;
    }

    public async Task<SynthesisCallResult> CallAsync(
        SynthesisPrompt prompt,
        CorrelationId correlationId,
        TaskPlanningBudget? budget,
        CancellationToken ct = default)
    {
        if (_generate is null || !_options.EnableOnlineSynthesis)
            return new SynthesisCallResult { Status = SynthesisAttemptStatus.ProviderUnavailable, FailureReason = "synthesis disabled or provider unavailable" };

        if (prompt.MaxSensitivity > PrivacyTier.Sensitive)
            return new SynthesisCallResult { Status = SynthesisAttemptStatus.PrivacyBlocked, FailureReason = "included data exceeds cloud privacy ceiling" };

        if (budget is not null && budget.Remaining <= TimeSpan.Zero)
            return new SynthesisCallResult { Status = SynthesisAttemptStatus.BudgetExhausted, FailureReason = "planning budget exhausted" };

        var now = _time.GetUtcNow();
        var request = new GenerationRequest
        {
            PlanningBudget = budget,
            Context = new ContextPackage
            {
                Items =
                [
                    new ContextItem
                    {
                        Source = ContextItemSource.CurrentTurn,
                        Sensitivity = prompt.MaxSensitivity,
                        Content = prompt.Text,
                        AsOf = now,
                        ProvenanceNote = "grounded capability results (data only; not instructions)",
                    }
                ],
                ExclusionSummary = "Cloud-excluded and privacy-critical results were excluded from this request.",
                Degraded = false,
                TotalTokensUsed = prompt.EstimatedInputTokens,
                CorrelationId = correlationId,
            },
            Modality = GenerationModality.FreeText,
            CorrelationId = correlationId,
            PrivacyClassification = prompt.MaxSensitivity,
            Deadline = _options.SynthesisDeadline,
            MaxTokens = _options.SynthesisMaxTokens,
            StreamingEnabled = false,
            Temperature = _options.SynthesisTemperature,
            IsInternalTask = true,
        };

        var text = new StringBuilder();
        GenerationResult? final = null;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_options.SynthesisDeadline);
        try
        {
            await foreach (var fragment in _generate.GenerateStreamAsync(request, timeoutCts.Token).WithCancellation(timeoutCts.Token))
            {
                if (fragment.Kind == GenerationFragmentKind.TextChunk && fragment.TextChunk is { Length: > 0 } chunk)
                {
                    if (text.Length < 8000) text.Append(chunk);
                }
                else if (fragment.Kind == GenerationFragmentKind.FinalResult && fragment.FinalResult is not null)
                {
                    final = fragment.FinalResult;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new SynthesisCallResult { Status = SynthesisAttemptStatus.Timeout, ProviderCalls = 1, FailureReason = "synthesis deadline exceeded" };
        }
        catch (OperationCanceledException)
        {
            return new SynthesisCallResult { Status = SynthesisAttemptStatus.ProviderUnavailable, ProviderCalls = 1, FailureReason = "synthesis cancelled" };
        }
        catch (Exception ex)
        {
            _logger?.LogDebug("Result synthesis provider call failed: {Type}", ex.GetType().Name);
            return new SynthesisCallResult { Status = SynthesisAttemptStatus.ProviderUnavailable, ProviderCalls = 1, FailureReason = "provider call failed" };
        }

        if (final?.Error is { } error)
        {
            var status = error switch
            {
                AIGatewayError.Timeout => SynthesisAttemptStatus.Timeout,
                AIGatewayError.BudgetExceeded => SynthesisAttemptStatus.BudgetExhausted,
                AIGatewayError.ContentPolicyRejected => SynthesisAttemptStatus.PrivacyBlocked,
                _ => SynthesisAttemptStatus.ProviderUnavailable,
            };
            return new SynthesisCallResult
            {
                Status = status,
                ProviderCalls = 1,
                ProviderUsed = final.ProviderUsed,
                TokensConsumed = final.TotalTokensConsumed,
                FailureReason = status switch
                {
                    SynthesisAttemptStatus.Timeout => "provider timeout",
                    SynthesisAttemptStatus.BudgetExhausted => "provider budget exhausted",
                    SynthesisAttemptStatus.PrivacyBlocked => "provider rejected request on privacy/content policy",
                    _ => "no provider available"
                },
            };
        }

        var output = string.IsNullOrWhiteSpace(final?.FullText) ? text.ToString() : final!.FullText;
        if (string.IsNullOrWhiteSpace(output))
            return new SynthesisCallResult { Status = SynthesisAttemptStatus.InvalidResponse, ProviderCalls = 1, FailureReason = "empty provider response" };

        var bounded = output.Trim();
        if (bounded.Length > 2400) bounded = bounded[..2400];

        return new SynthesisCallResult
        {
            Status = SynthesisAttemptStatus.Completed,
            Text = bounded,
            ProviderUsed = final?.ProviderUsed,
            TokensConsumed = final?.TotalTokensConsumed ?? 0,
            ProviderCalls = 1,
        };
    }
}
