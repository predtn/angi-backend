using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ANGI.Application.Common.Models.Agent;
using ANGI.Application.Common.Models.Discovery;
using ANGI.Domain.Entities;
using ANGI.Domain.Enums;

namespace ANGI.Application.Services.Agent.Conversation;

/// <summary>Holds the facts of a dish idea, which needs no trip: the model words the reply around slots the backend fills, and a missing reply shows the fixed one.</summary>
public static class AgentDishSuggestionPolicy
{
    // Câu cố định của backend — fallback khi model lỗi: chỉ hiện khi không tìm được món nào và model không trả được câu dùng được; bình thường model đọc
    // kết quả tìm kiếm rỗng trong tool result và tự viết câu.
    public const string NothingFound = "Mình chưa tìm thấy món nào phù hợp trên ANGI. Bạn thử bỏ bớt điều kiện hoặc chọn nơi khác nhé.";
    // A list asked for with no number shows 10 dishes; a stated number is followed up to this cap.
    public const int MaxCount = 20;
    // At most this many dishes of one restaurant in one list, so ten ideas are not four dishes of the same shop (Round 3 bug report).
    public const int MaxPerRestaurant = 2;
    private static readonly string[] MainMeals = ["breakfast", "lunch", "dinner"];

    private static readonly HashSet<string> GenericNameWords =
        ["mot", "1", "cai", "mon", "an", "do", "thuc", "quan", "bat", "ki", "ky", "nao", "gi", "ngon", "cung", "duoc", "tuy", "ngau", "nhien"];
    // Model viết câu quanh các ô này, backend điền dữ kiện: tên, quán và giá không thể sai hay bị tráo giữa các món.
    private static readonly Regex Slot = new(@"\{(?<field>name|restaurant|price|address|meals)(?<dish>\d{1,2})\}", RegexOptions.CultureInvariant);
    private static readonly Regex PriceUnit = new(@"(\{price\d{1,2}\})\s*(?:đồng|đ|vnđ|vnd)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>True when a catalog name is only generic words ("món ăn bất kì"), so a lookup could never find it.</summary>
    public static bool IsGenericName(string name)
    {
        var words = Normalize(name).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 0 && words.All(GenericNameWords.Contains);
    }

    /// <summary>States the chosen dishes with their backend-owned restaurant, price, address and meals, and says they follow the user's taste only when they were ranked by it.</summary>
    public static string Reply(IReadOnlyList<Dish> dishes, bool aroundPin, bool personalized = false, bool hasPlan = false, string? area = null, string? areaNotFound = null, bool mealAsked = false,
        Func<Dish, double>? distanceKm = null)
    {
        string AddressNote(Dish dish) => Address(dish, area, distanceKm) is { } address ? $" Địa chỉ: {address}." : "";
        // STEP-01: Return NothingFound early when dishes.Count is 0. This fixed text is only the fallback when the model's own reply cannot be used; what the
        // search found or could not locate reaches the model as facts in the tool result, and the model words it.
        if (dishes.Count == 0) return NothingFound;
        // STEP-02: Prepare near, start and next. A place that was not located searches nothing, so no dish ever comes with areaNotFound.
        var near = area is not null ? $" quanh {AgentReplyBuilder.Safe(area)}" : aroundPin ? " quanh điểm bạn đã chấm trên bản đồ" : "";
        var start = personalized ? "Theo khẩu vị của bạn, mình gợi ý" : "Mình gợi ý";
        var next = hasPlan ? "Muốn cho vào lịch thì nhắn mình ngày và bữa nhé." : "Muốn món khác cứ nhắn mình nhé.";
        // STEP-03: When dishes.Count is 1, return the sentence with its address and meals.
        if (dishes.Count == 1)
        {
            var dish = dishes[0];
            return $"{start} {Named(dish, mealAsked)} ở {AgentReplyBuilder.Safe(dish.Restaurant.Name)}{near}, khoảng {AgentReplyBuilder.Money(dish.Price)} đồng.{AddressNote(dish)} {next}";
        }
        // STEP-04: Prepare lines through dishes.Select.
        var lines = dishes.Select(dish => $"- {Named(dish, mealAsked)} ở {AgentReplyBuilder.Safe(dish.Restaurant.Name)}, khoảng {AgentReplyBuilder.Money(dish.Price)} đồng.{AddressNote(dish)}");
        // STEP-05: Return the formatted text.
        return $"{start} vài món{near} nhé:\n{string.Join('\n', lines)}\n{next}";
    }

    /// <summary>Packs the chosen dishes with the facts a reply may state and the fixed reply shown for a suggestion by meal or when the model wrote no reply.</summary>
    /// <param name="distanceKm">Around a place the user named: each dish's straight-line distance from it, added to the address so the user sees how near it is.</param>
    public static AgentDishSuggestion Suggestion(IReadOnlyList<Dish> dishes, bool aroundPin, bool personalized, bool hasPlan = false, string? area = null, string? areaNotFound = null, bool mealAsked = false,
        Func<Dish, double>? distanceKm = null) => new(
        dishes.Select(dish => new AgentSuggestedDish(AgentReplyBuilder.Safe(dish.Name), AgentReplyBuilder.Safe(dish.Restaurant.Name), dish.Price,
            Address(dish, area, distanceKm), mealAsked ? null : Meals(dish), dish.Id, dish.RestaurantId, Hours: MealHours.Describe(dish.Restaurant.BusinessHours))).ToArray(),
        personalized, aroundPin, Reply(dishes, aroundPin, personalized, hasPlan, area, areaNotFound, mealAsked, distanceKm), hasPlan, area, areaNotFound);

    /// <summary>
    /// Joins one suggestion per meal into a one-day suggestion whose reply lists the dishes under each meal. A meal with no dish says so,
    /// and when no meal has any the first empty suggestion stays, so the model can explain it as usual. cheapest holds each meal's cheapest match
    /// (shown or not), in the order of meals.
    /// </summary>
    public static AgentDishSuggestion ByMeal(IReadOnlyList<(string Meal, AgentDishSuggestion Found)> meals, IReadOnlyList<decimal?>? cheapest = null)
    {
        var first = meals[0].Found;
        var withDishes = meals.Where(meal => meal.Found.Dishes.Length > 0).ToArray();
        if (withDishes.Length == 0) return first;
        var personalized = withDishes.All(meal => meal.Found.Personalized);
        var near = first.Area is not null ? $" quanh {AgentReplyBuilder.Safe(first.Area)}" : first.AroundPin ? " quanh điểm bạn đã chấm trên bản đồ" : "";
        var start = (personalized ? "Theo khẩu vị của bạn, mình gợi ý" : "Mình gợi ý") + $" các món cho một ngày{near} nhé:";
        var groups = meals.Select(meal =>
        {
            var label = AgentReplyBuilder.Meal(meal.Meal);
            var lines = meal.Found.Dishes.Select(dish => $"- {dish.Name} ở {dish.Restaurant}, khoảng {AgentReplyBuilder.Money(dish.Price)} đồng." +
                (dish.Address is null ? "" : $" Địa chỉ: {dish.Address}.")).ToArray();
            return $"{char.ToUpperInvariant(label[0])}{label[1..]}:\n{(lines.Length > 0 ? string.Join('\n', lines) : "- Chưa có món phù hợp.")}";
        });
        var next = first.HasPlan ? "Muốn cho món nào vào lịch thì nhắn mình ngày và bữa nhé." : "Muốn đổi món hoặc lập lịch từ các món này cứ nhắn mình nhé.";
        return first with
        {
            Dishes = [.. meals.SelectMany(meal => meal.Found.Dishes)], Personalized = personalized,
            FixedReply = $"{start}\n\n{string.Join("\n\n", groups)}\n\n{next}", PriceBelow = null, PriceAbove = null, ByMeal = true,
            // Each meal keeps its own taste and community groups (MealLines): the joined list is not one mixed list, and asks for no AI dishes.
            Mixed = false, AiWanted = false, AiOnly = [],
            MealGroups = [.. meals.Select((meal, index) => new AgentMealGroup(meal.Meal, meal.Found.Dishes.Length, cheapest is not null && index < cheapest.Count ? cheapest[index] : null))]
        };
    }

    /// <summary>
    /// The cheapest dish of each meal of a suggestion by meal and their sum, so the reply can say for certain whether an amount covers those meals
    /// ("100k có ăn được cả sáng và tối không"): picking the cheapest combination is arithmetic the model gets wrong. Null unless every meal has a dish.
    /// </summary>
    public static (IReadOnlyList<(string Meal, decimal Price)> Meals, decimal Total)? Cheapest(AgentDishSuggestion suggestion)
    {
        // STEP-01: Return null unless this is a suggestion by meal where every meal found a dish.
        if (suggestion.MealGroups is not { Length: > 0 } groups || groups.Any(group => group.Count == 0)) return null;
        // STEP-02: Take each meal's cheapest match the search found, or the lowest price among its shown dishes when that is not known.
        var meals = new List<(string Meal, decimal Price)>();
        var at = 0;
        foreach (var group in groups)
        {
            meals.Add((group.Meal, group.Cheapest ?? suggestion.Dishes.Skip(at).Take(group.Count).Min(dish => dish.Price)));
            at += group.Count;
        }
        return (meals, meals.Sum(meal => meal.Price));
    }

    /// <summary>A suggestion by meal's list: each meal's label, then its dishes one per line as slots, numbered in the order of Dishes.</summary>
    private static string MealLines(AgentDishSuggestion suggestion, AgentMealGroup[] groups)
    {
        var parts = new List<string>();
        var at = 0;
        foreach (var group in groups)
        {
            var label = AgentReplyBuilder.Meal(group.Meal);
            var indexes = Enumerable.Range(at, group.Count).ToArray();
            // A meal whose dishes carry a basis lists them under the taste and community labels, as a one-meal suggestion does.
            string Basis(string basis, string heading) => indexes.Any(index => suggestion.Dishes[index].Basis == basis)
                ? $"{heading}\n{string.Join('\n', indexes.Where(index => suggestion.Dishes[index].Basis == basis).Select(index => Line(suggestion.Dishes[index], index)))}" : "";
            var body = indexes.Length == 0 ? "- Chưa có món phù hợp."
                : indexes.Any(index => suggestion.Dishes[index].Basis is not null)
                    ? string.Join('\n', new[] { Basis(AgentSuggestionBasis.Personalized, PersonalizedLabel), Basis(AgentSuggestionBasis.Community, CommunityLabel),
                        Basis(AgentSuggestionBasis.Catalog, CatalogLabel) }.Where(part => part.Length > 0))
                    : string.Join('\n', indexes.Select(index => Line(suggestion.Dishes[index], index)));
            parts.Add($"{char.ToUpperInvariant(label[0])}{label[1..]}:\n{body}");
            at += group.Count;
        }
        return string.Join("\n\n", parts);
    }

    /// <summary>The restaurant's address, with "cách {area} khoảng N km" when the search stayed around a named place.</summary>
    private static string? Address(Dish dish, string? area, Func<Dish, double>? distanceKm)
    {
        var address = string.IsNullOrWhiteSpace(dish.Restaurant.AddressLine) ? null : AgentReplyBuilder.Safe(dish.Restaurant.AddressLine);
        if (distanceKm is null || area is null) return address;
        var near = $"cách {AgentReplyBuilder.Safe(area)} khoảng {Math.Round(distanceKm(dish), 1).ToString("0.#", System.Globalization.CultureInfo.GetCultureInfo("vi-VN"))} km";
        return address is null ? near : $"{address}, {near}";
    }

    /// <summary>Điền các ô của model bằng dữ kiện món; ô trỏ tới món không có thì để nguyên.</summary>
    // The model may write the result's perMealCap as a slot of its own ("mỗi bữa sẽ có khoảng {perMealCap} đồng"), which must not reach the user
    // as is; it is filled with that number, written as the money format writes it.
    public static string FillSlots(string? reply, AgentDishSuggestion suggestion) => Slot.Replace(WithAddresses(AsList(WithCap(Template(reply), suggestion), suggestion), suggestion), slot =>
    {
        var index = int.Parse(slot.Groups["dish"].Value) - 1;
        if (index < 0 || index >= suggestion.Dishes.Length) return slot.Value;
        var dish = suggestion.Dishes[index];
        return slot.Groups["field"].Value switch
        {
            "name" => dish.Name, "restaurant" => dish.Restaurant, "price" => $"{AgentReplyBuilder.Money(dish.Price)} đồng",
            "meals" => dish.Meals ?? slot.Value, _ => dish.Address ?? slot.Value
        };
    });

    /// <summary>
    /// Several dishes are always one line each, starting with "- ", so the chat shows them as a list: the model was asked to write them that way and still
    /// joined them with ";" on one line. The model writes {dishes} where the list goes; when it wrote the dishes' own slots instead,
    /// the stretch from the first slot to the last becomes the list. Only the dish facts are laid out here: the model's opening and closing words stay as written.
    /// </summary>
    private static string AsList(string template, AgentDishSuggestion suggestion)
    {
        const string ListSlot = "{dishes}";
        // STEP-01: One dish stays in the sentence; {dishes} for it is its own slots. A mixed suggestion is always the labelled list, whatever its size.
        // A suggestion by meal is always the list under each meal's label.
        if (suggestion.Dishes.Length < 2 && !suggestion.Mixed && suggestion.MealGroups is null)
            return template.Replace(ListSlot, "{name1} ở {restaurant1}, khoảng {price1}", StringComparison.Ordinal);
        // STEP-02: Prepare the list, one line per dish; WithAddresses adds each address after its restaurant.
        var lines = suggestion.Mixed ? GroupedLines(suggestion) : suggestion.MealGroups is { } groups ? MealLines(suggestion, groups)
            : string.Join('\n', suggestion.Dishes.Select((dish, index) => Line(dish, index)));
        // STEP-03: Find where the list goes: the {dishes} slot, else the stretch of the dishes' slots, else after the words.
        int start, end;
        if (template.IndexOf(ListSlot, StringComparison.Ordinal) is var at and >= 0) (start, end) = (at, at + ListSlot.Length);
        else if (Slot.Matches(template).Where(slot => int.Parse(slot.Groups["dish"].Value) is var number && number >= 1 && number <= suggestion.Dishes.Length).ToArray() is { Length: > 0 } slots)
            (start, end) = (slots[0].Index, slots[^1].Index + slots[^1].Length);
        else (start, end) = (template.Length, template.Length);
        // STEP-04: Return the opening words, the list and the closing words, each on its own line.
        var opening = template[..start].TrimEnd();
        if (opening.Length > 0 && !".:!?…".Contains(opening[^1])) opening += ":";
        var closing = template[end..].TrimStart(' ', ';', ',', '.', ')').Trim();
        return (opening.Length > 0 ? opening + "\n" : "") + lines + (closing.Length > 0 ? "\n" + closing : "");
    }

    private static string Line(AgentSuggestedDish dish, int index) =>
        $"- {{name{index + 1}}}{(dish.Meals is not null ? $" (hợp {{meals{index + 1}}})" : "")} ở {{restaurant{index + 1}}}, khoảng {{price{index + 1}}}";


    /// <summary>The label of each basis group, as the chat shows it; the backend writes them so the model can never mislabel a dish.</summary>
    public const string PersonalizedLabel = "🎯 Hợp khẩu vị của bạn:";
    public const string CommunityLabel = "👥 Được cộng đồng ANGI yêu thích:";
    public const string CommunityByTasteLabel = "👥 Đúng vị bạn nêu, được cộng đồng ANGI yêu thích:";
    // The AI group follows what was asked (a meal, a taste, a kind), so its label no longer says "đặc trưng nơi này".
    public const string AiLabel = "✨ Theo hiểu biết của AI:";
    // A place's specialties are one list, specialty by specialty: what backs each dish (likes, rating, taste) is a mark on its line, never a group of its own,
    // so one specialty is never split between groups.
    public const string SpecialtyLabel = "📍 Đặc sản có trên ANGI:";
    public const string SpecialtyAiLabel = "✨ Đặc sản AI biết, chưa có trên ANGI:";
    // Dishes that fit the request with neither a taste ranking nor community likes or reviews behind them.
    public const string CatalogLabel = "📍 Món khác có trên ANGI:";
    public const string NoTasteNote = "(Bạn chưa có hồ sơ khẩu vị nên chưa có nhóm hợp khẩu vị riêng; làm khảo sát khẩu vị để mình gợi ý sát hơn nhé.)";

    /// <summary>
    /// A mixed suggestion's dishes by basis, each group under its label, slots numbered in the order of Dishes. The AI group lists the catalog dishes found for
    /// the model's names first (they can be planned), then the names ANGI does not hold, for reference only.
    /// </summary>
    private static string GroupedLines(AgentDishSuggestion suggestion)
    {
        var groups = new List<string>();
        // No dish on ANGI (a province or area without data): only the AI group, with no empty groups or taste-profile note.
        if (suggestion.Dishes.Length == 0)
            return suggestion.AiOnly.Length == 0 ? "" : $"{(suggestion.Specialty ? SpecialtyAiLabel : AiLabel)}\n" + string.Join('\n', suggestion.AiOnly.Select(dish => $"- {dish.Name}{(dish.Reason.Length > 0 ? $": {dish.Reason}" : "")}" +
                (suggestion.AiArea is not null ? " (ANGI chưa có quán quanh đây, chỉ để tham khảo)" : " (chưa có trên ANGI, chỉ để tham khảo)")));
        string Group(string basis) => string.Join('\n', suggestion.Dishes.Select((dish, index) => (dish, index)).Where(pair => pair.dish.Basis == basis)
            .Select(pair => Line(pair.dish, pair.index) + (pair.dish.Note is { Length: > 0 } note ? $" ({note}; có trên ANGI)" : "")));
        if (suggestion.Specialty)
            groups.Add($"{SpecialtyLabel}\n" + string.Join('\n', suggestion.Dishes.Select((dish, index) => (dish.Specialty is { Length: > 0 } specialty ? $"- {specialty}: " : "- ") +
                Line(dish, index)[2..] + (dish.Marks is { Length: > 0 } marks ? $" ({marks})" : ""))));
        else
        {
            var personal = Group(AgentSuggestionBasis.Personalized);
            if (personal.Length > 0) groups.Add($"{PersonalizedLabel}\n{personal}");
            else if (suggestion.NoTasteProfile) groups.Add(NoTasteNote);
            var communityLabel = suggestion.CommunityByTaste ? CommunityByTasteLabel : CommunityLabel;
            if (Group(AgentSuggestionBasis.Community) is { Length: > 0 } community) groups.Add($"{communityLabel}\n{community}");
            if (Group(AgentSuggestionBasis.Catalog) is { Length: > 0 } catalog) groups.Add($"{CatalogLabel}\n{catalog}");
        }
        var ai = Group(AgentSuggestionBasis.AiKnowledge);
        var names = string.Join('\n', suggestion.AiOnly.Select(dish => $"- {dish.Name}{(dish.Reason.Length > 0 ? $": {dish.Reason}" : "")}" +
            (dish.OnAngi ? " (có trên ANGI, xem ở trên)" : suggestion.AiArea is not null ? " (ANGI chưa có quán quanh đây, chỉ để tham khảo)"
                : suggestion.AiMinPrice is not null || suggestion.AiMaxPrice is not null ? " (chưa có trên ANGI, giá chưa xác minh, chỉ để tham khảo)" : " (chưa có trên ANGI, chỉ để tham khảo)")));
        if (ai.Length > 0 || names.Length > 0) groups.Add($"{(suggestion.Specialty ? SpecialtyAiLabel : AiLabel)}\n{string.Join('\n', new[] { ai, names }.Where(part => part.Length > 0))}");
        return string.Join("\n\n", groups);
    }

    /// <summary>The reply of a mixed suggestion when the model wrote none: the labelled groups between a fixed opening and closing.</summary>
    public static string MixedReply(AgentDishSuggestion suggestion)
    {
        // No dish on ANGI: the reply says where ANGI has no data and lists only the reference names, never a fixed opening over an empty list.
        if (suggestion.Dishes.Length == 0)
        {
            var place = AgentReplyBuilder.Safe(suggestion.AreaNotFound ?? suggestion.Province ?? suggestion.Area ?? "nơi này");
            return suggestion.AiOnly.Length == 0
                ? $"ANGI chưa có quán ở {place} nên mình chưa gợi ý được món ở đó."
                : $"ANGI chưa có quán ở {place}, nên mình chỉ gợi ý vài món theo hiểu biết chung để bạn tham khảo:\n{GroupedLines(suggestion)}";
        }
        var near = suggestion.Area is not null ? $" quanh {AgentReplyBuilder.Safe(suggestion.Area)}" : suggestion.AroundPin ? " quanh điểm bạn đã chấm trên bản đồ" : "";
        var next = suggestion.HasPlan ? "Muốn cho món nào vào lịch thì nhắn mình ngày và bữa nhé." : "Muốn lập lịch từ các món này hay đổi món khác cứ nhắn mình nhé.";
        return FillSlots($"Mình gợi ý vài món{near} nhé: {{dishes}} {next}", suggestion);
    }

    private static string WithCap(string template, AgentDishSuggestion suggestion) =>
        suggestion.PerMealCap is { } cap ? template.Replace("{perMealCap}", AgentReplyBuilder.Money(cap), StringComparison.Ordinal) : template;

    /// <summary>
    /// The prompt promises that a dish's address is added when the model leaves out {addressN}, because the user must know where to go
    /// (Round 3, AG-62 showed a suggestion with no address). It goes right after that dish's restaurant slot.
    /// </summary>
    private static string WithAddresses(string template, AgentDishSuggestion suggestion)
    {
        for (var index = 0; index < suggestion.Dishes.Length; index++)
        {
            var number = index + 1;
            if (suggestion.Dishes[index].Address is null || template.Contains($"{{address{number}}}", StringComparison.Ordinal)) continue;
            var restaurant = $"{{restaurant{number}}}";
            var at = template.IndexOf(restaurant, StringComparison.Ordinal);
            if (at >= 0) template = template.Insert(at + restaurant.Length, $" ({{address{number}}})");
        }
        return template;
    }

    // Backend điền giá kèm đơn vị, nên bỏ đơn vị model viết thêm để không thành "45.000 đồng đồng".
    // Ô model viết có dấu cách ("{ name1 }") được đưa về dạng chuẩn trước, để không lộ ô trống cho người dùng.
    private static string Template(string? reply) => PriceUnit.Replace(LooseSlot.Replace((reply ?? "").Trim(), "{${field}${dish}}"), "$1");
    private static readonly Regex LooseSlot = new(@"\{\s*(?<field>name|restaurant|price|address|meals)\s*(?<dish>\d{1,2})\s*\}", RegexOptions.CultureInvariant);

    private static string Named(Dish dish, bool mealAsked) =>
        AgentReplyBuilder.Safe(dish.Name) + (!mealAsked && Meals(dish) is { } meals ? $" (hợp {meals})" : "");


    /// <summary>The meals a dish is tagged for, in words; null when it has no such tag or fits every main meal, so there is nothing to warn about.</summary>
    private static string? Meals(Dish dish)
    {
        // STEP-01: Prepare tagged from the dish's meal-time tags.
        var tagged = dish.DishTags.Where(tag => tag.Tag?.TagType == TagType.MealTime).Select(tag => tag.Tag.Code).ToArray();
        // STEP-02: Return null early when nothing limits the dish to some meals.
        if (tagged.Length == 0 || MainMeals.All(tagged.Contains)) return null;
        // STEP-03: Return the labels in meal order.
        return string.Join(", ", UseCases.Validators.Agent.AgentStateValidator.Meals.Where(tagged.Contains).Select(AgentReplyBuilder.Meal));
    }

    private static string Normalize(string text)
    {
        var plain = new string(text.Normalize(NormalizationForm.FormD)
            .Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark).ToArray())
            .Normalize(NormalizationForm.FormC).ToLowerInvariant().Replace('đ', 'd');
        return Regex.Replace(Regex.Replace(plain, @"[^a-z0-9 ]+", " "), @"\s+", " ").Trim();
    }
}
