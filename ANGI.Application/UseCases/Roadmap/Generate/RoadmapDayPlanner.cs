using ANGI.Application.Common.Models.Discovery;
using ANGI.Application.Common.Models.Roadmap;
using ANGI.Domain.Entities;
using ANGI.Domain.Enums;

namespace ANGI.Application.UseCases.Roadmap.Generate;

/// <summary>A ranked dish the job may plan: its score (0..1) and whether this job is replacing it, so it only comes back when nothing else fits.</summary>
public sealed record RoadmapRankedDish(Dish Dish, double Score, bool IsReplaced = false);

/// <summary>A dish of one day's cluster: its distance from the day's center and its score after the distance penalty.</summary>
public sealed record RoadmapClusterDish(Dish Dish, double DistanceKm, double Score, bool IsReplaced);

/// <summary>One day's area: the restaurants its distances are measured from (the next day starts near them) and its dishes.</summary>
public sealed record RoadmapDayCluster(
    IReadOnlyList<Domain.Entities.Restaurant> Centers,
    IReadOnlyList<RoadmapClusterDish> Dishes);

/// <summary>
/// Pure steps of RM-10: the daily geographic cluster (step 4), the shortlist the AI chooses from, the check of the AI's
/// schedule, and the schedule the job builds itself when the AI is unavailable or answers something unusable.
/// </summary>
public static class RoadmapDayPlanner
{
    /// <summary>Radii tried after the configured one while the area has fewer restaurants than meals to fill.</summary>
    public static readonly IReadOnlyList<double> WiderRadiiKm = [2, 3, 5];

    /// <summary>Score lost per km from the day's center, so a slightly lower-ranked dish nearby beats a farther one.</summary>
    public const double DistancePenaltyPerKm = 0.15;

    /// <summary>The best-ranked restaurants that may become a day's center, and how many suitable ones the draw is between.</summary>
    public const int AnchorPool = 20;
    public const int AnchorChoices = 5;

    /// <summary>A center is preferred when its area has this many restaurants per meal to fill.</summary>
    public const int RestaurantsPerMeal = 3;

    public const int ShortlistPerMeal = 10;
    public const int ShortlistPerRestaurant = 3;

    /// <summary>
    /// The dishes of one day. A day that keeps meals is planned around their restaurants, using other restaurants. Otherwise
    /// the center is drawn among the best-ranked restaurants whose area offers enough choice, the better-ranked more often,
    /// so generating again can lead to another area. The radius widens only while it holds fewer restaurants than meals;
    /// when no area has enough, the best-ranked dish and the widest radius are used. After another day, the center is
    /// first looked for within <see cref="RoadmapClusterOptions.NextDayKm"/> of that day's centers, then farther away, and
    /// anywhere only when no nearby area can fill the day without spreading its own dishes beyond that distance.
    /// Requested tags decide first: while any area offers dishes with them that suit the meals, the one covering the most
    /// meals is used, even farther from the previous day.
    /// </summary>
    public static RoadmapDayCluster Cluster(
        IReadOnlyList<RoadmapRankedDish> available,
        IReadOnlyList<Domain.Entities.Restaurant> keptRestaurants,
        IReadOnlyList<Domain.Entities.Restaurant> previousDayCenters,
        IReadOnlyList<MealSlot> meals,
        IReadOnlySet<short> preferredTagIds,
        RoadmapClusterOptions options,
        Random random)
    {
        if (available.Count == 0)
        {
            return new RoadmapDayCluster([], []);
        }

        var wanted = available.Where(dish => IsPreferred(dish.Dish, preferredTagIds) && meals.Any(meal => Suits(dish.Dish, meal))).ToArray();
        for (var coveredMeals = Math.Min(meals.Count, wanted.Length); coveredMeals > 0; coveredMeals--)
        {
            if (Cluster(available, wanted, keptRestaurants, previousDayCenters, meals, preferredTagIds, coveredMeals, options, random) is { } area)
            {
                return area;
            }
        }

        var best = available[0].Dish.Restaurant;
        return Cluster(available, available, keptRestaurants, previousDayCenters, meals, preferredTagIds, 0, options, random)
               ?? new RoadmapDayCluster([best], Around(available, [best], Widening(options.RadiusKm)[^1]));
    }

    /// <summary>The area of <see cref="Cluster(IReadOnlyList{RoadmapRankedDish}, IReadOnlyList{Domain.Entities.Restaurant}, IReadOnlyList{Domain.Entities.Restaurant}, IReadOnlyList{MealSlot}, IReadOnlySet{short}, RoadmapClusterOptions, Random)"/> whose requested tags cover at least the given number of meals; null when none does.</summary>
    private static RoadmapDayCluster? Cluster(
        IReadOnlyList<RoadmapRankedDish> available,
        IReadOnlyList<RoadmapRankedDish> centerCandidates,
        IReadOnlyList<Domain.Entities.Restaurant> keptRestaurants,
        IReadOnlyList<Domain.Entities.Restaurant> previousDayCenters,
        IReadOnlyList<MealSlot> meals,
        IReadOnlySet<short> preferredTagIds,
        int coveredMeals,
        RoadmapClusterOptions options,
        Random random)
    {
        bool Covers(IReadOnlyList<RoadmapClusterDish> area) =>
            coveredMeals == 0 || CoveredMeals(area, meals, preferredTagIds) >= coveredMeals;

        var radii = Widening(options.RadiusKm);
        if (keptRestaurants.Count > 0)
        {
            var keptIds = keptRestaurants.Select(restaurant => restaurant.Id).ToHashSet();
            var elsewhere = available.Where(dish => !keptIds.Contains(dish.Dish.RestaurantId)).ToArray();
            foreach (var radius in radii)
            {
                var near = Around(elsewhere, keptRestaurants, radius);
                if (RestaurantCount(near) >= meals.Count && Covers(near))
                {
                    return new RoadmapDayCluster(keptRestaurants, near);
                }
            }
        }

        if (previousDayCenters.Count > 0)
        {
            var compactRadii = radii.Where(radius => radius <= Math.Max(options.RadiusKm, options.NextDayKm)).ToArray();
            foreach (var step in Widening(options.NextDayKm))
            {
                var nearby = centerCandidates.Where(dish => DistanceToNearestKm(previousDayCenters, dish.Dish) <= step);
                if (DrawArea(available, nearby, meals.Count, Covers, compactRadii, random) is { } area)
                {
                    return area;
                }
            }
        }

        return DrawArea(available, centerCandidates, meals.Count, Covers, radii, random);
    }

    private static double[] Widening(double firstKm) => [firstKm, .. WiderRadiiKm.Where(wider => wider > firstKm)];

    /// <summary>
    /// Draws the center among the best-ranked restaurants of the candidates whose area has enough restaurants, at the
    /// smallest radius that has any; null when none has.
    /// </summary>
    private static RoadmapDayCluster? DrawArea(
        IReadOnlyList<RoadmapRankedDish> available,
        IEnumerable<RoadmapRankedDish> centerCandidates,
        int mealsToFill,
        Func<IReadOnlyList<RoadmapClusterDish>, bool> covers,
        double[] radii,
        Random random)
    {
        var anchors = centerCandidates.DistinctBy(dish => dish.Dish.RestaurantId).Take(AnchorPool).ToArray();
        (double Radius, int Restaurants)[] attempts =
            [(radii[0], mealsToFill * RestaurantsPerMeal), .. radii.Select(radius => (radius, mealsToFill))];
        foreach (var (radius, restaurants) in attempts)
        {
            var areas = anchors
                .Select(anchor => new RoadmapDayCluster(
                    [anchor.Dish.Restaurant], Around(available, [anchor.Dish.Restaurant], radius)))
                .Where(area => RestaurantCount(area.Dishes) >= restaurants && covers(area.Dishes))
                .Take(AnchorChoices)
                .ToArray();
            if (areas.Length > 0)
            {
                return Draw(areas, random);
            }
        }

        return null;
    }

    /// <summary>
    /// What the AI chooses from: up to <see cref="ShortlistPerMeal"/> dishes for each meal in the order of
    /// <see cref="ByPreference"/>, at most <see cref="ShortlistPerRestaurant"/> of one restaurant besides those with a requested tag; best score
    /// first. Further dishes of a restaurant, then replaced dishes, are only added when meals would stay empty.
    /// </summary>
    public static IReadOnlyList<RoadmapClusterDish> Shortlist(
        IReadOnlyList<RoadmapClusterDish> cluster,
        IReadOnlyList<MealSlot> meals,
        IReadOnlySet<short> preferredTagIds)
    {
        var fresh = cluster.Where(dish => !dish.IsReplaced).ToArray();
        var chosen = new HashSet<RoadmapClusterDish>();
        var perRestaurant = new Dictionary<long, int>();
        foreach (var meal in meals)
        {
            var taken = 0;
            foreach (var dish in ByPreference(fresh, meal, preferredTagIds, new HashSet<long>()))
            {
                if (taken == ShortlistPerMeal)
                {
                    break;
                }

                var fromRestaurant = perRestaurant.GetValueOrDefault(dish.Dish.RestaurantId);
                var preferred = IsPreferred(dish.Dish, preferredTagIds);
                if ((!preferred && fromRestaurant == ShortlistPerRestaurant) || !chosen.Add(dish))
                {
                    continue;
                }

                if (!preferred)
                {
                    perRestaurant[dish.Dish.RestaurantId] = fromRestaurant + 1;
                }

                taken++;
            }
        }

        var missing = Math.Max(0, meals.Count - chosen.Count);
        return InScoreOrder(chosen.Concat(InScoreOrder(cluster.Where(dish => !chosen.Contains(dish))).Take(missing))).ToArray();
    }

    private static double DistanceKm(Domain.Entities.Restaurant from, Domain.Entities.Restaurant to) =>
        NearbyArea.DistanceKm(from.Latitude, from.Longitude, to.Latitude, to.Longitude);

    /// <summary>
    /// Accepts the AI's schedule only when it fills min(meals, shortlist size) distinct meals of the request with distinct
    /// dishes of the shortlist; returns it in meal order, or null so the job plans the day itself.
    /// </summary>
    public static IReadOnlyList<RoadmapPlanAssignment>? Accept(
        RoadmapPlanResult? plan,
        IReadOnlyList<MealSlot> meals,
        IReadOnlyCollection<int> shortlistDishIds)
    {
        if (plan is null)
        {
            return null;
        }

        var expected = Math.Min(meals.Count, shortlistDishIds.Count);
        var assignments = plan.Assignments;
        var valid = assignments.Count == expected &&
                    assignments.All(assignment => meals.Contains(assignment.MealSlot) && shortlistDishIds.Contains(assignment.DishId)) &&
                    assignments.Select(assignment => assignment.MealSlot).Distinct().Count() == assignments.Count &&
                    assignments.Select(assignment => assignment.DishId).Distinct().Count() == assignments.Count;
        return valid ? assignments.OrderBy(assignment => meals.ToList().IndexOf(assignment.MealSlot)).ToArray() : null;
    }

    /// <summary>For each meal in order, the first unused dish of <see cref="ByPreference"/>.</summary>
    public static IReadOnlyList<RoadmapPlanAssignment> Fallback(
        IReadOnlyList<RoadmapClusterDish> shortlist,
        IReadOnlyList<MealSlot> meals,
        IReadOnlySet<short> preferredTagIds)
    {
        var remaining = shortlist.ToList();
        var usedRestaurantIds = new HashSet<long>();
        var assignments = new List<RoadmapPlanAssignment>();
        foreach (var meal in meals)
        {
            if (ByPreference(remaining, meal, preferredTagIds, usedRestaurantIds).FirstOrDefault() is not { } best)
            {
                break;
            }

            remaining.Remove(best);
            usedRestaurantIds.Add(best.Dish.RestaurantId);
            assignments.Add(new RoadmapPlanAssignment(meal, best.Dish.Id));
        }

        return assignments;
    }

    /// <summary>meal_time tag code of a meal slot.</summary>
    public static string? MealTimeCode(MealSlot meal) => meal switch
    {
        MealSlot.Breakfast => "breakfast",
        MealSlot.Lunch => "lunch",
        MealSlot.Dinner => "dinner",
        MealSlot.Snack => "snack",
        MealSlot.LateNight => "late_night",
        _ => null
    };

    /// <summary>Dishes not being replaced, then tagged for the meal time, then a main dish at lunch and dinner, then with a requested tag, then of a restaurant not used that day, then by score.</summary>
    private static IEnumerable<RoadmapClusterDish> ByPreference(
        IEnumerable<RoadmapClusterDish> dishes,
        MealSlot meal,
        IReadOnlySet<short> preferredTagIds,
        IReadOnlySet<long> usedRestaurantIds)
    {
        var code = MealTimeCode(meal);
        return dishes
            .OrderBy(dish => dish.IsReplaced)
            .ThenBy(dish => code is null || !HasMealTime(dish.Dish, code))
            .ThenBy(dish => meal is MealSlot.Lunch or MealSlot.Dinner && !IsMain(dish.Dish))
            .ThenBy(dish => !IsPreferred(dish.Dish, preferredTagIds))
            .ThenBy(dish => usedRestaurantIds.Contains(dish.Dish.RestaurantId))
            .ThenByDescending(dish => dish.Score);
    }

    private static IEnumerable<RoadmapClusterDish> InScoreOrder(IEnumerable<RoadmapClusterDish> dishes) =>
        dishes.OrderBy(dish => dish.IsReplaced).ThenByDescending(dish => dish.Score);

    /// <summary>The dishes within the radius of the nearest center.</summary>
    private static IReadOnlyList<RoadmapClusterDish> Around(
        IEnumerable<RoadmapRankedDish> dishes,
        IReadOnlyList<Domain.Entities.Restaurant> centers,
        double radiusKm) =>
        dishes
            .Select(dish => (Ranked: dish, Km: DistanceToNearestKm(centers, dish.Dish)))
            .Where(entry => entry.Km <= radiusKm)
            .Select(entry => new RoadmapClusterDish(
                entry.Ranked.Dish, entry.Km, entry.Ranked.Score - DistancePenaltyPerKm * entry.Km, entry.Ranked.IsReplaced))
            .ToArray();

    private static double DistanceToNearestKm(IReadOnlyList<Domain.Entities.Restaurant> centers, Dish dish) =>
        centers.Min(center => DistanceKm(center, dish.Restaurant));

    private static int RestaurantCount(IEnumerable<RoadmapClusterDish> dishes) =>
        dishes.Select(dish => dish.Dish.RestaurantId).Distinct().Count();

    /// <summary>Draws one area with weights n, n-1, ..., 1.</summary>
    private static RoadmapDayCluster Draw(RoadmapDayCluster[] areas, Random random)
    {
        var draw = random.Next(areas.Length * (areas.Length + 1) / 2);
        var index = 0;
        for (var weight = areas.Length; draw >= weight; weight--)
        {
            draw -= weight;
            index++;
        }

        return areas[index];
    }

    private static bool IsPreferred(Dish dish, IReadOnlySet<short> preferredTagIds) =>
        dish.DishTags.Any(dishTag => preferredTagIds.Contains(dishTag.TagId));

    /// <summary>A dish that makes a meal on its own, by its meal_role tags.</summary>
    private static bool IsMain(Dish dish) =>
        dish.DishTags.Any(dishTag => dishTag.Tag.Code is "role.mon_chinh" or "role.bua_du_trong_mot_mon");

    private static bool Suits(Dish dish, MealSlot meal) =>
        MealTimeCode(meal) is { } code && HasMealTime(dish, code) && (meal is not (MealSlot.Lunch or MealSlot.Dinner) || IsMain(dish));

    /// <summary>How many meals can each get their own dish with a requested tag, the meals with the fewest such dishes first.</summary>
    private static int CoveredMeals(IReadOnlyList<RoadmapClusterDish> area, IReadOnlyList<MealSlot> meals, IReadOnlySet<short> preferredTagIds)
    {
        var wanted = area.Where(dish => IsPreferred(dish.Dish, preferredTagIds)).ToArray();
        var used = new HashSet<int>();
        return meals
            .Select(meal => wanted.Where(dish => Suits(dish.Dish, meal)).ToArray())
            .OrderBy(dishes => dishes.Length)
            .Count(dishes => dishes.FirstOrDefault(dish => !used.Contains(dish.Dish.Id)) is { } dish && used.Add(dish.Dish.Id));
    }

    private static bool HasMealTime(Dish dish, string code) =>
        dish.DishTags.Any(dishTag => dishTag.Tag.TagType == TagType.MealTime && dishTag.Tag.Code == code);
}
