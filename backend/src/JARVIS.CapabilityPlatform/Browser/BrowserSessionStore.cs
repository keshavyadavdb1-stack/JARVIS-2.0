using System.Net;
using System.Text.RegularExpressions;

namespace JARVIS.CapabilityPlatform.Browser;

/// <summary>
/// ADR-030 mechanism 1: HTTP + HTML (no JS, no pixel).
/// Holds the last navigated page so fill/submit stay same-origin.
/// </summary>
public sealed class BrowserSessionStore
{
    private readonly Lock _gate = new();
    private BrowserPage? _current;
    private Task<BrowserPage?>? _pendingPage;

    public BrowserPage? Current { get { lock (_gate) return _current; } }
    internal BrowserPage? StagedFormPage { get; set; }
    /// <summary>The staged values are also typed into the form in the person's browser.</summary>
    internal bool StagedInBrowser { get; set; }
    /// <summary>The staged values last shown in an approval prompt.</summary>
    internal long? ApprovedStaging { get; set; }

    public void Remember(BrowserPage page)
    {
        lock (_gate)
        {
            _current = page;
            _pendingPage = null;
        }
    }

    /// <summary>
    /// Whether reading the page now means reading the person's own browser: a plain download of a
    /// page that scripts build holds little more than its title. Unknown while the page still loads.
    /// </summary>
    internal bool MayNeedBrowserToRead { get { lock (_gate) return _pendingPage is not null || _current is { IsBuiltByScripts: true }; } }

    /// <summary>The last authorization was asked about reading the browser, not just the download.</summary>
    internal bool BrowserReadAuthorized { get; set; }

    internal bool TryReplace(BrowserPage expected, BrowserPage replacement)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_current, expected)) return false;
            _current = replacement;
            return true;
        }
    }

    internal bool TryStartNavigation(Func<bool> launch, Func<Task<BrowserPage?>> fetch)
    {
        var pending = new TaskCompletionSource<BrowserPage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!launch()) return false;
            _current = null;
            _pendingPage = pending.Task;
        }

        _ = CompleteNavigationAsync(pending, fetch);
        return true;
    }

    internal async ValueTask<BrowserPage?> WaitForCurrentAsync(CancellationToken ct)
    {
        Task<BrowserPage?> pending;
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (_pendingPage is null) return _current;
            pending = _pendingPage;
        }

        var page = await pending.WaitAsync(ct).ConfigureAwait(false);
        lock (_gate) return ReferenceEquals(page, _current) ? page : null;
    }

    private async Task CompleteNavigationAsync(TaskCompletionSource<BrowserPage?> pending, Func<Task<BrowserPage?>> fetch)
    {
        BrowserPage? page = null;
        try { page = await fetch().ConfigureAwait(false); }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_pendingPage, pending.Task))
                {
                    _current = page;
                    _pendingPage = null;
                }
                pending.TrySetResult(page);
            }
        }
    }

    public bool IsSameOrigin(Uri candidate) =>
        Current is { Url: var url }
        && string.Equals(url.Scheme, candidate.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(url.Host, candidate.Host, StringComparison.OrdinalIgnoreCase)
        && url.Port == candidate.Port;
}

public sealed record BrowserPage(Uri Url, string Html, DateTimeOffset FetchedAt)
{
    /// <summary>Less visible text than this, on a page with scripts, means the scripts write the page.</summary>
    private const int FewCharacters = 200;

    public string TextContent => StripTags(Html);

    internal bool IsBuiltByScripts =>
        Html.Contains("<script", StringComparison.OrdinalIgnoreCase) &&
        StripTags(Regex.Replace(Html, "<(head|title|noscript|template)\\b[\\s\\S]*?</\\1>", " ", RegexOptions.IgnoreCase)).Length < FewCharacters;

    public IReadOnlyDictionary<string, string> FormFields => ExtractInputs(Html);

    /// <summary>
    /// Where a plain POST of exactly <paramref name="fields"/> would go, or null with the reason
    /// when the form needs a real browser (hidden tokens, other inputs, scripts building the form).
    /// </summary>
    internal (Uri? Action, string Reason) FindSimpleForm(IReadOnlyCollection<string> fields)
    {
        static string? Attribute(string tag, string name)
        {
            var match = Regex.Match(tag, $"\\s{name}\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s>]+))", RegexOptions.IgnoreCase);
            return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value + match.Groups[2].Value + match.Groups[3].Value) : null;
        }

        var html = Regex.Replace(Html, "<!--[\\s\\S]*?-->|<script[\\s\\S]*?</script>", " ", RegexOptions.IgnoreCase);
        var forms = Regex.Matches(html, "(<form\\b[^>]*>)([\\s\\S]*?)</form>", RegexOptions.IgnoreCase)
            .Select(form => (Tag: form.Groups[1].Value, Names: Regex.Matches(form.Groups[2].Value, "<(?:input|textarea|select|button)\\b[^>]*>", RegexOptions.IgnoreCase)
                .Select(control => Attribute(control.Value, "name")).OfType<string>().Where(name => name.Length > 0).ToArray()))
            .Where(form => fields.All(field => form.Names.Contains(field, StringComparer.OrdinalIgnoreCase)))
            .ToArray();
        if (forms.Length != 1) return (null, "I couldn't find one form with those fields on the page.");

        var (tag, names) = forms[0];
        if (names.Any(name => !fields.Contains(name, StringComparer.OrdinalIgnoreCase)))
            return (null, "This form also sends other information.");
        if (!string.Equals(Attribute(tag, "method"), "post", StringComparison.OrdinalIgnoreCase) ||
            Attribute(tag, "enctype") is { } encoding && !encoding.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            return (null, "This form isn't a simple one.");
        var action = Attribute(tag, "action");
        return Uri.TryCreate(Url, string.IsNullOrWhiteSpace(action) ? Url.AbsoluteUri : action, out var uri)
            ? (uri, "") : (null, "The form's address is invalid.");
    }

    private static string StripTags(string html)
    {
        var noScript = Regex.Replace(html, "<script[\\s\\S]*?</script>", " ", RegexOptions.IgnoreCase);
        var noStyle = Regex.Replace(noScript, "<style[\\s\\S]*?</style>", " ", RegexOptions.IgnoreCase);
        var text = Regex.Replace(noStyle, "<[^>]+>", " ");
        return WebUtility.HtmlDecode(Regex.Replace(text, "\\s+", " ").Trim());
    }

    private static Dictionary<string, string> ExtractInputs(string html)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(html, "<input[^>]*name=[\"']([^\"']+)[\"'][^>]*>", RegexOptions.IgnoreCase))
            map[m.Groups[1].Value] = "";
        foreach (Match m in Regex.Matches(html, "<textarea[^>]*name=[\"']([^\"']+)[\"'][^>]*>", RegexOptions.IgnoreCase))
            map[m.Groups[1].Value] = "";
        return map;
    }
}
