namespace ANGI.Application.Common.Models.Agent;

/// <summary>Backend-enforced resource and retention limits for the Agent MVP.</summary>
public sealed class AgentLimits
{
    public const string SectionName = "Agent";
    public int MaxToolRounds { get; set; } = 3;
    public int MaxToolCalls { get; set; } = 6;
    public int MaxLlmCalls { get; set; } = 8;
    public int MaxMessageLength { get; set; } = 4000;
    public int MaxContextCharacters { get; set; } = 300000;
    /// <summary>User and assistant messages sent to the model each call; this one costs tokens.</summary>
    public int MaxHistoryMessages { get; set; } = 20;
    /// <summary>User and assistant messages returned to the chat screen; it only bounds the response size, so a reload restores the conversation.</summary>
    public int MaxTranscriptMessages { get; set; } = 1000;
    public int MaxCandidates { get; set; } = 2000;
    public int MaxRanked { get; set; } = 2000;
    public int LlmTimeoutSeconds { get; set; } = 60;
    public int TimeoutSeconds { get; set; } = 90;
    public int LeaseSeconds { get; set; } = 120;
    public int MessagesPerMinute { get; set; } = 20;
    public int MessagesPerDay { get; set; } = 60;
    public int ActiveDays { get; set; } = 7;
    public int RetentionDays { get; set; } = 30;
    public int CleanupSeconds { get; set; } = 3600;
    /// <summary>Web searches one user may run per day (each one is a slow, priced provider call with search fees).</summary>
    public int WebSearchesPerDay { get; set; } = 5;
    /// <summary>Timeout of one web search, not its usual length (9–24 s measured 2026-12-01); it runs beside the turn and must end inside LeaseSeconds.</summary>
    public int WebSearchSeconds { get; set; } = 100;
    /// <summary>max_tool_calls sent to the provider for one search, the same whatever the request asks. The provider may still report a few more web_search_call items (opening a page counts as one: 4 were reported with a cap of 3 on 2026-12-01).</summary>
    public int WebSearchMaxToolCalls { get; set; } = 3;
    /// <summary>
    /// max_output_tokens for one search. Was 3000: on 2026-12-03 a call stopped as incomplete (max_output_tokens) with 28 page reads left open and no
    /// answer, so the cap was raised to 5000 (user decision). Only the tokens the provider really writes are paid.
    /// </summary>
    public int WebSearchMaxOutputTokens { get; set; } = 5000;
    /// <summary>Per-call completion budget, including provider reasoning tokens and structured output.</summary>
    public int MaxOutputTokens { get; set; } = 16000;
    /// <summary>Optional provider-supported reasoning effort; null preserves the provider default.</summary>
    public string? ReasoningEffort { get; set; }
    /// <summary>
    /// Optional reasoning effort for the read step only, which sends no tools (GPT-6 Luna allows reasoning only without tools). Null keeps the read step like the
    /// others. Tried 2026-12-03 because the read step sometimes left out a province the user named ("Hưng Yên có gì ngon", 1 of 4 runs).
    /// </summary>
    public string? ReadReasoningEffort { get; set; }

    /// <summary>The effort sent for a step: ReadReasoningEffort for the read step when set, ReasoningEffort otherwise.</summary>
    public string? EffortFor(AgentTurnPhase phase) => phase == AgentTurnPhase.Read && ReadReasoningEffort is { } read ? read : ReasoningEffort;
}
