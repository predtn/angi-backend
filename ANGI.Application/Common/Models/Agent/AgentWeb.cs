namespace ANGI.Application.Common.Models.Agent;

/// <summary>
/// One web search beside a chat turn (user decision 2026-12-01): a bounded list of places found on the web, shown in the reply as reference only.
/// It never becomes an ANGI plan, has no catalog ids and is never saved. A message asking for a schedule gets the places by day and meal (user decision
/// 2026-12-01, "Ngày 1: sáng, trưa, tối" as a chat assistant would answer), at most <see cref="MaxDays"/> days of three meals; any other message gets at most
/// <see cref="MaxPlaces"/> places. Both caps hold whatever the request asks, so time and cost do not grow with the days asked; they still vary with how many
/// searches the provider runs.
/// </summary>
/// <param name="Message">The user's message as typed.</param>
/// <param name="Place">Where the conversation is about: the area or province already known, null when only the message says it.</param>
public sealed record AgentWebRequest(int UserId, string Message, string? Place, short? NumDays)
{
    public const int MaxPlaces = 5;
    public const int MaxDays = 3;
    public static readonly string[] Meals = ["breakfast", "lunch", "dinner"];
}

/// <summary>One place the web search found; every field comes from the provider and is shown as unverified.</summary>
/// <param name="Day">The schedule day (1 to <see cref="AgentWebRequest.MaxDays"/>) when the message asked for a schedule, otherwise null.</param>
/// <param name="Meal">breakfast, lunch or dinner with <paramref name="Day"/>, otherwise null.</param>
public sealed record AgentWebPlace(string Name, string? Dish, string? Address, string? Url, string? Why, int? Day = null, string? Meal = null);

/// <summary>What the web search returned and what it cost.</summary>
/// <param name="Status">ok, limit (the user's daily web searches are used up) or failed.</param>
/// <param name="Note">One sentence from the provider when the request asked for more than the list holds (for example a five-day trip).</param>
/// <param name="Trace">What the provider reported about the call, for the logs only (measured before any fix, after a failed search in replay c192-1203d-x2).</param>
public sealed record AgentWebResult(string Status, AgentWebPlace[] Places, string? Note, int Searches, int InputTokens, int CachedTokens, int OutputTokens,
    long ElapsedMs, int UsedToday = 0, int PerDay = 0, AgentWebTrace? Trace = null)
{
    public static AgentWebResult Failed(long elapsedMs, AgentWebTrace? trace = null) => new("failed", [], null, 0, 0, 0, 0, elapsedMs, Trace: trace);
}

/// <summary>The provider's own account of one web search call; nothing in it reaches the user.</summary>
/// <param name="ProviderStatus">The response status (completed, incomplete, failed…), or null when no response was read.</param>
/// <param name="IncompleteReason">incomplete_details.reason of an incomplete response (max_output_tokens, content_filter…).</param>
/// <param name="Actions">The web_search_call items by action type (search, open_page, find_in_page…) and by their own status.</param>
/// <param name="ReasoningTokens">Reasoning tokens the model used, from usage.output_tokens_details.</param>
/// <param name="HasMessage">Whether the response held a final message with text.</param>
/// <param name="HttpStatus">The HTTP status of a refused call.</param>
/// <param name="Error">The provider's error code, or the exception type when the call did not finish (a timeout is TaskCanceledException).</param>
/// <param name="Retried">The first call came back with nothing to read and this is the second call.</param>
/// <param name="FirstTry">What the first call returned, in a few words, when <paramref name="Retried"/>.</param>
public sealed record AgentWebTrace(string? ProviderStatus = null, string? IncompleteReason = null, Dictionary<string, int>? Actions = null, int ReasoningTokens = 0,
    bool HasMessage = false, int? HttpStatus = null, string? Error = null, bool Retried = false, string? FirstTry = null);
