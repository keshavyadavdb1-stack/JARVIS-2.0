using System.Text.RegularExpressions;

namespace JARVIS.Understanding;

/// <summary>
/// Decides when an utterance depends on earlier turns of the same conversation.
/// Shared by transcript recording/retention, context assembly and local routing so
/// conversational context is attached only to turns that actually reference it.
/// </summary>
public static class ConversationContextPolicy
{
    private static readonly Regex Recall = new(
        @"\b(?:what|which)\s+did\s+i\s+(?:just\s+)?(?:ask|say|tell|request)(?:\s+you)?\b" +
        @"|\bwhat\s+(?:have|did)\s+i\s+(?:just\s+)?(?:asked|said)\b" +
        @"|\bwhat\s+was\s+(?:my|the)\s+(?:last|previous)\s+(?:question|request|message|command)\b" +
        @"|\bwhat\s+did\s+you\s+(?:just\s+)?(?:say|answer|reply|tell\s+me)\b" +
        @"|\bwhat\s+was\s+your\s+(?:last|previous)\s+(?:answer|reply|response)\b" +
        @"|\babhi\s+maine\s+(?:tumse\s+)?kya\s+(?:pucha|poocha|kaha|kahha)\b" +
        @"|\b(?:maine|main\s+ne)\s+(?:tumse\s+)?kya\s+(?:pucha|poocha|kaha)\s*(?:tha|thi|hai)?\b" +
        @"|\bkya\s+(?:pucha|poocha)\s+tha\b" +
        @"|\bpichh?le\s+(?:sawaal|question|baat)\b" +
        @"|(?:अभी\s+)?मैंने\s+.*क्या\s+(?:पूछा|कहा)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Transform = new(
        @"\b(?:previous|last|above|your)\s+(?:answer|response|reply|message)\b" +
        @"|\b(?:make|keep|say|write|give|put)\b[^.!?]*\b(?:shorter|longer|simpler|clearer|more\s+brief|concise)\b" +
        @"|\b(?:explain|expand(?:\s+on)?|elaborate\s+on|describe|rewrite|summarize|summarise|rephrase|simplify|shorten)\s+(?:it|that|this|the\s+(?:first|second|third|next|last|other)\s+\w+)\b" +
        @"|\b(?:first|second|third|next|last|other)\s+(?:advantage|disadvantage|point|reason|benefit|item|example|step)\b" +
        @"|\b(?:give|show|tell|provide)\s+(?:me\s+)?(?:an?\s+)?example\s+of\s+(?:that|it|this)\b" +
        @"|\b(?:explain|translate|say|write|answer|respond|repeat|convert)\b[^.!?]*\b(?:in|into)\s+(?:hindi|english|hinglish|marathi|tamil|telugu|bengali|gujarati|punjabi|urdu|spanish|french|german|japanese|chinese)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex FollowUp = new(
        @"^(?:and\b|what\s+about\b|how\s+about\b|why[?!.]*$|continue\b|elaborate\b|say\s+more\b|tell\s+me\s+more\b|more\b|aur\b|phir\b|uske\s+baare\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex CorrectionOrAnaphora = new(
        @"\bi\s+(?:meant|mean)\b|\binstead\b|\bwhat\s+about\b|\bhow\s+about\b|\bmatlab\b" +
        @"|\b(?:sorry|actually|no\s+wait|wait)\b[^.!?]*\b(?:meant|mean|instead|not|change|wrong)\b" +
        @"|\bnahi\b[^.!?]*\b(?:matlab|meant)\b|\bgalat\b|\bbadal\b" +
        @"|\b(?:it|that|this|them|those|these)\b" +
        @"|\b(?:usko|isko|uska|iska|usme|isme|uski|iski|wo|woh|vah)\b" +
        @"|\b(?:pichh?la|pichh?le|pehle\s+kya|abhi\s+wala)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>True when the utterance is a question/recall about earlier conversation turns.</summary>
    public static bool IsConversationRecall(string? input) =>
        !string.IsNullOrWhiteSpace(input) && Recall.IsMatch(input);

    /// <summary>True when the utterance asks to transform or continue the preceding answer.</summary>
    public static bool IsConversationalTransform(string? input) =>
        !string.IsNullOrWhiteSpace(input) && Transform.IsMatch(input);

    /// <summary>
    /// True when bounded recent-turn context is relevant to interpreting this utterance.
    /// Unrelated standalone requests return false and stay transcript-free.
    /// </summary>
    public static bool NeedsPriorTurns(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return false;
        var text = input.Trim();
        return Recall.IsMatch(text)
            || Transform.IsMatch(text)
            || FollowUp.IsMatch(text)
            || CorrectionOrAnaphora.IsMatch(text);
    }
}
