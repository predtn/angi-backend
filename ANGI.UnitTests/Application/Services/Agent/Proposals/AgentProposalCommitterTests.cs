using System.Text.Json;
using ANGI.Application.Common.Exceptions;
using ANGI.Application.Common.Interfaces.Repositories.Agent;
using ANGI.Application.Common.Models.Agent;
using ANGI.Application.Services.Agent.Proposals;
using ANGI.Domain.Entities;
using ANGI.Domain.Enums;
using ANGI.UnitTests.Application.UseCases.Agent;
using FluentAssertions;
using Moq;
using ANGI.Application.Common.Interfaces.Repositories.Roadmap;
using ANGI.Application.Common.Models.Roadmap;
using ANGI.Application.Services.Agent;
using ANGI.Application.Services.Agent.Constraints;

namespace ANGI.UnitTests.Application.Services.Agent.Proposals;

/// <summary>Verifies AgentProposalCommitter queues impression events only for dishes that reco actually ranked.</summary>
public sealed class AgentProposalCommitterTests
{
    // TEST-01: Committed items are grouped into one impression event per recommendation request with distinct dishes, and fallback items without a request id are skipped.
    /// <summary>Ensures reco receives one deduplicated impression per request and never an impression for a fallback dish it did not rank.</summary>
    [Fact]
    public void EnqueueImpressions_GroupsDistinctDishesByRequestAndSkipsFallback()
    {
        // STEP-01: Create request through Guid.NewGuid.
        var request = Guid.NewGuid();
        // STEP-02: Create events as List<OutboxMessage>; mock IAgentRepository; stub repository.AddOutboxMessage.
        var repository = new Mock<IAgentRepository>();
        var events = new List<OutboxMessage>();
        repository.Setup(x => x.AddOutboxMessage(It.IsAny<OutboxMessage>())).Callback<OutboxMessage>(events.Add);
        // STEP-03: Get snapshot from AgentTestData.Snapshot and call AgentProposalCommitter.EnqueueImpressions.
        var snapshot = AgentTestData.Snapshot(AgentTestData.Item() with { RequestId = request },
            AgentTestData.Item() with { ItemKey = "second", RequestId = request },
            AgentTestData.Item() with { ItemKey = "fallback", DishId = 2, RequestId = null });
        AgentProposalCommitter.EnqueueImpressions(repository.Object, snapshot, 9, 3, DateTime.UtcNow);
        // STEP-04: Read payload from the response; assert events has exactly one matching item, message.EventType is AgentImpressionRecorded and 2 more.
        var message = events.Should().ContainSingle().Subject;
        message.EventType.Should().Be(OutboxEventType.AgentImpressionRecorded);
        using var payload = JsonDocument.Parse(message.Payload);
        payload.RootElement.GetProperty("agent_proposal_id").GetInt64().Should().Be(9);
        payload.RootElement.GetProperty("dish_ids").GetArrayLength().Should().Be(1);
    }

    // TEST-02: The save button takes the plan as shown: a stored open question or trip values that moved after the plan was made do not block PrepareAsync.
    /// <summary>A save is an explicit choice of the plan on screen, so trip values that never reached the plan do not refuse it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrepareAsync_DriftedStoredState_StillPrepares(bool movedBudget)
    {
        // STEP-01: Create fixture with ready current proposal 9 and a stored state that holds an open question or a budget the plan was not made for.
        var fixture = new AgentUseCaseFixture(); fixture.Conversation.CurrentProposalId = 9;
        var snapshot = AgentTestData.Snapshot(AgentTestData.Item());
        fixture.Conversation.State = AgentJson.Write(movedBudget ? snapshot.State with { BudgetAmount = 700000 } : snapshot.State with { PendingQuestion = "Bạn muốn đổi món nào?" });
        var proposal = new AgentProposal { Id = 9, ConversationId = 7, ProposalVersion = 2, Status = AgentProposalStatus.Ready,
            ExpiresAt = AgentUseCaseFixture.Now.AddDays(1), Payload = AgentJson.Write(snapshot) };
        // STEP-02: Stub fixture.Repository.GetProposalSnapshotAsync to return proposal.
        fixture.Repository.Setup(x => x.GetProposalSnapshotAsync(7, 9, It.IsAny<CancellationToken>())).ReturnsAsync(proposal);

        // STEP-03: Run PrepareAsync as the confirm endpoint does and keep prepared.
        var prepared = await fixture.Committer().PrepareAsync(fixture.Conversation, 3, new() { ProposalId = 9, ProposalVersion = 2 }, false, CancellationToken.None);

        // STEP-04: Assert proposal 9 is prepared.
        prepared.ProposalId.Should().Be(9);
    }

    // TEST-03: A roadmap saved from a zone has no pin, while a real pinned point and GPS save as before.
    /// <summary>The roadmap page used to show "Nội Đô Hà Nội" pinned at one ward.</summary>
    [Fact]
    public void RoadmapOrigin_Zone_SavesNoPin()
    {
        // STEP-01: Assert the result of AgentProposalCommitter.RoadmapOrigin.
        AgentProposalCommitter.RoadmapOrigin(AgentTestData.ZoneState()).Should().Be((RoadmapOriginMode.None, (decimal?)null, (decimal?)null, (string?)null));
        AgentProposalCommitter.RoadmapOrigin(AgentTestData.ZoneState() with { OriginZone = null })
            .Should().Be((RoadmapOriginMode.Pinned, (decimal?)21.0287m, (decimal?)105.8524m, (string?)"Nội Đô Hà Nội"));
        AgentProposalCommitter.RoadmapOrigin(new AgentState { OriginMode = "gps", OriginLatitude = 21m, OriginLongitude = 105m }).Mode.Should().Be(RoadmapOriginMode.Gps);
    }
}
