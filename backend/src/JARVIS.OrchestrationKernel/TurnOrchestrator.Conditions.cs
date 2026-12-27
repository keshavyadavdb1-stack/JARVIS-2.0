using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;

namespace JARVIS.OrchestrationKernel;

/// <summary>
/// "If the battery is below 20%, tell me": checks the condition once, through the capability that
/// already reads it, then either runs the action as an ordinary request of this turn or says why not.
/// </summary>
internal sealed partial class TurnOrchestrator
{
    /// <param name="Holds">True or false when known; null when it could not be checked.</param>
    /// <param name="Finding">A sentence that says what was found, or why the check failed.</param>
    internal sealed record ConditionCheck(bool? Holds, string Finding, bool Denied = false);

    private async Task RunConditionalAsync(ClassifiedRequest request, ConditionalCommand command,
        ChannelWriter<TurnStateUpdate> writer, CancellationToken ct)
    {
        var corr = request.CorrelationId;
        await writer.WriteAsync(State(corr, TurnState.Understood, "Checking the condition"), ct);

        if (command.Condition.Kind == ConditionKind.PreviousStepFailed)
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Clarifying, command.OnlyStops
                ? "Nothing is running now, so there is nothing to stop. To stop part-way, put it in the same request, for example \"open Notepad, and if that fails, stop, then type hello\"."
                : "I don't carry one request's result over to the next. Put both steps in the same request and I can check it."), ct);
            return;
        }

        var check = await CheckConditionAsync(request, command.Condition, writer, ct);
        ct.ThrowIfCancellationRequested();
        if (check.Holds is not { } holds)
        {
            // Not knowing is never a reason to act, and not a reason to do the opposite either.
            await writer.WriteAsync(Terminal(corr, check.Denied ? TurnState.Denied : TurnState.Clarifying,
                $"{check.Finding} So I haven't done anything about \"{command.Action}\"."), ct);
            return;
        }

        if (command.ReportsCondition)
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Presented, check.Finding,
                completion: TurnCompletion.CapabilityCompleted), ct);
            return;
        }

        var met = holds != command.Condition.Negated;
        var action = met ? command.Action : command.Otherwise;
        if (action is null)
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Presented, command.TellsTheReading
                ? $"{check.Finding} So there's nothing to tell you about that right now. I checked once, just now."
                : $"{check.Finding} So I skipped \"{command.Action}\".",
                completion: TurnCompletion.CapabilityCompleted), ct);
            return;
        }
        if (command.TellsTheReading && met)
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Presented, check.Finding,
                completion: TurnCompletion.CapabilityCompleted), ct);
            return;
        }

        // The action is an ordinary request from here: same understanding, approval and reporting.
        var session = new SessionContextReference(request.SessionId, corr);
        var classified = await _classifier.ClassifyAsync(action, session, ct);
        if (classified.IntentName == RequestClassifier.ConditionalIntent)
        {
            await writer.WriteAsync(Terminal(corr, TurnState.Clarifying,
                $"{check.Finding} The rest has a condition of its own, so I haven't done it. Please ask for \"{action}\" separately."), ct);
            return;
        }
        await RunStateMachineAsync(request with { OriginalText = action, Classification = ToStep(classified) },
            new LeadingSentenceWriter(writer, check.Finding), ct);
    }

    private async Task<ConditionCheck> CheckConditionAsync(ClassifiedRequest request, Condition condition,
        ChannelWriter<TurnStateUpdate> writer, CancellationToken ct)
    {
        async Task<CapabilityResult> Read(CapabilityId capability, Dictionary<string, object> arguments) =>
            ExecutionResult(await DispatchLocalStepAsync(request,
                AppendLocalStep(CreateLocalPlan(request, 1, TimeSpan.FromSeconds(30)), capability, arguments, 0, []),
                new LocalTaskOrchestrator.ExecutionRun(null), writer, ct));

        ConditionCheck Unknown(CapabilityResult result, string what) =>
            new(null, $"I couldn't check {what}: {ComposeIncompleteResult(result).TrimEnd('.')}.",
                result.FailureCause == CapabilityFailureCause.Unauthorized);

        switch (condition.Kind)
        {
            case ConditionKind.BatteryLevel or ConditionKind.BatteryCharging:
            {
                var result = await Read(CapabilityId.GetBatteryInfo, []);
                if (result.Outcome != CapabilityResultOutcome.Success) return Unknown(result, "the battery");
                return ReadBattery(condition, result.OutputPayload);
            }
            case ConditionKind.Raining:
            {
                var sentence = condition.Subject is { } place ? $"what is the weather in {place}" : "what is the weather";
                var arguments = DeterministicCommandMatcher.TryMatch(sentence) is { IntentName: "GetWeather" } match
                    ? new Dictionary<string, object>(match.Entities) : new Dictionary<string, object> { ["Location"] = condition.Subject ?? "" };
                var result = await Read(CapabilityId.GetWeather, arguments);
                if (result.Outcome != CapabilityResultOutcome.Success) return Unknown(result, "the weather");
                return ReadRain(GetProp(result.OutputPayload, "summary"), GetProp(result.OutputPayload, "location"));
            }
            case ConditionKind.PathExists:
            {
                var path = condition.Subject!;
                var result = await Read(CapabilityId.GetFileInfo, new() { ["path"] = path });
                if (result.FailureCause == CapabilityFailureCause.NotFound && result.Outcome != CapabilityResultOutcome.Success)
                    return new(false, $"{path} doesn't exist.");
                if (result.Outcome != CapabilityResultOutcome.Success) return Unknown(result, path);
                var folder = GetProp(result.OutputPayload, "type") == "directory";
                return condition.Folder && !folder
                    ? new(false, $"{path} is a file, not a folder.")
                    : new(true, $"{path} exists.");
            }
            case ConditionKind.AppOpen:
            {
                var names = AppNames(condition.Subject!);
                var found = new List<CapabilityResult>();
                foreach (var name in names)
                    found.Add(await Read(CapabilityId.ListRunningProcesses, new() { ["nameContains"] = name, ["maxResults"] = 200 }));
                var windows = await Read(CapabilityId.ListOpenWindows, []);
                if (found.FirstOrDefault(r => r.Outcome != CapabilityResultOutcome.Success) is { } failed)
                    return Unknown(failed, $"whether {condition.Subject} is open");
                if (windows.Outcome != CapabilityResultOutcome.Success)
                    return Unknown(windows, $"whether {condition.Subject} is open");
                return ReadAppOpen(condition.Subject!, names, found.SelectMany(r => Rows(r.OutputPayload, "processes"))
                    .Select(row => GetProp(row, "ProcessName") ?? ""), windows.OutputPayload);
            }
            default:
                return new(null, $"I can't check whether {condition.Text}.");
        }
    }

    internal static ConditionCheck ReadBattery(Condition condition, object? payload)
    {
        if (!bool.TryParse(GetProp(payload, "IsPresent"), out var present))
            return new(null, "I couldn't read the battery.");
        if (!present) return new(null, "This computer doesn't report a battery.");
        var reading = FormatBatteryInfoResult(payload).TrimEnd('.') + ".";
        if (condition.Kind == ConditionKind.BatteryCharging)
        {
            return bool.TryParse(GetProp(payload, "IsCharging"), out var charging) &&
                   bool.TryParse(GetProp(payload, "IsOnAcPower"), out var plugged)
                ? new(condition.Text.Contains("plugged", StringComparison.OrdinalIgnoreCase) ? plugged : charging, reading)
                : new(null, "I couldn't tell whether the battery is charging.");
        }
        if (!int.TryParse(GetProp(payload, "ChargePercent"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var percent) ||
            percent is < 0 or > 100)
            return new(null, "Windows didn't report the battery level.");
        var holds = condition.Below ? percent < condition.Level : percent > condition.Level;
        return new(holds, $"The battery is at {percent}%, which is {(holds ? "" : "not ")}{(condition.Below ? "below" : "above")} {condition.Level:0}%.");
    }

    // The one-line report carries the condition as a symbol only ("Delhi: 🌦 +30°C").
    private static readonly Regex RainSymbol = new("🌦|🌧|🌩|⛈", RegexOptions.CultureInvariant);
    private static readonly Regex DrySymbol = new("☀|☁|⛅|🌤|🌥|🌫|🌨|❄", RegexOptions.CultureInvariant);

    internal static ConditionCheck ReadRain(string? summary, string? location)
    {
        var where = string.IsNullOrWhiteSpace(location) ? "" : $" in {location}";
        if (summary is not null && RainSymbol.IsMatch(summary)) return new(true, $"It's raining{where}.");
        if (summary is not null && DrySymbol.IsMatch(summary)) return new(false, $"It isn't raining{where}.");
        return new(null, $"The weather report{where} doesn't say whether it's raining.");
    }

    /// <summary>The app's own name and, when JARVIS knows how it is started, the program behind it.</summary>
    internal static IReadOnlyList<string> AppNames(string app)
    {
        var names = new List<string> { app };
        if (LaunchApplicationHandler.KnownProgram(app) is { } program && !program.Contains(':'))
            names.Add(Path.GetFileNameWithoutExtension(program));
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static ConditionCheck ReadAppOpen(string app, IReadOnlyList<string> names, IEnumerable<string> processes, object? windows)
    {
        static string Compact(string s) => Regex.Replace(s, @"[^\p{L}\p{N}]", "").ToLowerInvariant();
        var wanted = names.Select(Compact).Where(n => n.Length > 0).ToArray();
        bool IsApp(string process)
        {
            var name = Compact(process);
            return wanted.Any(w => name == w || w.Length >= 4 && name == w + "app");
        }

        var open = Rows(windows, null).Any(window =>
        {
            var title = GetProp(window, "Title") ?? "";
            return title != "Program Manager" && (IsApp(GetProp(window, "ProcessName") ?? "") ||
                names.Any(n => title.Equals(n, StringComparison.OrdinalIgnoreCase) ||
                               title.EndsWith(" - " + n, StringComparison.OrdinalIgnoreCase)));
        });
        // Explorer is always running: only a window of it counts as open.
        if (!open && !wanted.Contains("explorer")) open = processes.Any(IsApp);
        if (open) return new(true, $"{Sentence(app)} is open.");
        return LaunchApplicationHandler.KnownProgram(app) is null
            ? new(null, $"I can't tell whether {app} is open, because I don't know its program name.")
            : new(false, $"{Sentence(app)} isn't open.");
    }

    private static string Sentence(string name) => name.Length == 0 ? name : char.ToUpperInvariant(name[0]) + name[1..];

    private static IEnumerable<object> Rows(object? payload, string? property)
    {
        var rows = property is null ? payload : payload?.GetType().GetProperty(property)?.GetValue(payload);
        return rows is IEnumerable list and not string ? list.Cast<object>() : [];
    }

    /// <summary>Puts what the check found in front of the action's own reply.</summary>
    private sealed class LeadingSentenceWriter(ChannelWriter<TurnStateUpdate> inner, string sentence) : ChannelWriter<TurnStateUpdate>
    {
        private bool _said;

        public override bool TryWrite(TurnStateUpdate item)
        {
            if (!_said && item.FinalOutcome is null && !string.IsNullOrEmpty(item.AssistantTextFragment))
            {
                _said = true;   // streamed text: the sentence goes first
                item = item with { AssistantTextFragment = sentence + " " + item.AssistantTextFragment };
            }
            else if (item.FinalOutcome is { } outcome)
            {
                var text = string.IsNullOrWhiteSpace(outcome.AssistantText) ? sentence : sentence + " " + outcome.AssistantText;
                item = item with
                {
                    AssistantTextFragment = _said || item.AssistantTextFragment is null ? item.AssistantTextFragment : text,
                    FinalOutcome = new TurnOutcome
                    {
                        Kind = outcome.Kind, CorrelationId = outcome.CorrelationId, AssistantText = text,
                        DenialReason = outcome.DenialReason, FailureCause = outcome.FailureCause,
                        Completion = outcome.Completion, Segments = outcome.Segments
                    }
                };
            }
            return inner.TryWrite(item);
        }

        public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default) =>
            inner.WaitToWriteAsync(cancellationToken);
    }
}
