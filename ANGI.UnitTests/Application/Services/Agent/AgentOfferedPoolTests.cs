using ANGI.Application.Common.Models.Agent;
using ANGI.Application.Services.Agent;
using FluentAssertions;

namespace ANGI.UnitTests.Application.Services.Agent;

/// <summary>
/// Checks the guard for a shown list copied into mealRequests (conversations 182, 185, 186): more dishes than the trip has meals become a plan from
/// that list, while a few dishes the user wants in the plan stay pinned.
/// </summary>
public sealed class AgentOfferedPoolTests
{
    private static readonly AgentOfferedDish[] Shown = Enumerable.Range(1, 10).Select(id => new AgentOfferedDish(id, $"Món {id}", id, $"Quán {id}", "community")).ToArray();

    private static AgentState Known => new() { NumDays = 3, MealSlots = ["breakfast", "lunch", "dinner"], OfferedDishes = Shown, OfferedLists = [new(4, null, Shown)] };

    private static AgentRecommendationInput Copy(int count, AgentMealRequest? extra = null) => new(State: new AgentState
    {
        NumDays = 3,
        MealRequests = [.. Shown.Take(count).Select(dish => new AgentMealRequest(null, null, null, null, [], DishId: dish.DishId)), .. extra is null ? [] : new[] { extra }]
    });

    // TEST-01: Ten shown dishes for nine meals become fromOffered on the list holding them, with no pinned requests.
    [Fact]
    public void WholeListForFewerMeals_BecomesPlanFromList()
    {
        var pooled = AgentToolExecutor.OfferedListAsPool(Copy(10), Known);

        pooled.Should().NotBeNull();
        pooled!.FromOffered.Should().BeTrue();
        pooled.OfferedListIds.Should().Equal(4);
        pooled.State!.MealRequests.Should().BeEmpty();
    }

    // TEST-01b: offeredQuote must be the user's own words (accents and case aside), in this message or the waiting plan request; a quote the user never
    // wrote, or none, does not count.
    [Fact]
    public void OfferedQuoted_OnlyUserWords()
    {
        var context = new AgentContext
        {
            ConversationId = 1, UserId = 1,
            State =new AgentState { PendingPlanningRequest = new(["Lập lịch cho tôi các món mà cộng đồng thích"]) },
            Request = new ANGI.Application.DTOs.Agent.SendAgentMessageRequestDto { ClientMessageId = 1, ExpectedConversationVersion = 1, Content = "3 ngày" }
        };

        AgentToolExecutor.OfferedQuoted(context, "các món mà cộng đồng thích").Should().BeTrue();
        AgentToolExecutor.OfferedQuoted(context, "cac mon ma cong dong thich").Should().BeTrue();
        AgentToolExecutor.OfferedQuoted(context, "mấy món trên").Should().BeFalse();
        AgentToolExecutor.OfferedQuoted(context, null).Should().BeFalse();
    }

    // TEST-02: Two shown dishes ("lập lịch có 2 món trên"), a request placed on a day, or a dish the chat never showed stay as the model sent them.
    [Fact]
    public void PinnedRequests_AreLeftAlone()
    {
        AgentToolExecutor.OfferedListAsPool(Copy(2), Known).Should().BeNull();
        AgentToolExecutor.OfferedListAsPool(Copy(9, new AgentMealRequest(2, "lunch", null, null, [], DishId: 10)), Known).Should().BeNull();
        AgentToolExecutor.OfferedListAsPool(Copy(9, new AgentMealRequest(null, null, null, null, [], DishId: 99)), Known).Should().BeNull();
    }
}
