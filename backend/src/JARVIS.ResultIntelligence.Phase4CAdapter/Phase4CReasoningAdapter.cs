using System.Globalization;
using System.Text.RegularExpressions;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.ResultIntelligence.Reasoning;
using JARVIS.Understanding;

namespace JARVIS.ResultIntelligence.Phase4CAdapter;

/// <summary>
/// Isolated adapter boundary between the provisional Phase 4C RequestStructure contract and the
/// neutral result-reasoning contract. This is the only file that references Phase 4C types; the
/// reasoner itself never sees RequestStructure and never re-parses the user request.
/// </summary>
public sealed class Phase4CReasoningAdapter
{
    private static readonly HashSet<string> RequiredTargetArguments = new(StringComparer.OrdinalIgnoreCase)
    {
        "appIdentifier", "windowPattern", "processName", "path", "url", "query", "name", "source", "destination",
        "sourcePath", "destinationPath", "oldPath", "newPath", "outputPath", "searchPath", "referenceImagePath",
        "personaId", "drive", "driveName", "drives", "excludeDrives"
    };

    private sealed record ReadBinding(StepExecutionResult? Step, string? Reason);

    public ResultReasoningRequest ToReasoningRequest(
        RequestStructure structure,
        IReadOnlyList<StepExecutionResult> stepResults,
        Guid sessionId,
        CorrelationId correlationId,
        TaskPlanningBudget? budget = null,
        bool requiresFreshMeasurement = false)
    {
        var readRequirements = structure.Requirements
            .Where(r => r.Kind == RequestRequirementKind.InformationRead)
            .ToList();
        var bindings = AssociateReads(readRequirements, stepResults);
        var requirements = new List<ReasoningRequirement>();
        var links = new List<RequirementResultLinkView>();
        var readLinkByRequirement = new Dictionary<string, (RequirementResultLink Link, CapabilityId? Capability, string? Reason)>(StringComparer.Ordinal);

        foreach (var read in readRequirements)
        {
            var binding = bindings.TryGetValue(read.Id, out var b)
                ? b
                : new ReadBinding(null, "no executed result was associated with this requirement");
            var requiredCaps = read.CapabilityId is { } id && !id.IsEmpty ? new[] { id } : [];
            var link = RequirementResultLink.Bind(read, requiredCaps, binding.Step?.StepIndex, binding.Step);
            var reason = binding.Step is not null && !link.Satisfied
                ? "the associated step did not complete successfully"
                : binding.Reason;
            readLinkByRequirement[read.Id] = (link, read.CapabilityId, reason);
        }

        foreach (var requirement in structure.Requirements)
        {
            var kind = MapKind(requirement.Kind);
            if (kind is null) continue;
            var mapped = kind.Value;
            requirements.Add(new ReasoningRequirement(
                requirement.Id,
                mapped,
                requirement.InputRequirementIds,
                requirement.SourceText,
                requirement.CapabilityId,
                requirement.Unresolved,
                requirement.HandledByCapability,
                BuildFilterSpec(requirement, structure, readLinkByRequirement, mapped)));

            if (mapped == ReasoningRequirementKind.InformationRead)
            {
                if (readLinkByRequirement.TryGetValue(requirement.Id, out var bound))
                {
                    links.Add(ToView(bound.Link, mapped, bound.Reason));
                    continue;
                }
                var fallbackLink = RequirementResultLink.Bind(
                    requirement,
                    requirement.CapabilityId is { } cap && !cap.IsEmpty ? new[] { cap } : [],
                    null,
                    null);
                links.Add(ToView(fallbackLink, mapped, "no executed result was associated with this requirement"));
                continue;
            }

            var operandCapabilities = new List<CapabilityId>();
            var operandSatisfied = true;
            StepExecutionResult? linkedStep = null;
            var linkedStepCount = 0;
            foreach (var inputId in requirement.InputRequirementIds)
            {
                if (readLinkByRequirement.TryGetValue(inputId, out var readInfo))
                {
                    if (readInfo.Capability is { } cap && !cap.IsEmpty) operandCapabilities.Add(cap);
                    operandSatisfied &= readInfo.Link.Satisfied;
                    if (readInfo.Link.StepResult is { } step)
                    {
                        linkedStep ??= step;
                        linkedStepCount++;
                    }
                }
                else
                {
                    var input = structure.Requirements.FirstOrDefault(r => r.Id == inputId);
                    if (input?.CapabilityId is { } inputCap && !inputCap.IsEmpty) operandCapabilities.Add(inputCap);
                    else operandSatisfied = false;
                }
            }
            if (requirement.InputRequirementIds.Count == 0 && requirement.IsResponseRequirement)
                operandSatisfied = false;

            var singleLinkedStep = linkedStepCount == 1 ? linkedStep : null;
            var responseLink = RequirementResultLink.Bind(requirement, operandCapabilities.Distinct().ToList(), singleLinkedStep?.StepIndex, singleLinkedStep);
            links.Add(new RequirementResultLinkView(
                responseLink.RequirementId,
                mapped,
                responseLink.InputRequirementIds,
                responseLink.RequiredReadCapabilities,
                responseLink.StepIndex,
                responseLink.StepResult,
                responseLink.Satisfied && operandSatisfied));
        }

        return new ResultReasoningRequest
        {
            SessionId = sessionId,
            CorrelationId = correlationId,
            UserRequestText = structure.OriginalText,
            StepResults = stepResults,
            Requirements = requirements,
            Links = links,
            PlanningBudget = budget,
            RequestsCurrentMeasurement = requiresFreshMeasurement,
        };
    }

    private static Dictionary<string, ReadBinding> AssociateReads(
        IReadOnlyList<RequestRequirement> reads,
        IReadOnlyList<StepExecutionResult> steps)
    {
        var result = new Dictionary<string, ReadBinding>(StringComparer.Ordinal);
        var used = new HashSet<StepExecutionResult>(ReferenceEqualityComparer.Instance);
        var assignedRead = new Dictionary<StepExecutionResult, RequestRequirement>(ReferenceEqualityComparer.Instance);
        var ordered = reads
            .Select((read, order) => (read, order))
            .OrderBy(x => x.read.SourceClauseIndex)
            .ThenBy(x => x.order)
            .Select(x => x.read)
            .ToList();

        void Bind(RequestRequirement read, StepExecutionResult step)
        {
            result[read.Id] = new ReadBinding(step, null);
            used.Add(step);
            assignedRead[step] = read;
        }

        foreach (var read in ordered)
        {
            if (read.CapabilityId is not { } capability || capability.IsEmpty) continue;
            var compatible = steps
                .Where(s => s.CapabilityId == capability && TargetsCompatible(read, s))
                .ToList();
            var exact = compatible
                .Where(s => s.StepIndex == read.SourceClauseIndex && !used.Contains(s))
                .ToList();
            if (exact.Count == 1) Bind(read, exact[0]);
        }

        var remaining = ordered.Where(r => !result.ContainsKey(r.Id)).ToList();
        while (remaining.Count > 0)
        {
            var read = remaining[0];
            if (read.CapabilityId is not { } capability || capability.IsEmpty)
            {
                result[read.Id] = new ReadBinding(null, "the required read capability was not identified");
                remaining.Remove(read);
                continue;
            }

            var sameCapability = steps.Where(s => s.CapabilityId == capability).ToList();
            if (sameCapability.Count == 0)
            {
                foreach (var item in remaining.Where(r => r.CapabilityId == capability).ToList())
                {
                    result[item.Id] = new ReadBinding(null, "no executed step exists for the required capability");
                    remaining.Remove(item);
                }
                continue;
            }

            var group = remaining
                .Where(r => r.CapabilityId == capability && SameTargetSignature(r, read))
                .ToList();
            var compatible = sameCapability
                .Where(s => group.All(r => TargetsCompatible(r, s)))
                .ToList();
            if (compatible.Count == 0)
            {
                foreach (var item in group)
                {
                    result[item.Id] = new ReadBinding(null, "no executed step matches the required target");
                    remaining.Remove(item);
                }
                continue;
            }

            var available = compatible
                .Where(s => !used.Contains(s))
                .OrderBy(s => s.StepIndex)
                .ToList();
            if (available.Count == group.Count && group.Count > 0)
            {
                for (var i = 0; i < group.Count; i++) Bind(group[i], available[i]);
            }
            else if (group.Count == 1)
            {
                var item = group[0];
                if (available.Count == 1)
                {
                    Bind(item, available[0]);
                }
                else if (available.Count > 1)
                {
                    var successes = available.Where(IsCompletedSuccess).ToList();
                    if (successes.Count == 1) Bind(item, successes[0]);
                    else result[item.Id] = new ReadBinding(null, "ambiguous: multiple executed results match the same capability and target");
                }
                else
                {
                    var reusable = compatible.FirstOrDefault(s =>
                        used.Contains(s) &&
                        assignedRead.TryGetValue(s, out var owner) &&
                        owner.SourceClauseIndex == item.SourceClauseIndex);
                    if (reusable is not null) result[item.Id] = new ReadBinding(reusable, null);
                    else result[item.Id] = new ReadBinding(null, "no executed step is associated with this requirement");
                }
            }
            else
            {
                var reason = available.Count == 0
                    ? "no executed step is associated with this requirement"
                    : "ambiguous: the executed results cannot be distinguished between these requirements";
                foreach (var item in group)
                    result[item.Id] = new ReadBinding(null, reason);
            }

            foreach (var item in group) remaining.Remove(item);
        }

        return result;
    }

    private static bool IsCompletedSuccess(StepExecutionResult step) =>
        step.Status == StepExecutionStatus.Completed &&
        step.CapabilityResult?.Outcome == CapabilityResultOutcome.Success;

    private static bool SameTargetSignature(RequestRequirement left, RequestRequirement right) =>
        string.Equals(TargetSignature(left.Match?.Entities), TargetSignature(right.Match?.Entities), StringComparison.Ordinal);

    private static string TargetSignature(IReadOnlyDictionary<string, object>? entities)
    {
        if (entities is null || entities.Count == 0) return string.Empty;
        var parts = new List<string>();
        foreach (var (key, value) in entities.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            var text = ValueText(value);
            if (string.IsNullOrWhiteSpace(text)) continue;
            parts.Add($"{key.ToLowerInvariant()}={NormalizeValue(key, text)}");
        }
        return string.Join("|", parts);
    }

    private static bool TargetsCompatible(RequestRequirement read, StepExecutionResult step)
    {
        var entities = read.Match?.Entities;
        if (entities is null || entities.Count == 0) return true;
        foreach (var (key, expected) in entities)
        {
            var expectedText = ValueText(expected);
            if (string.IsNullOrWhiteSpace(expectedText)) continue;
            string? actualText = null;
            if (step.ResolvedArguments is { } arguments)
            {
                foreach (var (argumentKey, argumentValue) in arguments)
                {
                    if (!string.Equals(argumentKey, key, StringComparison.OrdinalIgnoreCase)) continue;
                    actualText = ValueText(argumentValue);
                    break;
                }
            }
            if (actualText is null)
            {
                if (RequiredTargetArguments.Contains(key)) return false;
                continue;
            }
            if (!ValuesEqual(key, expectedText, actualText)) return false;
        }
        return true;
    }

    private static string ValueText(object? value) => value switch
    {
        null => string.Empty,
        string text => text,
        System.Collections.IEnumerable items => string.Join(",",
            items.Cast<object?>().Select(ValueText).Where(part => part.Length > 0)),
        _ => value.ToString() ?? string.Empty
    };

    private static bool ValuesEqual(string key, string expected, string actual)
    {
        var left = NormalizeValue(key, expected);
        var right = NormalizeValue(key, actual);
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase)) return true;
        if (double.TryParse(left, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var leftNumber) &&
            double.TryParse(right, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var rightNumber))
            return Math.Abs(leftNumber - rightNumber) < 0.0001;
        return false;
    }

    private static string NormalizeValue(string key, string value)
    {
        var trimmed = value.Trim().Trim('"', '\'', '“', '”', '‘', '’');
        if (string.Equals(key, "appIdentifier", StringComparison.OrdinalIgnoreCase))
            return EntityExtractor.NormalizeApplicationName(trimmed);
        if (key.Contains("path", StringComparison.OrdinalIgnoreCase))
            return trimmed.Replace('/', '\\').TrimEnd('\\');
        if (IsDriveKey(key))
        {
            var labels = trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(label => DriveLabel.Normalize(label) ?? label.Trim().ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(label => label, StringComparer.OrdinalIgnoreCase);
            return string.Join(",", labels);
        }
        return trimmed;
    }

    private static bool IsDriveKey(string key) =>
        key.Equals("drive", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("driveName", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("drives", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("excludeDrives", StringComparison.OrdinalIgnoreCase);

    private static RequirementResultLinkView ToView(RequirementResultLink link, ReasoningRequirementKind kind, string? reason = null) => new(
        link.RequirementId,
        kind,
        link.InputRequirementIds,
        link.RequiredReadCapabilities,
        link.StepIndex,
        link.StepResult,
        link.Satisfied)
    {
        AssociationReason = reason
    };

    private static readonly Regex ThresholdCue = new(
        @"(?<dir>over|above|more\s+than|greater\s+than|at\s+least|>=|under|below|less\s+than|smaller\s+than|at\s+most|<=)\s+(?<num>\d+(?:\.\d+)?)\s*(?<unit>tb|gb|mb|%)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static ReasoningFilterSpec? BuildFilterSpec(
        RequestRequirement requirement,
        RequestStructure structure,
        IReadOnlyDictionary<string, (RequirementResultLink Link, CapabilityId? Capability, string? Reason)> readLinks,
        ReasoningRequirementKind kind)
    {
        if (kind is not (ReasoningRequirementKind.Filtering or ReasoningRequirementKind.Ranking or ReasoningRequirementKind.Comparison))
            return null;

        var capabilities = new List<CapabilityId>();
        if (requirement.CapabilityId is { IsEmpty: false } own) capabilities.Add(own);
        foreach (var inputId in requirement.InputRequirementIds)
            if (readLinks.TryGetValue(inputId, out var info) && info.Capability is { IsEmpty: false } cap)
                capabilities.Add(cap);
        var isDisk = capabilities.Any(cap => cap == CapabilityId.GetDiskInfo) ||
            requirement.SourceText.Contains("drive", StringComparison.OrdinalIgnoreCase) ||
            requirement.SourceText.Contains("disk", StringComparison.OrdinalIgnoreCase) ||
            requirement.SourceText.Contains("storage", StringComparison.OrdinalIgnoreCase) ||
            requirement.SourceText.Contains("ड्राइव", StringComparison.Ordinal);
        if (!isDisk) return null;

        var includes = new List<string>();
        var excludes = new List<string>();
        static void AddDrives(object? value, List<string> target)
        {
            foreach (var part in ValueText(value).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (DriveLabel.Normalize(part) is { } label && !target.Contains(label, StringComparer.OrdinalIgnoreCase))
                    target.Add(label);
        }
        void Collect(IReadOnlyDictionary<string, object>? entities)
        {
            if (entities is null) return;
            foreach (var (key, value) in entities)
            {
                if (key.Equals("drive", StringComparison.OrdinalIgnoreCase) || key.Equals("drives", StringComparison.OrdinalIgnoreCase))
                    AddDrives(value, includes);
                else if (key.Equals("excludeDrives", StringComparison.OrdinalIgnoreCase))
                    AddDrives(value, excludes);
            }
        }
        foreach (var inputId in requirement.InputRequirementIds)
            Collect(structure.Requirements.FirstOrDefault(read => read.Id == inputId)?.Match?.Entities);
        Collect(requirement.Match?.Entities);
        if (includes.Count == 0 && excludes.Count == 0 &&
            DriveRequestParser.TryParse(requirement.SourceText) is { IsAmbiguous: false } parsed)
        {
            includes.AddRange(parsed.Drives);
            excludes.AddRange(parsed.ExcludeDrives);
        }

        var metricField = ChooseDiskMetric(requirement.SourceText);
        var metricDisplay = DiskMetricDisplay(metricField);
        var threshold = kind == ReasoningRequirementKind.Filtering ? ThresholdCue.Match(requirement.SourceText) : null;
        var applyNumeric = threshold is { Success: true };
        var op = FilterOperator.Equal;
        var thresholdValue = 0.0;
        if (applyNumeric)
        {
            var direction = threshold!.Groups["dir"].Value.ToLowerInvariant();
            op = direction switch
            {
                "over" or "above" or "more than" or "greater than" => FilterOperator.GreaterThan,
                "at least" or ">=" => FilterOperator.GreaterOrEqual,
                "under" or "below" or "less than" or "smaller than" => FilterOperator.LessThan,
                "at most" or "<=" => FilterOperator.LessOrEqual,
                _ => FilterOperator.Equal
            };
            if (double.TryParse(threshold.Groups["num"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedValue))
                thresholdValue = parsedValue;
            else
                applyNumeric = false;
            var unit = threshold.Groups["unit"].Value.ToLowerInvariant();
            if (unit == "%")
            {
                metricField = "usedPercent";
                metricDisplay = DiskMetricDisplay(metricField);
            }
            else if (unit.Length > 0)
            {
                if (metricField == "usedPercent")
                {
                    metricField = "freeGb";
                    metricDisplay = DiskMetricDisplay(metricField);
                }
                thresholdValue = unit switch
                {
                    "tb" => thresholdValue * 1024,
                    "mb" => thresholdValue / 1024,
                    _ => thresholdValue
                };
            }
        }

        if (includes.Count == 0 && excludes.Count == 0 && !applyNumeric) return null;
        var labelOp = includes.Count > 0 ? FilterLabelOperator.In
            : excludes.Count > 0 ? FilterLabelOperator.NotIn : FilterLabelOperator.Any;
        var labels = includes.Count > 0 ? includes : excludes;
        return new ReasoningFilterSpec(
            "drives",
            metricField,
            op,
            thresholdValue,
            LabelField: "name",
            LabelOperator: labelOp,
            Labels: labels.Count > 0 ? labels.ToArray() : null,
            ApplyNumeric: applyNumeric,
            MetricDisplayName: metricDisplay);
    }

    private static string ChooseDiskMetric(string text)
    {
        var lower = text.ToLowerInvariant();
        if (Regex.IsMatch(lower, @"%|\b(?:percent|percentage|usage)\b|प्रतिशत|परसेंट")) return "usedPercent";
        if (Regex.IsMatch(lower, @"\b(?:used|occupied)\b|इस्तेमाल|उपयोग")) return "usedGb";
        if (Regex.IsMatch(lower, @"\b(?:total|capacity)\b|कुल|क्षमता")) return "totalGb";
        return "freeGb";
    }

    private static string DiskMetricDisplay(string metricField) => metricField switch
    {
        "freeGb" => "free space",
        "usedGb" => "used space",
        "totalGb" => "total capacity",
        "usedPercent" => "usage percentage",
        _ => metricField
    };

    private static ReasoningRequirementKind? MapKind(RequestRequirementKind kind) => kind switch
    {
        RequestRequirementKind.InformationRead => ReasoningRequirementKind.InformationRead,
        RequestRequirementKind.Comparison => ReasoningRequirementKind.Comparison,
        RequestRequirementKind.Assessment => ReasoningRequirementKind.Assessment,
        RequestRequirementKind.Explanation => ReasoningRequirementKind.Explanation,
        RequestRequirementKind.Filtering => ReasoningRequirementKind.Filtering,
        RequestRequirementKind.Ranking => ReasoningRequirementKind.Ranking,
        _ => null,
    };
}
