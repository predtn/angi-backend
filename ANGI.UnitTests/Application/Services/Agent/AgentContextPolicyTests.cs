using System.Text.Json;
using ANGI.Application.Common.Models.Agent;
using ANGI.Application.Services.Agent;
using ANGI.Application.Services.Agent.Conversation;
using FluentAssertions;

namespace ANGI.UnitTests.Application.Services.Agent;

/// <summary>
/// The context for the intent (committee review 2026-12-01): which rules, how many messages, tags and the read step's reading each LLM call gets,
/// decided from the step and the state only.
/// </summary>
public sealed class AgentContextPolicyTests
{
    /// <summary>An Act call right after one result of the given tool.</summary>
    private static AgentContext After(string tool)
    {
        var context = AgentTestData.Context();
        context.Phase = AgentTurnPhase.Act;
        context.Exchanges.Add(new([new AgentToolCall("c1", tool, JsonSerializer.SerializeToElement(new { }))], [JsonSerializer.SerializeToElement(new { })]));
        return context;
    }

    // TEST-01: The read step reads the whole history with tags; the arguments step reads that tool's rules, the last 4 messages and the reading.
    /// <summary>Read and Forced plans.</summary>
    [Fact]
    public void For_ReadAndToolArguments()
    {
        // STEP-01: Prepare read.
        var read = AgentTestData.Context();
        read.Phase = AgentTurnPhase.Read;
        // STEP-02: Assert the result of AgentContextPolicy.For.
        AgentContextPolicy.For(read, false).Should().Be(new AgentContextPlan(AgentRuleSet.Read, null, null, null, true, false));

        // STEP-03: Prepare forced.
        var forced = AgentTestData.Context();
        forced.Phase = AgentTurnPhase.Forced;
        forced.ForcedTool = "edit_plan";
        // STEP-04: Assert the result of AgentContextPolicy.For.
        AgentContextPolicy.For(forced, false).Should().Be(new AgentContextPlan(AgentRuleSet.ToolArguments, "edit_plan", null, AgentContextPolicy.RecentHistory, true, true));

        // STEP-05: Set forced.ForcedTool.
        forced.ForcedTool = "suggest_dish";
        // STEP-06: Assert the result of AgentContextPolicy.For.
        AgentContextPolicy.For(forced, false).Should().Match<AgentContextPlan>(plan => plan.Rules == AgentRuleSet.Stage && plan.Stage == AgentRuleStage.Intake && plan.ReadState);
    }

    // TEST-02: The Writer after edit_plan only words the changes (no tags); after another tool it keeps every rule group but dish ideas; a repair or an
    // Act call with no tool result gets every rule and the whole history.
    /// <summary>Act plans.</summary>
    [Fact]
    public void For_WriterSteps()
    {
        // STEP-01: Assert the result of AgentContextPolicy.For.
        AgentContextPolicy.For(After("edit_plan"), false).Should().Be(new AgentContextPlan(AgentRuleSet.EditWording, null, null, AgentContextPolicy.RecentHistory, false, false));
        AgentContextPolicy.For(After("get_recommendation"), false).Should().Be(new AgentContextPlan(AgentRuleSet.AfterTool, null, null, AgentContextPolicy.RecentHistory, true, false));
        AgentContextPolicy.For(After("edit_plan"), true).Should().Be(new AgentContextPlan(AgentRuleSet.Full, null, null, null, true, false));

        // STEP-02: Prepare form.
        var form = AgentTestData.Context();
        form.Phase = AgentTurnPhase.Act;
        // STEP-03: Assert the result of AgentContextPolicy.For.
        AgentContextPolicy.For(form, false).Rules.Should().Be(AgentRuleSet.Full);
    }

    // TEST-03: A save answer awaited sends no tags while reading, and the stage rules follow it.
    /// <summary>The awaited save answer is read from state, not wording.</summary>
    [Fact]
    public void For_AwaitedSaveAnswer()
    {
        // STEP-01: Prepare forced.
        var forced = AgentTestData.Context();
        forced.Phase = AgentTurnPhase.Forced;
        forced.ForcedTool = "locate_places";
        forced.AwaitedAnswer = AgentConfirmationPolicy.AwaitingSave;
        // STEP-02: Assert the result of AgentContextPolicy.For.
        AgentContextPolicy.For(forced, false).Should().Match<AgentContextPlan>(plan => plan.Stage == AgentRuleStage.AwaitingAnswer && !plan.CatalogTags);

        // STEP-03: Prepare read.
        var read = AgentTestData.Context();
        read.Phase = AgentTurnPhase.Read;
        read.AwaitedAnswer = AgentConfirmationPolicy.AwaitingSaveDate;
        // STEP-04: Assert the result of AgentContextPolicy.For.
        AgentContextPolicy.For(read, false).CatalogTags.Should().BeFalse();
    }

    // TEST-04: A suggest_dish call sent back without a suggestion is called again with the stage rules, which hold the dish-idea and place rules the Writer's
    // group leaves out (2026-12-04 audit); an awaited save answer does not narrow that retry to the answer rules.
    /// <summary>After suggest_dish the Act call gets the stage rules, never AwaitingAnswer.</summary>
    [Fact]
    public void For_SuggestRetry_GetsTheStageRules()
    {
        // STEP-01: Prepare an Act call right after a suggest_dish result, with a save answer awaited.
        var retry = After("suggest_dish");
        retry.AwaitedAnswer = AgentConfirmationPolicy.AwaitingSave;

        // STEP-02: Assert the plan uses the stage rules at a non-answer stage, and a repair still gets the full rules.
        AgentContextPolicy.For(retry, false).Should().Match<AgentContextPlan>(plan => plan.Rules == AgentRuleSet.Stage && plan.Stage != AgentRuleStage.AwaitingAnswer);
        AgentContextPolicy.For(retry, true).Rules.Should().Be(AgentRuleSet.Full);
    }
}
