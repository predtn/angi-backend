using ANGI.Application.Common.Models.Agent;
using ANGI.Application.Services.Agent.Conversation;
using ANGI.Application.Services.Agent.Intake;

namespace ANGI.Application.Services.Agent;

/// <summary>Which group of rules one LLM call reads. The wording of each group belongs to the provider adapter.</summary>
public enum AgentRuleSet
{
    /// <summary>The read step: route the message, no tools.</summary>
    Read,
    /// <summary>Every rule: a repair, or an Act call with no tool result yet (a form or a re-plan), which may do anything.</summary>
    Full,
    /// <summary>The arguments of one tool (Tool names it).</summary>
    ToolArguments,
    /// <summary>The arguments of suggest_dish or locate_places, by the stage of the conversation (Stage names it).</summary>
    Stage,
    /// <summary>The wording of a dish suggestion the backend already picked.</summary>
    SuggestionWording,
    /// <summary>The Writer after edit_plan: it only words the changes the backend prepared.</summary>
    EditWording,
    /// <summary>The Writer after any other tool: it may still plan, edit, ask or call one more tool.</summary>
    AfterTool
}

/// <summary>Where the conversation is, for the Stage rule set: read from state, never from wording.</summary>
public enum AgentRuleStage { AwaitingAnswer, OverPlan, IntakeDone, Intake }

/// <summary>
/// What one LLM call reads, decided from the step and the state: the context for the intent (committee review 2026-12-01).
/// </summary>
/// <param name="Rules">The rule group.</param>
/// <param name="Tool">With ToolArguments, the tool whose arguments are filled.</param>
/// <param name="Stage">With Stage, where the conversation is.</param>
/// <param name="RecentMessages">How many of the latest messages it reads; null means the whole bounded history.</param>
/// <param name="CatalogTags">Whether it gets the catalog tags (calls that filter or draft).</param>
/// <param name="ReadState">Whether it gets what the read step understood (the arguments step).</param>
public sealed record AgentContextPlan(AgentRuleSet Rules, string? Tool, AgentRuleStage? Stage, int? RecentMessages, bool CatalogTags, bool ReadState);

/// <summary>
/// Decides the context for the intent of one LLM call from the base context AgentContextBuilder loaded: the read step reads the whole plan and history
/// to understand the message; the step that fills a tool's arguments reads what the read step understood, that tool's rules and the last few messages;
/// the Writer after tool results reads the rules of that work. The provider adapter (AgentPromptBuilder) turns the plan into rule text and messages.
/// </summary>
public static class AgentContextPolicy
{
    /// <summary>Messages a tool's arguments and a Writer after tool results read; the read step reads the whole bounded history.</summary>
    public const int RecentHistory = 4;

    /// <summary>The tools whose arguments have their own rule group; suggest_dish and locate_places use the conversation stage instead.</summary>
    public static readonly IReadOnlySet<string> ToolsWithOwnRules = new HashSet<string>(StringComparer.Ordinal)
        { "get_recommendation", "edit_plan", "search_catalog", "estimate_day_route", "get_roadmap" };

    /// <summary>The plan of one call: the rule group, the messages, whether tags and the read step's reading go with it.</summary>
    public static AgentContextPlan For(AgentContext context, bool repair)
    {
        // STEP-01: Read what the call is: the step, a save answer awaited, a Writer that only words a result.
        var spoken = context.Phase != AgentTurnPhase.Act;
        var answering = context.AwaitedAnswer is AgentConfirmationPolicy.AwaitingSave or AgentConfirmationPolicy.AwaitingSaveDate or AgentConfirmationPolicy.AwaitingStateChange;
        var afterTools = context.Phase == AgentTurnPhase.Act && context.Exchanges.Count > 0 && !repair;
        var editOnly = afterTools && context.Exchanges[^1].Calls.All(call => call.Name == "edit_plan");
        // STEP-02: Messages: the read step reads the whole history; a tool's arguments and a Writer after tool results read the last few, because the read
        // step already read the conversation. Tags only for calls that filter or draft.
        int? recent = context.Phase == AgentTurnPhase.Forced || afterTools ? RecentHistory : null;
        var tags = !(spoken && answering) && context.DishSuggestion is null && !editOnly;
        var readState = context.Phase == AgentTurnPhase.Forced;
        // STEP-03: The rule group.
        if (context.Phase == AgentTurnPhase.Read) return new(AgentRuleSet.Read, null, null, recent, tags, readState);
        if (context.DishSuggestion is not null) return new(AgentRuleSet.SuggestionWording, null, null, recent, tags, readState);
        if (context.Phase == AgentTurnPhase.Forced && context.ForcedTool is { } tool && ToolsWithOwnRules.Contains(tool))
            return new(AgentRuleSet.ToolArguments, tool, null, recent, tags, readState);
        // A suggest_dish call that came back without a suggestion (invalid_arguments, near_names) is called again: that call needs the dish-idea rules,
        // which the Writer's group leaves out (2026-12-04 audit: the dishNames and place rules were missing on the retry).
        var suggestRetry = afterTools && context.Exchanges[^1].Calls.All(call => call.Name == "suggest_dish");
        if (context.Phase == AgentTurnPhase.Act && !suggestRetry)
            return new(repair || context.Exchanges.Count == 0 ? AgentRuleSet.Full : editOnly ? AgentRuleSet.EditWording : AgentRuleSet.AfterTool, null, null, recent, tags, readState);
        var stage = answering && !suggestRetry ? AgentRuleStage.AwaitingAnswer : AgentIntakePolicy.HasPlan(context) ? AgentRuleStage.OverPlan
            : context.IntakeComplete ? AgentRuleStage.IntakeDone : AgentRuleStage.Intake;
        return new(AgentRuleSet.Stage, null, stage, recent, tags, readState);
    }
}
