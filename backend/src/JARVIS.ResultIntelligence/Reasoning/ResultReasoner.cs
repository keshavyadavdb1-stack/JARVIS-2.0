using System.Globalization;
using System.Text;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.ResultIntelligence.Context;
using JARVIS.ResultIntelligence.Grounded;
using JARVIS.ResultIntelligence.Synthesis;
using Microsoft.Extensions.Logging;

namespace JARVIS.ResultIntelligence.Reasoning;

/// <summary>
/// Post-execution, display-only result reasoning seam.
/// Consumes validated requirements and already-executed step results only. It holds no reference
/// to a dispatcher, planner, authorization gate or capability handler, performs no execution and
/// its text output is never parsed as a plan or command.
/// </summary>
public sealed class ResultReasoner
{
    private readonly ResultGroundingPolicy _policy;
    private readonly ResultReasoningOptions _options;
    private readonly ResultGrounder _grounder;
    private readonly LocalResultEvaluator _evaluator;
    private readonly BoundedSynthesizer _synthesizer;
    private readonly SynthesisPromptBuilder _promptBuilder;
    private readonly GroundedSynthesisValidator _validator = new();
    private readonly RecentResultStore _recent;
    private readonly TimeProvider _time;
    private readonly ILogger<ResultReasoner>? _logger;

    public ResultReasoner(
        IGenerate? generate,
        ResultReasoningOptions? options = null,
        RecentResultStore? recentStore = null,
        TimeProvider? time = null,
        ResultGroundingPolicy? policy = null,
        ILogger<ResultReasoner>? logger = null)
    {
        _options = options ?? new ResultReasoningOptions();
        _time = time ?? TimeProvider.System;
        _policy = policy ?? ResultGroundingPolicy.Default;
        _grounder = new ResultGrounder(_policy, _options, _time);
        _evaluator = new LocalResultEvaluator(_options);
        _synthesizer = new BoundedSynthesizer(generate, _options, _time, logger);
        _promptBuilder = new SynthesisPromptBuilder(_options);
        _recent = recentStore ?? new RecentResultStore(_options, _time);
        _logger = logger;
    }

    public RecentResultStore RecentResults => _recent;

    public async Task<ResultReasoningOutcome> ReasonAsync(ResultReasoningRequest request, CancellationToken ct = default)
    {
        try
        {
            return await ReasonCoreAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("Result reasoning failed: {Type}", ex.GetType().Name);
            return new ResultReasoningOutcome
            {
                Status = ResultReasoningStatus.Failed,
                Strategy = ReasoningStrategy.LocalFallbackUnsupported,
                DisplayText = "The executed results could not be analyzed.",
                FailureReason = "reasoning stage error",
            };
        }
    }

    private async Task<ResultReasoningOutcome> ReasonCoreAsync(ResultReasoningRequest request, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var grounded = _grounder.GroundAll(request.StepResults, now);
        var responseRequirements = request.Requirements
            .Where(r => r.IsResponseRequirement && !r.HandledByCapability)
            .ToList();

        if (responseRequirements.Count == 0)
        {
            var measurementFacts = ResultFactBuilder.BuildMeasurementFacts(grounded, _policy);
            RecordSnapshot(request, grounded, measurementFacts, null, now);
            return new ResultReasoningOutcome
            {
                Status = ResultReasoningStatus.NoReasoningRequired,
                Strategy = ReasoningStrategy.None,
                DisplayText = string.Empty,
                GroundedResults = grounded,
                Facts = measurementFacts,
            };
        }

        var facts = new List<ComputedFact>();
        var missing = new List<MissingInformationSlot>();
        var qualitative = false;
        var unsupported = false;
        var anyCloudExcludedOperand = false;
        var anyUnresolved = request.Requirements.Any(r => r.Unresolved) ||
            request.Links.Any(l => !l.Satisfied && l.StepResult is null && l.Kind == ReasoningRequirementKind.InformationRead && l.RequiredReadCapabilities.Count == 0);
        var cloudEligibleOperands = new List<GroundedResult>();
        var factIndex = 0;

        var anyRequirementIncomplete = false;
        foreach (var requirement in responseRequirements)
        {
            var missingBefore = missing.Count;
            var operands = ResolveOperands(requirement, request, grounded, missing, out var excludedOperand);
            if (excludedOperand) anyCloudExcludedOperand = true;
            var eligible = operands.Where(o => o.EligibleForReasoning).ToList();
            foreach (var operand in eligible.Where(o => o.EligibleForCloud))
                if (!cloudEligibleOperands.Contains(operand)) cloudEligibleOperands.Add(operand);

            var requirementFacts = ResultFactBuilder.BuildMeasurementFacts(eligible, _policy, $"r{factIndex++}m");
            facts.AddRange(requirementFacts);

            if (requirement.Unresolved)
            {
                unsupported = true;
                anyRequirementIncomplete = true;
                facts.Add(new ComputedFact { Id = $"r{factIndex++}", Kind = FactKind.Missing, Label = requirement.SourceText.Length > 0 ? requirement.SourceText : requirement.Kind.ToString(), TextValue = "requirement was not fully resolved" });
                continue;
            }

            switch (requirement.Kind)
            {
                case ReasoningRequirementKind.Comparison:
                    EvaluateComparison(requirement, eligible, facts, missing, ref factIndex);
                    break;
                case ReasoningRequirementKind.Ranking:
                    EvaluateRanking(requirement, eligible, facts, missing, ref factIndex);
                    break;
                case ReasoningRequirementKind.Filtering:
                    EvaluateFiltering(requirement, eligible, facts, missing, ref factIndex, out var filterUnsupported);
                    unsupported |= filterUnsupported;
                    break;
                case ReasoningRequirementKind.Assessment:
                case ReasoningRequirementKind.Explanation:
                case ReasoningRequirementKind.NonExecutableResponse:
                    qualitative = true;
                    if (eligible.Count == 0)
                    {
                        anyRequirementIncomplete = true;
                        facts.Add(new ComputedFact { Id = $"r{factIndex++}", Kind = FactKind.Missing, Label = requirement.Kind.ToString(), TextValue = "no grounded measurements available" });
                    }
                    break;
            }
            if (missing.Count > missingBefore) anyRequirementIncomplete = true;
        }

        if (facts.Count == 0 && (grounded.Any(g => g.EligibleForReasoning) || missing.Count > 0))
            facts.AddRange(ResultFactBuilder.BuildMeasurementFacts(grounded, _policy, "all"));

        var nonSuccessDisclosures = BuildMissingDisclosures(grounded, missing);
        var operandMeasurements = grounded.Where(g => g.EligibleForReasoning).ToList();
        var anyStale = cloudEligibleOperands.Count > 0
            ? cloudEligibleOperands.Any(g => g.IsStale)
            : operandMeasurements.Any(g => g.IsStale);
        DateTimeOffset? primaryMeasuredAt = cloudEligibleOperands.Where(g => g.CapturedAt is not null).Select(g => (DateTimeOffset?)g.CapturedAt!.Value).OrderByDescending(v => v).FirstOrDefault();

        string? synthesisText = null;
        var usedProvider = false;
        var providerCalls = 0;
        string? providerUsed = null;
        var providerTokens = 0;
        var maxTransmitted = PrivacyTier.Internal;
        string? fallbackReason = null;
        string? fallbackNote = null;
        var strategy = qualitative ? ReasoningStrategy.LocalWithBoundedSynthesis : ReasoningStrategy.LocalDeterministic;
        var status = ResultReasoningStatus.Completed;

        var wantsSynthesis = qualitative && !unsupported;
        if (wantsSynthesis)
        {
            if (anyCloudExcludedOperand)
            {
                strategy = ReasoningStrategy.LocalFallbackUnsupported;
                status = ResultReasoningStatus.CompletedWithFallback;
                fallbackReason = "required data is excluded from cloud processing";
                fallbackNote = "A qualitative assessment is not available because the required data cannot be sent to a cloud provider; here are the locally computed facts.";
            }
            else if (cloudEligibleOperands.Count == 0)
            {
                strategy = ReasoningStrategy.LocalFallbackUnsupported;
                status = ResultReasoningStatus.CompletedWithFallback;
                fallbackReason = "no eligible grounded data for synthesis";
                fallbackNote = "No eligible measurement data is available for an assessment.";
            }
            else
            {
                var promptInput = new SynthesisPromptInput
                {
                    UserRequestText = request.UserRequestText,
                    GroundedResults = grounded,
                    Facts = facts,
                    Missing = missing,
                    MeasuredAt = primaryMeasuredAt,
                    IsStale = anyStale,
                };
                var prompt = _promptBuilder.Build(promptInput);
                maxTransmitted = prompt.MaxSensitivity;
                var call = await _synthesizer.CallAsync(prompt, request.CorrelationId, request.PlanningBudget, ct).ConfigureAwait(false);
                providerCalls = call.ProviderCalls;
                providerUsed = call.ProviderUsed;
                providerTokens = call.TokensConsumed;
                if (call.Status == SynthesisAttemptStatus.Completed)
                {
                    usedProvider = true;
                    var validation = _validator.Validate(call.Text, new GroundedSynthesisContext
                    {
                        GroundedResults = grounded,
                        Facts = facts,
                        IsStale = anyStale,
                        MissingDisclosures = nonSuccessDisclosures,
                    });
                    if (validation.Outcome == SynthesisValidationOutcome.Accepted)
                    {
                        synthesisText = call.Text;
                    }
                    else if (validation.Outcome == SynthesisValidationOutcome.AcceptedWithQualification)
                    {
                        synthesisText = call.Text + "\n" + validation.QualificationText;
                    }
                    else
                    {
                        strategy = ReasoningStrategy.LocalFallbackAfterSynthesisFailure;
                        status = ResultReasoningStatus.CompletedWithFallback;
                        fallbackReason = string.Join("; ", validation.Violations);
                        fallbackNote = "The generated explanation could not be verified against the measured facts, so it was discarded.";
                    }
                }
                else
                {
                    strategy = ReasoningStrategy.LocalFallbackAfterSynthesisFailure;
                    status = ResultReasoningStatus.CompletedWithFallback;
                    fallbackReason = call.Status + (call.FailureReason is { Length: > 0 } ? ": " + call.FailureReason : string.Empty);
                    fallbackNote = call.Status switch
                    {
                        SynthesisAttemptStatus.Timeout => "The explanation timed out and was not included.",
                        SynthesisAttemptStatus.BudgetExhausted => "No AI budget was available for the explanation.",
                        SynthesisAttemptStatus.InvalidResponse => "The generated explanation was not usable.",
                        SynthesisAttemptStatus.PrivacyBlocked => "The explanation was blocked by the provider privacy policy.",
                        _ => "The explanation is unavailable right now.",
                    };
                }
            }
        }

        var display = ComposeDisplay(facts, grounded, missing, synthesisText, fallbackNote);
        if (display.Length == 0)
        {
            display = "No grounded result was available for this request.";
            status = ResultReasoningStatus.MissingInformationOnly;
        }
        else if (facts.All(f => f.Kind == FactKind.Missing) && synthesisText is null && missing.Count > 0)
        {
            status = ResultReasoningStatus.MissingInformationOnly;
        }
        else if (anyRequirementIncomplete && status != ResultReasoningStatus.Failed)
        {
            status = ResultReasoningStatus.MissingInformationOnly;
        }

        var outcome = new ResultReasoningOutcome
        {
            Status = status,
            Strategy = strategy,
            DisplayText = display,
            GroundedResults = grounded,
            Facts = facts,
            Missing = missing,
            UsedProvider = usedProvider,
            ProviderCalls = providerCalls,
            ProviderUsed = providerUsed,
            ProviderTokensConsumed = providerTokens,
            MaxTransmittedSensitivity = maxTransmitted,
            SynthesisFallbackReason = fallbackReason,
        };
        RecordSnapshot(request, grounded, facts, display, now);
        return outcome;
    }

    private static RequirementResultLinkView? FindLink(ResultReasoningRequest request, string requirementId) =>
        request.Links.FirstOrDefault(l => string.Equals(l.RequirementId, requirementId, StringComparison.Ordinal));

    private static ReasoningRequirement? FindRequirement(ResultReasoningRequest request, string requirementId) =>
        request.Requirements.FirstOrDefault(r => string.Equals(r.Id, requirementId, StringComparison.Ordinal));

    private List<GroundedResult> ResolveOperands(
        ReasoningRequirement requirement,
        ResultReasoningRequest request,
        IReadOnlyList<GroundedResult> grounded,
        List<MissingInformationSlot> missing,
        out bool excludedOperand)
    {
        excludedOperand = false;
        var operands = new List<GroundedResult>();
        if (requirement.Unresolved) return operands;

        var link = FindLink(request, requirement.Id);
        var inputIds = requirement.InputRequirementIds
            .Concat(link?.InputRequirementIds ?? [])
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (inputIds.Count > 0)
        {
            foreach (var inputId in inputIds)
            {
                var inputRequirement = FindRequirement(request, inputId);
                var inputLink = FindLink(request, inputId);
                ResolveExactOperand(inputRequirement, inputLink, grounded, operands, missing, ref excludedOperand);
            }
            return operands;
        }

        if (link?.StepResult is not null)
        {
            var exact = FindGroundedForStep(grounded, link.StepResult);
            if (exact is null)
                missing.Add(new MissingInformationSlot(CapabilityLabel(requirement.CapabilityId, link), "the linked execution result is not available"));
            else
                Consume(exact, missing, operands, ref excludedOperand);
            return operands;
        }

        if (link is not null && (link.RequiredReadCapabilities.Count > 0 || link.AssociationReason is not null))
        {
            var label = CapabilityLabel(requirement.CapabilityId, link);
            var reason = link.AssociationReason ?? "no validated execution result is associated with this requirement";
            missing.Add(new MissingInformationSlot(label, reason));
            return operands;
        }

        var ownCapability = requirement.CapabilityId ?? link?.RequiredReadCapabilities.FirstOrDefault();
        if (ownCapability is { IsEmpty: false } capability)
        {
            AssociateByCapability(capability, grounded, operands, missing, ref excludedOperand);
            return operands;
        }

        operands.AddRange(grounded.Where(g => g.EligibleForReasoning));
        if (operands.Count == 0) missing.Add(new MissingInformationSlot("-", "no grounded results were available"));
        return operands;
    }

    private static void ResolveExactOperand(
        ReasoningRequirement? inputRequirement,
        RequirementResultLinkView? inputLink,
        IReadOnlyList<GroundedResult> grounded,
        List<GroundedResult> operands,
        List<MissingInformationSlot> missing,
        ref bool excludedOperand)
    {
        var capability = inputRequirement?.CapabilityId ?? inputLink?.RequiredReadCapabilities.FirstOrDefault();
        var label = capability is { IsEmpty: false } c ? c.Value : "-";

        if (inputLink is not null)
        {
            if (inputLink.StepResult is { } linkedStep)
            {
                var exact = FindGroundedForStep(grounded, linkedStep);
                if (exact is null)
                {
                    missing.Add(new MissingInformationSlot(label, "the linked execution result is not available"));
                    return;
                }
                Consume(exact, missing, operands, ref excludedOperand);
                return;
            }
            // An existing link without a step is authoritative: never substitute another result with the same capability.
            var reason = inputLink.AssociationReason
                ?? (inputLink.Satisfied ? "the linked result was unavailable" : "no validated execution result is associated with this requirement");
            missing.Add(new MissingInformationSlot(label, reason));
            return;
        }

        if (capability is not { IsEmpty: false })
        {
            missing.Add(new MissingInformationSlot("-", "the required operand could not be identified"));
            return;
        }

        AssociateByCapability(capability.Value, grounded, operands, missing, ref excludedOperand);
    }

    private static void AssociateByCapability(
        CapabilityId capability,
        IReadOnlyList<GroundedResult> grounded,
        List<GroundedResult> operands,
        List<MissingInformationSlot> missing,
        ref bool excludedOperand)
    {
        var matches = grounded.Where(g => g.CapabilityId == capability).ToList();
        if (matches.Count == 0)
        {
            missing.Add(new MissingInformationSlot(capability.Value, "result is not available because the capability was not executed"));
            return;
        }
        var distinctSteps = matches
            .Select(g => $"{g.StepIndex}|{g.CapabilityId.Value}|{g.StepId}")
            .Distinct(StringComparer.Ordinal)
            .Count();
        if (distinctSteps > 1)
        {
            missing.Add(new MissingInformationSlot(capability.Value, "ambiguous: multiple executed results share this capability and no exact link identifies the operand"));
            return;
        }
        Consume(matches[0], missing, operands, ref excludedOperand);
    }

    private static void Consume(
        GroundedResult result,
        List<MissingInformationSlot> missing,
        List<GroundedResult> operands,
        ref bool excludedOperand)
    {
        if (!result.EligibleForReasoning)
        {
            missing.Add(new MissingInformationSlot(result.CapabilityId.Value, ReasonForOutcome(result)));
            if (result.Sensitivity > PrivacyTier.Sensitive) excludedOperand = true;
            return;
        }
        if (result.Sensitivity > PrivacyTier.Sensitive) excludedOperand = true;
        if (!operands.Contains(result)) operands.Add(result);
    }

    private static GroundedResult? FindGroundedForStep(IReadOnlyList<GroundedResult> grounded, StepExecutionResult linked)
    {
        return grounded.FirstOrDefault(g =>
            g.StepIndex == linked.StepIndex &&
            g.CapabilityId == linked.CapabilityId &&
            (linked.StepId is null || string.Equals(g.StepId, linked.StepId, StringComparison.Ordinal)));
    }

    private static string CapabilityLabel(CapabilityId? own, RequirementResultLinkView? link)
    {
        if (own is { IsEmpty: false } capability) return capability.Value;
        var required = link?.RequiredReadCapabilities.FirstOrDefault();
        return required is { IsEmpty: false } requirement ? requirement.Value : "-";
    }

    private static string ReasonForOutcome(GroundedResult result) => result.Outcome switch
    {
        GroundedOutcomeStatus.Failed => $"the capability failed{(result.FailureMessage is { Length: > 0 } m ? ": " + m : string.Empty)}",
        GroundedOutcomeStatus.Denied => $"the capability was not authorized{(result.FailureMessage is { Length: > 0 } d ? ": " + d : string.Empty)}",
        GroundedOutcomeStatus.Skipped => "the capability was skipped",
        GroundedOutcomeStatus.Partial => "the capability only partially completed",
        GroundedOutcomeStatus.Indeterminate => "the capability outcome is indeterminate",
        GroundedOutcomeStatus.Unverified => "the result could not be verified",
        GroundedOutcomeStatus.Unavailable => $"no usable data{(result.ExclusionReason is { Length: > 0 } r ? ": " + r : string.Empty)}",
        GroundedOutcomeStatus.MutatingNotReasoned => "state-changing results are not used as reasoning data",
        GroundedOutcomeStatus.UnclassifiedNotReasoned => "the result type is not registered for reasoning",
        _ => "no usable data"
    };

    private void EvaluateComparison(
        ReasoningRequirement requirement,
        IReadOnlyList<GroundedResult> eligible,
        List<ComputedFact> facts,
        List<MissingInformationSlot> missing,
        ref int factIndex)
    {
        MetricValue? left = null;
        MetricValue? right = null;
        if (eligible.Count >= 2)
        {
            left = MetricFor(eligible[0], requirement.Filter);
            right = MetricFor(eligible[1], requirement.Filter);
        }
        else if (eligible.Count == 1 &&
                 requirement.Filter is { IsLabelSelection: true, Labels.Count: >= 2 } labelFilter &&
                 _policy.TryGetDescriptor(eligible[0].CapabilityId, out var descriptor) &&
                 descriptor.DefaultRanking is { } ranking &&
                 eligible[0].Field(ranking.ListField) is { Kind: GroundedFieldKind.List, Rows: { Count: > 0 } rows })
        {
            var first = rows.FirstOrDefault(row => row.Label is not null &&
                LocalResultEvaluator.LabelMatches(row.Label, labelFilter.Labels![0]));
            var second = rows.FirstOrDefault(row => row.Label is not null &&
                LocalResultEvaluator.LabelMatches(row.Label, labelFilter.Labels![1]));
            left = RowMetric(eligible[0], ranking, first, labelFilter);
            right = RowMetric(eligible[0], ranking, second, labelFilter);
        }
        if (left is null || right is null)
        {
            if (eligible.Count < 2)
            {
                missing.Add(new MissingInformationSlot("-", "comparison requires two measured results"));
                facts.Add(new ComputedFact { Id = $"r{factIndex++}", Kind = FactKind.Missing, Label = "Comparison", TextValue = "fewer than two measured results were available" });
                return;
            }
            var validation = _evaluator.Compare(left, right);
            missing.Add(new MissingInformationSlot("-", $"comparison unavailable: {validation.Detail}"));
            facts.Add(new ComputedFact { Id = $"r{factIndex++}", Kind = FactKind.Missing, Label = "Comparison", TextValue = validation.Detail });
            return;
        }
        var result = _evaluator.Compare(left, right);
        if (!result.Success)
        {
            missing.Add(new MissingInformationSlot("-", $"comparison unavailable: {result.Detail}"));
            facts.Add(new ComputedFact { Id = $"r{factIndex++}", Kind = FactKind.Missing, Label = "Comparison", TextValue = result.Detail });
            return;
        }
        var relation = result.Value switch
        {
            ComparisonDirection.Greater => "greater",
            ComparisonDirection.Less => "less",
            _ => "equal"
        };
        facts.Add(new ComputedFact
        {
            Id = $"r{factIndex++}",
            Kind = FactKind.Comparison,
            Label = left!.Label,
            NumericValue = left.Value,
            OtherLabel = right!.Label,
            OtherNumericValue = right.Value,
            Unit = left.Unit,
            Dimension = left.Dimension,
            Relation = relation,
            MeasuredAt = left.MeasuredAt,
            IsStale = left.IsStale || right.IsStale,
            SourceCapabilities = [left.SourceCapabilityId, right.SourceCapabilityId],
            SourceFields = [left.SourceField, right.SourceField],
            Provenance = "locally computed comparison",
        });
    }

    private void EvaluateRanking(
        ReasoningRequirement requirement,
        IReadOnlyList<GroundedResult> eligible,
        List<ComputedFact> facts,
        List<MissingInformationSlot> missing,
        ref int factIndex)
    {
        var target = eligible.FirstOrDefault(g => _policy.TryGetDescriptor(g.CapabilityId, out var d) && d.DefaultRanking is not null);
        if (target is null)
        {
            missing.Add(new MissingInformationSlot("-", "ranking is not supported for the available results"));
            facts.Add(new ComputedFact { Id = $"r{factIndex++}", Kind = FactKind.Missing, Label = "Ranking", TextValue = "no rankable list was available" });
            return;
        }
        _policy.TryGetDescriptor(target.CapabilityId, out var descriptor);
        var ranking = descriptor!.DefaultRanking!;
        var listField = target.Field(ranking.ListField);
        if (listField is not { Kind: GroundedFieldKind.List, Rows: { Count: > 0 } rows })
        {
            missing.Add(new MissingInformationSlot(target.CapabilityId.Value, $"list '{ranking.ListField}' was empty or missing"));
            facts.Add(new ComputedFact { Id = $"r{factIndex++}", Kind = FactKind.Missing, Label = ranking.MetricDisplayName, TextValue = "list was missing" });
            return;
        }
        var filter = requirement.Filter;
        var metricField = filter is { MetricField.Length: > 0 } && rows.Any(row => row.Fields.ContainsKey(filter.MetricField))
            ? filter.MetricField
            : ranking.MetricField;
        var metricLabel = filter is { MetricField.Length: > 0 } && !string.Equals(filter.MetricField, ranking.MetricField, StringComparison.OrdinalIgnoreCase)
            ? filter.MetricDisplayName ?? ranking.MetricDisplayName
            : ranking.MetricDisplayName;
        var entries = new List<RankingEntryInput>();
        foreach (var row in rows)
        {
            var label = row.Label ?? $"item {entries.Count + 1}";
            if (!row.Fields.TryGetValue(metricField, out var metric) || metric.Kind != GroundedFieldKind.Number || metric.Number is not { } value)
            {
                entries.Add(new RankingEntryInput(label, null, ranking.MetricUnit, ranking.Dimension, target.CapabilityId.Value, "missing value"));
                continue;
            }
            entries.Add(new RankingEntryInput(label, value, metric.Unit ?? ranking.MetricUnit,
                metric.Dimension == MeasurementDimension.None ? ranking.Dimension : metric.Dimension, target.CapabilityId.Value));
        }
        if (filter is not null)
        {
            if (filter.IsLabelSelection)
                entries = _evaluator.FilterByLabel(entries, filter.LabelOperator, filter.Labels!).ToList();
            if (filter.ApplyNumeric)
                entries = _evaluator.Filter(entries, filter.Operator, filter.Threshold).ToList();
        }
        var ranked = _evaluator.Rank(entries, metricLabel, ranking.Descending);
        if (!ranked.Success)
        {
            missing.Add(new MissingInformationSlot(target.CapabilityId.Value, $"ranking unavailable: {ranked.Detail}"));
            facts.Add(new ComputedFact { Id = $"r{factIndex++}", Kind = FactKind.Missing, Label = metricLabel, TextValue = ranked.Detail });
            return;
        }
        var outcome = ranked.Value!;
        foreach (var skipped in outcome.Skipped)
            missing.Add(new MissingInformationSlot(target.CapabilityId.Value, $"ranking skipped an entry: {skipped}"));
        facts.Add(new ComputedFact
        {
            Id = $"r{factIndex++}",
            Kind = FactKind.Ranking,
            Label = metricLabel,
            Relation = ranking.Descending ? "descending" : "ascending",
            Unit = outcome.Unit,
            Dimension = outcome.Dimension,
            Entries = outcome.Ordered,
            Winners = outcome.Winners,
            Lowest = outcome.Lowest,
            MeasuredAt = target.CapturedAt,
            IsStale = target.IsStale,
            SourceCapabilities = [target.CapabilityId.Value],
            SourceFields = [$"{ranking.ListField}.{metricField}"],
            Provenance = "locally computed ranking",
        });
    }

    private void EvaluateFiltering(
        ReasoningRequirement requirement,
        IReadOnlyList<GroundedResult> eligible,
        List<ComputedFact> facts,
        List<MissingInformationSlot> missing,
        ref int factIndex,
        out bool unsupported)
    {
        unsupported = false;
        if (requirement.Filter is not { } filter)
        {
            unsupported = true;
            missing.Add(new MissingInformationSlot("-", "filtering condition was not specified"));
            facts.Add(new ComputedFact { Id = $"r{factIndex++}", Kind = FactKind.Missing, Label = "Filter", TextValue = "no filter condition was provided" });
            return;
        }
        GroundedResult? target = null;
        GroundedFieldValue? listField = null;
        foreach (var candidate in eligible)
        {
            var field = candidate.Field(filter.ListField);
            if (field is { Kind: GroundedFieldKind.List, Rows: { Count: > 0 } })
            {
                target = candidate;
                listField = field;
                break;
            }
        }
        if (target is null || listField is null)
        {
            unsupported = true;
            missing.Add(new MissingInformationSlot("-", $"no result contained list '{filter.ListField}'"));
            facts.Add(new ComputedFact { Id = $"r{factIndex++}", Kind = FactKind.Missing, Label = "Filter", TextValue = "the required list was not available" });
            return;
        }
        var entries = new List<RankingEntryInput>();
        foreach (var row in listField.Rows!)
        {
            var label = row.Label ?? $"item {entries.Count + 1}";
            row.Fields.TryGetValue(filter.MetricField, out var metric);
            entries.Add(new RankingEntryInput(label, metric is { Kind: GroundedFieldKind.Number } ? metric.Number : null, metric?.Unit, metric?.Dimension ?? MeasurementDimension.None, target.CapabilityId.Value));
        }
        IReadOnlyList<RankingEntryInput> filtered = entries;
        if (filter.IsLabelSelection)
            filtered = _evaluator.FilterByLabel(filtered, filter.LabelOperator, filter.Labels!);
        if (filter.ApplyNumeric)
            filtered = _evaluator.Filter(filtered, filter.Operator, filter.Threshold);
        var text = filtered.Count == 0
            ? "no matching entries"
            : string.Join("; ", filtered.Select(e => e.Value is null
                ? e.Label
                : $"{e.Label} {FactRenderer.Format(e.Value)} {e.Unit}".TrimEnd()));
        var filterDisplay = filter.MetricDisplayName ?? filter.MetricField;
        facts.Add(new ComputedFact
        {
            Id = $"r{factIndex++}",
            Kind = FactKind.Filter,
            Label = $"Matching {filterDisplay}",
            TextValue = text,
            MeasuredAt = target.CapturedAt,
            IsStale = target.IsStale,
            SourceCapabilities = [target.CapabilityId.Value],
            SourceFields = [$"{filter.ListField}.{filter.MetricField}"],
            Provenance = "locally computed filter",
        });
    }

    private MetricValue? MetricFor(GroundedResult result, ReasoningFilterSpec? filter)
    {
        if (!result.EligibleForReasoning) return null;
        var primary = ResultFactBuilder.ToMetric(result, _policy);
        if (primary is not null) return primary;
        if (!_policy.TryGetDescriptor(result.CapabilityId, out var descriptor) || descriptor.DefaultRanking is null) return null;
        var ranking = descriptor.DefaultRanking;
        if (result.Field(ranking.ListField) is not { Kind: GroundedFieldKind.List, Rows: { Count: > 0 } rows }) return null;
        GroundedListRow? row = null;
        if (filter?.IsLabelSelection == true)
            row = rows.FirstOrDefault(candidate => candidate.Label is not null &&
                filter.Labels!.Any(label => LocalResultEvaluator.LabelMatches(candidate.Label, label)));
        return RowMetric(result, ranking, row ?? rows[0], filter);
    }

    private MetricValue? RowMetric(
        GroundedResult result,
        RankingDescriptor ranking,
        GroundedListRow? row,
        ReasoningFilterSpec? filter)
    {
        if (row is null) return null;
        var metricField = filter is { MetricField.Length: > 0 } && row.Fields.ContainsKey(filter.MetricField)
            ? filter.MetricField
            : ranking.MetricField;
        if (!row.Fields.TryGetValue(metricField, out var metric) || metric.Kind != GroundedFieldKind.Number || metric.Number is not { } value)
            return null;
        _policy.TryGetDescriptor(result.CapabilityId, out var descriptor);
        var fieldDisplay = descriptor?.Fields
            .FirstOrDefault(field => string.Equals(field.Name, ranking.ListField, StringComparison.OrdinalIgnoreCase))?
            .ItemFields?.FirstOrDefault(field => string.Equals(field.Name, metricField, StringComparison.OrdinalIgnoreCase))?.DisplayName;
        var metricLabel = filter?.MetricDisplayName ?? fieldDisplay ?? ranking.MetricDisplayName;
        return new MetricValue
        {
            Label = $"{row.Label} {metricLabel}".Trim(),
            Value = value,
            Unit = metric.Unit ?? ranking.MetricUnit,
            Dimension = metric.Dimension == MeasurementDimension.None ? ranking.Dimension : metric.Dimension,
            SourceCapabilityId = result.CapabilityId.Value,
            SourceField = $"{ranking.ListField}.{metricField}",
            MeasuredAt = result.CapturedAt,
            IsStale = result.IsStale,
        };
    }

    private static List<string> BuildMissingDisclosures(IReadOnlyList<GroundedResult> grounded, IReadOnlyList<MissingInformationSlot> missing)
    {
        var disclosures = new List<string>();
        foreach (var result in grounded)
        {
            if (result.Outcome == GroundedOutcomeStatus.Success) continue;
            if (result.Outcome is GroundedOutcomeStatus.MutatingNotReasoned or GroundedOutcomeStatus.UnclassifiedNotReasoned) continue;
            disclosures.Add($"{result.CapabilityDisplayName} did not return a usable result ({(result.ExclusionReason ?? result.Outcome.ToString())})");
        }
        foreach (var slot in missing)
        {
            if (slot.CapabilityId == "-") disclosures.Add(slot.Reason);
            else if (!grounded.Any(g => string.Equals(g.CapabilityId.Value, slot.CapabilityId, StringComparison.OrdinalIgnoreCase) && g.Outcome != GroundedOutcomeStatus.Success))
                disclosures.Add($"{slot.CapabilityId} was unavailable ({slot.Reason})");
        }
        return disclosures.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string ComposeDisplay(
        IReadOnlyList<ComputedFact> facts,
        IReadOnlyList<GroundedResult> grounded,
        IReadOnlyList<MissingInformationSlot> missing,
        string? synthesisText,
        string? fallbackNote)
    {
        var builder = new StringBuilder();
        var factsText = FactRenderer.RenderFacts(facts);
        var statusText = FactRenderer.RenderStatusNotes(grounded);
        var missingText = RenderMissingSlots(missing, grounded);

        if (factsText.Length > 0 || statusText.Length > 0)
        {
            builder.AppendLine("Measured facts:");
            if (factsText.Length > 0) builder.AppendLine(factsText);
            if (statusText.Length > 0) builder.AppendLine(statusText);
        }
        if (missingText.Length > 0)
        {
            if (builder.Length == 0) builder.AppendLine("Measured facts:");
            builder.AppendLine(missingText);
        }
        if (synthesisText is { Length: > 0 })
        {
            if (builder.Length > 0) builder.AppendLine();
            builder.AppendLine("Assessment:");
            builder.AppendLine(synthesisText);
        }
        if (fallbackNote is { Length: > 0 })
        {
            if (builder.Length > 0) builder.AppendLine();
            builder.AppendLine(fallbackNote);
        }
        return builder.ToString().TrimEnd();
    }

    private static string RenderMissingSlots(IReadOnlyList<MissingInformationSlot> missing, IReadOnlyList<GroundedResult> grounded)
    {
        var builder = new StringBuilder();
        foreach (var slot in missing.DistinctBy(s => (s.CapabilityId, s.Reason)))
        {
            if (slot.CapabilityId != "-" && grounded.Any(g => string.Equals(g.CapabilityId.Value, slot.CapabilityId, StringComparison.OrdinalIgnoreCase) && g.Outcome != GroundedOutcomeStatus.Success))
                continue;
            var label = slot.CapabilityId == "-" ? "Result" : grounded.FirstOrDefault(g => string.Equals(g.CapabilityId.Value, slot.CapabilityId, StringComparison.OrdinalIgnoreCase))?.CapabilityDisplayName ?? slot.CapabilityId;
            builder.AppendLine($"- {label}: unavailable ({slot.Reason}).");
        }
        return builder.ToString().TrimEnd();
    }

    private void RecordSnapshot(
        ResultReasoningRequest request,
        IReadOnlyList<GroundedResult> grounded,
        IReadOnlyList<ComputedFact> facts,
        string? assistantText,
        DateTimeOffset now)
    {
        if (request.SessionId == Guid.Empty) return;
        if (!grounded.Any(g => g.EligibleForReasoning)) return;
        var snapshot = _recent.CreateSnapshot(request.SessionId, grounded, facts, assistantText, now);
        _recent.Store(snapshot, now);
    }

    /// <summary>
    /// Answers a follow-up about the previous result from the bounded in-memory session snapshot.
    /// It never dispatches capabilities: when fresh data is required it reports NeedsLiveRetrieval.
    /// Provider calls: zero.
    /// </summary>
    public FollowUpOutcome AnswerFollowUp(FollowUpRequest request)
    {
        try
        {
            var now = _time.GetUtcNow();
            var kind = request.ExplicitKind ?? FollowUpIntentDetector.Detect(request.UserText);
            var requiresFresh = request.ExplicitRequiresFresh ?? FollowUpIntentDetector.RequiresFreshMeasurement(request.UserText);
            if (kind != FollowUpKind.ShortenPreviousAnswer && kind != FollowUpKind.ExplainResult && kind != FollowUpKind.WhyDidYouSayThat && kind != FollowUpKind.WhichIsBetter && kind != FollowUpKind.Difference && requiresFresh)
                kind = FollowUpKind.CurrentValueRequest;

            if (requiresFresh && kind is FollowUpKind.CurrentValueRequest or FollowUpKind.General)
            {
                return new FollowUpOutcome
                {
                    Kind = FollowUpKind.CurrentValueRequest,
                    Status = FollowUpStatus.RequiresLiveRetrieval,
                    NeedsLiveRetrieval = true,
                    DisplayText = "That needs a fresh reading. I can't present an earlier result as the current value, so the capability must be checked again through the normal path.",
                };
            }
            if (requiresFresh && kind is FollowUpKind.WhichIsBetter or FollowUpKind.Difference)
            {
                return new FollowUpOutcome
                {
                    Kind = kind,
                    Status = FollowUpStatus.RequiresLiveRetrieval,
                    NeedsLiveRetrieval = true,
                    DisplayText = "That comparison needs fresh readings. I can't present earlier results as current values, so the capabilities must be checked again through the normal path.",
                };
            }
            if (kind == FollowUpKind.General)
            {
                return new FollowUpOutcome
                {
                    Kind = kind,
                    Status = FollowUpStatus.Unsupported,
                    DisplayText = "I can explain the previous result, compare its readings, state the difference, or shorten the previous answer.",
                };
            }
            if (request.SessionId == Guid.Empty || !_recent.TryGetLatest(request.SessionId, now, out var snapshot))
            {
                return new FollowUpOutcome
                {
                    Kind = kind,
                    Status = FollowUpStatus.MissingContext,
                    DisplayText = "I don't have a recent result from this session to work from. Please ask for the measurement again.",
                };
            }
            if (snapshot.ExpiresAt <= now)
            {
                return new FollowUpOutcome
                {
                    Kind = kind,
                    Status = FollowUpStatus.ExpiredContext,
                    DisplayText = "The previous result is too old to reuse. Please ask for the measurement again.",
                    SnapshotCapturedAt = snapshot.CapturedAt,
                    SnapshotIsStale = true,
                };
            }

            var stale = now - snapshot.CapturedAt > _options.FreshnessWindow;
            var stamp = snapshot.CapturedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
            var staleNote = stale ? " That reading is now stale." : string.Empty;

            if (kind == FollowUpKind.ShortenPreviousAnswer)
            {
                if (string.IsNullOrWhiteSpace(snapshot.AssistantText))
                {
                    return new FollowUpOutcome
                    {
                        Kind = kind,
                        Status = FollowUpStatus.MissingContext,
                        DisplayText = "I don't have a previous answer from this session to shorten.",
                        SnapshotCapturedAt = snapshot.CapturedAt,
                        SnapshotIsStale = stale,
                    };
                }
                return new FollowUpOutcome
                {
                    Kind = kind,
                    Status = FollowUpStatus.AnsweredFromSnapshot,
                    DisplayText = Shorten(snapshot.AssistantText),
                    SnapshotCapturedAt = snapshot.CapturedAt,
                    SnapshotIsStale = stale,
                };
            }

            if (kind is FollowUpKind.ExplainResult or FollowUpKind.WhyDidYouSayThat)
            {
                var factsText = FactRenderer.RenderFacts(snapshot.Facts);
                var statusText = FactRenderer.RenderStatusNotes(snapshot.Results);
                if (factsText.Length == 0 && statusText.Length == 0 && string.IsNullOrWhiteSpace(snapshot.AssistantText))
                {
                    return new FollowUpOutcome
                    {
                        Kind = kind,
                        Status = FollowUpStatus.MissingContext,
                        DisplayText = "I don't have grounded measurements from the previous result to explain. Please ask for the measurement again.",
                        SnapshotCapturedAt = snapshot.CapturedAt,
                        SnapshotIsStale = stale,
                    };
                }
                var builder = new StringBuilder();
                builder.AppendLine($"Based on the earlier reading at {stamp}:");
                if (factsText.Length > 0) builder.AppendLine(factsText);
                if (statusText.Length > 0) builder.AppendLine(statusText);
                if (kind == FollowUpKind.WhyDidYouSayThat && !string.IsNullOrWhiteSpace(snapshot.AssistantText))
                    builder.AppendLine("That answer was based on the measured facts above.");
                if (staleNote.Length > 0) builder.AppendLine(staleNote.Trim());
                return new FollowUpOutcome
                {
                    Kind = kind,
                    Status = FollowUpStatus.AnsweredFromSnapshot,
                    DisplayText = builder.ToString().TrimEnd(),
                    Facts = snapshot.Facts,
                    SnapshotCapturedAt = snapshot.CapturedAt,
                    SnapshotIsStale = stale,
                };
            }

            if (kind is FollowUpKind.WhichIsBetter or FollowUpKind.Difference)
            {
                var metrics = snapshot.Results.Where(r => r.EligibleForReasoning)
                    .Select(r => ResultFactBuilder.ToMetric(r, _policy))
                    .Where(m => m is not null)
                    .Select(m => m!)
                    .ToList();
                if (metrics.Count < 2)
                {
                    return new FollowUpOutcome
                    {
                        Kind = kind,
                        Status = FollowUpStatus.Unsupported,
                        DisplayText = "The earlier result does not contain two comparable measurements, so I can't compare them. Please ask for fresh readings.",
                        SnapshotCapturedAt = snapshot.CapturedAt,
                        SnapshotIsStale = stale,
                    };
                }
                var left = metrics[0];
                var right = metrics[1];
                if (kind == FollowUpKind.WhichIsBetter)
                {
                    var comparison = _evaluator.Compare(left, right);
                    if (!comparison.Success)
                    {
                        return new FollowUpOutcome
                        {
                            Kind = kind,
                            Status = FollowUpStatus.Unsupported,
                            DisplayText = $"I can't compare those earlier readings: {comparison.Detail}",
                            SnapshotCapturedAt = snapshot.CapturedAt,
                            SnapshotIsStale = stale,
                        };
                    }
                    var fact = new ComputedFact
                    {
                        Id = "followup-compare",
                        Kind = FactKind.Comparison,
                        Label = left.Label,
                        NumericValue = left.Value,
                        OtherLabel = right.Label,
                        OtherNumericValue = right.Value,
                        Unit = left.Unit,
                        Dimension = left.Dimension,
                        Relation = comparison.Value == ComparisonDirection.Greater ? "greater" : comparison.Value == ComparisonDirection.Less ? "less" : "equal",
                        MeasuredAt = left.MeasuredAt,
                        IsStale = stale || left.IsStale || right.IsStale,
                    };
                    return new FollowUpOutcome
                    {
                        Kind = kind,
                        Status = FollowUpStatus.AnsweredFromSnapshot,
                        DisplayText = $"Based on the earlier reading at {stamp}:\n{FactRenderer.RenderFact(fact)}{(staleNote.Length > 0 ? "\n" + staleNote.Trim() : string.Empty)}",
                        Facts = [fact],
                        SnapshotCapturedAt = snapshot.CapturedAt,
                        SnapshotIsStale = stale,
                    };
                }
                var difference = _evaluator.Difference(left, right);
                if (!difference.Success)
                {
                    return new FollowUpOutcome
                    {
                        Kind = kind,
                        Status = FollowUpStatus.Unsupported,
                        DisplayText = $"I can't compute the difference between those earlier readings: {difference.Detail}",
                        SnapshotCapturedAt = snapshot.CapturedAt,
                        SnapshotIsStale = stale,
                    };
                }
                var diffFact = new ComputedFact
                {
                    Id = "followup-diff",
                    Kind = FactKind.Difference,
                    Label = left.Label,
                    OtherLabel = right.Label,
                    NumericValue = difference.Value,
                    Unit = left.Unit,
                    Dimension = left.Dimension,
                    MeasuredAt = left.MeasuredAt,
                    IsStale = stale,
                };
                return new FollowUpOutcome
                {
                    Kind = kind,
                    Status = FollowUpStatus.AnsweredFromSnapshot,
                    DisplayText = $"Based on the earlier reading at {stamp}:\n{FactRenderer.RenderFact(diffFact)}{(staleNote.Length > 0 ? "\n" + staleNote.Trim() : string.Empty)}",
                    Facts = [diffFact],
                    SnapshotCapturedAt = snapshot.CapturedAt,
                    SnapshotIsStale = stale,
                };
            }

            return new FollowUpOutcome
            {
                Kind = kind,
                Status = FollowUpStatus.Unsupported,
                DisplayText = "I can't answer that from the previous result. Please ask the question again with the measurement you want.",
                SnapshotCapturedAt = snapshot.CapturedAt,
                SnapshotIsStale = stale,
            };
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("Result follow-up failed: {Type}", ex.GetType().Name);
            return new FollowUpOutcome
            {
                Kind = request.ExplicitKind ?? FollowUpKind.General,
                Status = FollowUpStatus.Unsupported,
                DisplayText = "I couldn't use the previous result context.",
                FailureReason = "follow-up stage error",
            };
        }
    }

    private string Shorten(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length <= _options.ShortenAnswerMaxChars) return trimmed;
        var limit = _options.ShortenAnswerMaxChars;
        var candidate = trimmed[..limit];
        var sentenceEnd = candidate.LastIndexOfAny(['.', '!', '?']);
        if (sentenceEnd > limit / 2)
            return candidate[..(sentenceEnd + 1)].Trim();
        var wordEnd = candidate.LastIndexOf(' ');
        if (wordEnd > limit / 2) candidate = candidate[..wordEnd];
        return candidate.TrimEnd(',', ';', ':', ' ') + "…";
    }
}
