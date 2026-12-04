using ANGI.Application.UseCases.Agent;
using ANGI.UnitTests.Application.Services.Agent;
using FluentAssertions;
using ANGI.Application.Common.Interfaces.Repositories.Agent;
using ANGI.Application.Common.Models.Agent;
using Moq;

namespace ANGI.UnitTests.Application.UseCases.Agent;

/// <summary>Verifies which state values count as a change to the trip's constraints.</summary>
public sealed class AgentConversationRulesTests
{
    // TEST-01: The mark of an offered dish is not a constraint, so it never makes a ready proposal look out of date; a real change still does.
    /// <summary>A suggestion must not stop the user from saving the plan they already have.</summary>
    [Fact]
    public void SameConstraints_OfferedDishMark_IsIgnored()
    {
        // STEP-01: Get state from AgentTestData.State.
        var state = AgentTestData.State();

        // STEP-02: Assert AgentConversationRules.SameConstraints() ignores the mark and sees a changed budget.
        AgentConversationRules.SameConstraints(state with { DishOffered = true }, state).Should().BeTrue();
        AgentConversationRules.SameConstraints(state with { BudgetAmount = (state.BudgetAmount ?? 0) + 1 }, state).Should().BeFalse();
    }

    // TEST-02: What a suggestion turn remembers (shown dishes, branch question, budget offer) is not a constraint, so a draft stays savable after it.
    /// <summary>Replan, then "gợi ý các món ở Hồ Gươm", then save: the suggestion must not make the draft uncommittable.</summary>
    [Fact]
    public void SameConstraints_SuggestionMemory_IsIgnored()
    {
        // STEP-01: Get state from AgentTestData.State.
        var state = AgentTestData.State();

        // STEP-02: Assert AgentConversationRules.SameConstraints() ignores the remembered suggestion values.
        AgentConversationRules.SameConstraints(state with
        {
            OfferedDishes = [new(615, "Sushi cá hồi", 23, "OMA Nhà Hàng Nhật Bản")],
            CatalogChoices = ["GÀ"],
            BudgetOffer = 900000m
        }, state).Should().BeTrue();
    }

    private static readonly DateTime Now = new(2026, 11, 18, 10, 0, 0, DateTimeKind.Utc);
    private readonly Mock<IAgentRepository> repository = new();
    private readonly AgentLimits limits = new() { MessagesPerDay = 60 };

    // TEST-03: An unused allowance is full and has no time to wait for.
    /// <summary>Does not look up an oldest attempt when none is counted.</summary>
    [Fact]
    public async Task QuotaAsync_NoAttempts_IsFullWithoutResetTime()
    {
        // STEP-01: Read the quota with the default count of zero.
        var quota = await AgentConversationRules.QuotaAsync(repository.Object, 3, Now, limits, default);

        // STEP-02: Assert the full allowance and that the oldest attempt was not queried.
        quota.Should().Be(new ANGI.Application.DTOs.Agent.AgentQuotaDto(60, 60));
        repository.Verify(x => x.GetOldestAttemptAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // TEST-04: Messages come back 24 hours after the oldest counted attempt; covers a partly used and an overspent allowance.
    /// <summary>Uses the same 24-hour window as admission and never reports a negative balance.</summary>
    [Theory]
    [InlineData(1, 59)]
    [InlineData(75, 0)]
    public async Task QuotaAsync_WithAttempts_ReturnsRemainingAndNextReturn(int used, int remaining)
    {
        // STEP-01: Stub the count and the oldest attempt inside the window.
        var since = Now.AddDays(-1); var oldest = Now.AddHours(-20);
        repository.Setup(x => x.CountAttemptsAsync(3, since, It.IsAny<CancellationToken>())).ReturnsAsync(used);
        repository.Setup(x => x.GetOldestAttemptAsync(3, since, It.IsAny<CancellationToken>())).ReturnsAsync(oldest);

        // STEP-02: Read the quota.
        var quota = await AgentConversationRules.QuotaAsync(repository.Object, 3, Now, limits, default);

        // STEP-03: Assert the balance and the time the oldest attempt leaves the window.
        quota.Remaining.Should().Be(remaining);
        quota.ResetsAt.Should().Be(oldest.AddDays(1));
    }
}
