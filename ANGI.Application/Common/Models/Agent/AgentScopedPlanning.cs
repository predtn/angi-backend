using System.Security.Cryptography;
using System.Text;
using ANGI.Application.Common.Models.Discovery;

namespace ANGI.Application.Common.Models.Agent;

/// <summary>Scoped taste targets; null meal means the whole day.</summary>
public sealed record AgentTasteOverride(short DayNumber, string? MealSlot, AgentTasteTarget[] Targets);

/// <summary>
/// A taste the model read the message as dropping. No day drops the dimension everywhere (trip and every day or meal); a day drops it from that day's
/// entries, and a meal from that meal's only. <paramref name="Reason"/> is the model's reading of why: "avoid" (the user cannot eat that taste or wants to
/// keep away from it), which becomes level không (0) in the same scope, or "noLongerWanted" (they stop asking for it), which lets the profile decide again.
/// </summary>
public sealed record AgentTasteRemoval(string Dimension, short? DayNumber = null, string? MealSlot = null, string? Reason = null)
{
    public const string Avoid = "avoid";
    public const string NoLongerWanted = "noLongerWanted";
}

/// <summary>Catalog selectors for a trip, day or meal; not additional taste dimensions.</summary>
/// <param name="DishId">
/// The exact dish of a suggestion the user picked from offeredDishes, so the plan gets that dish at that restaurant rather than another one of the same name;
/// the backend accepts only an id the chat's suggestions showed. Left out of the JSON when null, so fingerprints of earlier drafts stay the same.
/// </param>
public sealed record AgentMealRequest(short? DayNumber, string? MealSlot, string? DishName,
    string? RestaurantName, short[] TagIds, bool DifferentFromPlan = false, long? RestaurantId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? DishId = null);

/// <summary>Computes inheritance and provenance without mutating a profile or unrelated scope.</summary>
public static class AgentScopedPlanning
{
    /// <summary>Overlays only declared dimensions, from trip through day to meal.</summary>
    public static AgentTasteTarget[] Targets(AgentState state, short day, string meal) => state.TasteTargets
        .Concat(state.TasteOverrides.Where(x => x.DayNumber == day && x.MealSlot is null).SelectMany(x => x.Targets))
        .Concat(state.TasteOverrides.Where(x => x.DayNumber == day && x.MealSlot == meal).SelectMany(x => x.Targets))
        .GroupBy(x => x.Dimension).Select(x => x.Last()).OrderBy(x => x.Dimension, StringComparer.Ordinal).ToArray();

    /// <summary>
    /// The trip's tastes after this message: the model sends only what the message sets or changes, and the backend keeps the rest, so a taste the model
    /// leaves out of its state is never lost. Removals apply first (tasteReset drops every earlier taste, tasteRemove the listed ones), then each sent
    /// target replaces the one of the same scope and dimension. Repeating an earlier taste unchanged changes nothing.
    /// </summary>
    public static AgentState MergeTastes(AgentState proposed, AgentState current)
    {
        // STEP-01: Start from the current trip targets and overrides, or from none when the model read the message as starting over.
        var targets = proposed.TasteReset ? [] : current.TasteTargets.ToList();
        var overrides = proposed.TasteReset ? [] : current.TasteOverrides.Select(entry => (entry.DayNumber, entry.MealSlot, Targets: entry.Targets.ToList())).ToList();
        // STEP-02: Drop each removed dimension: everywhere without a day, else from that day's entries or from the one meal named. A taste to avoid then
        // takes level không (0) in that same scope, so the profile cannot bring it back.
        foreach (var removal in proposed.TasteRemove ?? [])
        {
            if (removal.DayNumber is null) targets.RemoveAll(target => target.Dimension == removal.Dimension);
            foreach (var entry in overrides.Where(entry => removal.DayNumber is null || entry.DayNumber == removal.DayNumber && (removal.MealSlot is null || entry.MealSlot == removal.MealSlot)))
                entry.Targets.RemoveAll(target => target.Dimension == removal.Dimension);
            if (removal.Reason != AgentTasteRemoval.Avoid) continue;
            if (removal.DayNumber is not { } day) { targets.Add(new(removal.Dimension, 0)); continue; }
            var index = overrides.FindIndex(entry => entry.DayNumber == day && entry.MealSlot == removal.MealSlot);
            if (index < 0) { overrides.Add((day, removal.MealSlot, [])); index = overrides.Count - 1; }
            overrides[index].Targets.Add(new(removal.Dimension, 0));
        }
        // STEP-03: Put each sent trip target in place of the one of the same dimension.
        foreach (var target in proposed.TasteTargets)
        {
            targets.RemoveAll(old => old.Dimension == target.Dimension);
            targets.Add(target);
        }
        // STEP-04: Put each sent day or meal target in its scope's entry, adding the entry when the scope has none.
        foreach (var sent in proposed.TasteOverrides)
        {
            var index = overrides.FindIndex(entry => entry.DayNumber == sent.DayNumber && entry.MealSlot == sent.MealSlot);
            if (index < 0) { overrides.Add((sent.DayNumber, sent.MealSlot, [])); index = overrides.Count - 1; }
            foreach (var target in sent.Targets)
            {
                overrides[index].Targets.RemoveAll(old => old.Dimension == target.Dimension);
                overrides[index].Targets.Add(target);
            }
        }
        // STEP-05: Return proposed with the merged tastes; a scope left with no target goes.
        return proposed with
        {
            TasteTargets = [.. targets],
            TasteOverrides = [.. overrides.Where(entry => entry.Targets.Count > 0).Select(entry => new AgentTasteOverride(entry.DayNumber, entry.MealSlot, [.. entry.Targets]))]
        };
    }

    /// <summary>
    /// The trip without one day: one day shorter, and every day-scoped value of that day gone while those of later days move one day earlier, so
    /// "xóa ngày 2" of a 3-day trip leaves days 1 and 2 with the old day 3's places, tastes and requests on day 2.
    /// </summary>
    public static AgentState WithoutDay(AgentState state, short day)
    {
        // STEP-01: Prepare Shift, which moves a later day one earlier and keeps an earlier day or no day as it is.
        static short? Shift(short? number, short dropped) => number > dropped ? (short)(number.Value - 1) : number;
        // STEP-02: Return state one day shorter with the dropped day's entries removed and later entries shifted.
        return state with
        {
            NumDays = (short)(state.NumDays!.Value - 1),
            DayAreas = state.DayAreas?.Where(area => area.DayNumber != day).Select(area => area with { DayNumber = Shift(area.DayNumber, day)!.Value }).ToArray(),
            TasteOverrides = [.. state.TasteOverrides.Where(entry => entry.DayNumber != day).Select(entry => entry with { DayNumber = Shift(entry.DayNumber, day)!.Value })],
            MealRequests = [.. state.MealRequests.Where(request => request.DayNumber != day).Select(request => request with { DayNumber = Shift(request.DayNumber, day) })],
            SkippedMeals = state.SkippedMeals?.Where(scope => scope.DayNumber != day).Select(scope => scope with { DayNumber = Shift(scope.DayNumber, day) }).ToArray(),
            DistanceSkippedMeals = state.DistanceSkippedMeals?.Where(scope => scope.DayNumber != day).Select(scope => scope with { DayNumber = Shift(scope.DayNumber, day) }).ToArray(),
            WidenedMeals = state.WidenedMeals?.Where(meal => meal.DayNumber != day).Select(meal => meal with { DayNumber = Shift(meal.DayNumber, day)!.Value }).ToArray(),
            FocusDay = null, FocusMeal = null
        };
    }

    /// <summary>Derives the request vector from the frozen profile without mutating it.</summary>
    public static double[]? Vector(AgentState state, short day, string meal) =>
        AgentTasteOntology.Apply(state.Preferences ?? new(), Targets(state, day, meal)).EffectiveVector;

    /// <summary>Combines catalog selectors independently of the ontology.</summary>
    public static AgentMealRequest Request(AgentState state, short day, string meal)
    {
        var applicable = state.MealRequests.Where(x => (!x.DayNumber.HasValue || x.DayNumber == day) &&
            (x.MealSlot is null || x.MealSlot == meal)).OrderBy(x => x.DayNumber.HasValue).ThenBy(x => x.MealSlot is not null).ToArray();
        // A picked dish's id belongs to the request that names it, so it never joins another request's name.
        var named = applicable.LastOrDefault(x => x.DishName is not null);
        return new(day, meal, named?.DishName,
            applicable.LastOrDefault(x => x.RestaurantName is not null)?.RestaurantName,
            applicable.SelectMany(x => x.TagIds).Distinct().Order().ToArray(), applicable.Any(x => x.DifferentFromPlan),
            applicable.LastOrDefault(x => x.RestaurantName is not null)?.RestaurantId, named?.DishId);
    }

    /// <summary>Identifies effective ranking inputs without unrelated scope or timestamp metadata.</summary>
    public static string Fingerprint(AgentState state, short day, string meal)
    {
        var request = Request(state, day, meal) with { DayNumber = null, MealSlot = null };
        var targets = Targets(state, day, meal);
        var vector = Vector(state, day, meal);
        var named = request with { DishName = Normalize(request.DishName), RestaurantName = Normalize(request.RestaurantName) };
        // Ngày có nơi đến riêng được xếp hạng riêng. Ngày không có thì giữ nguyên chuỗi băm cũ để bản nháp đã lưu trước đây vẫn xác nhận được.
        // Vùng nhiều nơi thêm các vòng tròn vào chuỗi băm; ngày một nơi giữ nguyên chuỗi cũ.
        var json = state.DayAreas?.FirstOrDefault(x => x.DayNumber == day) is { } place
            ? place.Zone is { Length: > 0 } zone
                ? AgentJson.Write(new { targets, vector, request = named, area = new { place.Latitude, place.Longitude, place.RadiusKm, zone } })
                : AgentJson.Write(new { targets, vector, request = named, area = new { place.Latitude, place.Longitude, place.RadiusKm } })
            : AgentJson.Write(new { targets, vector, request = named });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    /// <summary>The circle a day's dishes must fall in: the day's own place when the itinerary names one, otherwise the whole trip's origin and radius.</summary>
    /// <remarks>A zone read as several places is every one of its circles.</remarks>
    public static NearbyArea? Area(AgentState state, short day) => state.DayAreas?.FirstOrDefault(x => x.DayNumber == day) is { } place
        ? Circles(place.Zone, place.Latitude, place.Longitude, place.RadiusKm, place.Wards)
        : state.RadiusKm is { } radius && state.OriginLatitude is { } latitude && state.OriginLongitude is { } longitude
            ? Circles(state.OriginMode == "pinned" ? state.OriginZone : null, latitude, longitude, radius, NamedOrigin(state) ? state.OriginWards : null) : null;

    /// <summary>True while the trip's origin is still the area the user named in words; a point picked later on the map or by GPS is not, so its wards no longer apply.</summary>
    private static bool NamedOrigin(AgentState state) => state.OriginMode == "pinned" && state.NamedAreaLabel is not null && state.NamedAreaLabel == state.OriginLabel;

    /// <summary>
    /// The circle of a point, with the zone's other circles when the zone still starts at this point; a zone left behind by a later origin (a point on
    /// the map, GPS) is ignored. Each place keeps its own radius until the radius changes, which then applies to every place of the zone.
    /// A place named as a ward keeps its wards, so only that ward's restaurants count, whatever the radius.
    /// </summary>
    public static NearbyArea Circles(AgentZoneCircle[]? zone, decimal latitude, decimal longitude, decimal radiusKm, string[]? wards = null)
    {
        if (zone is not { Length: > 1 } || zone[0].Latitude != latitude || zone[0].Longitude != longitude) return new(latitude, longitude, radiusKm) { Wards = wards };
        var area = new NearbyArea(latitude, longitude, zone[0].RadiusKm)
        {
            Wards = zone[0].Wards, Also = zone[1..].Select(circle => new NearbyArea(circle.Latitude, circle.Longitude, circle.RadiusKm) { Wards = circle.Wards }).ToArray()
        };
        return radiusKm == zone[0].RadiusKm ? area : area.WithRadius(radiusKm);
    }

    /// <summary>True when the whole trip searches a zone of several places rather than around one point.</summary>
    public static bool HasZoneOrigin(AgentState state) => state.OriginMode == "pinned" && state.RadiusKm is { } radius && state.OriginLatitude is { } latitude &&
        state.OriginLongitude is { } longitude && Circles(state.OriginZone, latitude, longitude, radius).Also is { Length: > 0 };

    /// <summary>
    /// Where a day starts: the place the user named for that day, otherwise their current location or the point they pinned on the map; null when the
    /// trip searches the whole province, and null for a zone, whose first place is no more the start than any other, so its meals are not pulled there.
    /// </summary>
    public static (double Latitude, double Longitude)? StartPoint(AgentState state, short day) =>
        state.DayAreas?.FirstOrDefault(area => area.DayNumber == day) is { } place ? place.Zone is { Length: > 1 } ? null : ((double)place.Latitude, (double)place.Longitude)
        : HasZoneOrigin(state) ? null
        : state.OriginMode is "gps" or "pinned" && state.OriginLatitude is { } latitude && state.OriginLongitude is { } longitude ? ((double)latitude, (double)longitude)
        : null;

    /// <summary>The circle one meal's dish must fall in: its day's circle, or the wider one when that meal had nothing nearer.</summary>
    public static NearbyArea? MealArea(AgentState state, short day, string meal) =>
        Area(state, day) is { } area && state.WidenedMeals?.FirstOrDefault(x => x.DayNumber == day && x.MealSlot == meal) is { } widened
            ? area.WithRadius(widened.RadiusKm) : Area(state, day);

    /// <summary>Records how far a meal's search reached on these days; a null radius means the meal found dishes without widening.</summary>
    public static AgentState WithWidenedMeal(AgentState state, IEnumerable<short> days, string meal, decimal? radius)
    {
        var scope = days.ToArray();
        var kept = (state.WidenedMeals ?? []).Where(x => x.MealSlot != meal || !scope.Contains(x.DayNumber));
        var meals = (radius is { } km ? kept.Concat(scope.Select(day => new AgentWidenedMeal(day, meal, km))) : kept).ToArray();
        return meals.Length == 0 && state.WidenedMeals is null ? state : state with { WidenedMeals = meals.Length > 0 ? meals : null };
    }

    /// <summary>
    /// The place the user named for this day, in words: a day of the itinerary or an area of the whole trip. Null for a whole-province day
    /// and for an origin from GPS or the map, whose search order stays as it was.
    /// </summary>
    public static NearbyArea? NamedArea(AgentState state, short day) => state.DayAreas?.FirstOrDefault(x => x.DayNumber == day) is { } place
        ? Circles(place.Zone, place.Latitude, place.Longitude, place.RadiusKm, place.Wards)
        : state.NamedAreaLabel is not null && state.NamedAreaLabel == state.OriginLabel ? Area(state, day) : null;

    /// <summary>Detects affected existing meals, preserving explicit future-only taste changes.</summary>
    public static bool RequiresRefresh(AgentState previous, AgentState current, AgentItem item) =>
        Area(previous, item.DayNumber) != Area(current, item.DayNumber) ||
        AgentJson.Write(Request(previous, item.DayNumber, item.MealSlot)) != AgentJson.Write(Request(current, item.DayNumber, item.MealSlot)) ||
        current.PreferenceApplication != "future" && (previous.PreferenceApplication == "future" ||
            AgentJson.Write(Targets(previous, item.DayNumber, item.MealSlot)) != AgentJson.Write(Targets(current, item.DayNumber, item.MealSlot)) ||
            previous.Preferences?.Initialized == true && Fingerprint(previous, item.DayNumber, item.MealSlot) != Fingerprint(current, item.DayNumber, item.MealSlot));

    /// <summary>Enumerates bounded day/meal positions to verify a ranking scope is homogeneous.</summary>
    public static IEnumerable<(short Day, string Meal)> Slots(AgentState state, AgentScope scope) =>
        Enumerable.Range(1, state.NumDays ?? 0).SelectMany(day => new[] { "breakfast", "lunch", "dinner", "snack", "late_night" }
            .Select(meal => ((short)day, meal))).Where(x => (!scope.DayNumber.HasValue || scope.DayNumber == x.Item1) &&
                (scope.MealSlot is null || scope.MealSlot == x.meal));

    /// <summary>Past this many days the backend assembles a new plan itself: the model would have to write hundreds of items, more than one reply can hold.</summary>
    public const int LongTripDays = 14;

    public static bool IsLongTrip(AgentState state) => state.NumDays > LongTripDays;

    /// <summary>Number of planned meals in the trip; legacy state without declared meals plans breakfast, lunch and dinner.</summary>
    public static int MealCount(AgentState state) => (state.NumDays ?? 0) * (state.MealSlots.Length > 0 ? state.MealSlots.Length : 3);

    /// <summary>The trip budget split evenly over its meals: a price reference for choosing dishes, never a hard per-meal cap.</summary>
    public static decimal? BudgetPerMeal(AgentState state) =>
        state.BudgetAmount is { } budget && MealCount(state) is > 0 and var meals ? decimal.Floor(budget / meals) : null;

    /// <summary>Adds the source dishes no longer in the plan to the replaced names; bounded so the context cost stays small.</summary>
    public static string[]? Replaced(AgentState state, AgentSnapshot? source, AgentSnapshot result)
    {
        var kept = result.Items.Select(item => Normalize(item.DishName)).ToHashSet();
        var dropped = (source?.Items ?? []).Where(item => item.DishName is not null && !kept.Contains(Normalize(item.DishName))).Select(item => item.DishName!);
        var names = (state.ReplacedDishNames ?? []).Where(name => !kept.Contains(Normalize(name))).Concat(dropped)
            .DistinctBy(Normalize).TakeLast(MaxReplacedNames).ToArray();
        return names.Length == 0 ? null : names;
    }

    private const int MaxReplacedNames = 40;

    /// <summary>Catalog category code of a main dish; drinks, desserts, starters and snacks are side items.</summary>
    public const string MainTagCode = "local_sf_main";

    // Kinds of dish that are a meal themselves: asking for one still means its main dishes, so "Cơm &amp; xôi" for lunch is not a side of plain rice.
    private static readonly HashSet<string> MainKindCodes = ["form.mon_com_va_ngu_coc", "form.mon_soi", "form.banh_mi_va_banh_kep", "form.lau", "form.chao",
        "form.banh_bot_va_mon_nhan", "form.muc_menu_nhieu_cau_phan", "form.khac_cho_duyet"];
    private static readonly HashSet<string> MainRoleCodes = ["role.mon_chinh", "role.bua_du_trong_mot_mon"];

    /// <summary>
    /// True when asking for this tag means something other than a main dish: a side kind such as drinks, or a meal role such as starter.
    /// No such dish carries the main-dish tag on the catalog, so requiring both would find nothing.
    /// </summary>
    public static bool ReplacesMain(Domain.Entities.Tag tag) => tag.TagType switch
    {
        Domain.Enums.TagType.Category => !MainKindCodes.Contains(tag.Code),
        Domain.Enums.TagType.MealRole => !MainRoleCodes.Contains(tag.Code),
        _ => false
    };

    // Side kinds the catalog tags with one or two meals (most drinks only "snack" or "breakfast, snack") although their restaurants serve them all day:
    // a meal tag rule left 2 or 3 drinks for lunch and dinner out of 81, so "kèm nước bữa trưa" always gave the same beer.
    private static readonly HashSet<string> AnyMealCodes = ["local_sf_drink", "local_sf_dessert", "local_sf_snack", "role.do_uong", "role.trang_mieng", "role.an_vat"];

    /// <summary>
    /// True when the required tags ask for a side kind (drinks, desserts, snacks): such dishes go on any meal their restaurant is open for, so the
    /// search drops the meal tag rule and keeps the business hours.
    /// </summary>
    public static bool AnyMeal(IEnumerable<short> tagIds, IEnumerable<Domain.Entities.Tag> catalogTags)
    {
        var ids = tagIds.ToHashSet();
        return catalogTags.Any(tag => ids.Contains(tag.Id) && AnyMealCodes.Contains(tag.Code));
    }

    /// <summary>
    /// Splits required tags into those a dish must all have and groups it needs one of. Several category, meal role, cooking method or ingredient
    /// tags mean any of them ("cơm hoặc bún": a dish has one kind). The main-dish tag, diets, meals and unknown ids always stay required.
    /// </summary>
    public static (short[] All, short[][] AnyOf) SplitTags(IEnumerable<short> tagIds, IEnumerable<Domain.Entities.Tag> catalogTags)
    {
        var catalog = catalogTags.GroupBy(tag => tag.Id).ToDictionary(group => group.Key, group => group.First());
        var ids = tagIds.Distinct().ToArray();
        bool Alternative(short id) => catalog.TryGetValue(id, out var tag) && tag.Code != MainTagCode && tag.TagType is Domain.Enums.TagType.Category
            or Domain.Enums.TagType.MealRole or Domain.Enums.TagType.CookingMethod or Domain.Enums.TagType.Ingredient;
        var groups = ids.Where(Alternative).GroupBy(id => catalog[id].TagType).Where(group => group.Count() > 1).Select(group => group.ToArray()).ToArray();
        return (ids.Except(groups.SelectMany(group => group)).ToArray(), groups);
    }

    /// <summary>Whether a dish with these tags answers the required tags, read as in <see cref="SplitTags"/>.</summary>
    public static bool FitsTags(IEnumerable<short> dishTagIds, IEnumerable<short> tagIds, IEnumerable<Domain.Entities.Tag> catalogTags)
    {
        var owned = dishTagIds.ToHashSet();
        var (all, anyOf) = SplitTags(tagIds, catalogTags);
        return all.All(owned.Contains) && anyOf.All(group => group.Any(owned.Contains));
    }

    /// <summary>
    /// Breakfast, lunch and dinner need a main dish by default. A side kind or meal role, a dish or a restaurant the user asked for
    /// at that position (trip filters included) is an explicit choice that replaces the default, e.g. drinks-only breakfast.
    /// </summary>
    public static bool RequiresMain(AgentState state, short day, string meal, IEnumerable<Domain.Entities.Tag> catalogTags,
        IEnumerable<short>? searchTagIds = null)
    {
        if (meal is not ("breakfast" or "lunch" or "dinner")) return false;
        var request = Request(state, day, meal);
        if (request.DishName is not null || request.RestaurantName is not null) return false;
        var replacing = catalogTags.Where(ReplacesMain).Select(tag => tag.Id).ToHashSet();
        return !state.TagIds.Concat(request.TagIds).Concat(searchTagIds ?? []).Any(replacing.Contains);
    }

    /// <summary>
    /// True when a catalog dish answers a requested name: the same name, or a dish of the family the name stands for, whose name holds
    /// every requested word in order ("cà ri" fits "Cơm Cà Ri Nhật Gà Chiên"). A one-word name under three letters is too broad for a family.
    /// </summary>
    public static bool FitsName(string requested, string dishName, bool ignoreAccents = true)
    {
        if (Normalize(requested) == Normalize(dishName)) return true;
        requested = DishWords(requested);
        var wanted = Words(requested);
        if (wanted.Trim().Length == 0) return false;
        // A short word with its accents ("gà", "bò", "cá") is a kind of dish the user means, matched as a whole word: "thêm món gà" was refused as too broad and
        // sent the user a list of unfiltered catalog dishes to pick from. Without accents a short word is too loose ("ca" is in "cà phê").
        if (Words(dishName).Contains(wanted, StringComparison.Ordinal)) return true;
        if (wanted.Trim().Length < 3) return false;
        return ignoreAccents && Words(WithoutAccents(dishName)).Contains(Words(WithoutAccents(requested)), StringComparison.Ordinal);
    }

    /// <summary>A dish name without a leading "món", which only says "a dish" ("món bò" is the kind "bò"); only "món" is dropped, since "đồ uống" without "đồ" means something else.</summary>
    public static string DishWords(string name)
    {
        var trimmed = name.Trim();
        return trimmed.StartsWith("món ", StringComparison.OrdinalIgnoreCase) && trimmed[4..].Trim() is { Length: > 0 } rest ? rest : trimmed;
    }

    private static string Words(string text) => " " + string.Join(' ', System.Text.RegularExpressions.Regex.Split(text.ToLowerInvariant(), @"[^\p{L}\p{N}]+")
        .Where(word => word.Length > 0)) + " ";

    /// <summary>
    /// True when two spellings name the same place, ignoring accents, case and the administrative prefix: one holds the other's words in order
    /// ("Hồ Gươm" and "hồ gươm", "Hưng Yên" and "Tỉnh Hưng Yên", "HÀ Nội" and "Thành phố Hà Nội").
    /// </summary>
    public static bool SamePlace(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        if (Discovery.ProvinceSearch.Same(left, right)) return true;
        var a = Words(WithoutAccents(left)); var b = Words(WithoutAccents(right));
        return a.Trim().Length > 0 && b.Trim().Length > 0 && (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal));
    }

    private static string WithoutAccents(string text) => new string(text.Normalize(System.Text.NormalizationForm.FormD)
        .Where(character => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(character) != System.Globalization.UnicodeCategory.NonSpacingMark).ToArray())
        .Normalize(System.Text.NormalizationForm.FormC).ToLowerInvariant().Replace('đ', 'd');

    /// <summary>Normalizes case and spacing without treating a near name as an exact identity.</summary>
    public static string? Normalize(string? name) => name is null ? null : string.Join(' ', name.Split((char[]?)null,
        StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    /// <summary>
    /// The dish and restaurant requests a ranking keeps. A request already held when the turn began was made for a plan that holds it now, so a ranking
    /// that covers its meal again drops it; requests stated in this turn stay, and for one day and meal the last one stated wins over older ones.
    /// </summary>
    public static AgentMealRequest[] FreshMealRequests(IReadOnlyList<AgentMealRequest> proposed, IReadOnlyCollection<AgentMealRequest> turnStart,
        Func<AgentMealRequest, bool> inScope)
    {
        bool Old(AgentMealRequest request) => turnStart.Any(old => SameRequest(old, request));
        bool Scheduled(AgentMealRequest request) => request.DayNumber is not null || request.MealSlot is not null;
        var stated = proposed.Where(request => !Old(request)).ToArray();
        // The last request stated for a day and meal is the one meant; requests with no day or meal are names to place and all stay.
        var latest = stated.Where(request => !Scheduled(request) || ReferenceEquals(request,
            stated.Last(other => other.DayNumber == request.DayNumber && other.MealSlot == request.MealSlot))).ToArray();
        var kept = proposed.Where(request => Old(request) && !inScope(request) &&
            !latest.Any(other => Scheduled(other) && other.DayNumber == request.DayNumber && other.MealSlot == request.MealSlot));
        return [.. kept, .. latest];
    }

    /// <summary>Two requests for the same dish or restaurant on the same day and meal.</summary>
    public static bool SameRequest(AgentMealRequest left, AgentMealRequest right) =>
        left.DayNumber == right.DayNumber && left.MealSlot == right.MealSlot && left.DishId == right.DishId && left.RestaurantId == right.RestaurantId &&
        Normalize(left.DishName) == Normalize(right.DishName) && Normalize(left.RestaurantName) == Normalize(right.RestaurantName);
}
