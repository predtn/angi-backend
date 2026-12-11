namespace ANGI.Application.Services.Agent.Places;

/// <summary>
/// Keeps the meals of one day close together. Reco ranks every meal on its own, so the top dish of breakfast, lunch and dinner can sit
/// at opposite ends of a province. For each day this picks one dish per meal, walking from meal to meal: the next meal takes its
/// best-ranked dish within <c>legKm</c> (5 km unless the user said otherwise) of the previous one, else its nearest dish within <see cref="HardLegKm"/>, which the reply reports; a meal with no dish that
/// close stays empty (nobody rides 20 km between breakfast and lunch). Only catalog coordinates and rank order
/// are read, never the user's words.
/// </summary>
public static class AgentDayClustering
{
    /// <summary>How much longer a ride on city roads is than the straight line between the same two points. Every leg limit here is a road
    /// distance, the one the map shows for the route, so straight-line distances are multiplied by this before they are compared.</summary>
    public const double RoadFactor = 1.3;
    /// <summary>Road distance a meal may sit from the previous one before rank gives way to distance.</summary>
    public const double DefaultLegKm = 5;
    public const double MinLegKm = 0.5;
    public const double MaxLegKm = 30;
    /// <summary>The farthest a meal may sit from the previous meal of its day, by road; a meal with nothing nearer is left empty and reported.</summary>
    public const double HardLegKm = 10;
    /// <summary>A leg longer than this is a long ride: suggestedDays flags it (longLegs) and a draft that adds one is sent back once. Equal to <see cref="HardLegKm"/>.</summary>
    public const double LongLegKm = HardLegKm;
    // Một bữa bị bỏ trống tính đắt hơn mọi cách xếp đủ bữa, nên điểm neo luôn ưu tiên chuỗi giữ được nhiều bữa nhất.
    private const double SkipCost = 1000;
    // Thử vài món đầu của bữa đầu tiên làm điểm neo: món hạng 1 có thể nằm xa mọi món hợp khẩu vị của bữa sau.
    private const int AnchorTries = 5;
    // Chỉ xét phần đầu danh sách reco: sâu hơn là món kém hợp khẩu vị, gần mấy cũng không nên lấy.
    private const int Depth = 30;
    // Mỗi km vượt legKm tính bằng 3 bậc hạng: chặng xa phải đổi bằng món hợp khẩu vị hơn hẳn.
    private const double KmPenalty = 3;

    /// <summary>One dish a meal may take; RestaurantId 0 means its restaurant is unknown and is never counted as a repeat.</summary>
    public sealed record Option(int DishId, string Name, double Latitude, double Longitude, long RestaurantId = 0);

    /// <summary>Meals one restaurant may fill in a trip while another restaurant can fill them.</summary>
    public const int MaxRestaurantMealsPerTrip = 2;

    /// <summary>How far past the nearest dish a meal of a day with its own place may still reach, by road, once nothing lies within <see cref="DefaultLegKm"/>.</summary>
    public const double PlaceBandKm = 2;

    /// <summary>A place with no ANGI dish within this straight-line distance has no restaurant of its own on ANGI: its day takes the nearest ones and says so.</summary>
    public const double EmptyPlaceKm = 2;

    public sealed record MealPick(string MealSlot, Option Dish);

    /// <summary>A meal left empty: no dish within <see cref="HardLegKm"/> of the day's meals; NearestKm is its nearest dish from the closest of them.</summary>
    public sealed record SkippedMeal(string MealSlot, double NearestKm);

    /// <summary>One day's picks; StartKm is the distance from the day's starting point to the first meal, when there is one.</summary>
    public sealed record DayPlan(short DayNumber, MealPick[] Meals, double[] LegsKm, double? StartKm = null, SkippedMeal[]? Skipped = null);

    /// <summary>
    /// One dish per meal for each day, in meal order; names already used on another day are avoided while others remain. When a day has a
    /// starting point (the user's current location, a point pinned on the map, or the place the user named for that day) the first meal
    /// is also kept within legKm of it, so the walk starts where the user is.
    /// </summary>
    public static DayPlan[] Arrange(IReadOnlyList<short> days, IReadOnlyList<string> meals,
        Func<short, string, IReadOnlyList<Option>> candidates, double legKm, ISet<string> usedNames,
        Func<short, (double Latitude, double Longitude)?>? start = null, IDictionary<long, int>? restaurantUses = null)
    {
        var plans = new List<DayPlan>();
        restaurantUses ??= new Dictionary<long, int>();
        foreach (var day in days)
        {
            var dayMeals = meals.Where(meal => candidates(day, meal).Count > 0).ToArray();
            if (dayMeals.Length == 0) continue;
            (MealPick[] Picks, double Cost)? best = null;
            var from = start?.Invoke(day);
            // The walk may also start at the second meal, leaving the first empty: a breakfast far from every lunch and dinner then no longer drags the day.
            for (var startAt = 0; startAt < Math.Min(2, dayMeals.Length); startAt++)
                // Có điểm xuất phát thì xét sâu hơn ở bữa đầu: món gần người dùng có thể đứng dưới vài món đầu bảng.
                foreach (var anchor in Usable(candidates(day, dayMeals[startAt]), usedNames, new HashSet<string>(), new HashSet<long>(), restaurantUses).Take(from is null ? AnchorTries : Depth))
                {
                    var chain = Chain(day, dayMeals[startAt..], anchor, candidates, legKm, usedNames, restaurantUses);
                    var cost = chain.Cost + startAt * SkipCost +
                        (from is { } point ? Math.Max(0, RoadKm(point.Latitude, point.Longitude, anchor.Latitude, anchor.Longitude) - legKm) * KmPenalty : 0);
                    if (best is null || cost < best.Value.Cost) best = (chain.Picks, cost);
                }
            if (best is not { } chosen) continue;
            usedNames.UnionWith(chosen.Picks.Select(pick => pick.Dish.Name));
            foreach (var pick in chosen.Picks.Where(pick => pick.Dish.RestaurantId != 0))
                restaurantUses[pick.Dish.RestaurantId] = restaurantUses.TryGetValue(pick.Dish.RestaurantId, out var uses) ? uses + 1 : 1;
            var first = chosen.Picks[0].Dish;
            // Each meal of the day without a pick, with its nearest dish measured from the closest picked meal.
            var skipped = dayMeals.Where(meal => chosen.Picks.All(pick => pick.MealSlot != meal)).Select(meal => new SkippedMeal(meal,
                Math.Round(candidates(day, meal).Min(option => chosen.Picks.Min(pick => Distance(pick.Dish, option))), 1))).ToArray();
            plans.Add(new(day, chosen.Picks, Legs(chosen.Picks.Select(pick => pick.Dish).ToArray()),
                from is { } origin ? Math.Round(RoadKm(origin.Latitude, origin.Longitude, first.Latitude, first.Longitude), 1) : null,
                skipped.Length > 0 ? skipped : null));
        }
        return [.. plans];
    }

    /// <summary>
    /// Orders one meal's ranked dishes for an edit of that meal alone: dishes within <c>legKm</c> of every other meal kept that day come
    /// first in rank order, then the rest from nearest to farthest. With nothing kept that day the rank order is unchanged.
    /// </summary>
    public static T[] NearNeighbours<T>(IReadOnlyList<T> ranked, Func<T, (double Latitude, double Longitude)?> position,
        IReadOnlyList<(double Latitude, double Longitude)> neighbours, double legKm)
    {
        if (neighbours.Count == 0) return [.. ranked];
        double Farthest(T item) => position(item) is { } at ? neighbours.Max(other => RoadKm(at.Latitude, at.Longitude, other.Latitude, other.Longitude)) : double.MaxValue;
        var near = ranked.Where(item => Farthest(item) <= legKm);
        var far = ranked.Where(item => Farthest(item) > legKm).OrderBy(Farthest);
        return [.. near, .. far];
    }

    /// <summary>
    /// The meals next to <paramref name="meal"/> on its day: every dish of the nearest earlier meal and of the nearest later meal, plus the meal's own
    /// other dishes (a drink added to lunch goes near lunch). These are the legs a dish for that meal makes.
    /// </summary>
    public static (double Latitude, double Longitude)[] Adjacent(string meal, IReadOnlyList<(string MealSlot, double Latitude, double Longitude)> others)
    {
        static int Index(string slot) => Array.IndexOf(ANGI.Application.UseCases.Validators.Agent.AgentStateValidator.Meals, slot);
        var at = Index(meal);
        var before = others.Where(other => Index(other.MealSlot) < at).Select(other => Index(other.MealSlot)).DefaultIfEmpty(-1).Max();
        var after = others.Where(other => Index(other.MealSlot) > at).Select(other => Index(other.MealSlot)).DefaultIfEmpty(-1).Min();
        return [.. others.Where(other => Index(other.MealSlot) is var index && (index == at || index == before && before >= 0 || index == after && after >= 0))
            .Select(other => (other.Latitude, other.Longitude))];
    }

    /// <summary>
    /// Keeps the dishes within <paramref name="limitKm"/> (by default <see cref="HardLegKm"/>) of every adjacent point, in their order, so nobody rides more than 10 km
    /// between meals. <paramref name="nearestKm"/> is the shortest such worst leg among all dishes, for telling the user how far the nearest one is.
    /// </summary>
    public static T[] WithinHardLeg<T>(IReadOnlyList<T> ranked, Func<T, (double Latitude, double Longitude)?> position,
        IReadOnlyList<(double Latitude, double Longitude)> adjacent, out double? nearestKm, double limitKm = HardLegKm)
    {
        nearestKm = null;
        if (adjacent.Count == 0) return [.. ranked];
        double Worst(T item) => position(item) is { } at ? adjacent.Max(other => RoadKm(at.Latitude, at.Longitude, other.Latitude, other.Longitude)) : double.MaxValue;
        var legs = ranked.Select(item => (Item: item, Km: Worst(item))).ToArray();
        nearestKm = legs.Where(leg => leg.Km < double.MaxValue).Select(leg => (double?)Math.Round(leg.Km, 1)).Min();
        return [.. legs.Where(leg => leg.Km <= limitKm).Select(leg => leg.Item)];
    }

    /// <summary>
    /// Brings the plan's total within <paramref name="limit"/> by swapping picks for cheaper dishes of the same meal. Each meal was picked on its
    /// own against an even per-meal share, so dear meals with no cheap dish pushed the total a little over a budget the trip could meet (S1:
    /// 350.000 for 345.000). A swap that covers the whole excess is chosen by staying within legKm of that day's other meals, then by rank;
    /// otherwise the largest saving is taken (close ones first) and the loop goes on. It stops when the plan fits or no cheaper dish is left,
    /// so a plan still over budget really has no cheaper arrangement among the candidates. Names already in the plan are never added twice.
    /// </summary>
    public static DayPlan[] FitBudget(DayPlan[] plans, Func<short, string, IReadOnlyList<Option>> candidates, Func<int, decimal> price,
        decimal limit, double legKm)
    {
        // A budget even the cheapest dish of every meal cannot meet keeps the best-ranked close plan: swapping would only make it worse
        // and still over, and the reply then offers to raise the budget to that plan's total.
        var cheapest = plans.Sum(plan => plan.Meals.Sum(pick => candidates(plan.DayNumber, pick.MealSlot).Select(option => price(option.DishId))
            .Append(price(pick.Dish.DishId)).Min()));
        if (cheapest > limit) return plans;
        var result = plans.Select(plan => plan with { Meals = [.. plan.Meals] }).ToArray();
        decimal Total() => result.Sum(plan => plan.Meals.Sum(pick => price(pick.Dish.DishId)));
        // Mỗi lần đổi giảm hẳn tổng tiền nên vòng lặp luôn dừng; giới hạn số lần chỉ để chắc chắn.
        for (var round = 0; round < 100 && Total() is var total && total > limit; round++)
        {
            var over = total - limit;
            var names = result.SelectMany(plan => plan.Meals).Select(pick => pick.Dish.Name).ToHashSet(StringComparer.Ordinal);
            var swaps = new List<(int Plan, int Meal, Option Dish, decimal Saving, bool Far, int Rank)>();
            for (var p = 0; p < result.Length; p++)
                for (var m = 0; m < result[p].Meals.Length; m++)
                {
                    var pick = result[p].Meals[m];
                    var current = price(pick.Dish.DishId);
                    var others = result[p].Meals.Where((_, index) => index != m).Select(other => other.Dish).ToArray();
                    var options = candidates(result[p].DayNumber, pick.MealSlot);
                    for (var rank = 0; rank < options.Count; rank++)
                    {
                        var option = options[rank];
                        if (price(option.DishId) >= current || option.Name != pick.Dish.Name && names.Contains(option.Name)) continue;
                        // A cheaper dish beyond HardLegKm of the day's other meals is never swapped in.
                        if (others.Any(other => Distance(other, option) > HardLegKm)) continue;
                        var far = others.Any(other => Distance(other, option) > legKm);
                        swaps.Add((p, m, option, current - price(option.DishId), far, rank));
                    }
                }
            if (swaps.Count == 0) break;
            var covering = swaps.Where(swap => swap.Saving >= over).ToArray();
            var chosen = covering.Length > 0
                ? covering.OrderBy(swap => swap.Far).ThenBy(swap => swap.Rank).ThenBy(swap => swap.Saving).First()
                : swaps.OrderBy(swap => swap.Far).ThenByDescending(swap => swap.Saving).ThenBy(swap => swap.Rank).First();
            var plan = result[chosen.Plan];
            plan.Meals[chosen.Meal] = plan.Meals[chosen.Meal] with { Dish = chosen.Dish };
            result[chosen.Plan] = plan with { LegsKm = Legs(plan.Meals.Select(pick => pick.Dish).ToArray()) };
        }
        return result;
    }

    /// <summary>The middle of some points (the average of their coordinates, close enough within one city); null when there are none.</summary>
    public static (double Latitude, double Longitude)? Centroid(IReadOnlyCollection<(double Latitude, double Longitude)> points) =>
        points.Count == 0 ? null : (points.Average(point => point.Latitude), points.Average(point => point.Longitude));

    /// <summary>
    /// Keeps a trip without an itinerary in one area: a meal's dishes within <see cref="DefaultLegKm"/> of the trip's center, in rank order; with none that close,
    /// those within <see cref="HardLegKm"/> (<paramref name="widened"/>); with none of those either, nothing. A dish not yet in the trip (<paramref name="usedNames"/>)
    /// is looked for first at each distance, so a day reaches 10 km before repeating another day's dishes. <paramref name="nearestKm"/> is the nearest dish's distance.
    /// </summary>
    public static Option[] AroundCenter(IReadOnlyList<Option> options, (double Latitude, double Longitude) center, out bool widened, out double? nearestKm,
        ISet<string>? usedNames = null)
    {
        double From(Option option) => RoadKm(center.Latitude, center.Longitude, option.Latitude, option.Longitude);
        nearestKm = options.Count == 0 ? null : Math.Round(options.Min(From), 1);
        var near = options.Where(option => From(option) <= DefaultLegKm).ToArray();
        var wider = options.Where(option => From(option) <= HardLegKm).ToArray();
        bool Fresh(Option option) => usedNames is null || !usedNames.Contains(option.Name);
        widened = !near.Any(Fresh) && wider.Any(Fresh) || near.Length == 0 && wider.Length > 0;
        return widened ? wider : near;
    }

    /// <summary>
    /// Keeps a meal of a day with its own place near that place: the dishes within <see cref="DefaultLegKm"/> by road, in rank order; with none that close,
    /// only the nearest ones, within <see cref="PlaceBandKm"/> of the nearest dish and never past <see cref="HardLegKm"/> (<paramref name="widened"/>), so a
    /// better-ranked dish across the city does not beat a nearer one. A dish not yet in the trip is looked for first at each distance. With nothing within
    /// <see cref="HardLegKm"/> the list stays as it was. <paramref name="nearestKm"/> is the nearest dish's road distance. A reach holding fewer different
    /// dish names than <paramref name="enoughNames"/> (the meals of a day) goes on to the nearest dishes that make up that many, still within
    /// <see cref="HardLegKm"/>, so a place with one cheap dish nearby does not serve that dish at every meal.
    /// </summary>
    public static Option[] AroundPlace(IReadOnlyList<Option> options, (double Latitude, double Longitude) place, out bool widened, out double? nearestKm,
        ISet<string>? usedNames = null, int enoughNames = MealsPerDay)
    {
        double From(Option option) => RoadKm(place.Latitude, place.Longitude, option.Latitude, option.Longitude);
        bool Fresh(Option option) => usedNames is null || !usedNames.Contains(option.Name);
        nearestKm = options.Count == 0 ? null : Math.Round(options.Min(From), 1);
        widened = false;
        var wider = options.Where(option => From(option) <= HardLegKm).ToArray();
        if (wider.Length == 0) return [.. options];
        var near = wider.Where(option => From(option) <= DefaultLegKm).ToArray();
        var fresh = wider.Where(Fresh).ToArray();
        var basis = fresh.Length > 0 ? fresh : wider;
        double reach = DefaultLegKm;
        if (!near.Any(Fresh) && (fresh.Length > 0 || near.Length == 0))
        {
            reach = basis.Min(From) + PlaceBandKm;
            widened = true;
        }
        // The road distance at which each different name is first met, nearest first.
        var names = basis.GroupBy(option => option.Name).Select(group => group.Min(From)).Order().ToArray();
        if (names.Count(km => km <= reach) < enoughNames && names[Math.Min(enoughNames, names.Length) - 1] is var further && further > reach)
        {
            reach = further;
            widened = true;
        }
        return [.. wider.Where(option => From(option) <= reach)];
    }

    /// <summary>The main meals of a day; a place's reach holds at least this many different dish names when it can (<see cref="AroundPlace"/>).</summary>
    public const int MealsPerDay = 3;

    /// <summary>Estimated road distance between two points: the straight line times <see cref="RoadFactor"/>.</summary>
    public static double RoadKm(double lat1, double lng1, double lat2, double lng2) => Km(lat1, lng1, lat2, lng2) * RoadFactor;

    /// <summary>Straight-line distance between two points in km.</summary>
    public static double Km(double lat1, double lng1, double lat2, double lng2)
    {
        static double Rad(double degrees) => degrees * Math.PI / 180;
        var dLat = Rad(lat2 - lat1);
        var dLng = Rad(lng2 - lng1);
        var h = Math.Pow(Math.Sin(dLat / 2), 2) + Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Pow(Math.Sin(dLng / 2), 2);
        return 2 * 6371 * Math.Asin(Math.Sqrt(h));
    }

    private static (MealPick[] Picks, double Cost) Chain(short day, string[] meals, Option anchor,
        Func<short, string, IReadOnlyList<Option>> candidates, double legKm, ISet<string> usedNames, IDictionary<long, int> restaurantUses)
    {
        var picks = new List<MealPick> { new(meals[0], anchor) };
        var cost = (double)IndexOf(candidates(day, meals[0]), anchor);
        foreach (var meal in meals.Skip(1))
        {
            var previous = picks[^1].Dish;
            var usable = Usable(candidates(day, meal), usedNames, picks.Select(pick => pick.Dish.Name).ToHashSet(),
                picks.Select(pick => pick.Dish.RestaurantId).Where(id => id != 0).ToHashSet(), restaurantUses).ToArray();
            var options = usable.Take(Depth).ToArray();
            if (options.Length == 0) continue;
            // Within legKm first, from the top dishes and then deeper in the list: a closer dish beats a better-ranked one farther away.
            var close = options.FirstOrDefault(option => Distance(previous, option) <= legKm) ?? usable.Skip(Depth).FirstOrDefault(option => Distance(previous, option) <= legKm);
            // Beyond legKm: the nearest of the top dishes, else the best-ranked dish deeper in the list, still within HardLegKm; none means the meal stays empty.
            var next = close ?? options.Where(option => Distance(previous, option) <= HardLegKm).MinBy(option => Distance(previous, option))
                ?? usable.Skip(Depth).FirstOrDefault(option => Distance(previous, option) <= HardLegKm);
            if (next is null) { cost += SkipCost; continue; }
            cost += IndexOf(candidates(day, meal), next) + Math.Max(0, Distance(previous, next) - legKm) * KmPenalty;
            picks.Add(new(meal, next));
        }
        return ([.. picks], cost);
    }

    /// <summary>
    /// Dishes whose name is new to the trip and the day, first from restaurants not yet used that day and used fewer than <see cref="MaxRestaurantMealsPerTrip"/>
    /// times in the trip; a meal that has none of those falls back to a repeated restaurant, then to repeated names, rather than staying empty.
    /// </summary>
    private static IEnumerable<Option> Usable(IReadOnlyList<Option> options, ISet<string> usedNames, ISet<string> today, ISet<long> todayRestaurants,
        IDictionary<long, int> restaurantUses)
    {
        var spread = options.Where(option => option.RestaurantId == 0 || !todayRestaurants.Contains(option.RestaurantId) &&
            (restaurantUses.TryGetValue(option.RestaurantId, out var uses) ? uses : 0) < MaxRestaurantMealsPerTrip).ToArray();
        var spreadFresh = Fresh(spread, usedNames, today);
        return spreadFresh.Length > 0 ? spreadFresh : Fresh(options, usedNames, today) is { Length: > 0 } fresh ? fresh : Repeats(options, today);
    }

    /// <summary>Dishes whose name is new to the trip and the day, another kind than the day's dishes first.</summary>
    private static Option[] Fresh(IReadOnlyList<Option> options, ISet<string> usedNames, ISet<string> today)
    {
        var fresh = options.Where(option => !usedNames.Contains(option.Name) && !today.Contains(option.Name)).ToArray();
        // A day does not take two dishes of one kind ("Phở bò tái lăn" and "Phở bò chín") while a dish of another kind is left.
        var kinds = today.Select(Kind).ToHashSet(StringComparer.Ordinal);
        var otherKind = fresh.Where(option => !kinds.Contains(Kind(option.Name))).ToArray();
        return otherKind.Length > 0 ? otherKind : fresh;
    }

    /// <summary>Repeated names for a meal with nothing new: not the day's own dishes while others remain.</summary>
    private static Option[] Repeats(IReadOnlyList<Option> options, ISet<string> today)
    {
        var notToday = options.Where(option => !today.Contains(option.Name)).ToArray();
        return notToday.Length > 0 ? notToday : [.. options];
    }

    /// <summary>The kind of a dish for keeping a day varied: the first two words of its name, lower case ("phở bò", "bún chả"); a one-word name is its own kind.</summary>
    public static string Kind(string name) =>
        string.Join(' ', name.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(2));

    private static int IndexOf(IReadOnlyList<Option> options, Option option)
    {
        for (var index = 0; index < options.Count; index++) if (options[index].DishId == option.DishId) return index;
        return options.Count;
    }

    private static double Distance(Option from, Option to) => RoadKm(from.Latitude, from.Longitude, to.Latitude, to.Longitude);

    private static double[] Legs(Option[] dishes) => dishes.Skip(1).Select((dish, index) => Math.Round(Distance(dishes[index], dish), 1)).ToArray();
}
