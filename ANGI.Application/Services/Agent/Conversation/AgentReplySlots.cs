using System.Text.RegularExpressions;
using ANGI.Application.Common.Models.Agent;

namespace ANGI.Application.Services.Agent.Conversation;

/// <summary>
/// The last check on every reply before it is stored and shown: a slot the backend fills ({dishes}, {name1}, {total} …) that is still in the text
/// had no data to fill it on this turn, so it must never reach the user as raw braces.
/// </summary>
// Slots are filled only on the turn paths that hold their data (a draft fills the plan slots, a dish suggestion fills the dish slots); the model may
// still write one on any other path, for example {dishes} right after a search that found no dish. This reads only the model's reply, never the user's words.
public static class AgentReplySlots
{
    // The list slot only marks where a list would go, so dropping it leaves a whole sentence.
    private const string ListSlot = "dishes";
    private static readonly Regex Slot = new(@"\{\s*(?<slot>dishes|perMealCap|total|numDays|place|changes|(?:name|restaurant|price|address|meals)\d{1,2})\s*\}",
        RegexOptions.CultureInvariant);
    private static readonly Regex SentenceEnd = new(@"(?<=[.!?…])\s+", RegexOptions.CultureInvariant);

    /// <summary>The reply with no unfilled slot left, and the slots that were dropped (empty when the reply had none).</summary>
    public static (string Reply, string[] Dropped) Clean(string reply, AgentSnapshot? snapshot)
    {
        // STEP-01: Return the reply unchanged when no slot is left in it.
        var found = Slot.Matches(reply).Select(match => match.Groups["slot"].Value).Distinct().ToArray();
        if (found.Length == 0) return (reply, []);
        // STEP-02: Drop the list slot alone; a sentence holding any other slot loses a fact it states ("khoảng {price1}"), so that whole sentence goes.
        // A line left empty by this goes too, while the model's own blank lines stay.
        var lines = reply.Split('\n')
            .Select(line => (line, kept: string.Join(' ', SentenceEnd.Split(Slot.Replace(line, match => match.Groups["slot"].Value == ListSlot ? "" : match.Value))
                .Where(sentence => !Slot.IsMatch(sentence)).Select(sentence => Regex.Replace(sentence, @"[ \t]{2,}", " ").Trim()).Where(sentence => sentence.Length > 0))))
            .Where(pair => pair.kept.Length > 0 || pair.line.Trim().Length == 0).Select(pair => pair.kept);
        var cleaned = Regex.Replace(string.Join('\n', lines), @"\n{3,}", "\n\n").Trim();
        // STEP-03: Return the backend's own wording when nothing is left: the draft's summary when this turn made one, otherwise the plain fallback answer.
        if (cleaned.Length == 0) cleaned = snapshot is not null ? AgentReplyBuilder.Proposal(snapshot) : AgentReplyBuilder.AnswerUnavailable;
        return (cleaned, found);
    }
}
