using System.Globalization;
using System.Text.Json;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;

namespace JARVIS.ResultIntelligence.Grounded;

/// <summary>
/// Converts executed step results into grounded, whitelisted, privacy-classified result models.
/// Never fabricates values; failed, partial, indeterminate, unverified, mutating and unclassified
/// executions are represented explicitly and cannot become successful facts.
/// </summary>
public sealed class ResultGrounder
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    private readonly ResultGroundingPolicy _policy;
    private readonly ResultReasoningOptions _options;
    private readonly TimeProvider _time;

    public ResultGrounder(ResultGroundingPolicy policy, ResultReasoningOptions options, TimeProvider time)
    {
        _policy = policy;
        _options = options;
        _time = time;
    }

    public IReadOnlyList<GroundedResult> GroundAll(IEnumerable<StepExecutionResult> stepResults, DateTimeOffset evaluatedAt) =>
        stepResults.Select(step => Ground(step, evaluatedAt)).ToList();

    public GroundedResult Ground(StepExecutionResult step, DateTimeOffset evaluatedAt)
    {
        var hasDescriptor = _policy.TryGetDescriptor(step.CapabilityId, out var descriptor);
        var isMutating = _policy.IsMutating(step.CapabilityId);
        var sensitivity = _policy.Classify(step.CapabilityId);
        var displayName = hasDescriptor ? descriptor.DisplayName : step.CapabilityId.ToString();
        var result = step.CapabilityResult;
        var verification = step.VerificationStatus;
        var capturedAt = ResolveExecutionTimestamp(step);
        var capturedSource = capturedAt is null ? CapturedAtSource.None : CapturedAtSource.ExecutionTimestamp;

        GroundedOutcomeStatus outcome;
        string? exclusion = null;
        var payloadCollected = false;
        var fields = new List<GroundedFieldValue>();
        var missing = new List<string>();

        if (isMutating || (hasDescriptor && !descriptor.IsReadOnly))
        {
            outcome = GroundedOutcomeStatus.MutatingNotReasoned;
            exclusion = "State-changing capability payloads are never treated as reasoning data.";
        }
        else if (!hasDescriptor)
        {
            outcome = GroundedOutcomeStatus.UnclassifiedNotReasoned;
            exclusion = "Capability has no result grounding descriptor (default-deny).";
        }
        else if (step.Status == StepExecutionStatus.Skipped)
        {
            outcome = GroundedOutcomeStatus.Skipped;
            exclusion = "Step was skipped.";
        }
        else if (result is null || step.Status != StepExecutionStatus.Completed)
        {
            outcome = MapFailureOutcome(step, result);
            exclusion = result?.FailureMessage ?? step.ErrorMessage ?? $"Step status was {step.Status}.";
        }
        else if (result.Outcome == CapabilityResultOutcome.Failure)
        {
            outcome = MapFailureOutcome(step, result);
            exclusion = result.FailureMessage ?? "Capability reported failure.";
        }
        else if (result.Outcome == CapabilityResultOutcome.PartialSuccess)
        {
            outcome = GroundedOutcomeStatus.Partial;
            exclusion = "Partial results are not treated as complete facts.";
        }
        else if (result.Outcome == CapabilityResultOutcome.Indeterminate)
        {
            outcome = GroundedOutcomeStatus.Indeterminate;
            exclusion = "Execution outcome is indeterminate.";
        }
        else if (verification == StepVerificationStatus.Unverified)
        {
            outcome = GroundedOutcomeStatus.Unverified;
            exclusion = "Step result could not be verified.";
        }
        else if (!descriptor.CollectPayload)
        {
            outcome = GroundedOutcomeStatus.Unavailable;
            exclusion = "Payload is classified as non-collectable.";
        }
        else
        {
            outcome = GroundedOutcomeStatus.Success;
            payloadCollected = true;
            ExtractPayload(result.OutputPayload, descriptor, fields, missing, ref capturedAt, ref capturedSource);
        }

        var eligible = outcome == GroundedOutcomeStatus.Success && payloadCollected;
        var freshness = ResolveFreshness(capturedAt, evaluatedAt);

        return new GroundedResult
        {
            StepIndex = step.StepIndex,
            StepId = step.StepId,
            CapabilityId = step.CapabilityId,
            CapabilityDisplayName = displayName,
            Outcome = outcome,
            FailureCause = result?.FailureCause,
            FailureMessage = result?.FailureMessage,
            ReconciliationGuidance = result?.ReconciliationGuidance,
            CompensationRequired = result?.CompensationRequired,
            VerificationStatus = verification,
            Sensitivity = sensitivity,
            IsReadOnly = hasDescriptor && descriptor.IsReadOnly,
            IsMutating = isMutating,
            PayloadCollected = payloadCollected,
            ExclusionReason = exclusion,
            CapturedAt = capturedAt,
            CapturedAtSource = capturedSource,
            Freshness = freshness,
            EligibleForReasoning = eligible,
            Fields = fields,
            MissingInformation = missing,
            ProvenanceNote = verification switch
            {
                StepVerificationStatus.IndependentlyVerified => "independently-verified",
                StepVerificationStatus.HandlerReported => "handler-reported",
                StepVerificationStatus.Unverified => "unverified",
                _ => "not-assessed"
            },
        };
    }

    private GroundedOutcomeStatus MapFailureOutcome(StepExecutionResult step, CapabilityResult? result)
    {
        if (result?.Outcome == CapabilityResultOutcome.PartialSuccess) return GroundedOutcomeStatus.Partial;
        if (result?.Outcome == CapabilityResultOutcome.Indeterminate) return GroundedOutcomeStatus.Indeterminate;
        if (result?.FailureCause is CapabilityFailureCause.Unauthorized or CapabilityFailureCause.NoAuthorizedScope
            or CapabilityFailureCause.InsufficientPrivilege or CapabilityFailureCause.BlockedByOpenApplicationations)
            return GroundedOutcomeStatus.Denied;
        return result?.Outcome == CapabilityResultOutcome.Failure || step.Status == StepExecutionStatus.Failed
            ? GroundedOutcomeStatus.Failed
            : GroundedOutcomeStatus.Unavailable;
    }

    private DateTimeOffset? ResolveExecutionTimestamp(StepExecutionResult step)
    {
        if (step.CompletedAt != default) return step.CompletedAt;
        if (step.StartedAt != default) return step.StartedAt;
        return null;
    }

    private ResultFreshness ResolveFreshness(DateTimeOffset? capturedAt, DateTimeOffset evaluatedAt)
    {
        if (capturedAt is null) return ResultFreshness.Unknown;
        var age = evaluatedAt - capturedAt.Value;
        return age <= _options.FreshnessWindow ? ResultFreshness.Fresh : ResultFreshness.Stale;
    }

    private void ExtractPayload(
        object? payload,
        ResultCapabilityDescriptor descriptor,
        List<GroundedFieldValue> fields,
        List<string> missing,
        ref DateTimeOffset? capturedAt,
        ref CapturedAtSource capturedSource)
    {
        if (payload is null)
        {
            missing.Add("result payload was empty");
            return;
        }

        JsonElement root;
        try
        {
            root = payload is JsonElement element
                ? element
                : JsonSerializer.SerializeToElement(payload, payload.GetType(), JsonOptions);
        }
        catch (Exception)
        {
            missing.Add("result payload could not be read");
            return;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            missing.Add("result payload was not an object");
            return;
        }

        if (descriptor.TimestampField is { Length: > 0 } timestampField &&
            TryGetProperty(root, timestampField, out var timestampElement) &&
            TryReadTimestamp(timestampElement, out var payloadTimestamp))
        {
            capturedAt = payloadTimestamp;
            capturedSource = CapturedAtSource.PayloadTimestamp;
        }

        var itemsCap = _options.MaxListItems;
        foreach (var fieldDescriptor in descriptor.Fields)
        {
            if (!TryGetProperty(root, fieldDescriptor.Name, out var property))
            {
                missing.Add($"{fieldDescriptor.Name} not present");
                continue;
            }

            if (TryReadField(property, fieldDescriptor, itemsCap, missing, out var field))
                fields.Add(field);
        }
    }

    private bool TryReadField(
        JsonElement element,
        ResultFieldDescriptor descriptor,
        int itemsCap,
        List<string> missing,
        out GroundedFieldValue field)
    {
        field = default!;
        switch (descriptor.Kind)
        {
            case GroundedFieldKind.Number:
            {
                if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var number) || !double.IsFinite(number))
                {
                    missing.Add($"{descriptor.Name} was not a valid number");
                    return false;
                }
                field = new GroundedFieldValue
                {
                    Name = descriptor.Name,
                    DisplayName = descriptor.DisplayName,
                    Kind = descriptor.Kind,
                    Number = number,
                    Unit = descriptor.Unit,
                    Dimension = descriptor.Dimension,
                    AllowSnapshot = descriptor.AllowSnapshot,
                };
                return true;
            }
            case GroundedFieldKind.Boolean:
            {
                if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    missing.Add($"{descriptor.Name} was not a boolean");
                    return false;
                }
                field = new GroundedFieldValue
                {
                    Name = descriptor.Name,
                    DisplayName = descriptor.DisplayName,
                    Kind = descriptor.Kind,
                    Boolean = element.GetBoolean(),
                    AllowSnapshot = descriptor.AllowSnapshot,
                };
                return true;
            }
            case GroundedFieldKind.Text:
            {
                if (element.ValueKind != JsonValueKind.String)
                {
                    missing.Add($"{descriptor.Name} was not text");
                    return false;
                }
                var raw = element.GetString() ?? string.Empty;
                var sanitized = SanitizeText(raw);
                var truncated = sanitized.Length > descriptor.MaxTextLength;
                var text = truncated ? sanitized[..descriptor.MaxTextLength] : sanitized;
                field = new GroundedFieldValue
                {
                    Name = descriptor.Name,
                    DisplayName = descriptor.DisplayName,
                    Kind = descriptor.Kind,
                    Text = text,
                    IsTruncated = truncated,
                    AllowSnapshot = descriptor.AllowSnapshot,
                };
                return true;
            }
            case GroundedFieldKind.Timestamp:
            {
                if (!TryReadTimestamp(element, out var timestamp))
                {
                    missing.Add($"{descriptor.Name} was not a valid timestamp");
                    return false;
                }
                field = new GroundedFieldValue
                {
                    Name = descriptor.Name,
                    DisplayName = descriptor.DisplayName,
                    Kind = descriptor.Kind,
                    Timestamp = timestamp,
                    AllowSnapshot = descriptor.AllowSnapshot,
                };
                return true;
            }
            case GroundedFieldKind.List:
            {
                if (element.ValueKind != JsonValueKind.Array)
                {
                    missing.Add($"{descriptor.Name} was not a list");
                    return false;
                }
                var rows = new List<GroundedListRow>();
                var itemFields = descriptor.ItemFields ?? [];
                foreach (var item in element.EnumerateArray().Take(itemsCap))
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var rowFields = new Dictionary<string, GroundedFieldValue>(StringComparer.OrdinalIgnoreCase);
                    var ignored = new List<string>();
                    foreach (var itemField in itemFields)
                    {
                        if (!TryGetProperty(item, itemField.Name, out var itemProperty)) continue;
                        if (TryReadField(itemProperty, itemField, itemsCap, ignored, out var value))
                            rowFields[itemField.Name] = value;
                    }
                    string? label = null;
                    if (descriptor.ItemLabelField is { Length: > 0 } labelField &&
                        rowFields.TryGetValue(labelField, out var labelValue))
                        label = labelValue.Text;
                    rows.Add(new GroundedListRow { Fields = rowFields, Label = label });
                }
                field = new GroundedFieldValue
                {
                    Name = descriptor.Name,
                    DisplayName = descriptor.DisplayName,
                    Kind = descriptor.Kind,
                    Rows = rows,
                    IsTruncated = element.GetArrayLength() > itemsCap,
                    AllowSnapshot = descriptor.AllowSnapshot,
                };
                return true;
            }
            case GroundedFieldKind.Object:
            {
                if (element.ValueKind == JsonValueKind.Null)
                {
                    missing.Add($"{descriptor.Name} was not present");
                    return false;
                }
                if (element.ValueKind != JsonValueKind.Object)
                {
                    missing.Add($"{descriptor.Name} was not an object");
                    return false;
                }
                var fields = new List<GroundedFieldValue>();
                var ignored = new List<string>();
                foreach (var objectField in descriptor.ObjectFields ?? [])
                {
                    if (!TryGetProperty(element, objectField.Name, out var objectProperty)) continue;
                    if (TryReadField(objectProperty, objectField, itemsCap, ignored, out var value))
                        fields.Add(value);
                }
                field = new GroundedFieldValue
                {
                    Name = descriptor.Name,
                    DisplayName = descriptor.DisplayName,
                    Kind = descriptor.Kind,
                    ObjectFields = fields,
                    AllowSnapshot = descriptor.AllowSnapshot,
                };
                return true;
            }
            default:
                return false;
        }
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value)) return true;
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static bool TryReadTimestamp(JsonElement element, out DateTimeOffset timestamp)
    {
        timestamp = default;
        if (element.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(element.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out timestamp))
            return true;
        return false;
    }

    internal static string SanitizeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var builder = new System.Text.StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsControl(ch) && ch is not ('\n' or '\t' or '\r')) continue;
            builder.Append(ch);
        }
        return builder.ToString().Trim();
    }
}

