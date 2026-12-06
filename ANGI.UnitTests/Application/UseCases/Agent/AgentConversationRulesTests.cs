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

    // TEST-03: An unused allowance is full, and the next refill is still the coming 0:00 Vietnam time.
    /// <summary>10:00 UTC on 18/11 is 17:00 in Vietnam, so the day began at 17:00 UTC on 17/11 and refills at 17:00 UTC on 18/11.</summary>
    [Fact]
    public async Task QuotaAsync_NoAttempts_IsFullUntilVietnamMidnight()
    {
        // STEP-01: Read the quota with the default count of zero.
        var quota = await AgentConversationRules.QuotaAsync(repository.Object, 3, Now, limits, default);

        // STEP-02: Assert the full allowance and the next 0:00 Vietnam time.
        quota.Should().Be(new ANGI.Application.DTOs.Agent.AgentQuotaDto(60, 60, new DateTime(2026, 11, 18, 17, 0, 0, DateTimeKind.Utc)));
    }

    // TEST-04: Only attempts since 0:00 Vietnam time count, and all of them come back together at the next 0:00; covers a partly used and an overspent allowance.
    /// <summary>Uses the same day as admission and never reports a negative balance.</summary>
    [Theory]
    [InlineData(1, 59)]
    [InlineData(75, 0)]
    public async Task QuotaAsync_WithAttempts_CountsTodayAndRefillsAtMidnight(int used, int remaining)
    {
        // STEP-01: Stub the count from the start of today in Vietnam.
        var dayStart = new DateTime(2026, 11, 17, 17, 0, 0, DateTimeKind.Utc);
        repository.Setup(x => x.CountAttemptsAsync(3, dayStart, It.IsAny<CancellationToken>())).ReturnsAsync(used);

        // STEP-02: Read the quota.
        var quota = await AgentConversationRules.QuotaAsync(repository.Object, 3, Now, limits, default);

        // STEP-03: Assert the balance and that the whole allowance returns at the next 0:00 Vietnam time.
        quota.Remaining.Should().Be(remaining);
        quota.ResetsAt.Should().Be(dayStart.AddDays(1));
    }

    // TEST-05: The quota day follows the Vietnam calendar, not the UTC one.
    /// <summary>16:59 UTC is still 23:59 of the same Vietnam day; 17:00 UTC is 0:00 of the next one.</summary>
    [Theory]
    [InlineData("2026-11-18T16:59:00Z", "2026-11-17T17:00:00Z")]
    [InlineData("2026-11-18T17:00:00Z", "2026-11-18T17:00:00Z")]
    [InlineData("2026-11-18T23:30:00Z", "2026-11-18T17:00:00Z")]
    public void QuotaDayStart_UsesVietnamMidnight(string now, string start)
    {
        // STEP-01: Parse both instants as UTC.
        static DateTime Utc(string value) => DateTime.Parse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);

        // STEP-02: Assert the start of the Vietnam day holding now.
        AgentConversationRules.QuotaDayStart(Utc(now)).Should().Be(Utc(start));
    }
}
