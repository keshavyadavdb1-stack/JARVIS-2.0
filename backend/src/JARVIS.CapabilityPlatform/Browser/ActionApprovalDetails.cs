using System.Globalization;
using System.Text.Json;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.CapabilityPlatform.Browser;

/// <summary>
/// Names what an approval is really about: the website and filled values for SubmitWebForm, the
/// folder and how much is in it for a deletion, and the requested values for everything else.
/// </summary>
public sealed class ActionApprovalDetails(BrowserSessionStore session) : IApprovalDetails
{
    private const int MaxValueLength = 300;

    /// <summary>Counting stops here, so a huge folder cannot hold up the prompt.</summary>
    internal const int MaxCountedFiles = 10_000;

    private const int MaxArguments = 12;

    public string? Describe(CapabilityId capability, object? arguments) =>
        capability == CapabilityId.DeleteFolder || capability == CapabilityId.DeleteFile ? DescribeDeletion(arguments)
        : capability == CapabilityId.SubmitWebForm ? DescribeWebForm()
        : capability == CapabilityId.ClickUiElement ? DescribeClick(arguments)
        : capability == CapabilityId.ExtractPageContent ? DescribePageRead()
        : DescribeArguments(arguments);

    /// <summary>The folder, app or text that was asked for, so the prompt is never just a capability name.</summary>
    private static string? DescribeArguments(object? arguments)
    {
        if (arguments is not IEnumerable<KeyValuePair<string, object>> pairs) return null;
        var lines = pairs
            .Select(p => (p.Key, Value: p.Value switch
            {
                null => "",
                string text => text,
                JsonElement json => json.ToString(),
                IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
                var other => JsonSerializer.Serialize(other)
            }))
            // The session id is JARVIS's own bookkeeping, not something the user asked for.
            .Where(p => !string.IsNullOrWhiteSpace(p.Value) && !p.Key.Equals("sessionId", StringComparison.OrdinalIgnoreCase))
            .Select(p => $"{Label(p.Key)}: {OneLine(p.Value)}")
            .ToList();
        if (lines.Count == 0) return null;
        if (lines.Count > MaxArguments)
            lines = [.. lines.Take(MaxArguments), $"… and {lines.Count - MaxArguments} more"];
        return string.Join(Environment.NewLine, lines);
    }

    // "destinationPath" reads as "Destination path".
    private static string Label(string key)
    {
        var words = string.Concat(OneLine(key).Select((c, i) =>
            i > 0 && char.IsUpper(c) && !char.IsUpper(key[i - 1]) ? $" {char.ToLowerInvariant(c)}" : c.ToString()));
        return words.Length == 0 ? key : char.ToUpperInvariant(words[0]) + words[1..];
    }

    /// <summary>Names the real control, and remembers it so that only this one can be clicked.</summary>
    private static string? DescribeClick(object? arguments)
    {
        ClickUiElementArgs? args;
        try { args = JsonSerializer.Deserialize<ClickUiElementArgs>(JsonSerializer.Serialize(arguments), JsonSerializerOptions.Web); }
        catch (JsonException) { return null; }
        if (args is null) return null;

        UiClickTarget? target = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            var found = Task.Run(() => UiAutomationHelper.FindElementAsync(
                args.WindowTitle, args.Name, args.AutomationId, args.ControlType, timeout.Token)).GetAwaiter().GetResult();
            if (found is not null) target = UiClickTarget.From(found);
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.Windows.Automation.ElementNotAvailableException
            or System.Runtime.InteropServices.COMException) { }

        var refused = target?.Refusal;
        UiClickApprovals.Remember(args, refused is null ? target : null);
        if (target is null) return "The control was not found, so nothing will be clicked.";
        return string.Join(Environment.NewLine,
            $"Application: {OneLine(target.ProcessName)}",
            $"Window: {OneLine(target.WindowTitle)}",
            $"Control: {OneLine(target.ElementName)} ({target.ElementType})",
            refused ?? "A click can send, buy or delete. The label does not prove what it does.");
    }

    private static string? DescribeDeletion(object? arguments)
    {
        if (arguments is not IEnumerable<KeyValuePair<string, object>> pairs) return null;
        var raw = pairs.FirstOrDefault(p => p.Key.Equals("path", StringComparison.OrdinalIgnoreCase)).Value;
        if ((raw is JsonElement json ? json.ToString() : raw as string) is not { } path ||
            !UserProfilePaths.TryResolveUnderProfile(path, out var full, out _))
            return null;   // the handler refuses it and says why

        if (File.Exists(full)) return $"File: {OneLine(full)}";
        if (!Directory.Exists(full)) return null;

        var contents = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        int files;
        try { files = Directory.EnumerateFiles(full, "*", contents).Take(MaxCountedFiles + 1).Count(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { files = -1; }
        var inside = files switch
        {
            < 0 => "could not be counted",
            0 => "no files",
            1 => "1 file",
            > MaxCountedFiles => $"more than {MaxCountedFiles:N0} files",
            _ => $"{files:N0} files"
        };
        return $"Folder: {OneLine(full)}{Environment.NewLine}Inside it, with subfolders: {inside}";
    }

    // The punycode host, so a look-alike address cannot pass for the real one.
    private static string Website(Uri url) => $"Website: {url.Scheme}://{url.IdnHost}{(url.IsDefaultPort ? "" : $":{url.Port}")}";

    private string DescribePageRead() => string.Join(Environment.NewLine,
        session.Current is { } page ? Website(page.Url) : "Website: the page JARVIS just opened",
        "JARVIS reads the text shown on this page in your browser, including anything you see because you are signed in.");

    private string? DescribeWebForm()
    {
        if (session.Current is not { } page) return null;
        lock (FillWebFormHandler.Staged)
        {
            session.ApprovedStaging = FillWebFormHandler.StagingVersion;
            var lines = new List<string> { Website(page.Url) };
            if (FillWebFormHandler.Staged.Count == 0)
                lines.Add("No values have been filled yet.");
            else
            {
                lines.AddRange(FillWebFormHandler.Staged.Select(field => $"{OneLine(field.Key)}: {OneLine(field.Value)}"));
                lines.Add("Anything else already in the form is sent too.");
            }
            return string.Join(Environment.NewLine, lines);
        }
    }

    // A value must not be able to look like another line of the prompt.
    private static string OneLine(string text)
    {
        var clean = new string(text.Select(c => char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? ' ' : c).ToArray());
        return clean.Length <= MaxValueLength ? clean : $"{clean[..MaxValueLength]}… ({text.Length} characters)";
    }
}
