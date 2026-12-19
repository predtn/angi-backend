using ANGI.Application.Common.Exceptions;
using ANGI.Application.Common.Models.Agent;
using ANGI.Application.Services.Agent.Constraints;
using ANGI.Application.Services.Agent.Intake;
using FluentAssertions;
using ANGI.Application.Common.Interfaces.Repositories.Agent;
using ANGI.Application.Common.Interfaces.Repositories.Roadmap;
using ANGI.Application.Common.Models.Roadmap;
using ANGI.Application.Services.Agent;
using ANGI.Application.Services.Agent.Proposals;
using ANGI.Domain.Entities;
using ANGI.Domain.Enums;
using Moq;

namespace ANGI.UnitTests.Application.Services.Agent.Constraints;

/// <summary>Verifies AgentConstraintGuard: model consent cannot bypass hard trip constraints, and budgets, tastes, named dishes, removals and zones need evidence or stay as the backend set them.</summary>
public sealed class AgentConstraintGuardTests
{
    // TEST-01: The model's state can neither set nor clear the mark that a dish was just offered.
    /// <summary>Only the backend knows it made an offer, and that mark decides how "ok" is read.</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData(true, null)]
    public void Accept_DishOffered_StaysBackendOwned(bool? current, bool? proposed)
    {
        // STEP-01: Derive state from a copy of AgentTestData.State() and create policy as AgentConstraintGuard.
        var state = AgentTestData.State() with { DishOffered = current };
        var policy = new AgentConstraintGuard();

        // STEP-02: Assert policy.Accept().DishOffered is current.
        policy.Accept(state, state with { DishOffered = proposed }).DishOffered.Should().Be(current);
    }

    // TEST-02: Transient search filters can be removed while removing a confirmed constraint is rejected.
    /// <summary>Ensures temporary search filters can be dropped while confirmed constraints stay enforced.</summary>
    [Fact]
    public void Accept_TransientSearchFilters_CanBeRemovedWithoutRelaxingConfirmedConstraints()
    {
        // STEP-01: Derive confirmed from a copy of AgentTestData.State(), derive temporary from a copy of confirmed and create policy as AgentConstraintGuard.
        var confirmed = AgentTestData.State() with { ExcludeTagIds = [1] };
        var temporary = confirmed with { ExcludeTagIds = [1, 2] };
        var policy = new AgentConstraintGuard();
        // STEP-02: Assert policy.Accept().ExcludeTagIds equals 1 and policy.Accept() throws ANGI.Application.Common.Exceptions.AgentStateChangeRequiredException.
        policy.Accept(temporary, confirmed, confirmed).ExcludeTagIds.Should().Equal((short)1);
        ((Action)(() => policy.Accept(temporary, confirmed with { ExcludeTagIds = [] }, confirmed)))
            .Should().Throw<ANGI.Application.Common.Exceptions.AgentStateChangeRequiredException>();
    }

    // TEST-03: Reject silent constraint relaxation across province, days, budget, tags, radius and origin.
    /// <summary>Protects each hard-constraint equivalence class from model-controlled relaxation.</summary>
    [Theory]
    [InlineData("province")][InlineData("days")][InlineData("budget")][InlineData("budget-null")][InlineData("unrestricted")]
    [InlineData("price")][InlineData("price-null")][InlineData("tag")][InlineData("exclude")][InlineData("radius")][InlineData("origin")]
    public void Accept_RelaxedConstraint_RequiresHumanState(string area)
    {
        // STEP-01: Derive current from a copy of AgentTestData.State() and derive proposed from the expected value.
        var current = AgentTestData.State() with { MaxPricePerMeal = 50000, TagIds = [1], ExcludeTagIds = [2],
            OriginMode = "pinned", OriginLatitude = 16, OriginLongitude = 108, RadiusKm = 10 };
        var proposed = area switch
        {
            "province" => current with { Province = "Other" }, "days" => current with { NumDays = 3 },
            "budget" => current with { BudgetAmount = 500001 }, "budget-null" => current with { BudgetAmount = null },
            "unrestricted" => current with { BudgetUnrestricted = true }, "price" => current with { MaxPricePerMeal = 50001 },
            "price-null" => current with { MaxPricePerMeal = null }, "tag" => current with { TagIds = [] },
            "exclude" => current with { ExcludeTagIds = [] }, "radius" => current with { RadiusKm = 11 },
            _ => current with { OriginLatitude = 17 }
        };
        // STEP-02: Wrap new AgentConstraintGuard().Accept with current and proposed in act so its outcome can be asserted.
        var act = () => new AgentConstraintGuard().Accept(current, proposed);
        // STEP-03: Assert act throws ConflictException and the thrown exception.ErrorCode is "PROPOSAL_NOT_COMMITTABLE".
        act.Should().Throw<ConflictException>().Which.ErrorCode.Should().Be("PROPOSAL_NOT_COMMITTABLE");
    }

    // TEST-04: Allow initial enrichment, unchanged state and stricter monetary constraints without changing preferences globally.
    /// <summary>Verifies safe enrichment and tightening remain functional.</summary>
    [Fact]
    public void Accept_EnrichmentAndTightening_Succeeds()
    {
        // STEP-01: Create policy as AgentConstraintGuard with the clock before the test start date, and get current from AgentTestData.State.
        var policy = new AgentConstraintGuard(new FixedClock(new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero)));
        var current = AgentTestData.State();
        // STEP-02: Assert policy.Accept() is the same instance as current and policy.Accept().BudgetAmount is 100000.
        policy.Accept(new AgentState(), current).Should().BeSameAs(current);
        policy.Accept(current, null).Should().BeSameAs(current);
        policy.Accept(current, current with { BudgetAmount = 100000, MaxPricePerMeal = 40000 }).BudgetAmount.Should().Be(100000);
    }

    // TEST-05: The model or a client cannot open, advance or close the pre-plan questions.
    /// <summary>Verifies the intake stage stays backend-owned, like the other pending metadata.</summary>
    [Fact]
    public void Accept_IntakeStage_StaysBackendOwned()
    {
        // STEP-01: Create policy as AgentConstraintGuard and derive current from a copy of AgentTestData.State().
        var policy = new AgentConstraintGuard();
        var current = AgentTestData.State() with { PlanningIntake = AgentIntakePolicy.Details };

        // STEP-02: Assert policy.Accept().PlanningIntake is AgentIntakePolicy.Details and policy.Accept().PlanningIntake is null.
        policy.Accept(current, AgentTestData.State()).PlanningIntake.Should().Be(AgentIntakePolicy.Details);
        policy.Accept(AgentTestData.State(), current).PlanningIntake.Should().BeNull();
    }

    // TEST-06: Day places stay backend-owned: the model can neither drop nor write them; a shorter trip drops later days and a new province drops them all.
    /// <summary>Verifies the itinerary survives every model state, whose schema has no such field, and never outlives the trip it belongs to.</summary>
    [Fact]
    public void Accept_DayAreas_StayBackendOwned()
    {
        // STEP-01: Create policy as AgentConstraintGuard, build the areas collection and derive current from a copy of AgentTestData.State().
        var policy = new AgentConstraintGuard();
        AgentDayArea[] areas = [new(1, "Hoàn Kiếm", 21.03m, 105.85m, 3m), new(2, "Lăng Bác", 21.04m, 105.83m, 3m)];
        var current = AgentTestData.State() with { DayAreas = areas };

        // STEP-02: Assert policy.Accept().DayAreas equals areas and policy.Accept().DayAreas is null.
        policy.Accept(current, AgentTestData.State()).DayAreas.Should().Equal(areas);
        policy.Accept(AgentTestData.State(), current).DayAreas.Should().BeNull();
        policy.Accept(current, current with { BudgetAmount = 100000 }).DayAreas.Should().Equal(areas);
        // STEP-03: Define delegate shorter.
        var shorter = () => policy.Accept(current, AgentTestData.State() with { NumDays = 1 });
        // STEP-04: Assert shorter throws ANGI.Application.Common.Exceptions.AgentStateChangeRequiredException and the thrown exception.Proposed.DayAreas equals areas[0].
        shorter.Should().Throw<ANGI.Application.Common.Exceptions.AgentStateChangeRequiredException>().Which.Proposed.DayAreas.Should().Equal(areas[0]);
        // STEP-05: Define delegate moved.
        var moved = () => policy.Accept(current, AgentTestData.State() with { Province = "Huế" });
        // STEP-06: Assert moved throws ANGI.Application.Common.Exceptions.AgentStateChangeRequiredException and the thrown exception.Proposed.DayAreas is null.
        moved.Should().Throw<ANGI.Application.Common.Exceptions.AgentStateChangeRequiredException>().Which.Proposed.DayAreas.Should().BeNull();
    }

    // TEST-07: The waiting "which day" place stays backend-owned: a model state can neither drop nor write it.
    /// <summary>Verifies a model reply in between cannot lose or invent the place the user named.</summary>
    [Fact]
    public void Accept_PendingDayArea_StaysBackendOwned()
    {
        // STEP-01: Create policy as AgentConstraintGuard, create pending as AgentPlaceMatch and derive current from a copy of AgentTestData.State().
        var policy = new AgentConstraintGuard();
        var pending = new AgentPlaceMatch("Da Nang", "Cầu Giấy", 21.03m, 105.79m, 3m);
        var current = AgentTestData.State() with { PendingDayArea = pending };

        // STEP-02: Assert policy.Accept().PendingDayArea is pending and policy.Accept().PendingDayArea is null.
        policy.Accept(current, AgentTestData.State()).PendingDayArea.Should().Be(pending);
        policy.Accept(AgentTestData.State(), current).PendingDayArea.Should().BeNull();
    }

    // TEST-08: A widened radius stays backend-owned: a model can neither drop nor write it, a shorter trip drops later days, and a new province drops all.
    /// <summary>Verifies only the backend's own search can allow a meal to reach further out.</summary>
    [Fact]
    public void Accept_WidenedMeals_StayBackendOwned()
    {
        // STEP-01: Create policy as AgentConstraintGuard, build the widened collection and derive current from a copy of AgentTestData.State().
        var policy = new AgentConstraintGuard();
        AgentWidenedMeal[] widened = [new(1, "lunch", 8m), new(2, "lunch", 8m)];
        var current = AgentTestData.State() with { WidenedMeals = widened };

        // STEP-02: Assert policy.Accept().WidenedMeals equals widened and policy.Accept().WidenedMeals is null.
        policy.Accept(current, AgentTestData.State()).WidenedMeals.Should().Equal(widened);
        policy.Accept(AgentTestData.State(), current).WidenedMeals.Should().BeNull();
        // STEP-03: Define delegate shorter.
        var shorter = () => policy.Accept(current, AgentTestData.State() with { NumDays = 1 });
        // STEP-04: Assert shorter throws ANGI.Application.Common.Exceptions.AgentStateChangeRequiredException and 1 more.
        shorter.Should().Throw<ANGI.Application.Common.Exceptions.AgentStateChangeRequiredException>().Which.Proposed.WidenedMeals.Should().Equal(widened[0]);
        // STEP-05: Define delegate moved.
        var moved = () => policy.Accept(current, AgentTestData.State() with { Province = "Huế" });
        // STEP-06: Assert moved throws ANGI.Application.Common.Exceptions.AgentStateChangeRequiredException and the thrown exception.Proposed.WidenedMeals is null.
        moved.Should().Throw<ANGI.Application.Common.Exceptions.AgentStateChangeRequiredException>().Which.Proposed.WidenedMeals.Should().BeNull();
    }

    // TEST-09: A meal left out goes with its day: a shorter trip drops the skipped meals of the days it no longer has, so they do not come back empty when the trip
    // grows again.
    /// <summary>Skipped meals of days a shorter trip no longer has are dropped with those days.</summary>
    [Fact]
    public void Accept_ShorterTrip_DropsSkippedMealsOfLaterDays()
    {
        // STEP-01: Prepare a 3-day state with dinner of day 2 and breakfast of day 1 left out.
        var policy = new AgentConstraintGuard();
        var current = AgentTestData.State() with { NumDays = 3, SkippedMeals = [new(2, "dinner"), new(1, "breakfast")], DistanceSkippedMeals = [new(2, "dinner")] };

        // STEP-02: Shorten the trip to one day and read the staged state.
        var shorter = () => policy.Accept(current, current with { NumDays = 1 });
        var proposed = shorter.Should().Throw<ANGI.Application.Common.Exceptions.AgentStateChangeRequiredException>().Which.Proposed;

        // STEP-03: Assert only day 1's skipped meal is kept, and the same days keep theirs.
        proposed.SkippedMeals.Should().Equal(new AgentScope(1, "breakfast"));
        proposed.DistanceSkippedMeals.Should().BeNull();
        policy.Accept(current, current).SkippedMeals.Should().HaveCount(2);
    }

    // TEST-10: The named-area label stays backend-owned, so a model or client cannot turn a GPS or map origin into a named area.
    /// <summary>Verifies only the backend's reading of the user's words can switch on the near-first order.</summary>
    [Fact]
    public void Accept_NamedAreaLabel_StaysBackendOwned()
    {
        // STEP-01: Create policy as AgentConstraintGuard and derive current from a copy of AgentTestData.State().
        var policy = new AgentConstraintGuard();
        var current = AgentTestData.State() with { NamedAreaLabel = "Cầu Giấy" };

        // STEP-02: Assert policy.Accept().NamedAreaLabel is the expected text and policy.Accept().NamedAreaLabel is null.
        policy.Accept(current, AgentTestData.State()).NamedAreaLabel.Should().Be("Cầu Giấy");
        policy.Accept(AgentTestData.State(), current).NamedAreaLabel.Should().BeNull();
    }

    // TEST-11: A state of a longer saved roadmap is accepted only while it is checked against that roadmap.
    /// <summary>Without this a chat over an older long roadmap could not change its taste or budget.</summary>
    [Fact]
    public void Accept_LongSavedRoadmap_KeepsItsLengthButCannotGrow()
    {
        // STEP-01: Prepare a 10-day state and the policy.
        var state = AgentTestData.State() with { NumDays = 10 };
        var policy = new AgentConstraintGuard();

        // STEP-02: Assert the same length passes for that roadmap and is refused for a new trip.
        policy.Accept(state, state with { Note = "ít cay" }, roadmapDays: 10).Note.Should().Be("ít cay");
        policy.Invoking(guard => guard.Accept(state, state with { Note = "ít cay" })).Should().Throw<FluentValidation.ValidationException>();
    }

    /// <summary>A context for the given message and state, optionally replanning after a confirmation.</summary>
    private static AgentContext Context(string content, AgentState? state = null, bool replan = false)
    {
        var context = AgentTestData.Context();
        context.State = state ?? new AgentState();
        context.Request.Content = content;
        context.ReplanAfterConfirmation = replan;
        return context;
    }

    // TEST-12: A budget backed by a quote passes; covers a daily amount multiplied by the days, a total, group separators, a decimal unit, accents, and slang no pattern can read.
    /// <summary>The model reads any wording; only a quote that was really written and a figure of the right size are required.</summary>
    [Theory]
    [InlineData("500k 1 ngày", "500k 1 ngày", 3, 1500000)]
    [InlineData("khoảng 2 triệu", "khoảng 2 triệu", 3, 2000000)]
    [InlineData("ngân sách 1.500.000 đồng", "1.500.000 đồng", 3, 1500000)]
    [InlineData("tầm 1,5tr thôi", "1,5tr", 3, 1500000)]
    [InlineData("KHOANG 2 TRIEU", "khoảng 2 triệu", 3, 2000000)]
    [InlineData("tầm 2 củ", "tầm 2 củ", 3, 2000000)]
    [InlineData("năm trăm một ngày", "năm trăm một ngày", 3, 1500000)]
    [InlineData("1 triệu rưỡi", "1 triệu rưỡi", 3, 1500000)]
    public void Unbacked_QuoteWrittenAndSizeFits_IsFalse(string message, string quote, short days, int budget)
    {
        // STEP-01: Create proposed as AgentState.
        var proposed = new AgentState { NumDays = days, BudgetAmount = budget, BudgetQuote = quote };

        // STEP-02: Assert AgentConstraintGuard.HasUnbackedBudget() is false.
        AgentConstraintGuard.HasUnbackedBudget(Context(message), proposed).Should().BeFalse();
    }

    // TEST-13: A budget nothing backs is refused; covers no quote, a quote the user never wrote, and the lost unit that turned "500k 1 ngày" into 1,500 đồng.
    /// <summary>Stops an invented or misread figure before it can reach a plan.</summary>
    [Theory]
    [InlineData("đi Hà Nội 3 ngày", null, 1500000)]
    [InlineData("đi Hà Nội 3 ngày", "ngân sách 2 triệu", 2000000)]
    [InlineData("500k 1 ngày", "500k 1 ngày", 1500)]
    [InlineData("khoảng 2 triệu", "khoảng 2 triệu", 2000)]
    public void Unbacked_NoEvidenceOrWrongSize_IsTrue(string message, string? quote, int budget)
    {
        // STEP-01: Create proposed as AgentState.
        var proposed = new AgentState { NumDays = 3, BudgetAmount = budget, BudgetQuote = quote };

        // STEP-02: Assert AgentConstraintGuard.HasUnbackedBudget() is true.
        AgentConstraintGuard.HasUnbackedBudget(Context(message), proposed).Should().BeTrue();
    }

    // TEST-14: Nothing is asked of a budget that did not change, of no budget and of a change already confirmed; an earlier message may back the quote.
    /// <summary>Keeps the check on new figures, so copying the state back or replanning after a yes costs no repair.</summary>
    [Fact]
    public void Unbacked_NoNewBudget_IsFalse()
    {
        // STEP-01: Prepare the state with a budget and a context whose history states another.
        var state = new AgentState { BudgetAmount = 1000000 };
        var earlier = Context("ok");
        earlier.History.Add(new("user", "tầm 2 triệu nhé"));

        // STEP-02: Assert each case is false.
        AgentConstraintGuard.HasUnbackedBudget(Context("đổi món", state), state).Should().BeFalse();
        AgentConstraintGuard.HasUnbackedBudget(Context("đổi món", state), new AgentState()).Should().BeFalse();
        AgentConstraintGuard.HasUnbackedBudget(Context("ok", state, replan: true), state with { BudgetAmount = 2000000 }).Should().BeFalse();
        AgentConstraintGuard.HasUnbackedBudget(earlier, new AgentState { BudgetAmount = 2000000, BudgetQuote = "tầm 2 triệu" }).Should().BeFalse();
    }

    // TEST-15: Exactly the backend's offered budget needs no quote; any other unquoted amount, such as the offer multiplied by the days, is still refused.
    /// <summary>Fixes "có" to "Mình nâng ngân sách lên 370.000 đồng nhé?" being refused because the user never typed the figure (S1).</summary>
    [Fact]
    public void Unbacked_BackendOffer_IsFalseOnlyForThatAmount()
    {
        // STEP-01: Prepare a state holding the offer.
        var state = new AgentState { NumDays = 3, BudgetAmount = 300000, BudgetOffer = 370000 };

        // STEP-02: Assert the offer passes and a misread multiple does not.
        AgentConstraintGuard.HasUnbackedBudget(Context("có", state), state with { BudgetAmount = 370000 }).Should().BeFalse();
        AgentConstraintGuard.HasUnbackedBudget(Context("có", state), state with { BudgetAmount = 1110000, BudgetQuote = "370000" }).Should().BeTrue();
    }

    // TEST-16: A per-day quote copied as the trip budget is multiplied by the days; covers "/ngày", "mỗi ngày" and "1 ngày", an amount already multiplied,
    // a whole-trip quote, a one-day trip, an unchanged budget and a length known only from the current state.
    /// <summary>"500k/ngày" for a 3-day trip is 1.500.000, never 500.000.</summary>
    [Theory]
    [InlineData("500k/ngày", 500000, (short)3, 1500000)]
    [InlineData("500k mỗi ngày", 500000, (short)3, 1500000)]
    [InlineData("500k 1 ngày", 500000, (short)2, 1000000)]
    [InlineData("500k/ngày", 1500000, (short)3, 1500000)]
    [InlineData("500k cả chuyến", 500000, (short)3, 500000)]
    [InlineData("500k/ngày", 500000, (short)1, 500000)]
    public void WithDailyBudget_MultipliesOnlyACopiedDailyFigure(string quote, int amount, short days, int expected)
    {
        // STEP-01: Create the proposed state.
        var proposed = new AgentState { NumDays = days, BudgetAmount = amount, BudgetQuote = quote };

        // STEP-02: Assert the trip budget.
        AgentConstraintGuard.WithDailyBudget(proposed, new AgentState())!.BudgetAmount.Should().Be(expected);
    }

    // TEST-17: An unchanged budget is left alone, and a trip length missing from the proposal is taken from the current state.
    /// <summary>The model often leaves out values it did not change; the check must still know the trip's days.</summary>
    [Fact]
    public void WithDailyBudget_UsesCurrentStateAndKeepsUnchanged()
    {
        // STEP-01: Create a current 3-day state with a budget, and proposals without a length.
        var current = new AgentState { NumDays = 3, BudgetAmount = 500000 };

        // STEP-02: Assert the unchanged budget stays and a new daily one is multiplied by the current length.
        AgentConstraintGuard.WithDailyBudget(new AgentState { BudgetAmount = 500000, BudgetQuote = "500k/ngày" }, current)!.BudgetAmount.Should().Be(500000);
        AgentConstraintGuard.WithDailyBudget(new AgentState { BudgetAmount = 400000, BudgetQuote = "400k/ngày" }, current)!.BudgetAmount.Should().Be(1200000);
    }

    // TEST-18: A turn that ends on a catalog question drops the dish/restaurant names it added and keeps their tags, while a name already
    // in the turn-start state stays; covers a new unfound restaurant with a tag, a new unfound dish alone and an earlier restaurant.
    /// <summary>Keeps an unsettled name out of the state so the user can name another dish or restaurant without a change confirmation.</summary>
    [Fact]
    public void WithoutUnsettledNames_DropsOnlyNamesAddedThisTurn()
    {
        // STEP-01: Derive before from a copy of AgentTestData.State(), derive after from a copy of before and 1 more.
        var before = AgentTestData.State() with { MealRequests = [new(2, "lunch", null, "Lẩu Bò Mai", [], RestaurantId: 575)] };
        var after = before with { MealRequests = [new(2, "lunch", null, "Lẩu Bò Mai", [], RestaurantId: 575),
            new(1, "dinner", null, "Hương Sen Phố Cổ", [53]), new(1, "lunch", "Phở Không Có", null, [])] };

        var result = AgentConstraintGuard.WithoutUnsettledNames(after, before);

        // STEP-02: Assert result.MealRequests has 2 item(s), result.MealRequests[0] is the same instance as after.MealRequests[0] and 1 more.
        result.MealRequests.Should().HaveCount(2);
        result.MealRequests[0].Should().BeSameAs(after.MealRequests[0]);
        result.MealRequests[1].Should().Match<AgentMealRequest>(request => request.DayNumber == 1 && request.MealSlot == "dinner" &&
            request.RestaurantName == null && request.DishName == null && request.TagIds.Single() == 53);
    }

    /// <summary>Returns a three-day trip holding the supplied meal requests.</summary>
    private static AgentState State(params AgentMealRequest[] requests) => AgentTestData.State() with
        { NumDays = 3, MealSlots = ["breakfast", "lunch", "dinner"], MealRequests = requests };

    // TEST-19: A name without explicit every-meal wording is placeable; covers "phải có", a request with another message present and a day-level request.
    /// <summary>Ensures "must include" wording never filters every meal down to one dish.</summary>
    [Theory]
    [InlineData("nhất định phải có món Bún Chả")]
    [InlineData("Lập lịch 3 ngày")]
    [InlineData("ngày 2 có món Bún Chả nhé")]
    [InlineData("Đi Hà Nội 2 ngày, 1 triệu cả chuyến, phải có món Bún Chả")]
    public void Placeable_NoEveryMealWording_ReturnsRequest(string message)
    {
        // STEP-01: Create request as AgentMealRequest.
        var request = new AgentMealRequest(null, null, "Bún Chả", null, []);

        // STEP-02: Assert AgentConstraintGuard.PlaceableRequests() equals request.
        AgentConstraintGuard.PlaceableRequests(State(request), [message]).Should().Equal(request);
    }

    // TEST-20: Explicit every-meal wording naming that dish keeps the wide scope; covers "mọi bữa", "cả chuyến chỉ ăn" and unaccented wording.
    /// <summary>Keeps a user's real whole-trip request intact.</summary>
    [Theory]
    [InlineData("mọi bữa đều ăn Bún Chả")]
    [InlineData("cả chuyến chỉ ăn Bún Chả")]
    [InlineData("tat ca deu an bun cha")]
    public void Placeable_EveryMealWording_KeepsWideScope(string message)
    {
        // STEP-01: Assert AgentConstraintGuard.PlaceableRequests() is empty.
        AgentConstraintGuard.PlaceableRequests(State(new AgentMealRequest(null, null, "Bún Chả", null, [])), [message]).Should().BeEmpty();
    }

    // TEST-21: Meal-level requests and requests without a name are never placeable.
    /// <summary>Ensures only names wider than a meal are moved, so tag-only filters keep their scope.</summary>
    [Fact]
    public void Placeable_MealLevelOrUnnamed_ReturnsEmpty()
    {
        // STEP-01: Get state from State.
        var state = State(new AgentMealRequest(1, "lunch", "Bún Chả", null, []), new AgentMealRequest(null, null, null, null, [5]));

        // STEP-02: Assert AgentConstraintGuard.PlaceableRequests() is empty.
        AgentConstraintGuard.PlaceableRequests(state, ["phải có Bún Chả"]).Should().BeEmpty();
    }

    // TEST-22: Lunch comes first among declared meals; covers declared meals, a reduced declaration and legacy state without declared meals.
    /// <summary>Prefers a main mid-day meal and never adds a meal the trip did not declare.</summary>
    [Theory]
    [InlineData(new[] { "breakfast", "lunch", "dinner" }, new[] { "lunch", "dinner", "breakfast" })]
    [InlineData(new[] { "dinner", "snack" }, new[] { "dinner", "snack" })]
    [InlineData(new string[0], new[] { "lunch", "dinner", "breakfast" })]
    public void Meals_FollowPreferenceWithinDeclaredMeals(string[] declared, string[] expected)
    {
        // STEP-01: Assert AgentConstraintGuard.PlaceableMeals() equals expected.
        AgentConstraintGuard.PlaceableMeals(AgentTestData.State() with { MealSlots = declared }).Should().Equal(expected);
    }

    // TEST-23: The first free position is chosen; covers a free trip, an occupied first position, a day-level request and no free position.
    /// <summary>Keeps two named requests on different meals and a day request inside its day.</summary>
    [Fact]
    public void Slot_SkipsOccupiedPositionsAndStaysInScope()
    {
        // STEP-01: Create wide as AgentMealRequest, create occupied as AgentMealRequest and create dayLevel as AgentMealRequest.
        var wide = new AgentMealRequest(null, null, "Phở", null, []);
        var occupied = new AgentMealRequest(1, "lunch", "Bún Chả", null, []);
        var dayLevel = new AgentMealRequest(2, null, "Phở", null, []);

        // STEP-02: Assert AgentConstraintGuard.PlaceSlot() is ((short)1, "lunch"), AgentConstraintGuard.PlaceSlot() is ((short)2, "lunch") and 1 more.
        AgentConstraintGuard.PlaceSlot(State(wide), wide, ["lunch"]).Should().Be(((short)1, "lunch"));
        AgentConstraintGuard.PlaceSlot(State(wide, occupied), wide, ["lunch"]).Should().Be(((short)2, "lunch"));
        AgentConstraintGuard.PlaceSlot(State(dayLevel, occupied), dayLevel, ["lunch"]).Should().Be(((short)2, "lunch"));
        AgentConstraintGuard.PlaceSlot(State(wide) with { NumDays = 1 }, new AgentMealRequest(1, null, "Phở", null, []), []).Should().BeNull();
    }

    // TEST-24: Placing moves the name to the meal while tags and differentFromPlan keep their wide scope.
    /// <summary>Prevents placement from narrowing unrelated filters to one meal.</summary>
    [Fact]
    public void Place_MovesNameAndKeepsWideFilters()
    {
        // STEP-01: Create wide as AgentMealRequest and derive requests from Place().MealRequests.
        var wide = new AgentMealRequest(null, null, "Phở", null, [5], DifferentFromPlan: true);

        var requests = AgentConstraintGuard.PlaceRequest(State(wide), wide, 2, "dinner").MealRequests;

        // STEP-02: Assert requests is equivalent to the expected items.
        requests.Should().BeEquivalentTo(new[]
        {
            new AgentMealRequest(null, null, null, null, [5], DifferentFromPlan: true),
            new AgentMealRequest(2, "dinner", "Phở", null, [])
        });
    }

    // TEST-25: A later model state keeps the placement; covers a resent wide request, a state without the placed request, null state and no placement.
    /// <summary>Ensures the final model output cannot widen or silently drop a backend placement.</summary>
    [Fact]
    public void Retain_ModelResendsOrDrops_KeepsPlacement()
    {
        // STEP-01: Create placed as AgentMealRequest.
        var placed = new AgentMealRequest(1, "lunch", "Phở", null, []);

        // STEP-02: Assert AgentConstraintGuard.RetainPlacements().MealRequests equals placed and AgentConstraintGuard.RetainPlacements() is null.
        AgentConstraintGuard.RetainPlacements(State(new AgentMealRequest(null, null, "PHỞ", null, [])), [placed])!.MealRequests.Should().Equal(placed);
        AgentConstraintGuard.RetainPlacements(State(), [placed])!.MealRequests.Should().Equal(placed);
        AgentConstraintGuard.RetainPlacements(null, [placed]).Should().BeNull();
        // STEP-03: Get untouched from State.
        var untouched = State(new AgentMealRequest(null, null, "Phở", null, []));
        // STEP-04: Assert AgentConstraintGuard.RetainPlacements() is the same instance as untouched.
        AgentConstraintGuard.RetainPlacements(untouched, []).Should().BeSameAs(untouched);
    }

    // TEST-26: A later model state cannot keep the old meal of a moved request.
    /// <summary>Ensures a relocation survives the model resending the meal it was moved away from.</summary>
    [Fact]
    public void Retain_ModelResendsOldMeal_KeepsMovedMeal()
    {
        // STEP-01: Create moved as AgentMealRequest.
        var moved = new AgentMealRequest(1, "dinner", null, "Lẩu Bò", []);

        // STEP-02: Assert AgentConstraintGuard.RetainPlacements().MealRequests equals moved.
        AgentConstraintGuard.RetainPlacements(State(new AgentMealRequest(1, "lunch", null, "Lẩu Bò", [])), [moved])!.MealRequests.Should().Equal(moved);
    }

    // TEST-27: The turn-start constraints move only when they hold the same request; covers a held request and one added this turn.
    /// <summary>Ensures a placement is not treated as relaxing a constraint, and adds nothing the user never had.</summary>
    [Fact]
    public void Rebase_MovesOnlyAHeldRequest()
    {
        // STEP-01: Create wide as AgentMealRequest.
        var wide = new AgentMealRequest(null, null, "Phở", null, []);

        // STEP-02: Assert AgentConstraintGuard.RebasePlacement().MealRequests equals a new AgentMealRequest and AgentConstraintGuard.RebasePlacement().MealRequests is empty.
        AgentConstraintGuard.RebasePlacement(State(wide), wide, 1, "lunch").MealRequests.Should().Equal(new AgentMealRequest(1, "lunch", "Phở", null, []));
        AgentConstraintGuard.RebasePlacement(State(), wide, 1, "lunch").MealRequests.Should().BeEmpty();
    }

    // TEST-28: Emptied meals are recorded, a meal with a dish again is dropped, and an empty result stays null so state has no empty field.
    /// <summary>Keeps skipped meals exact so a re-added meal is required again after later removals.</summary>
    [Fact]
    public void WithSkippedMeals_TracksOnlyEmptyMeals()
    {
        // STEP-01: Get source from AgentTestData.Snapshot and derive state from a copy of AgentTestData.State().
        var source = AgentTestData.Snapshot(AgentTestData.Item(1, "a", 1, "lunch"), AgentTestData.Item(2, "b", 1, "dinner"));
        var state = AgentTestData.State() with { SkippedMeals = [new(2, "lunch"), new(1, "dinner")] };

        // STEP-02: Assert WithSkippedMeals().SkippedMeals is equivalent to the expected items and AgentConstraintGuard.Uncovered() is null.
        AgentConstraintGuard.WithSkippedMeals(state, source, [AgentTestData.Item(2, "b", 1, "dinner")]).SkippedMeals
            .Should().BeEquivalentTo(new[] { new AgentScope(2, "lunch"), new AgentScope(1, "lunch") });
        AgentConstraintGuard.Uncovered([new(1, "lunch")], [AgentTestData.Item(1, "a", 1, "lunch")]).Should().BeNull();
    }

    // TEST-29: A new target is backed only by words the user wrote that say more than the taste; covers a level, another spelling, no accents, spoken wording, no quote, an empty quote, an invented quote, the taste alone and words of liking.
    /// <summary>Any wording of a level passes, because the model reads it; only a level with nothing behind it stops.</summary>
    [Theory]
    [InlineData("tôi thích cay nhẹ", "cay nhẹ", true)]
    [InlineData("tôi thích CAY NHẸ!", "Cay nhẹ", true)]
    [InlineData("toi thich cay nhe", "cay nhẹ", true)]
    [InlineData("cay xé lưỡi luôn nha", "cay xé lưỡi", true)]
    [InlineData("tôi thích cay", null, false)]
    [InlineData("tôi thích cay", "  ", false)]
    [InlineData("tôi thích cay", "cay nhẹ", false)]
    [InlineData("tôi thích cay", "cay", false)]
    [InlineData("tôi thích ăn cay", "thích ăn cay", false)]
    public void Unbacked_NewTarget_NeedsTheUsersWordsForItsLevel(string content, string? quote, bool backed)
    {
        // STEP-01: Get context from Context and create proposed with the target.
        var context = Context(content);
        var proposed = context.State with { TasteTargets = [new("spicy", .25, quote)] };

        // STEP-02: Assert AgentConstraintGuard.UnbackedTastes() is empty or names the dimension.
        AgentConstraintGuard.UnbackedTastes(context, proposed).Should().BeEquivalentTo(backed ? [] : new[] { "spicy" });
    }

    // TEST-30: Words from an earlier message or the request being clarified also back a level, because the answer may come over several turns.
    /// <summary>"Vừa" answering a question is a level even though the current message says something else.</summary>
    [Theory]
    [InlineData("history")]
    [InlineData("pending")]
    public void Unbacked_EarlierWords_BackALevel(string source)
    {
        // STEP-01: Get context from Context and put the words in source.
        var context = Context("cho cả chuyến nhé");
        if (source == "history") context.History.Add(new("user", "Vừa"));
        else context.State = context.State with { PendingPlanningRequest = new(["Vừa"]) };

        // STEP-02: Assert AgentConstraintGuard.UnbackedTastes() is empty.
        AgentConstraintGuard.UnbackedTastes(context, context.State with { TasteTargets = [new("spicy", .5, "Vừa")] }).Should().BeEmpty();
    }

    // TEST-31: The model's own earlier reply never backs a level.
    /// <summary>A level the assistant suggested is not one the user chose.</summary>
    [Fact]
    public void Unbacked_AssistantWords_DoNotBackALevel()
    {
        // STEP-01: Get context from Context and add an assistant message naming the level.
        var context = Context("ok");
        context.History.Add(new("assistant", "Mình để cay nhiều nhé"));

        // STEP-02: Assert AgentConstraintGuard.UnbackedTastes() names the dimension.
        AgentConstraintGuard.UnbackedTastes(context, context.State with { TasteTargets = [new("spicy", .75, "cay nhiều")] }).Should().Equal("spicy");
    }

    // TEST-32: A target already in the state needs no quote, while changing its level or scope does; covers unchanged, another level, a whole trip moved to one day and another meal.
    /// <summary>The model keeps resending state every turn, so only what it changes is checked.</summary>
    [Theory]
    [InlineData("same", false)]
    [InlineData("level", true)]
    [InlineData("day", true)]
    [InlineData("meal", true)]
    public void Unbacked_KnownTarget_NeedsNoQuote(string change, bool unbacked)
    {
        // STEP-01: Get context from Context with a trip target and a meal target.
        var context = Context("đổi món khác");
        context.State = context.State with { TasteTargets = [new("spicy", .5)], TasteOverrides = [new(1, "lunch", [new("sour", .25)])] };
        // STEP-02: Create proposed from change.
        var proposed = change switch
        {
            "level" => context.State with { TasteTargets = [new("spicy", .75)] },
            "day" => context.State with { TasteOverrides = [new(1, null, [new("sour", .25)])] },
            "meal" => context.State with { TasteOverrides = [new(1, "dinner", [new("sour", .25)])] },
            _ => context.State
        };

        // STEP-03: Assert whether AgentConstraintGuard.UnbackedTastes() has items.
        AgentConstraintGuard.UnbackedTastes(context, proposed).Any().Should().Be(unbacked);
    }

    // TEST-33: Nothing is checked with no proposed state or after the user confirmed the change; a proposal with no taste passes.
    /// <summary>A confirmed change was already agreed by the user, so it must not ask again.</summary>
    [Theory]
    [InlineData("none")]
    [InlineData("confirmed")]
    [InlineData("tasteless")]
    public void Unbacked_NothingToCheck_IsEmpty(string kind)
    {
        // STEP-01: Get context from Context and set it up from kind.
        var context = Context("xác nhận");
        context.ReplanAfterConfirmation = kind == "confirmed";
        AgentState? proposed = kind switch { "none" => null, "confirmed" => context.State with { TasteTargets = [new("spicy", .75)] }, _ => context.State with { NumDays = 3 } };

        // STEP-02: Assert AgentConstraintGuard.UnbackedTastes() is empty.
        AgentConstraintGuard.UnbackedTastes(context, proposed).Should().BeEmpty();
    }

    // TEST-34: Quotes are dropped from targets and overrides, and a state without any is returned as the same instance.
    /// <summary>A quote stored in state would make the same target look different and force a needless replan.</summary>
    [Fact]
    public void WithoutQuotes_DropsThemEverywhere()
    {
        // STEP-01: Create state with a quote in a target and in an override.
        var state = new AgentState { TasteTargets = [new("spicy", .25, "cay nhẹ")], TasteOverrides = [new(1, null, [new("sour", .5, "chua vừa")])] };

        // STEP-02: Prepare clean through AgentConstraintGuard.WithoutQuotes.
        var clean = AgentConstraintGuard.WithoutQuotes(state);

        // STEP-03: Assert the quotes are gone, the values stay and a clean state is returned as it is.
        clean.TasteTargets.Should().Equal(new AgentTasteTarget("spicy", .25));
        clean.TasteOverrides.Single().Targets.Should().Equal(new AgentTasteTarget("sour", .5));
        AgentConstraintGuard.WithoutQuotes(clean).Should().BeSameAs(clean);
    }

    /// <summary>Builds a context holding the given message over an empty trip.</summary>
    private static AgentContext Context(string content)
    {
        var context = AgentTestData.Context();
        context.State = new AgentState();
        context.Request.Content = content;
        return context;
    }

    // TEST-35: A model copying the zone's point back rounded gets the backend's point, so the zone stays; the radius it narrows is kept.
    /// <summary>Without this, 21.0287 written as 21.03 silently dropped the zone to one circle.</summary>
    [Fact]
    public void Accept_ZonePointRounded_KeepsBackendPoint()
    {
        // STEP-01: Run Accept and keep accepted.
        var accepted = new AgentConstraintGuard().Accept(AgentTestData.ZoneState(), AgentTestData.ZoneState() with { OriginLatitude = 21.03m, OriginLongitude = 105.85m, OriginLabel = "nội đô", RadiusKm = 2m });

        // STEP-02: Assert accepted.OriginLatitude, accepted.OriginLongitude and accepted.OriginLabel.
        accepted.OriginLatitude.Should().Be(21.0287m);
        accepted.OriginLongitude.Should().Be(105.8524m);
        accepted.OriginLabel.Should().Be("Nội Đô Hà Nội");
        accepted.RadiusKm.Should().Be(2m);
        AgentScopedPlanning.HasZoneOrigin(accepted).Should().BeTrue();
    }

    // TEST-36: A state that leaves the pinned point out keeps it, and only dropOrigin, the model's reading that the message asks to stop using the point,
    // clears it; no regex reads the message. Accept never stores the one-call signal.
    /// <summary>Origin kept without dropOrigin, cleared with it; dropOrigin is not kept.</summary>
    [Fact]
    public void WithoutErased_OriginGoesOnlyWithDropOrigin()
    {
        // STEP-01: Prepare a pinned trip and a model state that leaves the origin out.
        var current = AgentTestData.State() with { OriginMode = "pinned", OriginLatitude = 21.03m, OriginLongitude = 105.85m, OriginLabel = "Nhà", RadiusKm = 3m };
        var leftOut = AgentTestData.State();

        // STEP-02: Assert the origin stays without dropOrigin and goes with it.
        AgentConstraintGuard.WithoutErased(leftOut, current)!.Should().Match<AgentState>(state => state.OriginMode == "pinned" && state.OriginLatitude == 21.03m && state.RadiusKm == 3m);
        AgentConstraintGuard.WithoutErased(leftOut with { DropOrigin = true }, current)!.Should().Match<AgentState>(state => state.OriginMode == "none" && state.OriginLatitude == null && state.RadiusKm == null);

        // STEP-03: Assert Accept drops the signal.
        new AgentConstraintGuard().Accept(AgentTestData.State(), AgentTestData.State() with { DropOrigin = true }).DropOrigin.Should().BeFalse();
    }

    // TEST-37: Accept never stores the one-call tasteReset and tasteRemove signals; the tastes they already shaped stay.
    /// <summary>Ensures a state carrying both signals is accepted with tasteReset false, tasteRemove empty and its targets kept.</summary>
    [Fact]
    public void Accept_TasteSignals_AreNotStored()
    {
        // STEP-01: Prepare a proposed state with sweet 0.75, tasteReset and a spicy removal.
        var proposed = AgentTestData.State() with { TasteTargets = [new AgentTasteTarget("sweet", 0.75)], TasteReset = true, TasteRemove = [new AgentTasteRemoval("spicy")] };

        // STEP-02: Run Accept over the default state.
        var accepted = new AgentConstraintGuard().Accept(AgentTestData.State(), proposed);

        // STEP-03: Assert the signals are cleared and sweet is kept.
        accepted.TasteReset.Should().BeFalse();
        accepted.TasteRemove.Should().BeEmpty();
        accepted.TasteTargets.Select(target => target.Dimension).Should().Equal("sweet");
    }

    // TEST-38: A start date newly set before today (Vietnam time) is refused, while today, a later day and a past date already kept are accepted.
    /// <summary>Ensures a trip never starts in the past, and a saved trip already under way keeps its start date.</summary>
    [Theory]
    [InlineData(null, "2026-12-10", true)]
    [InlineData(null, "2026-12-11", false)]
    [InlineData(null, "2026-12-12", false)]
    [InlineData("2026-12-01", "2026-12-01", false)]
    [InlineData("2026-12-01", "2026-11-30", true)]
    public void Accept_PastStartDate_IsRefused(string? current, string proposed, bool refused)
    {
        // STEP-01: Fix the clock at 2026-12-10 18:00 UTC, which is 2026-12-11 01:00 in Vietnam, and prepare both states.
        var guard = new AgentConstraintGuard(new FixedClock(new DateTimeOffset(2026, 12, 10, 18, 0, 0, TimeSpan.Zero)));
        var state = AgentTestData.State() with { StartDate = current is null ? null : DateOnly.Parse(current, System.Globalization.CultureInfo.InvariantCulture) };
        var start = DateOnly.Parse(proposed, System.Globalization.CultureInfo.InvariantCulture);

        // STEP-02: Run Accept with the proposed start date.
        var accept = () => guard.Accept(state, state with { StartDate = start });

        // STEP-03: Assert a refusal names the start date, and an accepted state keeps the date.
        if (refused) accept.Should().Throw<FluentValidation.ValidationException>().Which.Errors.Should().ContainSingle(error => error.PropertyName == nameof(AgentState.StartDate));
        else accept().StartDate.Should().Be(start);
    }

    // TEST-39: dropOrigin clears the whole trip area even when the model copies the old point and radius next to it: point, radius and the located
    // place's label and wards all go, so later searches cover the whole province.
    /// <summary>Ensures a dropped origin leaves no point, radius, label or wards behind.</summary>
    [Fact]
    public void Accept_DropOrigin_ClearsTheWholeArea()
    {
        // STEP-01: Prepare a trip located at a ward, and a model state that drops the origin while copying the point and the 1 km radius back.
        var current = AgentTestData.State() with { OriginMode = "pinned", OriginLatitude = 21.01m, OriginLongitude = 105.82m, OriginLabel = "Đống Đa", RadiusKm = 1m,
            NamedAreaLabel = "Đống Đa", OriginWards = ["Phường Đống Đa"] };
        var proposed = current with { DropOrigin = true };

        // STEP-02: Run Accept; a loosened area reaches the callers as the state to apply.
        AgentState accepted;
        try { accepted = new AgentConstraintGuard().Accept(current, proposed); }
        catch (AgentStateChangeRequiredException change) { accepted = change.Proposed; }

        // STEP-03: Assert nothing of the old area is left.
        accepted.Should().Match<AgentState>(state => state.OriginMode == "none" && state.OriginLatitude == null && state.OriginLabel == null && state.RadiusKm == null &&
            state.NamedAreaLabel == null && state.OriginWards == null && !state.DropOrigin);
    }

    /// <summary>Stops time at a chosen instant.</summary>
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        /// <summary>Returns the chosen instant.</summary>
        public override DateTimeOffset GetUtcNow() => now;
    }
}
