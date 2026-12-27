using System.Text.RegularExpressions;

namespace JARVIS.Understanding;

/// <summary>
/// The small readings people ask for by name ("time", "the date", "RAM usage", "battery bhi check karo").
/// Maps one such phrase to the sentence the command matcher already knows, and reads a list of them
/// ("the time, date and available memory") so that every item is answered or asked about.
/// Adds no capability: it only finds the items.
/// </summary>
internal static class InformationTopics
{
    private const RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Measure = @"(?:usage|use|load|percentage|percent|level|status|charge|speed|utili[sz]ation|उपयोग|प्रयोग|स्थिति|स्तर|प्रतिशत|परसेंट)";

    // Sentence adverbs that apply to the whole list, not to its last item.
    private static readonly Regex SharedModifier = new(
        @"\b(?:together|all\s+together|at\s+once|in\s+total|ek\s+saath|ek\s+sath|saath\s+mein|sabhi\s+saath)\b|एक\s+साथ|साथ\s+में", O);

    // "could you tell me the", "show my", "mujhe aaj ki": words around the topic, not the topic.
    private static readonly Regex Lead = new(
        @"^(?:(?:(?:hey|ok|okay)\s+)?jarvis[,\s]+|(?:please|kindly|can\s+you|could\s+you|would\s+you|will\s+you|also|and|now|then|zara|mujhe|मुझे|ज़रा|जरा)\s+)*" +
        @"(?:(?<ask>(?:please\s+)?(?:tell\s+me|let\s+me\s+know|show(?:\s+me)?|give\s+me|get(?:\s+me)?|check|display|read\s+out|report))\s+(?:about\s+|what\s+)?|(?<what>what(?:['’]s|\s+is|\s+are)?)\s+)?" +
        @"(?:(?<own>the|my|our|current|today['’]?s|aaj\s+(?:ka|ki)|abhi\s+(?:ka|ki)|आज\s+(?:का|की)|मेरी|मेरा|meri|mera)\s+)*", O);

    private static readonly Regex Trail = new(
        @"(?:[\s,]+(?:please|thanks|now|right\s+now|too|as\s+well|also|today|is|it\s+is|bhi|abhi|भी|अभी|" +
        @"batao|bata\s+do|bataiye|bataye|dikhao|dikha\s+do|check\s+kar(?:o|\s+do|iye)|check|kya\s+hai|kitn[ia]\s+hai|" +
        @"बताओ|बता\s+दो|बताइए|दिखाओ|दिखा\s+दो|चेक\s+कर(?:ो|\s+दो)|क्या\s+है|कितन[ीा]\s+है))+$", O);

    private static readonly (string Form, string Sentence)[] TopicForms =
    [
        (@"time|samay|clock|समय|टाइम", "what is the time"),
        (@"date|tareekh|tarikh|तारीख|डेट", "what is the date"),
        (@"day|day\s+of\s+the\s+week", "what is the day"),
        ($@"(?:cpu|processor|सीपीयू)(?:\s+{Measure})?", "cpu usage"),
        ($@"(?:ram|रैम)(?:\s+{Measure})?" +
         $@"|(?:available|free|used|total|remaining|left|system)\s+(?:memory|ram|रैम|मेमोरी)" +
         $@"|(?:enough|sufficient|kaafi|काफी|पर्याप्त)\s+(?:memory|ram|रैम|मेमोरी)" +
         $@"|(?:memory|मेमोरी)\s+(?:{Measure}|available|free|used|total|remaining|left|enough|sufficient|kaafi|capacity|kitni|kitna|bachi|bacha|bache|khali|upalabdh|उपलब्ध|खाली|मुक्त|कुल)" +
         $@"|(?:how\s+much|kitni|kitna|कितनी|कितना)\s+(?:memory|ram|रैम|मेमोरी)(?:\s+(?:is|are|hai|hain|available|free|used|left|remaining|bachi|बची|उपलब्ध|खाली|है|हैं))*" +
         $@"|(?:available|free|used|उपलब्ध|ख़ाली|खाली|मुक्त)\s*(?:memory|ram|रैम|मेमोरी)" +
         $@"|how\s+much\s+(?:memory|ram)\s+(?:is\s+(?:free|available|left|used|in\s+use)|do\s+i\s+have(?:\s+left)?)" +
         $@"|(?:check|show|get)\s+(?:my|the|current)\s+(?:memory|ram)" +
         $@"|memory\s+{Measure}", "ram usage"),
        ($@"(?:battery|बैटरी)(?:\s+(?:{Measure}|life))?|how\s+much\s+battery\s+(?:is\s+(?:left|remaining)|do\s+i\s+have(?:\s+left)?)", "battery percentage"),
        (@"(?:disk|storage|drives?)(?:\s+(?:space|usage|status|drive|storage))?|(?:free|available|खाली|ख़ाली|उपलब्ध)\s+(?:disk|storage|drive|space|जगह|स्टोरेज)(?:\s+(?:space|storage))?|how\s+much\s+(?:disk\s+|storage\s+)?space\s+is\s+(?:free|left|available)", "disk space"),
        (@"(?:system|pc|computer)\s+(?:health|status)", "system health"),
        (@"open\s+windows", "list open windows"),
        (@"(?:upcoming\s+)?reminders", "show my reminders"),
        (@"weather|mausam|मौसम", "what is the weather"),
        (@"network\s+(?:status|info)", "network status"),
        (@"running\s+processes", "list running processes"),
    ];

    private static readonly (Regex Form, string Sentence)[] Topics =
        TopicForms.Select(topic => (T(topic.Form), topic.Sentence)).ToArray();
    private static readonly (Regex Form, string Sentence)[] TopicMentions =
        TopicForms.Select(topic => (new Regex(
            $@"(?<![\p{{L}}\p{{N}}])(?:{topic.Form})(?![\p{{L}}\p{{N}}])", O), topic.Sentence)).ToArray();

    private static readonly Regex Concept = T($@"cpu|processor|ram|battery|disk|storage");
    private static readonly Regex PlainMemory = T("memory");
    // A reading that names its own place is already a sentence the matcher knows.
    private static readonly Regex WithPlace = T(@"(?<topic>weather|time)\s+in\s+[\p{L}\p{M} .'-]+");

    // "time, date and battery", "time aur date", "समय और तारीख": what joins the items.
    private static readonly Regex Joint = new(
        @"\s*[,;।]\s*(?:(?:and(?:\s+also)?|also|plus|then|aur|और)\s+)?|\s+(?:and(?:\s+also)?|plus|aur|और|&|as\s+well\s+as)\s+", O);

    private static Regex T(string form) => new($@"^(?:{form})$", O);

    /// <summary>The matcher's sentence for a phrase that is exactly one known reading; otherwise null.</summary>
    public static string? Single(string text) =>
        Read(SharedModifier.Replace(text, " ").Trim(), inList: false).Sentence;

    /// <summary>Known reading topics mentioned in a clause, in the order they appear.</summary>
    internal static IReadOnlyList<string> MentionedTopics(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var found = new List<(int Index, string Sentence)>();
        foreach (var (form, sentence) in TopicMentions)
            foreach (Match match in form.Matches(text))
                found.Add((match.Index, sentence));
        return found.OrderBy(item => item.Index).Select(item => item.Sentence).Distinct().ToArray();
    }

    /// <summary>The raw items of a reading list (modifiers removed), for request structure spans.</summary>
    internal static IReadOnlyList<string>? RawItems(string text) => ParseItems(text)?.Items;

    private static (string? Sentence, bool Asked, bool Placed) Read(string text, bool inList)
    {
        var item = text.Trim().TrimEnd('.', '!', '?', '।', ',', ' ');
        if (item.Length is 0 or > 80) return default;
        // A drive-scoped disk request already carries its target; keep the phrasing intact so
        // the command matcher can extract the drive scope instead of collapsing it to "disk space".
        if (DriveRequestParser.TryParse(item) is not null) return (item, false, false);
        var lead = Lead.Match(item);
        var asked = lead.Groups["ask"].Success || lead.Groups["what"].Success;
        var body = item[lead.Length..];
        var topic = Trail.Replace(body, "");
        asked |= topic.Length < body.Length;
        if (WithPlace.IsMatch(topic))
            return (topic.StartsWith("time", StringComparison.OrdinalIgnoreCase) ? "what is the " + topic : topic, asked, true);
        // "what is memory", "what is CPU" ask what the word means.
        if (lead.Groups["what"].Success && !lead.Groups["own"].Success && Concept.IsMatch(topic)) return default;
        // "memory" alone can mean what JARVIS remembers; next to other readings it is the RAM.
        if (inList && PlainMemory.IsMatch(topic) && !lead.Groups["what"].Success) return ("ram usage", asked, false);
        foreach (var (form, sentence) in Topics)
            if (form.IsMatch(topic)) return (sentence, asked, false);
        return default;
    }

    /// <summary>
    /// The items of a list that asks only for readings, as sentences. An item that is not known stays
    /// as the user wrote it, so it is asked about and not dropped. Null when this is not such a list.
    /// </summary>
    public static IReadOnlyList<string>? List(string text)
    {
        var parsed = ParseItems(text);
        return parsed is null ? null : parsed.Value.Items.Select((item, i) => parsed.Value.Read[i].Sentence ?? item).ToArray();
    }

    private static (string[] Items, (string? Sentence, bool Asked, bool Placed)[] Read)? ParseItems(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 300 || text.IndexOfAny(['"', '“', '”', '\\']) >= 0)
            return null;
        var cleaned = Regex.Replace(SharedModifier.Replace(text.Trim(), " "), @"\s+", " ").Trim();
        var items = Joint.Split(cleaned).Select(item => item.Trim(' ', '.', '!', '?', '।')).ToArray();
        if (items.Length is < 2 or > 10 || items.Any(item => item.Length == 0)) return null;

        var read = items.Select(item => Read(item, inList: true)).ToArray();
        if (read[0].Sentence is null) return null;
        var known = read.Count(r => r.Sentence is not null);
        if (known < items.Length)
        {
            // "the time in Trinidad and Tobago", "weather and climate change": not a list of readings.
            if (read.Any(r => r.Placed) || (known < 2 && !read[0].Asked)) return null;
            for (var i = 0; i < items.Length; i++)
                if (read[i].Sentence is null && !IsPlainItem(items[i])) return null;
        }
        return (items, read);
    }

    // "moon phase", "the unicorn level": a short noun phrase with no verb of its own.
    private static bool IsPlainItem(string item) =>
        item.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 3 &&
        !CompoundCommandParser.StartsWithActionVerb(item.ToLowerInvariant() + " ") &&
        DeterministicCommandMatcher.TryMatch(item) is null &&
        !Regex.IsMatch(item, @"^(?:(?:please|thanks?|thank|jarvis|sir|is|are|was|do|does|did|can|why|how|when|where|who|which|i|you|we|he|she|it|they|that|this)\b|a\s+half|so\s+on)|\b(?:kholo|karo|chalao|band)\b", O);

    // A natural request for the machine's physical memory: a RAM/memory word plus a reading cue.
    // Conversational memory (remembering, recalling, "your memory") never qualifies.
    private static readonly Regex PhysicalMemoryWord = new(
        @"(?<![\p{L}\p{N}])(?:ram|रैम|memory|मेमोरी)(?![\p{L}\p{N}])", O);
    private static readonly Regex ConversationalMemory = new(
        @"(?<![\p{L}\p{N}])(?:your|jarvis['’]?s?)\s+(?:memory|मेमोरी)(?![\p{L}\p{N}])" +
        @"|(?<![\p{L}\p{N}])(?:remember|recall|forgot|forget|memorize|memorise|yaad|याद)(?![\p{L}\p{N}])" +
        @"|^what(?:['’]s|\s+is|\s+are)\s+(?:a\s+|the\s+)?(?:memory|ram)\b" +
        @"|\b(?:save|store|write|put|add)\b.{0,30}\b(?:to|in|into)\s+(?:my|your|the)\s+memory\b",
        O);
    private static readonly Regex PhysicalMemoryCue = new(
        @"(?<![\p{L}\p{N}])(?:available|free|used|total|remaining|left|usage|use|level|capacity|kitni|kitna|bachi|bacha|bache|khali|khaali|upalabdh|उपलब्ध|खाली|ख़ाली|मुक्त|कुल|कितनी|कितना|बची|बचा|बचे|उपयोग)(?![\p{L}\p{N}])" +
        @"|\bhow\s+much\b",
        O);
    private static readonly Regex PhysicalMemoryVerb = new(
        @"^(?:please\s+|zara\s+|ज़रा\s+)?(?:check|show(?:\s+me)?|display|get|report|batao|bata\s+do|dikhao|bataye|बताओ|दिखाओ)\b[^.?!]{0,40}" +
        @"(?<![\p{L}\p{N}])(?:memory|ram|रैम|मेमोरी)(?![\p{L}\p{N}])",
        O);

    public static bool IsPhysicalMemoryRequest(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!PhysicalMemoryWord.IsMatch(text)) return false;
        if (ConversationalMemory.IsMatch(text)) return false;
        return PhysicalMemoryCue.IsMatch(text) || PhysicalMemoryVerb.IsMatch(text.Trim());
    }
}
