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
        var read = AgentTestData.Context();
        read.Phase = AgentTurnPhase.Read;
        AgentContextPolicy.For(read, false).Should().Be(new AgentContextPlan(AgentRuleSet.Read, null, null, null, true, false));

        var forced = AgentTestData.Context();
        forced.Phase = AgentTurnPhase.Forced;
        forced.ForcedTool = "edit_plan";
        AgentContextPolicy.For(forced, false).Should().Be(new AgentContextPlan(AgentRuleSet.ToolArguments, "edit_plan", null, AgentContextPolicy.RecentHistory, true, true));

        forced.ForcedTool = "suggest_dish";
        AgentContextPolicy.For(forced, false).Should().Match<AgentContextPlan>(plan => plan.Rules == AgentRuleSet.Stage && plan.Stage == AgentRuleStage.Intake && plan.ReadState);
    }

    // TEST-02: The Writer after edit_plan only words the changes (no tags); after another tool it keeps every rule group but dish ideas; a repair or an
    // Act call with no tool result gets every rule and the whole history.
    /// <summary>Act plans.</summary>
    [Fact]
    public void For_WriterSteps()
    {
        AgentContextPolicy.For(After("edit_plan"), false).Should().Be(new AgentContextPlan(AgentRuleSet.EditWording, null, null, AgentContextPolicy.RecentHistory, false, false));
        AgentContextPolicy.For(After("get_recommendation"), false).Should().Be(new AgentContextPlan(AgentRuleSet.AfterTool, null, null, AgentContextPolicy.RecentHistory, true, false));
        AgentContextPolicy.For(After("edit_plan"), true).Should().Be(new AgentContextPlan(AgentRuleSet.Full, null, null, null, true, false));

        var form = AgentTestData.Context();
        form.Phase = AgentTurnPhase.Act;
        AgentContextPolicy.For(form, false).Rules.Should().Be(AgentRuleSet.Full);
    }

    // TEST-03: A save answer awaited sends no tags while reading, and the stage rules follow it.
    /// <summary>The awaited save answer is read from state, not wording.</summary>
    [Fact]
    public void For_AwaitedSaveAnswer()
    {
        var forced = AgentTestData.Context();
        forced.Phase = AgentTurnPhase.Forced;
        forced.ForcedTool = "locate_places";
        forced.AwaitedAnswer = AgentConfirmationPolicy.AwaitingSave;
        AgentContextPolicy.For(forced, false).Should().Match<AgentContextPlan>(plan => plan.Stage == AgentRuleStage.AwaitingAnswer && !plan.CatalogTags);

        var read = AgentTestData.Context();
        read.Phase = AgentTurnPhase.Read;
        read.AwaitedAnswer = AgentConfirmationPolicy.AwaitingSaveDate;
        AgentContextPolicy.For(read, false).CatalogTags.Should().BeFalse();
    }
}
