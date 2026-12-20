using ANGI.Application.Common.Models.Roadmap;
using ANGI.Application.UseCases.Roadmap.Generate;
using ANGI.Domain.Entities;
using ANGI.Domain.Enums;
using FluentAssertions;

namespace ANGI.UnitTests.Application.UseCases.Roadmap.Generate;

/// <summary>Verifies RoadmapDayPlanner clusters nearby dishes, accepts only complete AI schedules and builds a sensible fallback.</summary>
public sealed class RoadmapDayPlannerTests
{
    private static readonly RoadmapClusterOptions Options = new(1, 2);
    private static readonly IReadOnlySet<short> NoTags = new HashSet<short>();

    private static MealSlot[] Meals(int count) => Enum.GetValues<MealSlot>().Concat(Enum.GetValues<MealSlot>()).Take(count).ToArray();

    // About 0.009° of latitude per km.
    /// <summary>Creates a dish of its own restaurant placed the given distance north of the base point, with optional tags.</summary>
    private static Dish Dish(int id, double kmNorth, params (TagType Type, short Id, string Code)[] tags)
    {
        var dish = new Dish
        {
            Id = id,
            Name = $"Món {id}",
            RestaurantId = id,
            Restaurant = new Domain.Entities.Restaurant { Id = id, Latitude = 16.0m + (decimal)(kmNorth * 0.009), Longitude = 108.2m }
        };
        foreach (var (type, tagId, code) in tags)
        {
            dish.DishTags.Add(new DishTag { TagId = tagId, Tag = new Tag { Id = tagId, TagType = type, Code = code, Name = code } });
        }

        return dish;
    }

    // TEST-01: Keep the dishes within the configured radius of the best dish, and widen only while there are fewer restaurants than meals.
    /// <summary>Ensures a day's dishes stay close together and the radius widens only when needed.</summary>
    [Theory]
    [InlineData(2, new[] { 1, 2 })]
    [InlineData(3, new[] { 1, 2, 3 })]
    [InlineData(4, new[] { 1, 2, 3, 4 })]
    [InlineData(6, new[] { 1, 2, 3, 4 })]
    public void Cluster_ShouldWidenOnlyWhileRestaurantsAreMissing(int meals, int[] expected)
    {
        var ranked = Ranked(Dish(1, 0), Dish(2, 0.8), Dish(3, -1.8), Dish(4, -4.5), Dish(5, 12));

        Ids(RoadmapDayPlanner.Cluster(ranked, [], [], Meals(meals), NoTags, Options, new StubRandom(0)).Dishes).Should().Equal(expected);
    }

    // TEST-06: Prefer an area with enough choice over the best dish standing alone, and draw between such areas.
    /// <summary>Ensures generating again can lead to another area, and never to a center without choice.</summary>
    [Theory]
    [InlineData(0, 10)]
    [InlineData(1, 10)]
    [InlineData(2, 20)]
    public void Cluster_ShouldDrawBetweenAreasWithEnoughChoice(int draw, int expectedFirst)
    {
        var ranked = Ranked(Dish(1, 100), Dish(10, 0), Dish(20, 30), Dish(11, 0.9), Dish(12, -0.9), Dish(21, 30.9), Dish(22, 29.1));

        var cluster = RoadmapDayPlanner.Cluster(ranked, [], [], Meals(1), NoTags, Options, new StubRandom(draw)).Dishes;

        Ids(cluster).Should().Equal(expectedFirst, expectedFirst + 1, expectedFirst + 2);
    }

    // TEST-07: Plan a day that keeps meals around them, at other restaurants; with nothing around them, choose an area freely.
    /// <summary>Ensures the empty meals of a day are filled near the dishes the traveler already chose.</summary>
    [Fact]
    public void Cluster_WithKeptMeals_ShouldStayAroundThem()
    {
        var ranked = Ranked(Dish(1, 0), Dish(2, 20), Dish(3, 20.5));

        Ids(RoadmapDayPlanner.Cluster(ranked, [Dish(2, 20).Restaurant], [], Meals(1), NoTags, Options, new StubRandom(0)).Dishes).Should().Equal(3);
        Ids(RoadmapDayPlanner.Cluster(ranked, [Dish(9, 60).Restaurant], [], Meals(1), NoTags, Options, new StubRandom(0)).Dishes).Should().Equal(1);
    }

    // TEST-11: Start the next day within 2 km of the previous day's center, farther only when no area there can fill the day.
    /// <summary>Ensures consecutive days stay in neighbouring areas when the catalog allows.</summary>
    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    [InlineData(3, 1)]
    public void Cluster_AfterAnotherDay_ShouldStayNearItsCenter(int meals, int expectedCenter)
    {
        // Around the previous day: one restaurant at 1.5 km and two at 4.5 km; the best-ranked area is 30 km away.
        var ranked = Ranked(Dish(1, 30), Dish(5, 30.5), Dish(6, 29.5), Dish(2, 1.5), Dish(3, -4.5), Dish(4, -4.9));

        var cluster = RoadmapDayPlanner.Cluster(ranked, [], [Dish(9, 0).Restaurant], Meals(meals), NoTags, Options, new StubRandom(0));

        cluster.Centers.Should().ContainSingle().Which.Id.Should().Be(expectedCenter);
    }

    // TEST-08: A slightly lower-ranked dish nearby comes before a farther one, and one restaurant cannot fill the shortlist.
    /// <summary>Ensures the shortlist balances rank and distance and keeps several restaurants.</summary>
    [Fact]
    public void Shortlist_ShouldBalanceScoreAndDistanceAndLimitOneRestaurant()
    {
        var sameRestaurant = Enumerable.Range(10, 6).Select(id =>
        {
            var dish = Dish(id, 0);
            dish.RestaurantId = 99;
            return dish;
        });
        RoadmapRankedDish[] ranked =
            [new(Dish(1, 0), 0.9), new(Dish(2, 0.95), 0.8), new(Dish(3, 0.1), 0.74), .. sameRestaurant.Select(dish => new RoadmapRankedDish(dish, 0.85))];
        var cluster = RoadmapDayPlanner.Cluster(ranked, [], [], Meals(1), NoTags, Options, new StubRandom(0)).Dishes;

        var shortlist = RoadmapDayPlanner.Shortlist(cluster, [MealSlot.Lunch], new HashSet<short>());

        Ids(shortlist).Should().Equal(1, 10, 11, 12, 3, 2);
    }

    // TEST-09: Every meal gets its own candidates, so dishes of another meal time cannot push out the breakfast ones.
    /// <summary>Ensures a cut shortlist still offers dishes tagged for each meal.</summary>
    [Fact]
    public void Shortlist_ShouldKeepDishesOfEveryMealTime()
    {
        var dishes = Enumerable.Range(1, 40).Select(id => Dish(id, 0, (TagType.MealTime, 2, "dinner")))
            .Append(Dish(41, 0, (TagType.MealTime, 1, "breakfast"))).ToArray();
        var cluster = RoadmapDayPlanner.Cluster(Ranked(dishes), [], [], Meals(2), NoTags, Options, new StubRandom(0)).Dishes;

        var shortlist = RoadmapDayPlanner.Shortlist(cluster, [MealSlot.Breakfast, MealSlot.Dinner], new HashSet<short>());

        shortlist.Should().HaveCount(2 * RoadmapDayPlanner.ShortlistPerMeal);
        Ids(shortlist).Should().Contain(41);
    }

    // TEST-10: A dish being replaced is only offered when the other dishes cannot fill the meals.
    /// <summary>Ensures generating again suggests something else whenever it can.</summary>
    [Fact]
    public void Shortlist_ShouldAddReplacedDishesOnlyWhenMealsWouldStayEmpty()
    {
        RoadmapRankedDish[] ranked = [new(Dish(2, 0), 0.5), new(Dish(1, 0), 0.9, IsReplaced: true)];
        var cluster = RoadmapDayPlanner.Cluster(ranked, [], [], Meals(1), NoTags, Options, new StubRandom(0)).Dishes;

        Ids(RoadmapDayPlanner.Shortlist(cluster, [MealSlot.Lunch], new HashSet<short>())).Should().Equal(2);
        Ids(RoadmapDayPlanner.Shortlist(cluster, [MealSlot.Lunch, MealSlot.Dinner], new HashSet<short>())).Should().Equal(2, 1);
    }

    // TEST-02: Accept a schedule that fills each meal once with distinct cluster dishes, in meal order.
    /// <summary>Ensures a complete AI schedule is accepted and returned in meal order.</summary>
    [Fact]
    public void Accept_WithValidPlan_ShouldReturnItInMealOrder()
    {
        var meals = new[] { MealSlot.Breakfast, MealSlot.Dinner };
        var plan = new RoadmapPlanResult("gpt", [new(MealSlot.Dinner, 2), new(MealSlot.Breakfast, 1)]);

        RoadmapDayPlanner.Accept(plan, meals, [1, 2, 3]).Should().Equal(
            new RoadmapPlanAssignment(MealSlot.Breakfast, 1), new RoadmapPlanAssignment(MealSlot.Dinner, 2));
    }

    // TEST-03: Refuse a missing meal, a repeated dish or meal, a dish outside the cluster, or no plan at all.
    /// <summary>Ensures an incomplete or inconsistent AI schedule is rejected so the fallback is used.</summary>
    [Theory]
    [MemberData(nameof(InvalidPlans))]
    public void Accept_WithUnusablePlan_ShouldReturnNull(RoadmapPlanResult? plan)
    {
        RoadmapDayPlanner.Accept(plan, [MealSlot.Breakfast, MealSlot.Dinner], [1, 2, 3]).Should().BeNull();
    }

    /// <summary>Supplies AI schedules that are missing, incomplete, repeated or outside the cluster.</summary>
    public static TheoryData<RoadmapPlanResult?> InvalidPlans() => new()
    {
        null,
        new RoadmapPlanResult("gpt", [new(MealSlot.Breakfast, 1)]),
        new RoadmapPlanResult("gpt", [new(MealSlot.Breakfast, 1), new(MealSlot.Dinner, 1)]),
        new RoadmapPlanResult("gpt", [new(MealSlot.Breakfast, 1), new(MealSlot.Breakfast, 2)]),
        new RoadmapPlanResult("gpt", [new(MealSlot.Breakfast, 1), new(MealSlot.Dinner, 9)]),
        new RoadmapPlanResult("gpt", [new(MealSlot.Breakfast, 1), new(MealSlot.Lunch, 2)])
    };

    // TEST-04: A cluster smaller than the meals only needs one dish per dish available.
    /// <summary>Ensures a small cluster does not make every AI schedule invalid.</summary>
    [Fact]
    public void Accept_WithSmallCluster_ShouldExpectOnlyAsManyMealsAsDishes()
    {
        var plan = new RoadmapPlanResult("gpt", [new(MealSlot.Lunch, 3)]);

        RoadmapDayPlanner.Accept(plan, [MealSlot.Breakfast, MealSlot.Lunch], [3]).Should().ContainSingle();
    }

    // TEST-05: The fallback prefers the meal-time tag, then a requested tag, then the score, never repeating a dish.
    /// <summary>Ensures the fallback picks dishes in the documented priority without repeats.</summary>
    [Fact]
    public void Fallback_ShouldPreferMealTimeThenRequestedTagThenRank()
    {
        var cluster = Cluster(
            Dish(1, 0, (TagType.MealTime, 2, "dinner")),
            Dish(2, 0, (TagType.Category, 9, "soup")),
            Dish(3, 0, (TagType.MealTime, 1, "breakfast")),
            Dish(4, 0));

        var plan = RoadmapDayPlanner.Fallback(cluster, [MealSlot.Breakfast, MealSlot.Lunch, MealSlot.Dinner, MealSlot.LateNight], new HashSet<short> { 9 });

        plan.Should().Equal(
            new RoadmapPlanAssignment(MealSlot.Breakfast, 3),
            new RoadmapPlanAssignment(MealSlot.Lunch, 2),
            new RoadmapPlanAssignment(MealSlot.Dinner, 1),
            new RoadmapPlanAssignment(MealSlot.LateNight, 4));
        RoadmapDayPlanner.Fallback(cluster.Take(1).ToArray(), [MealSlot.Breakfast, MealSlot.Lunch], new HashSet<short>()).Should().ContainSingle();
    }

    // TEST-12: A late-night meal prefers a dish tagged late_night over a better-scored one, like every other meal time.
    /// <summary>Ensures late night uses its meal-time tag.</summary>
    [Fact]
    public void Fallback_ForLateNight_ShouldPreferLateNightTag()
    {
        var cluster = Cluster(Dish(1, 0, (TagType.MealTime, 2, "lunch")), Dish(2, 0, (TagType.MealTime, 5, "late_night")));

        RoadmapDayPlanner.Fallback(cluster, [MealSlot.LateNight], new HashSet<short>())
            .Should().Equal(new RoadmapPlanAssignment(MealSlot.LateNight, 2));
    }

    // TEST-13: A requested tag leads to the area that offers it for the meal, even when its dishes rank last or are only a side dish elsewhere.
    /// <summary>Ensures a tag the traveler picked is found instead of being lost with the area.</summary>
    [Fact]
    public void Cluster_WithRequestedTag_ShouldChooseAreaOfferingItForTheMeal()
    {
        (TagType, short, string) lunch = (TagType.MealTime, 2, "lunch"), main = (TagType.MealRole, 3, "role.mon_chinh"), vegetarian = (TagType.Dietary, 5, "vegetarian");
        var ranked = Ranked(Dish(1, 0, lunch, main), Dish(2, 0.1, lunch, main), Dish(3, 0.2, lunch, vegetarian), Dish(4, 20, lunch, main, vegetarian), Dish(5, 20.1, lunch, main));
        var tags = new HashSet<short> { 5 };

        var cluster = RoadmapDayPlanner.Cluster(ranked, [], [Dish(1, 0).Restaurant], [MealSlot.Lunch], tags, Options, new StubRandom(0));

        cluster.Centers.Should().ContainSingle().Which.Id.Should().Be(4);
        RoadmapDayPlanner.Fallback(RoadmapDayPlanner.Shortlist(cluster.Dishes, [MealSlot.Lunch], tags), [MealSlot.Lunch], tags)
            .Should().Equal(new RoadmapPlanAssignment(MealSlot.Lunch, 4));
    }

    /// <summary>Ranks the dishes in the order given, all with nearly the same score.</summary>
    private static RoadmapRankedDish[] Ranked(params Dish[] dishes) =>
        dishes.Select((dish, index) => new RoadmapRankedDish(dish, 0.9 - index * 0.001)).ToArray();

    /// <summary>A cluster of dishes at its center, best first.</summary>
    private static RoadmapClusterDish[] Cluster(params Dish[] dishes) =>
        dishes.Select((dish, index) => new RoadmapClusterDish(dish, 0, 0.9 - index * 0.001, false)).ToArray();

    private static IEnumerable<int> Ids(IEnumerable<RoadmapClusterDish> dishes) => dishes.Select(dish => dish.Dish.Id);

    /// <summary>Returns the same draw every time.</summary>
    private sealed class StubRandom(int draw) : Random
    {
        public override int Next(int maxValue) => Math.Min(draw, maxValue - 1);
    }
}
