using System.Text.RegularExpressions;
using JARVIS.Contracts.Capabilities;

namespace JARVIS.Understanding;

/// <summary>Whole-clause commands for an existing window or a named app.</summary>
internal static class WindowCommandParser
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Window = @"(?:window|विंडो|विन्डो|खिड़की)";
    private static readonly Regex ListWindows = new(
        @"^(?:please )?(?:(?:list|display) (?:(?:all|the|my|currently) )*(?:open )?windows|" +
        @"show(?: me)? (?:(?:all|the|my|currently) )*open windows|" +
        @"(?:what|which) windows are (?:currently )?open|" +
        @"(?:sabhi |सभी )?(?:khuli|khule|खुली|खुले) (?:windows|विंडो|विंडोज़) (?:dikhao|batao|दिखाओ|बताओ))[.!?।]*$", Options);
    private static readonly Regex Command = new(
        $@"^(?<target>[\p{{L}}\p{{M}}\p{{N}}][\p{{L}}\p{{M}}\p{{N}} .'-]*?)(?:\s+ko|\s+को)?(?:\s+(?<window>{Window}))?(?:\s+(?:ko|को|pe|पर|par))?\s+(?:" +
        @"(?<focus>(?:saamne|samne)\s+(?:lao|laao|le aao)|सामने\s+(?:लाओ|ले आओ)|(?:wapas|waapas|vapas)\s+(?:jao|jaao|jaiye|chale\s+jao)|(?:switch|focus)\s+(?:karo|करो)|(?:focus|फोकस)\s+(?:mein|main|me|में)\s+(?:lao|laao|le aao|लाओ|ले आओ))|" +
        @"(?<restore>(?:waapas|wapas|vapas)\s+(?:lao|laao|le aao)|वापस\s+(?:लाओ|ले आओ)|(?:restore|रिस्टोर)\s+(?:karo|करो))|" +
        @"(?<minimize>(?:minimi[sz]e|chho[dt][ai]|छोटी|छोटा|मिनिमाइज़)\s+(?:karo|kar do|करो|कर दो))|" +
        @"(?<maximize>(?:maximi[sz]e|ba[dt][ai]|बड़ी|बड़ा|मैक्सिमाइज़)\s+(?:karo|kar do|करो|कर दो))|" +
        @"(?<close>band\s+(?:karo|kar do|kar de)|बंद\s+(?:करो|कर दो|कर दे)|close\s+(?:karo|करो))|" +
        @"(?<launch>kholo|open\s+karo|खोलो|खोल दो))[.!?।]?$", Options);

    // "bring/get/put X to the front | into focus | in the foreground". "bring X forward/up" says the same
    // of a window, but also of a meeting or the volume, so it needs a known app, a window or a reference.
    private static readonly Regex BringToFront = new(
        $@"^(?:please\s+)?(?:bring|get|put|pull)\s+(?:the\s+)?(?:""(?<target>[^""]+)""|(?<target>[\p{{L}}\p{{M}}\p{{N}}][\p{{L}}\p{{M}}\p{{N}} .'-]*?))(?:\s+(?<window>{Window}))?\s+(?:back\s+)?" +
        @"(?:(?<focus>(?:(?:in)?to|in)\s+(?:the\s+)?(?:front|foreground|focus|view))|(?<forward>forwards?|up))(?:\s+please)?[.!?]?$",
        Options);

    private static readonly Regex OtherResources = new(
        @"\b(?:and|then|aur|phir|all|tab|tabs|file|folder|timer|alarm|reminder|system|computer|everything)\b|(?:^|\s)(?:और|फिर|टैब|फ़ाइल|फाइल|फ़ोल्डर|फोल्डर|टाइमर|अलार्म)(?:\s|$)", Options);

    // Map common spoken app names to the same names Windows handlers already understand.
    private static readonly Dictionary<string, string> Apps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["calculator"] = "Calculator", ["calc"] = "Calculator", ["कैलकुलेटर"] = "Calculator", ["कैलक्युलेटर"] = "Calculator",
        ["brave"] = "Brave", ["ब्रेव"] = "Brave",
        ["notepad"] = "Notepad", ["नोटपैड"] = "Notepad",
        ["edge"] = "Edge", ["microsoft edge"] = "Edge", ["एज"] = "Edge", ["एड्ज"] = "Edge", ["माइक्रोसॉफ्ट एज"] = "Edge",
        ["paint"] = "Paint", ["पेंट"] = "Paint",
        ["chrome"] = "Chrome", ["google chrome"] = "Chrome", ["क्रोम"] = "Chrome", ["गूगल क्रोम"] = "Chrome",
        ["firefox"] = "Firefox", ["फायरफॉक्स"] = "Firefox",
        ["spotify"] = "Spotify", ["स्पॉटिफाई"] = "Spotify",
        ["explorer"] = "Explorer", ["file explorer"] = "Explorer", ["फाइल एक्सप्लोरर"] = "Explorer"
    };

    private static readonly Regex SwitchBackTo = new(
        @"^(?:please\s+)?(?:switch|go|take\s+me)\s+back\s+to\s+(?<target>""[^""]+""|[\p{L}\p{M}\p{N}][\p{L}\p{M}\p{N} .'-]*?)(?:\s+(?:window|app))?[.!?]?$", Options);

    public static DeterministicMatch? TryMatch(string text)
    {
        if (ListWindows.IsMatch(text))
            return new("ListOpenWindows", CapabilityId.ListOpenWindows, new() { ["includeMinimized"] = true });

        var switchBack = SwitchBackTo.Match(text.Trim());
        if (switchBack.Success)
        {
            var backTarget = switchBack.Groups["target"].Value.Trim().Trim('"');
            if (backTarget.Length == 0 ||
                Regex.IsMatch(backTarget, @"^(?:this|that|it|current|active|all|everything)$", Options) ||
                Regex.IsMatch(backTarget, @"^(?:the\s+|my\s+)?(?:last|previous|next|other)(?:\s+(?:window|app|application))?$", Options) ||
                Regex.IsMatch(backTarget, @"^(?:the\s+)?(?:previous|last|next)\s+tab$", Options)) return null;
            return new("FocusWindow", CapabilityId.FocusWindow, new()
            {
                ["windowPattern"] = Apps.TryGetValue(backTarget, out var app) ? app : backTarget
            });
        }

        var match = Command.Match(text);
        if (!match.Success) match = BringToFront.Match(text);
        if (!match.Success) return null;

        var target = match.Groups["target"].Value.Trim();
        var knownApp = Apps.TryGetValue(target, out var resolved);
        var earlierTarget = SegmentReference.IsPlaceholder(target);
        if (!knownApp && !earlierTarget && (OtherResources.IsMatch(target) ||
            !match.Groups["window"].Success && !match.Groups["focus"].Success))
            return null;
        if (target is "यह" or "इस" or "वह" or "उस" ||
            Regex.IsMatch(target, @"^(?:this|that|it|yeh?|woh?|current|active)$", Options))
            return null;

        if (match.Groups["launch"].Success)
            return (knownApp || earlierTarget) && !match.Groups["window"].Success
                ? new("LaunchApplication", CapabilityId.LaunchApplication, new() { ["appIdentifier"] = resolved ?? target })
                : null;

        var (intent, capability) = match.Groups["focus"].Success || match.Groups["forward"].Success ? ("FocusWindow", CapabilityId.FocusWindow)
            : match.Groups["restore"].Success ? ("RestoreWindow", CapabilityId.RestoreWindow)
            : match.Groups["minimize"].Success ? ("MinimizeWindow", CapabilityId.MinimizeWindow)
            : match.Groups["maximize"].Success ? ("MaximizeWindow", CapabilityId.MaximizeWindow)
            : ("CloseWindow", CapabilityId.CloseWindow);

        return new(intent, capability, new() { ["windowPattern"] = resolved ?? target });
    }
}
