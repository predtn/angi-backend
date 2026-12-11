using ANGI.Application.Common.Models.Agent;
using ANGI.Application.Services.Agent.Places;
using FluentAssertions;
using Option = ANGI.Application.Services.Agent.Places.AgentDayClustering.Option;

namespace ANGI.UnitTests.Application.Services.Agent.Places;

/// <summary>Checks that a day's meals stay close together and that a family dish name ("cà ri") matches its members.</summary>
public sealed class AgentDayClusteringTests
{
    // Hoàn Kiếm, Ba Đình (~2 km apart) Hà Đông (~10 km south-west) and Sơn Tây (~38 km west).
    private static readonly (double Lat, double Lng) HoanKiem = (21.0287, 105.8524), BaDinh = (21.0368, 105.8347), HaDong = (20.9715, 105.7788), SonTay = (21.1400, 105.5000);

    /// <summary>A candidate dish at the given place.</summary>
    private static Option At(int id, string name, (double Lat, double Lng) place) => new(id, name, place.Lat, place.Lng);

    // TEST-01: A plan from five specialties put "Phở Bò Tái Lăn", "Phở Bò Tái Chín" and "Phở Bò Chín" on one day. A day takes a dish of another kind
    // (another first two words) while one is left, and repeats a kind only when nothing else fits.
    /// <summary>Lunch skips a second "phở bò" for the next dish; with only phở left it still takes one.</summary>
    [Fact]
    public void Arrange_AvoidsTwoDishesOfOneKindInADay()
    {
        // STEP-01: Breakfast is a pho bo; lunch ranks another pho bo first and bun cha second; dinner has pho only.
        var lists = new Dictionary<string, Option[]>
        {
            ["breakfast"] = [At(1, "Phở Bò Tái Lăn", HoanKiem)],
            ["lunch"] = [At(2, "Phở Bò Chín", HoanKiem), At(3, "Bún chả chấm", BaDinh)],
            ["dinner"] = [At(4, "Phở bò tái chín", BaDinh)]
        };

        // STEP-02: Arrange one day.
        var plan = AgentDayClustering.Arrange([1], ["breakfast", "lunch", "dinner"], (_, meal) => lists[meal], 5, new HashSet<string>()).Single();

        // STEP-03: Assert lunch took bun cha and dinner still has its only dish.
        plan.Meals.Select(pick => pick.Dish.DishId).Should().Equal(1, 3, 4);
        AgentDayClustering.Kind("Phở Bò Tái Lăn").Should().Be(AgentDayClustering.Kind("phở bò chín"));
    }

    // TEST-02: Meals stay within 5 km of each other when any dish that close exists, even one ranked below the top 30; only with none is a dish up to 10 km taken.
    /// <summary>Lunch takes the 31st dish 2 km away over the top 30 about 7 km away.</summary>
    [Fact]
    public void Arrange_CloseDishBelowTopList_BeatsFartherTopDishes()
    {
        // STEP-01: Breakfast in Hoan Kiem; lunch ranks 30 dishes about 7 km north, then one in Ba Dinh.
        var north = (HoanKiem.Lat + 0.063, HoanKiem.Lng);
        var lunch = Enumerable.Range(10, 30).Select(id => At(id, $"Món {id}", north)).Append(At(99, "Cơm", BaDinh)).ToArray();
        var lists = new Dictionary<string, Option[]> { ["breakfast"] = [At(1, "Phở", HoanKiem)], ["lunch"] = lunch };

        // STEP-02: Arrange one day.
        var plan = AgentDayClustering.Arrange([1], ["breakfast", "lunch"], (_, meal) => lists[meal], 5, new HashSet<string>()).Single();

        // STEP-03: Assert lunch is the close dish.
        plan.Meals.Select(pick => pick.Dish.DishId).Should().Equal(1, 99);
    }

    // TEST-03: A trip without an itinerary keeps a meal's dishes within 5 km by road of the trip's center, else within 10 km (widened), else none.
    /// <summary>Ba Đình is kept near Hoàn Kiếm; Hà Đông only when nothing nearer; Sơn Tây never.</summary>
    [Fact]
    public void AroundCenter_FiveKmThenTenKmThenNone()
    {
        // STEP-01: Measure three meals' dishes around Hoan Kiem.
        var near = AgentDayClustering.AroundCenter([At(1, "A", BaDinh), At(2, "B", HaDong)], HoanKiem, out var nearWidened, out _);
        var wider = AgentDayClustering.AroundCenter([At(2, "B", (HoanKiem.Lat - 0.06, HoanKiem.Lng)), At(3, "C", SonTay)], HoanKiem, out var widerWidened, out _);
        var none = AgentDayClustering.AroundCenter([At(3, "C", SonTay)], HoanKiem, out _, out var nearestKm);

        // STEP-02: Assert each case.
        near.Select(x => x.DishId).Should().Equal(1);
        nearWidened.Should().BeFalse();
        wider.Select(x => x.DishId).Should().Equal(2);
        widerWidened.Should().BeTrue();
        none.Should().BeEmpty();
        nearestKm.Should().BeGreaterThan(30);
    }

    // TEST-04: Lunch takes a lower-ranked dish near breakfast instead of the top dish across the city.
    /// <summary>Rank decides only among dishes within the leg distance.</summary>
    [Fact]
    public void Arrange_PrefersCloseDishOverTopRankedFarDish()
    {
        // STEP-01: Breakfast has one dish in Hoan Kiem; lunch ranks Ha Dong first and Ba Dinh second.
        var lists = new Dictionary<string, Option[]>
        {
            ["breakfast"] = [At(1, "PHỞ", HoanKiem)],
            ["lunch"] = [At(2, "BÚN CHẢ", HaDong), At(3, "CƠM", BaDinh)]
        };

        // STEP-02: Arrange one day.
        var plan = AgentDayClustering.Arrange([1], ["breakfast", "lunch"], (_, meal) => lists[meal], 5, new HashSet<string>()).Single();

        // STEP-03: Assert lunch is the Ba Dinh dish and the leg is about 2 km.
        plan.Meals.Select(pick => pick.Dish.DishId).Should().Equal(1, 3);
        plan.LegsKm.Single().Should().BeLessThan(3);
    }

    // TEST-05: A breakfast about 25 km from every lunch and dinner (Hoài Đức vs Sơn Tây) is left empty and reported with its distance,
    // and lunch and dinner stay together in Sơn Tây instead of following the far breakfast; a dinner with nothing within 10 km of lunch is left empty too.
    /// <summary>The hard 10 km leg: a meal is never filled from farther away.</summary>
    [Fact]
    public void Arrange_LeavesMealEmptyBeyondHardLeg()
    {
        // STEP-01: Prepare lists.
        (double, double) hoaiDuc = (21.0250, 105.7100), sonTay = (21.1400, 105.5000), sonTay2 = (21.1450, 105.5050);
        var lists = new Dictionary<string, Option[]>
        {
            ["breakfast"] = [At(1, "PHỞ", hoaiDuc)],
            ["lunch"] = [At(2, "CÁ BỐNG", sonTay)],
            ["dinner"] = [At(3, "CHẢ ỐC", sonTay2)]
        };

        // STEP-02: Run Arrange and keep plan.
        var plan = AgentDayClustering.Arrange([1], ["breakfast", "lunch", "dinner"], (_, meal) => lists[meal], 5, new HashSet<string>()).Single();

        // STEP-03: Assert the result of plan.Meals.Select, plan.Skipped and plan.Skipped![0].NearestKm.
        plan.Meals.Select(pick => pick.MealSlot).Should().Equal("lunch", "dinner");
        plan.Skipped.Should().ContainSingle().Which.MealSlot.Should().Be("breakfast");
        plan.Skipped![0].NearestKm.Should().BeGreaterThan(20);

        // STEP-04: Run Arrange and keep noDinner.
        lists["dinner"] = [At(4, "LẨU", hoaiDuc)];
        var noDinner = AgentDayClustering.Arrange([1], ["lunch", "dinner"], (_, meal) => lists[meal], 5, new HashSet<string>()).Single();
        // STEP-05: Assert the result of noDinner.Meals.Select and noDinner.Skipped.
        noDinner.Meals.Select(pick => pick.MealSlot).Should().Equal("lunch");
        noDinner.Skipped.Should().ContainSingle().Which.MealSlot.Should().Be("dinner");
    }

    // TEST-06: A dish fetched or swapped for lunch alone keeps only dishes within 10 km of breakfast and dinner (c-province-hanoi: lunch 22 km away), and
    // reports the nearest leg when none is; only the meals next to lunch count, and lunch's own other dishes count for an added drink.
    /// <summary>The hard leg holds outside the backend's own arrangement too.</summary>
    [Fact]
    public void WithinHardLeg_KeepsOnlyDishesNearTheAdjacentMeals()
    {
        // STEP-01: Prepare adjacent.
        (string, double, double)[] day = [("breakfast", HoanKiem.Lat, HoanKiem.Lng), ("dinner", BaDinh.Lat, BaDinh.Lng), ("late_night", SonTay.Lat, SonTay.Lng)];
        var adjacent = AgentDayClustering.Adjacent("lunch", day);
        // STEP-02: Assert adjacent.
        adjacent.Should().HaveCount(2, "late_night is not next to lunch");

        // STEP-03: Prepare lunch and kept.
        Option[] lunch = [At(1, "XA", SonTay), At(2, "GẦN", BaDinh)];
        var kept = AgentDayClustering.WithinHardLeg(lunch, option => (option.Latitude, option.Longitude), adjacent, out var nearest);
        // STEP-04: Assert the result of kept.Select.
        kept.Select(option => option.DishId).Should().Equal(2);

        // STEP-05: Prepare none.
        var none = AgentDayClustering.WithinHardLeg([At(1, "XA", SonTay)], option => (option.Latitude, option.Longitude), adjacent, out nearest);
        // STEP-06: Assert none and nearest.
        none.Should().BeEmpty();
        nearest.Should().BeGreaterThan(10);

        // STEP-07: Assert the result of AgentDayClustering.Adjacent and the result of AgentDayClustering.WithinHardLeg.
        AgentDayClustering.Adjacent("lunch", [("lunch", SonTay.Lat, SonTay.Lng)]).Should().ContainSingle("a drink added to lunch goes near lunch");
        AgentDayClustering.WithinHardLeg(lunch, option => (option.Latitude, option.Longitude), [], out _).Should().HaveCount(2, "nothing else on the day leaves the list as it is");
    }

    // TEST-07: A plan a little over budget swaps one meal for a cheaper dish of that meal; covers a single covering swap that keeps the day close,
    // a plan already within budget and a plan with no cheaper dish left.
    /// <summary>Fixes a re-picked plan costing 350.000 for a 345.000 budget because each meal was chosen alone against an even share (S1).</summary>
    [Fact]
    public void FitBudget_SwapsCheapestCloseDishOnlyWhenOver()
    {
        // STEP-01: Breakfast 40k (one dish), lunch ranks a 60k dish first, then a cheap far one and a cheap close one.
        var prices = new Dictionary<int, decimal> { [1] = 40000, [2] = 60000, [3] = 30000, [4] = 35000 };
        var lists = new Dictionary<string, Option[]>
        {
            ["breakfast"] = [At(1, "PHỞ", HoanKiem)],
            ["lunch"] = [At(2, "LẨU", BaDinh), At(3, "BÚN XA", (HoanKiem.Lat - 0.06, HoanKiem.Lng)), At(4, "CƠM", BaDinh)]
        };
        var plans = new[] { new AgentDayClustering.DayPlan(1, [new("breakfast", lists["breakfast"][0]), new("lunch", lists["lunch"][0])], [2]) };
        IReadOnlyList<Option> Candidates(short _, string meal) => lists[meal];

        // STEP-02: Fit to 80k, 200k, 60k and 70k.
        var fitted = AgentDayClustering.FitBudget(plans, Candidates, id => prices[id], 80000, 5).Single();
        var within = AgentDayClustering.FitBudget(plans, Candidates, id => prices[id], 200000, 5).Single();
        var impossible = AgentDayClustering.FitBudget(plans, Candidates, id => prices[id], 60000, 5).Single();
        var farOnly = AgentDayClustering.FitBudget(plans, Candidates, id => prices[id], 70000, 5).Single();

        // STEP-03: Assert the close cheaper lunch replaces the dear one, nothing changes within budget or when even the cheapest dishes cannot fit (70k > 60k),
        // and a far dish is taken only when it is what makes the plan fit.
        fitted.Meals.Select(pick => pick.Dish.DishId).Should().Equal(1, 4);
        within.Meals.Select(pick => pick.Dish.DishId).Should().Equal(1, 2);
        impossible.Meals.Select(pick => pick.Dish.DishId).Should().Equal(1, 2);
        farOnly.Meals.Select(pick => pick.Dish.DishId).Should().Equal(1, 3);
        plans.Single().Meals.Select(pick => pick.Dish.DishId).Should().Equal(1, 2);
    }

    // TEST-08: With nothing within the leg distance, the nearest dish is taken rather than the top-ranked one.
    /// <summary>A far meal is never chosen when a nearer one exists.</summary>
    [Fact]
    public void Arrange_NothingClose_TakesNearest()
    {
        // STEP-01: Lunch candidates are all beyond 1 km of breakfast; Ba Dinh is nearer than Ha Dong.
        var lists = new Dictionary<string, Option[]>
        {
            ["breakfast"] = [At(1, "PHỞ", HoanKiem)],
            ["lunch"] = [At(2, "BÚN CHẢ", HaDong), At(3, "CƠM", BaDinh)]
        };

        // STEP-02: Arrange with a 1 km leg.
        var plan = AgentDayClustering.Arrange([1], ["breakfast", "lunch"], (_, meal) => lists[meal], 1, new HashSet<string>()).Single();

        // STEP-03: Assert the nearer dish is chosen.
        plan.Meals[1].Dish.DishId.Should().Be(3);
    }

    // TEST-09: With the user's location in Hà Đông, breakfast starts there even though a Hoàn Kiếm dish ranks first.
    /// <summary>The day's walk starts where the user is.</summary>
    [Fact]
    public void Arrange_WithStartPoint_StartsNearTheUser()
    {
        // STEP-01: Breakfast ranks Hoan Kiem first and Ha Dong second; lunch has one dish in each place.
        var lists = new Dictionary<string, Option[]>
        {
            ["breakfast"] = [At(1, "PHỞ", HoanKiem), At(2, "BÁNH CUỐN", HaDong)],
            ["lunch"] = [At(3, "BÚN CHẢ", HoanKiem), At(4, "CƠM", HaDong)]
        };

        // STEP-02: Arrange one day starting from Ha Dong.
        var plan = AgentDayClustering.Arrange([1], ["breakfast", "lunch"], (_, meal) => lists[meal], 5, new HashSet<string>(), _ => HaDong).Single();

        // STEP-03: Assert both meals are the Ha Dong dishes and the first meal is at the start point.
        plan.Meals.Select(pick => pick.Dish.DishId).Should().Equal(2, 4);
        plan.StartKm.Should().Be(0);
    }

    // TEST-10: Two days with the same candidates do not repeat a dish name while another one is available.
    /// <summary>Names used on day 1 are avoided on day 2.</summary>
    [Fact]
    public void Arrange_TwoDays_DoNotRepeatNames()
    {
        // STEP-01: Each meal has two dishes in the same district.
        Option[] breakfast = [At(1, "PHỞ", HoanKiem), At(2, "BÁNH CUỐN", HoanKiem)];
        Option[] lunch = [At(3, "BÚN CHẢ", HoanKiem), At(4, "CƠM", HoanKiem)];

        // STEP-02: Arrange two days.
        var plans = AgentDayClustering.Arrange([1, 2], ["breakfast", "lunch"], (_, meal) => meal == "breakfast" ? breakfast : lunch, 5, new HashSet<string>());

        // STEP-03: Assert all four dishes are used once.
        plans.SelectMany(plan => plan.Meals).Select(pick => pick.Dish.DishId).Should().OnlyHaveUniqueItems().And.HaveCount(4);
    }

    // TEST-11: An edit of one meal lists dishes near the day's other meals first, keeping rank order among them.
    /// <summary>The far top dish moves behind the near ones.</summary>
    [Fact]
    public void NearNeighbours_PutsNearDishesFirst()
    {
        // STEP-01: Rank order is Ha Dong, Ba Dinh, Hoan Kiem; the day's other meal is in Hoan Kiem.
        Option[] ranked = [At(1, "A", HaDong), At(2, "B", BaDinh), At(3, "C", HoanKiem)];

        // STEP-02: Order around the neighbour.
        var ordered = AgentDayClustering.NearNeighbours(ranked, option => (option.Latitude, option.Longitude), [HoanKiem], 5);

        // STEP-03: Assert the two near dishes come first in rank order, then the far one.
        ordered.Select(option => option.DishId).Should().Equal(2, 3, 1);
    }

    // TEST-12: A family name fits its members with or without accents; a different dish does not. A short word fits as a whole word with its accents ("gà" is every
    // chicken dish), never without them ("ca" would be in "cà phê") or inside another word.
    /// <summary>"cà ri" stands for every curry dish in the catalog.</summary>
    [Theory]
    [InlineData("cà ri", "Cơm Cà Ri Nhật Gà Chiên", true)]
    [InlineData("ca ri", "Cà Ri Xanh Gà", true)]
    [InlineData("Cà Ri Chay Khoai Môn", "Cà Ri Chay Khoai Môn", true)]
    [InlineData("phở bò", "Phở Gà Bờ Hồ", false)]
    [InlineData("cá", "Cà Ri Xanh Gà", false)]
    [InlineData("gà", "Lẩu gà lá é", true)]
    [InlineData("bò", "Phở Bò Tái", true)]
    [InlineData("ga", "Lẩu gà lá é", false)]
    [InlineData("gà", "Gạo lứt", false)]
    public void FitsName_MatchesFamilyMembers(string requested, string dish, bool fits) =>
        AgentScopedPlanning.FitsName(requested, dish).Should().Be(fits);

    // TEST-13: A place whose near reach holds one dish name goes on to the nearest dishes that make up a day's meals of different names, never past the hard leg.
    /// <summary>Three dishes of one name sit at the place; two other names lie 6–8 km by road and one 12 km away.</summary>
    [Fact]
    public void AroundPlace_OneNameNearby_ReachesForADayOfNames()
    {
        // STEP-01: Prepare the dishes, north of the place.
        (double Lat, double Lng) North(double degrees) => (HoanKiem.Lat + degrees, HoanKiem.Lng);
        Option[] options = [At(1, "Bún thịt nướng", HoanKiem), At(2, "Bún thịt nướng", HoanKiem), At(3, "Bún thịt nướng", North(0.01)),
            At(4, "Phở bò", North(0.04)), At(5, "Bánh cuốn", North(0.05)), At(6, "Chả cá", North(0.08))];

        // STEP-02: Take the reach for a day of three meals, then for one meal.
        var day = AgentDayClustering.AroundPlace(options, HoanKiem, out var widened, out _);
        var one = AgentDayClustering.AroundPlace(options, HoanKiem, out var oneWidened, out _, enoughNames: 1);

        // STEP-03: Assert the day reach holds three names within 10 km, and one meal stays within 5 km.
        day.Select(option => option.DishId).Should().Equal(1, 2, 3, 4, 5);
        widened.Should().BeTrue();
        one.Select(option => option.DishId).Should().Equal(1, 2, 3);
        oneWidened.Should().BeFalse();
    }
}
