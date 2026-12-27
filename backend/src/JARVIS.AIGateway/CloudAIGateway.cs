using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using JARVIS.AIGateway.Providers;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using Microsoft.Extensions.Logging;

namespace JARVIS.AIGateway;

/// <summary>
/// IFC-AG-01 IGenerate + IFC-AG-02 IProviderHealth + IFC-AG-03 IProposePlan
///
/// Orchestrates provider selection, circuit-breaker routing, streaming, and fallback.
/// Interface Spec §2.8.
///
/// Provider selection order (configurable via appsettings):
///   1. Preferred provider (default: groq)
///   2. First available fallback (default: gemini, then openrouter)
///
/// INVARIANT: Provider selected must support the privacy tier of the context package.
///            CloudExcluded / PrivacyCritical items are NEVER sent to any cloud provider.
///            That filtering is the ContextService's job (IFC-CS-01) — we double-check here.
///
/// INVARIANT: Cost ceiling — if the estimated cost of a request exceeds the configured
///            per-turn limit, the request is rejected with AllProvidersUnavailable.
///
/// INVARIANT: If ALL providers are in Open circuit state, return AllProvidersUnavailable.
///            The shell shows the stub message in that case.
/// </summary>
public sealed class CloudAIGateway : IGenerate, IProposePlan, IProviderHealth
{
    private const string JarvisSystemPrompt =
        """
        You are JARVIS, a Windows AI assistant. JARVIS's capability system controls the
        computer (volume, brightness, power, files, folders, applications, search); you
        classify, plan and converse for it.
        When responding to structured requests, respond in JSON format as instructed.

        TRUTHFULNESS (always):
        - In a free-text reply you have NOT executed anything and have NO live system data.
        - Never claim an action was performed ("Done", "Opened ...", "I'll remember that")
          and never invent results or measurements (CPU %, battery, files found, IPs).
        - If the user asks for an action or a live reading, say briefly that it was not run
          and only suggest commands supported by an available capability. You can adjust the system
          volume but cannot retrieve its current level. Explain this limitation for volume readings.
        - Only a completed memory lookup establishes whether a personal fact is saved. If a lookup
          was unavailable, say you could not check.
        - Be concise; answer questions and chat normally.
        - Command phrasing help: "open downloads" opens a folder, "find invoice.pdf" searches
          files, "open chrome" launches an app; adding "folder", "file" or "app" disambiguates.

        Actions are carried out only by JARVIS's capabilities, never by your reply text.
        """;

    // Internal, machine-read tasks put every instruction in their own prompt; the persona
    // above would only add ~350 input tokens per call without changing the output.
    private const string InternalTaskSystemPrompt =
        """
        You are an internal component of JARVIS, a Windows assistant. You do not execute
        anything. Follow the instructions in the user message exactly and reply only in the
        format it asks for (JSON when JSON is requested), with no extra text.
        """;

    private readonly IReadOnlyList<(IProviderAdapter Adapter, CircuitBreaker Breaker)> _providers;
    private readonly ISecretsAdapter _secrets;
    private readonly IEventBus _eventBus;
    private readonly ILogger<CloudAIGateway> _logger;
    private readonly AIGatewayConfig _config;

    public CloudAIGateway(
        IReadOnlyList<(IProviderAdapter, CircuitBreaker)> providers,
        ISecretsAdapter secrets,
        IEventBus eventBus,
        ILogger<CloudAIGateway> logger,
        AIGatewayConfig config)
    {
        _providers = providers;
        _secrets   = secrets;
        _eventBus  = eventBus;
        _logger    = logger;
        _config    = config;
    }

    // ── IFC-AG-01 IGenerate ───────────────────────────────────────────────────

    public IAsyncEnumerable<GenerationFragment> GenerateStreamAsync(
        GenerationRequest request, CancellationToken cancellationToken = default) =>
        EndWithTimeoutResult(request, GenerateAsync(request, null, cancellationToken), cancellationToken);

    /// <summary>
    /// F2: when the request's own deadline (not the caller) ends generation, finish with a
    /// Timeout result carrying any text produced so far instead of throwing a cancellation
    /// the caller never asked for. Planning callers keep their existing cancellation contract.
    /// </summary>
    private async IAsyncEnumerable<GenerationFragment> EndWithTimeoutResult(
        GenerationRequest request, IAsyncEnumerable<GenerationFragment> inner,
        [EnumeratorCancellation] CancellationToken callerToken)
    {
        var text = new StringBuilder();
        await using var e = inner.GetAsyncEnumerator(callerToken);
        while (true)
        {
            var timedOut = false;
            try
            {
                if (!await e.MoveNextAsync()) yield break;
            }
            catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && request.PlanningBudget is null)
            {
                timedOut = true;
            }

            if (timedOut)
            {
                _logger.LogWarning("[AIGateway] Request {Corr} exceeded its {Deadline} deadline", request.CorrelationId, request.Deadline);
                yield return new GenerationFragment
                {
                    Kind = GenerationFragmentKind.FinalResult,
                    FinalResult = new GenerationResult
                    {
                        FullText            = text.ToString(),
                        ProviderUsed        = string.Empty,
                        TotalTokensConsumed = EstimateTokens(text.ToString()),
                        Error               = AIGatewayError.Timeout
                    }
                };
                yield break;
            }

            if (e.Current is { Kind: GenerationFragmentKind.TextChunk, TextChunk: { } chunk })
                text.Append(chunk);
            yield return e.Current;
        }
    }

    private async IAsyncEnumerable<GenerationFragment> GenerateAsync(
        GenerationRequest request, Func<string, bool>? acceptProposal,
        [EnumeratorCancellation] CancellationToken callerToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        // F2: every request is bounded by its Deadline (previously only planning requests were;
        // a chat reply that stalled after its headers had no limit at all).
        TimeSpan? timeLimit;
        {
            var remaining = request.PlanningBudget?.Remaining ?? request.Deadline;
            var timeout = remaining < request.Deadline ? remaining : request.Deadline;
            timeLimit = timeout;
            if (timeout > TimeSpan.Zero)
                deadline.CancelAfter(timeout);
            else
                deadline.Cancel();
        }
        TimeSpan? RemainingTime() => timeLimit - System.Diagnostics.Stopwatch.GetElapsedTime(started);
        var cancellationToken = deadline.Token;
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Context.Items.Any(item => item.Source == ContextItemSource.CurrentTurn &&
            item.Sensitivity > PrivacyTier.Sensitive))
        {
            yield return ErrorFragment(AIGatewayError.ContentPolicyRejected, "The request cannot be sent to a cloud provider.");
            yield break;
        }

        if ((request.MaxTokens ?? _config.DefaultMaxTokens) <= 0)
        {
            yield return ErrorFragment(AIGatewayError.Unknown, "The requested output token limit must be positive.");
            yield break;
        }

        var turnBudget = AiTurnBudget.Current ?? new AiTurnBudget();
        // Build the prompt from the context package
        var (systemPrompt, userMessage) = BuildPrompt(request);

        string? fallbackReason = null;
        string? usedProvider   = null;
        var fullResponse       = new StringBuilder();
        var stream             = new StreamState();

        foreach (var (adapter, breaker) in GetOrderedProviders(request))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!breaker.IsAllowed())
            {
                _logger.LogDebug("[AIGateway] {Provider} circuit is open — skipping", adapter.ProviderId);
                stream.Failures.Add(new(adapter.ProviderId, ProviderErrors.FromRecordedReason(breaker.LastFailureReason)));
                continue;
            }

            _logger.LogInformation("[AIGateway] Trying provider: {Provider}", adapter.ProviderId);
            bool success = false;
            var proposal = acceptProposal is null ? null : new StringBuilder();

            await foreach (var token in TryStreamFromProvider(
                adapter, breaker, systemPrompt, userMessage, request, RemainingTime, stream, turnBudget, cancellationToken))
            {
                if (proposal is not null)
                {
                    proposal.Append(token);
                    continue;
                }
                fullResponse.Append(token);
                yield return new GenerationFragment
                {
                    Kind      = GenerationFragmentKind.TextChunk,
                    TextChunk = token
                };
                success = true;
            }

            if (proposal is not null && proposal.Length > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!acceptProposal!(proposal.ToString()))
                {
                    breaker.RecordFailure("Invalid plan proposal");
                    stream.Failures.Add(new(adapter.ProviderId, AIProviderFailureKind.IncompleteResponse));
                    fallbackReason ??= "Invalid plan proposal";
                    continue;
                }
                breaker.RecordSuccess();
                fullResponse.Append(proposal);
                success = true;
            }

            // F3: text already reached the caller, so another provider cannot take over without
            // repeating it; finish with this provider and report the interruption.
            if (success)
            {
                usedProvider = adapter.ProviderId;
                break;
            }

            // Provider failed — try next
            if (fallbackReason is null) fallbackReason = breaker.LastFailureReason;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (usedProvider is null)
        {
            if (stream.BudgetDenied)
            {
                yield return ErrorFragment(AIGatewayError.BudgetExceeded, AiTurnBudget.ExhaustedMessage);
                yield break;
            }

            // All providers failed or open
            _logger.LogWarning("[AIGateway] All providers unavailable. Returning stub message.");
            const string noProvider =
                "I'm unable to reach any AI provider right now. " +
                "I can still handle direct commands — try 'open notepad', 'set volume 50', " +
                "or 'search files'. Check your API keys in Settings if this persists.";

            // Only in the final result: a text chunk would be shown as if it were the answer
            // before the error arrives (F5). Consumers that display text check Error.
            yield return new GenerationFragment
            {
                Kind = GenerationFragmentKind.FinalResult,
                FinalResult = new GenerationResult
                {
                    FullText            = noProvider,
                    ProviderUsed        = "none",
                    TotalTokensConsumed = 0,
                    Error               = AIGatewayError.AllProvidersUnavailable,
                    ProviderFailures    = stream.Failures.ToArray()
                }
            };
            yield break;
        }

        // Emit fallback event if we had to fall back
        if (fallbackReason is not null)
        {
            _eventBus.Publish(new AIFallbackOccurred
            {
                CorrelationId    = request.CorrelationId,
                PreferredProvider= _providers[0].Adapter.ProviderId,
                FallbackProvider = usedProvider,
                Reason           = fallbackReason
            });
        }

        var responseText = fullResponse.ToString();

        var tokens = stream.Usage is { } usage
            ? (int)Math.Min((long)usage.InputTokens + usage.OutputTokens, int.MaxValue)
            : EstimateTokens(responseText);

        yield return new GenerationFragment
        {
            Kind = GenerationFragmentKind.FinalResult,
            FinalResult = new GenerationResult
            {
                FullText              = responseText,
                ProviderUsed          = usedProvider ?? string.Empty,
                TotalTokensConsumed   = tokens,
                FallbackOccurred      = fallbackReason is not null,
                FallbackReason        = fallbackReason,
                // F3: a reply cut off mid-stream is not a complete answer.
                Error                 = stream.Interrupted ? AIGatewayError.Unknown : null,
                ProviderFailures      = stream.Interrupted ? stream.Failures.ToArray() : []
            }
        };
    }

    /// <summary>Set by <see cref="TryStreamFromProvider"/> when a provider failed after sending text.</summary>
    private sealed class StreamState
    {
        public bool Interrupted { get; set; }
        public bool BudgetDenied { get; set; }
        public ProviderUsage? Usage { get; set; }
        /// <summary>Why each provider that was asked, or skipped, did not serve the request.</summary>
        public List<AIProviderFailure> Failures { get; } = [];
    }

    // ── IFC-AG-03 IProposePlan ────────────────────────────────────────────────

    public async Task<PlanProposalResult> ProposePlanAsync(
        ContextPackage context,
        IReadOnlyList<CapabilityMetadataSummary> availableCapabilities,
        ActionPlanConstraints constraints,
        ActionPlan? nonAuthoritativeDraftSeed,
        CancellationToken ct = default)
    {
        // Build a structured plan prompt
        var capList = string.Join("\n", availableCapabilities.Select(c =>
            // The category is already part of the id (CAP-FILE-005); repeating it costs ~3 tokens per line.
            $"  {c.CapabilityId}: {c.DisplayName}{(c.ArgumentSchema is null ? "" : " args " + c.ArgumentSchema)}{(c.OutputSchema is null ? "" : " outputs " + c.OutputSchema)}"));

        var draftHint = nonAuthoritativeDraftSeed is null ? string.Empty :
            $"\nDraft seed (non-authoritative, may ignore): {nonAuthoritativeDraftSeed.PlanId}";

        var planPrompt = $$"""
            Generate a JSON action plan with at most {{constraints.MaxSteps}} steps.
            Use ONLY these registered capabilities:
            {{capList}}
            Cover every requested action in order. Preserve negative instructions, exact scope,
            data and other constraints. Never propose a prohibited action. If any part cannot be
            planned or a constraint is ambiguous, return {"steps": []} so JARVIS can ask.
            Use "dependsOn":["earlier-step-id"] when a step requires an earlier success without
            using its output. Do not add dependencies between independent actions.

            Disambiguation rules:
            - Eye-comfort requests (e.g. "easier on my eyes", "too bright", "too much glare",
              "dim the screen", "make my screen easier on my eyes") are brightness adjustments ONLY.
              Produce a single step: CAP-SYS-002 (Set Display Brightness) with arguments
              {"delta": -10} for dimming, or {"delta": 10} for brightening ("too dim", "brighter").
            - Do NOT add ToggleSystemSetting, dark-mode, or "NightLight" steps for these requests.
              "NightLight" is not a valid setting value.
            - If the request states an explicit level ("set brightness to 40") or explicit delta
              ("dim by 20"), use that value in the CAP-SYS-002 step arguments unchanged.
            - Requests that explicitly name dark mode ("turn on dark mode", "enable dark mode")
              are NOT eye-comfort requests.
            - Preserve paths explicitly supplied by the user, including drive letters, spaces and scope.
              Escape backslashes for JSON. Never turn a supplied absolute path into a relative path.
              For paths the user did not specify exactly, use a named user folder when the argument
              supports it. Never invent an absolute path, a drive letter, a user name, or an environment variable.
              Bind a later step to the earlier folder output when the output contract declares a path.

            Return ONLY valid JSON in this schema:
            {
              "steps": [
                { "stepId": "find", "capabilityId": "CAP-XXX-NNN", "arguments": { }, "declaredRiskTier": "Low" }
              ]
            }
            To consume an earlier output, give steps unique stepId values and add optional
            "inputBindings": [{"argument":"targetArg","sourceStepId":"find","outputPath":"Property"}].
            Output paths are dot-separated, case-sensitive property names. Bind a declared output
            field whose type matches the target argument. Use "" to select the entire output.
            For a text argument, select a string field if it contains the requested text.
            To format an existing structured result as text, bind it directly to the consuming
            capability's text argument using "transform":{"kind":"ReadableText"}. For example, bind
            the whole result to Create File's content argument. Do not insert a separate text
            generation or typing step just to format an existing result.
            To invoke a capability once per array item, use
            "forEach": {"argument":"sourcePath","sourceStepId":"find","outputPath":"Files"}.
            Here "argument" is the exact input parameter on the consuming capability. The loop sets
            that parameter directly. Omit it from both arguments and inputBindings.
            To build a destination path from a source file path, add a binding such as
            {"argument":"destinationPath","sourceStepId":"find","outputPath":"Files","useCurrentItem":true,
             "transform":{"kind":"ComposeFilePath","directoryFrom":{"sourceStepId":"folder","outputPath":"path"},"suffix":"-reviewed"} }.
            With "useCurrentItem":true, repeat the exact forEach sourceStepId and outputPath.
            Use "directory":"<absolute directory>" instead of "directoryFrom" for a literal destination.
            ComposeFilePath accepts optional literal prefix, suffix and extension. Omit extension to
            preserve it or supply a leading dot to replace it. Put computed parameters in inputBindings,
            outside arguments. Set "arguments":{} if all inputs come from bindings.
            A request to copy only matching files uses Search Files with the literal search folder
            and filename pattern, then Copy File once per item in Files. Copying the whole directory
            would include unmatched files.
            The executor does not substitute templates such as {basename} in literal arguments.
            When Copy File targets an existing directory and filenames should stay the same,
            pass that directory unchanged as destinationPath. Use ComposeFilePath when names change.
            Put the producing step earlier in the list. Never invent output properties.

            Do NOT include explanation. Do NOT use capabilities not in the list.{{draftHint}}
            """;

        // FIX: planPrompt was built above but never delivered to the AI request.
        // BuildPrompt() extracts userMessage from the CurrentTurn context item.
        // When RunActionableAsync assembles context it does not set CurrentUserInput,
        // so no CurrentTurn item is added and BuildPrompt falls back to "Hello".
        // Solution: build a new ContextPackage that replaces the CurrentTurn item
        // with one whose Content is planPrompt, preserving all other context items.
        var originalUserText = context.Items
            .FirstOrDefault(item => item.Source == ContextItemSource.CurrentTurn)?.Content
            ?? string.Empty;

        var planningUserMessage = string.IsNullOrWhiteSpace(originalUserText)
            ? planPrompt
            : $"User request: \"{originalUserText}\"\n\n{planPrompt}";

        var planningContext = new ContextPackage
        {
            Items = new[]
            {
                new ContextItem
                {
                    Source         = ContextItemSource.CurrentTurn,
                    Sensitivity    = PrivacyTier.Internal,
                    Content        = planningUserMessage,
                    AsOf           = DateTimeOffset.UtcNow,
                    ProvenanceNote = "planning-prompt"
                }
            }
            .Concat(context.Items.Where(
                item => item.Source != ContextItemSource.CurrentTurn))
            .ToList(),
            ExclusionSummary = context.ExclusionSummary,
            Degraded         = context.Degraded,
            TotalTokensUsed  = context.TotalTokensUsed,
            CorrelationId    = context.CorrelationId
        };

        var genRequest = new GenerationRequest
        {
            PlanningBudget        = constraints.PlanningBudget ?? new TaskPlanningBudget(constraints.TimeBudget, 4),
            Context               = planningContext,
            Modality              = GenerationModality.StructuredPlan,
            CorrelationId         = context.CorrelationId,
            PrivacyClassification = PrivacyTier.Internal,
            Deadline              = constraints.TimeBudget,
            MaxTokens             = constraints.MaxTokens,
            StreamingEnabled      = false,
            IsInternalTask        = true
        };
        PlanProposalResult? proposal = null;
        string? unavailable = null;
        try
        {
            await foreach (var fragment in GenerateAsync(genRequest, content =>
            {
                proposal = ParseProposal(content, constraints, availableCapabilities, nonAuthoritativeDraftSeed);
                return !proposal.Failed;
            }, ct))
            {
                if (fragment.FinalResult?.Error == AIGatewayError.BudgetExceeded)
                    return new PlanProposalResult { Failed = true, FailureReason = AiTurnBudget.ExhaustedMessage };
                if (fragment.Kind == GenerationFragmentKind.FinalResult)
                {
                    if (fragment.FinalResult is { Error: not null, ProviderFailures.Count: > 0 } failed)
                        unavailable = failed.FailureMessage;
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new PlanProposalResult { Failed = true, FailureReason = "Planning timed out." };
        }
        return proposal ?? (unavailable is not null
            ? new PlanProposalResult { Failed = true, ProviderUnavailable = true, FailureReason = unavailable }
            : new PlanProposalResult { Failed = true, FailureReason = "AI providers are unavailable or the planning request budget was exhausted." });
    }

    private PlanProposalResult ParseProposal(string planContent, ActionPlanConstraints constraints,
        IReadOnlyList<CapabilityMetadataSummary> availableCapabilities, ActionPlan? nonAuthoritativeDraftSeed)
    {
        // Guard 1: empty or whitespace after both collection paths — treat as provider failure.
        if (string.IsNullOrWhiteSpace(planContent))
        {
            _logger.LogWarning("[AIGateway] ProposePlan received empty content from provider");
            return new PlanProposalResult
            {
                Failed        = true,
                FailureReason = "AI provider returned empty content. Cannot generate a plan."
            };
        }

        // Guard 2: provider-unavailable stub — not parseable as a plan.
        if (planContent.TrimStart().StartsWith("I'm unable to reach any AI provider",
                StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("[AIGateway] ProposePlan received provider-unavailable stub");
            return new PlanProposalResult
            {
                Failed        = true,
                FailureReason = "AI providers are currently unavailable. Cannot generate a plan."
            };
        }

        // Guard 3: response contains no JSON object or array — conversational reply, not a plan.
        if (planContent.IndexOf('{') < 0 && planContent.IndexOf('[') < 0)
        {
            _logger.LogWarning("[AIGateway] ProposePlan received a conversational response; content length={Len}",
                planContent.Length);
            return new PlanProposalResult
            {
                Failed        = true,
                FailureReason = "AI returned a conversational response instead of a plan."
            };
        }

        // Parse the plan JSON
        try
        {
            var json   = planContent.Trim();
            if (json.StartsWith("```", StringComparison.Ordinal) && json.EndsWith("```", StringComparison.Ordinal) &&
                json.IndexOf('\n') is var fenceEnd && fenceEnd >= 0 && fenceEnd < json.Length - 3)
                json = json[(fenceEnd + 1)..^3].Trim();
            using var parsed = JsonDocument.Parse(json);
            var steps  = new List<ActionPlanStep>();
            int idx    = 0;

            foreach (var stepEl in parsed.RootElement.GetProperty("steps").EnumerateArray())
            {
                var inputBindings = stepEl.TryGetProperty("inputBindings", out var bindings)
                    && bindings.ValueKind != JsonValueKind.Null
                    ? bindings.EnumerateArray().Select(ParseBinding).ToList() : [];
                var arguments = ParseArguments(stepEl.GetProperty("arguments"), inputBindings);
                var forEach = stepEl.TryGetProperty("forEach", out var each) && each.ValueKind != JsonValueKind.Null
                    ? ParseBinding(each) : null;
                // The planner sometimes repeats the loop's implicit assignment. Collapse
                // only identical untransformed aliases and let validation reject conflicts.
                if (forEach is not null)
                    inputBindings.RemoveAll(binding => binding.UseCurrentItem && binding.Transform is null &&
                        string.Equals(binding.Argument, forEach.Argument, StringComparison.OrdinalIgnoreCase) &&
                        binding.SourceStepId == forEach.SourceStepId && binding.OutputPath == forEach.OutputPath);
                steps.Add(new ActionPlanStep
                {
                    StepIndex        = idx++,
                    StepId           = stepEl.TryGetProperty("stepId", out var id) ? id.GetString() : null,
                    InputBindings    = inputBindings,
                    ForEach          = forEach,
                    DependsOn        = stepEl.TryGetProperty("dependsOn", out var dependencies)
                        ? dependencies.EnumerateArray().Select(dep => dep.GetString() ??
                            throw new PlanStructureException("Dependency IDs must be nonempty strings.")).ToArray() : [],
                    CapabilityId     = new JARVIS.Contracts.Capabilities.CapabilityId(
                        stepEl.GetProperty("capabilityId").GetString()!),
                    Arguments        = arguments,
                    DeclaredRiskTier = Enum.TryParse<RiskTier>(
                        stepEl.TryGetProperty("declaredRiskTier", out var rt) ? rt.GetString() : "Low",
                        out var tier) ? tier : RiskTier.Low
                });
            }

            if (steps.Count == 0 || steps.Count > constraints.MaxSteps ||
                steps.Any(step => !availableCapabilities.Any(cap => cap.CapabilityId == step.CapabilityId.Value)))
                return new PlanProposalResult { Failed = true, FailureReason = "The proposal used an unsupported capability or step count." };

            var plan = new ActionPlan
            {
                PlanId              = Guid.NewGuid().ToString("N")[..8],
                Steps               = steps,
                IsNonAuthoritative  = true,
                MaxStepBudget       = constraints.MaxSteps,
                TimeBudget          = constraints.TimeBudget
            };
            if (constraints.ValidateProposal?.Invoke(plan) is { } error)
                return new PlanProposalResult { Failed = true, FailureReason = error };
            return new PlanProposalResult
            {
                Plan = plan,
                DraftSeedWasUsed = nonAuthoritativeDraftSeed is not null
            };
        }
        catch (PlanStructureException ex)
        {
            return new PlanProposalResult { Failed = true, FailureReason = ex.Message };
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[AIGateway] Plan JSON parse failed ({ExceptionType}); content length={Len}",
                ex.GetType().Name, planContent.Length);
            return new PlanProposalResult
            {
                Failed        = true,
                FailureReason = "AI returned malformed plan JSON."
            };
        }
    }
    // Only parser-owned messages may be returned with a rejected plan.
    private sealed class PlanStructureException(string message) : Exception(message);

    // ── IFC-AG-02 IProviderHealth ─────────────────────────────────────────────

    private static readonly JsonSerializerOptions BindingJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static StepInputBinding ParseBinding(JsonElement json)
    {
        return ParseBinding(json, null);
    }

    private static StepInputBinding ParseBinding(JsonElement json, string? argument)
    {
        var binding = json.Deserialize<StepInputBinding>(BindingJsonOptions);
        if (binding is not null && argument is not null)
            binding = binding with { Argument = argument };
        if (binding is null || string.IsNullOrWhiteSpace(binding.Argument) ||
            string.IsNullOrWhiteSpace(binding.SourceStepId) || binding.OutputPath is null)
            throw new PlanStructureException("Each plan binding requires a target argument and source step ID.");
        return binding;
    }

    public IReadOnlyList<ProviderHealthState> GetAllProviderHealth() =>
        _providers.Select(p => new ProviderHealthState
        {
            ProviderId        = p.Adapter.ProviderId,
            State             = p.Breaker.State,
            LastFailureReason = p.Breaker.LastFailureReason,
            LastFailureTime   = p.Breaker.LastFailureTime,
            SuccessRate       = p.Breaker.SuccessRate,
            FailureRate       = p.Breaker.FailureRate
        }).ToList();

    public ProviderHealthState GetProviderHealth(string providerId)
    {
        var match = _providers.FirstOrDefault(p => p.Adapter.ProviderId == providerId);
        if (match == default)
            return new ProviderHealthState 
            { 
                ProviderId = providerId, 
                State = CircuitBreakerState.Open,
                SuccessRate = 0.0,
                FailureRate = 1.0
            };

        return new ProviderHealthState
        {
            ProviderId        = providerId,
            State             = match.Breaker.State,
            LastFailureReason = match.Breaker.LastFailureReason,
            LastFailureTime   = match.Breaker.LastFailureTime,
            SuccessRate       = match.Breaker.SuccessRate,
            FailureRate       = match.Breaker.FailureRate
        };
    }

    // ── Internals ─────────────────────────────────────────────────────────────

    private IEnumerable<(IProviderAdapter Adapter, CircuitBreaker Breaker)>
        GetOrderedProviders(GenerationRequest request)
    {
        var contextTier = request.Context.Items.Where(item => item.Sensitivity <= PrivacyTier.Sensitive)
            .Select(item => item.Sensitivity).DefaultIfEmpty(PrivacyTier.Internal).Max();
        var privacyTier = request.PrivacyClassification >= contextTier ? request.PrivacyClassification : contextTier;
        
        // Filter providers that can't handle this privacy tier
        var eligible = _providers.Where(p =>
            p.Adapter.MaxPrivacyTier >= privacyTier &&
            privacyTier != PrivacyTier.CloudExcluded &&
            privacyTier != PrivacyTier.PrivacyCritical);

        // If request has images (vision request), prioritize Gemini
        // Only Gemini supports vision among our providers
        if (request.Images != null && request.Images.Count > 0)
        {
            _logger.LogDebug("[AIGateway] Vision request detected � prioritizing Gemini");
            // Text-only providers silently drop the image and answer as if blind, which
            // made AnalyzeScreenshot report success with "I can't see the image". Only a
            // vision-capable provider may serve the request; none → failure → OCR fallback.
            return eligible.Where(p => p.Adapter.ProviderId == "gemini");
        }

        // Normal ordering: first registered = preferred
        return eligible;
    }

    private async IAsyncEnumerable<string> TryStreamFromProvider(
        IProviderAdapter adapter,
        CircuitBreaker breaker,
        string systemPrompt,
        string userMessage,
        GenerationRequest request,
        Func<TimeSpan?> remainingTime,
        StreamState state,
        AiTurnBudget turnBudget,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var maxRetries = request.PlanningBudget is null ? 3 : 1;
        const int BaseDelayMs = 500;
        var MaxRateLimitWait = TimeSpan.FromSeconds(20);
        
        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var attemptDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (request.PlanningBudget is not null)
                attemptDeadline.CancelAfter(TimeSpan.FromSeconds(8));
            var attemptToken = attemptDeadline.Token;
            // Get API key just-in-time from secrets vault
            // Key name convention: AI:{ProviderName}ApiKey where ProviderName is PascalCase
            // e.g. groq -> AI:GroqApiKey, gemini -> AI:GeminiApiKey, openrouter -> AI:OpenRouterApiKey
            var providerPascal = char.ToUpperInvariant(adapter.ProviderId[0]) + adapter.ProviderId[1..];
            string apiKey;
            try
            {
                apiKey = await _secrets.GetSecretAsync(
                    $"AI:{providerPascal}ApiKey", ModuleIdentity.AIGateway, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning("[AIGateway] API key not configured for {Provider}", adapter.ProviderId);
                breaker.RecordFailure(ProviderErrors.MissingKeyReason);
                state.Failures.Add(new(adapter.ProviderId, AIProviderFailureKind.NotConfigured));
                yield break;
            }

            var maxTokens = request.MaxTokens ?? _config.DefaultMaxTokens;
            var inputTokens = EstimateInputTokens(systemPrompt, userMessage, request.Images);
            var rate = adapter.CostPer1KTokens;
            var estimate = (inputTokens + (decimal)maxTokens) * rate / 1000m;
            if (request.CostCeiling is { } requestCeiling && estimate > requestCeiling ||
                !turnBudget.TryReserve(estimate, _config.MaxCostPerTurnUsd))
            {
                state.BudgetDenied = true;
                yield break;
            }
            if (request.PlanningBudget is { } budget && !budget.TryUseRequest())
            {
                turnBudget.Reconcile(estimate, 0);
                yield break;
            }

            var providerRequest = new ProviderRequest
            {
                ApiKey       = apiKey,
                SystemPrompt = systemPrompt,
                UserMessage  = userMessage,
                ModelId      = GetModelId(adapter.ProviderId),
                MaxTokens    = maxTokens,
                Temperature  = request.Temperature ?? _config.Temperature,
                Modality     = request.Modality,
                Images       = request.Images
            };

            bool yieldedAny = false;
            Exception? caughtEx = null;
            var buffered = !request.StreamingEnabled || request.IsInternalTask ||
                request.Modality == GenerationModality.StructuredPlan || request.PlanningBudget is not null
                ? new StringBuilder() : null;
            var started = System.Diagnostics.Stopwatch.GetTimestamp();

            // Cannot use try-catch with yield return in same block (CS1626)
            // Instead, enumerate and capture exceptions via IAsyncEnumerable's natural flow
            var enumerator = adapter.StreamAsync(providerRequest, attemptToken).GetAsyncEnumerator(attemptToken);
            try
            {
                while (true)
                {
                    string token;
                    try
                    {
                        if (!await enumerator.MoveNextAsync()) break;
                        token = enumerator.Current;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("[AIGateway] {Provider} streaming failed ({ErrorType}) on attempt {Attempt}",
                            adapter.ProviderId, ex.GetType().Name, attempt + 1);
                        caughtEx = ex;
                        break;
                    }

                    if (string.IsNullOrEmpty(token) || !yieldedAny && string.IsNullOrWhiteSpace(token)) continue;
                    yieldedAny = true;
                    if (buffered is null)
                        yield return token;
                    else
                        buffered.Append(token);
                }
            }
            finally
            {
                await enumerator.DisposeAsync();
            }

            if (attemptToken.IsCancellationRequested)
                caughtEx ??= new TimeoutException("Provider attempt timed out.");

            var reported = providerRequest.Usage;
            decimal? billed = caughtEx is null && yieldedAny ? reported?.BilledUsd : null;
            var accounted = caughtEx is null && yieldedAny && reported is not null
                ? billed ?? (reported.InputTokens + (decimal)reported.OutputTokens) * rate / 1000m
                : estimate;
            turnBudget.Reconcile(estimate, accounted);
            if (_config.EnableTokenLogging)
                _logger.LogInformation(
                    "[AIGateway] Attempt {Provider}/{Model} {Purpose} #{Attempt}: input estimate {InputEstimate}, output reservation {MaxOutput}, reported input {Input}, reported output {Output}, cached {Cached}, reasoning {Reasoning}, accounted USD {Cost}, billed USD {Billed}, elapsed {ElapsedMs}ms",
                    adapter.ProviderId, providerRequest.ModelId, RequestPurpose(request), attempt + 1,
                    inputTokens, maxTokens, reported?.InputTokens, reported?.OutputTokens, reported?.CachedInputTokens,
                    reported?.ReasoningTokens, accounted, billed, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);

            ct.ThrowIfCancellationRequested();
            if (yieldedAny && caughtEx is not null)
            {
                // Unpublished structured results can be discarded safely. Once text has
                // reached the caller, a fallback would splice two different replies.
                breaker.RecordFailure(ProviderErrors.InterruptedReason);
                state.Failures.Add(new(adapter.ProviderId, ProviderErrors.ToFailure(caughtEx)));
                state.Interrupted = buffered is null;
                yield break;
            }
            if (yieldedAny)
            {
                state.Usage = reported;
                if (request.Modality != GenerationModality.StructuredPlan)
                    breaker.RecordSuccess();
                if (buffered is not null)
                    yield return buffered.ToString();
                yield break; // Success - exit retry loop
            }
            else if (caughtEx is not null)
            {
                var providerEx = caughtEx as ProviderException;
                var rateLimited = providerEx?.Kind == ProviderErrorKind.RateLimited;

                // A rate limit (429) means the provider is healthy but busy: it must not
                // open the circuit breaker and take the provider offline.
                if (!rateLimited)
                    breaker.RecordFailure($"Provider attempt failed ({providerEx?.Kind.ToString() ?? caughtEx.GetType().Name}).");

                void GiveUp() => state.Failures.Add(new(adapter.ProviderId, ProviderErrors.ToFailure(caughtEx)));

                // Retrying cannot fix a missing/invalid key or a rejected request.
                if (providerEx is { IsRetriable: false })
                {
                    GiveUp();
                    _logger.LogError("[AIGateway] {Provider} rejected the request ({Kind}); not retrying", adapter.ProviderId, providerEx.Kind);
                    yield break;
                }

                // If this is the last attempt, propagate the error
                if (attempt == maxRetries)
                {
                    GiveUp();
                    _logger.LogError("[AIGateway] {Provider} failed after {Attempts} attempts", adapter.ProviderId, maxRetries + 1);
                    yield break;
                }

                // Exponential backoff: 500ms, 1000ms, 2000ms — or the provider's Retry-After
                // (capped so a turn never hangs; beyond the cap the next provider is tried).
                var delay = TimeSpan.FromMilliseconds(BaseDelayMs * Math.Pow(2, attempt));
                if (rateLimited && providerEx!.RetryAfter is { } retryAfter)
                {
                    if (retryAfter > MaxRateLimitWait)
                    {
                        GiveUp();
                        _logger.LogWarning("[AIGateway] {Provider} rate-limited for {Wait:F1}s; falling back", adapter.ProviderId, retryAfter.TotalSeconds);
                        yield break;
                    }
                    delay = retryAfter + TimeSpan.FromMilliseconds(250);
                }
                if (remainingTime() is { } remaining && delay >= remaining)
                {
                    GiveUp();
                    _logger.LogInformation("[AIGateway] {Provider} retry exceeds the remaining deadline; falling back", adapter.ProviderId);
                    yield break;
                }
                _logger.LogInformation("[AIGateway] Retrying {Provider} in {Delay}ms (attempt {NextAttempt}/{MaxRetries})",
                    adapter.ProviderId, delay.TotalMilliseconds, attempt + 2, maxRetries + 1);

                await Task.Delay(delay, ct);
            }
            else
            {
                // No tokens yielded and no exception - treat as failure; an empty reply
                // is usually transient, so retry before handing over to the next provider.
                breaker.RecordFailure(ProviderErrors.EmptyReplyReason);
                _logger.LogWarning("[AIGateway] {Provider} returned no tokens (attempt {Attempt}/{MaxRetries})",
                    adapter.ProviderId, attempt + 1, maxRetries + 1);
                if (attempt >= 1)
                {
                    state.Failures.Add(new(adapter.ProviderId, AIProviderFailureKind.IncompleteResponse));
                    yield break;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(BaseDelayMs), ct);
            }
        }
    }

    private (string systemPrompt, string userMessage) BuildPrompt(GenerationRequest request)
    {
        // Extract the current user input from context
        var currentTurn = request.Context.Items
            .FirstOrDefault(item => item.Source == JARVIS.Contracts.Interfaces.ContextItemSource.CurrentTurn);

        var userMessage = currentTurn?.Content ?? "Hello";

        // Assemble context items into a coherent system prompt extension
        var ctxBuilder = new StringBuilder(request.IsInternalTask ? InternalTaskSystemPrompt : JarvisSystemPrompt);
        ctxBuilder.AppendLine();

        // Add recent conversation history (not current turn) - reduced from 5 to 2 for token efficiency
        var recentTurns = request.Context.Items
            .Where(item => item.Source == ContextItemSource.RecentTurns && item.Sensitivity <= PrivacyTier.Sensitive)
            .DistinctBy(item => Clip(item.Content))
            .Take(2)
            .ToList();

        if (recentTurns.Count > 0)
        {
            ctxBuilder.AppendLine("\n[Recent conversation]");
            foreach (var item in recentTurns)
                ctxBuilder.AppendLine($"- {Clip(item.Content)}");
        }

        // Add other context (memory, knowledge graph, etc.) - reduced from 10 to 3 for token efficiency
        var otherContext = request.Context.Items
            .Where(item => item.Source != ContextItemSource.CurrentTurn
                        && item.Source != ContextItemSource.RecentTurns && item.Sensitivity <= PrivacyTier.Sensitive)
            .DistinctBy(item => Clip(item.Content))
            .Take(3)
            .ToList();

        if (otherContext.Count > 0)
        {
            ctxBuilder.AppendLine("\n[Context from memory]");
            foreach (var item in otherContext)
                ctxBuilder.AppendLine($"- ({item.Source}) {Clip(item.Content)}");
        }

        return (ctxBuilder.ToString(), userMessage);
    }

    // Background context only needs the gist: a long earlier answer (a summary, a file's
    // content) would otherwise be re-sent in full with every following message.
    private const int MaxContextItemChars = 600;
    private static string Clip(string? text) =>
        text is null ? string.Empty
        : text.Length <= MaxContextItemChars ? text
        : text[..MaxContextItemChars] + " …";

    private static string RequestPurpose(GenerationRequest request) =>
        request.Context.Items.FirstOrDefault(item => item.Source == ContextItemSource.CurrentTurn)?.ProvenanceNote switch
        {
            "intent-classification-prompt" => "IntentClassification",
            "compound-command-decomposition" => "CompoundDecomposition",
            "fact-extraction" => "FactExtraction",
            _ => request.Modality.ToString()
        };

    private static int EstimateInputTokens(string systemPrompt, string userMessage, IReadOnlyList<ImageContent>? images)
    {
        // Reserve over the usual four-text-characters heuristic and leave room for
        // message framing. Image byte size is a coarse proxy, not provider metering.
        var textBytes = (long)Encoding.UTF8.GetByteCount(systemPrompt) + Encoding.UTF8.GetByteCount(userMessage);
        var imageEstimate = images?.Sum(image => Math.Max(1024L, image.DataBase64.Length / 256L)) ?? 0;
        return (int)Math.Min((textBytes + 2) / 3 + imageEstimate + 16, int.MaxValue);
    }

    private static int EstimateTokens(string text) => Math.Max(1, text.Length / 4);

    private string GetModelId(string providerId) => providerId switch
    {
        "groq"        => _config.GroqModel,
        "gemini"      => _config.GeminiModel,
        "openrouter"  => _config.OpenRouterModel,
        _ => _config.GroqModel  // Permanent fix: use config default instead of hardcoded retired model
    };

    private static string ExtractJson(string raw)
    {
        // Try to find object first (expected format: {"steps":[...]})
        var objStart = raw.IndexOf('{');
        var objEnd   = raw.LastIndexOf('}');
        
        // Try to find array as fallback (if AI returns [...] directly)
        var arrStart = raw.IndexOf('[');
        var arrEnd   = raw.LastIndexOf(']');
        
        // Prefer object over array (correct format)
        if (objStart >= 0 && objEnd > objStart)
            return raw[objStart..(objEnd + 1)];
        
        // Fallback: if AI returned array, wrap it in {"steps":[...]} object
        if (arrStart >= 0 && arrEnd > arrStart)
        {
            var arrayJson = raw[arrStart..(arrEnd + 1)];
            return $"{{\"steps\":{arrayJson}}}";
        }
        
        // No JSON found, return raw (will fail parsing, but preserves error message)
        return raw;
    }

    private static Dictionary<string, object> ParseArguments(JsonElement el, List<StepInputBinding> bindings)
    {
        var dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in el.EnumerateObject())
        {
            if (!supplied.Add(prop.Name))
                throw new PlanStructureException("A plan step specifies an argument more than once.");
            // Normalize the inline form occasionally emitted by the planner into the same
            // validated binding contract. The computed value never enters literal arguments.
            if (prop.Value.ValueKind == JsonValueKind.Object && prop.Value.TryGetProperty("transform", out var transform) &&
                transform.ValueKind == JsonValueKind.Object &&
                prop.Value.EnumerateObject().All(field => field.Name is "sourceStepId" or "outputPath" or "useCurrentItem" or "transform"))
            {
                bindings.Add(ParseBinding(prop.Value, prop.Name));
                continue;
            }
            dict[prop.Name] = prop.Value.ValueKind switch
            {
                System.Text.Json.JsonValueKind.Number  => prop.Value.GetDouble(),
                System.Text.Json.JsonValueKind.True    => (object)true,
                System.Text.Json.JsonValueKind.False   => false,
                JsonValueKind.String => prop.Value.GetString()!,
                _ => prop.Value.Clone()
            };
        }
        return dict;
    }

    private static GenerationFragment ErrorFragment(AIGatewayError error, string message) =>
        new()
        {
            Kind = GenerationFragmentKind.FinalResult,
            FinalResult = new GenerationResult
            {
                FullText = message, ProviderUsed = "none", TotalTokensConsumed = 0, Error = error
            }
        };
}
