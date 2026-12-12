using ANGI.Application.Common.Models.Agent;
using ANGI.Application.Services.Agent.Conversation;
using ANGI.Domain.Entities;
using ANGI.Domain.Enums;
using FluentAssertions;

namespace ANGI.UnitTests.Application.Services.Agent.Conversation;

/// <summary>Verifies how the backend words a dish idea and fills the slots of the model's sentence.</summary>
public sealed class AgentDishSuggestionPolicyTests
{
    // TEST-01: Generic phrases are not catalog names, whereas a real dish name is.
    /// <summary>"một món ăn" used to reach the catalog and come back as "not found".</summary>
    [Theory]
    [InlineData("món ăn bất kì", true)]
    [InlineData("một món ăn", true)]
    [InlineData("Phở Gà", false)]
    [InlineData("", false)]
    public void IsGenericName_ReturnsExpected(string name, bool expected) =>
        // STEP-01: Assert AgentDishSuggestionPolicy.IsGenericName() is expected.
        AgentDishSuggestionPolicy.IsGenericName(name).Should().Be(expected);

    // TEST-02: One dish states its restaurant, price and address; several become a list; none gets the fixed line; a pin is mentioned.
    /// <summary>Every fact in the reply comes from the catalog entity.</summary>
    [Fact]
    public void Reply_StatesBackendFacts()
    {
        // STEP-01: Create dish as Dish and create other as Dish.
        var dish = new Dish { Name = "Bún Chả", Price = 45000, Restaurant = new Domain.Entities.Restaurant { Name = "Quán A", AddressLine = "1 Hàng Mành" } };
        var other = new Dish { Name = "Phở Gà", Price = 50000, Restaurant = new Domain.Entities.Restaurant { Name = "Quán B", AddressLine = "2 Lý Quốc Sư" } };

        // STEP-02: Assert AgentDishSuggestionPolicy.Reply() contains the expected text and AgentDishSuggestionPolicy.Reply() is NothingFound.
        AgentDishSuggestionPolicy.Reply([dish], aroundPin: false).Should().Contain("Bún Chả ở Quán A").And.Contain("45.000 đồng").And.Contain("1 Hàng Mành").And.NotContain("bản đồ");
        AgentDishSuggestionPolicy.Reply([dish], aroundPin: true).Should().Contain("quanh điểm bạn đã chấm trên bản đồ");
        AgentDishSuggestionPolicy.Reply([dish, other], aroundPin: false).Should().Contain("- Bún Chả ở Quán A").And.Contain("- Phở Gà ở Quán B");
        AgentDishSuggestionPolicy.Reply([], aroundPin: false).Should().Be(AgentDishSuggestionPolicy.NothingFound);
        // STEP-03: Assert the taste opening appears only when ranked by taste, for one dish and for several.
        AgentDishSuggestionPolicy.Reply([dish], aroundPin: false, personalized: true).Should().StartWith("Theo khẩu vị của bạn, mình gợi ý Bún Chả");
        AgentDishSuggestionPolicy.Reply([dish, other], aroundPin: false, personalized: true).Should().StartWith("Theo khẩu vị của bạn, mình gợi ý vài món");
        AgentDishSuggestionPolicy.Reply([], aroundPin: false, personalized: true).Should().Be(AgentDishSuggestionPolicy.NothingFound);
    }

    // TEST-03: The packed suggestion carries each dish's facts, the ranking, the pin and the same fixed reply as before; a dish with no address has none, and no dish gives the fixed line.
    /// <summary>The model and the fixed reply must state the same facts.</summary>
    [Fact]
    public void Suggestion_CarriesFactsAndFixedReply()
    {
        // STEP-01: Create dish as Dish and bare as Dish.
        var dish = new Dish { Name = "Bún Chả", Price = 45000, Restaurant = new Domain.Entities.Restaurant { Name = "Quán A", AddressLine = "1 Hàng Mành" } };
        var bare = new Dish { Name = "Phở Gà", Price = 50000, Restaurant = new Domain.Entities.Restaurant { Name = "Quán B", AddressLine = " " } };

        // STEP-02: Prepare suggestion through AgentDishSuggestionPolicy.Suggestion.
        var suggestion = AgentDishSuggestionPolicy.Suggestion([dish, bare], aroundPin: true, personalized: true);

        // STEP-03: Assert the dishes, flags and fixed replies.
        suggestion.Dishes.Should().Equal(new AgentSuggestedDish("Bún Chả", "Quán A", 45000, "1 Hàng Mành", Hours: "chưa khai giờ mở cửa"), new AgentSuggestedDish("Phở Gà", "Quán B", 50000, null, Hours: "chưa khai giờ mở cửa"));
        suggestion.Personalized.Should().BeTrue();
        suggestion.AroundPin.Should().BeTrue();
        suggestion.FixedReply.Should().Be(AgentDishSuggestionPolicy.Reply([dish, bare], aroundPin: true, personalized: true));
        AgentDishSuggestionPolicy.Suggestion([], false, false).FixedReply.Should().Be(AgentDishSuggestionPolicy.NothingFound);
    }

    // TEST-04: The fixed reply invites adding the dish only over a plan, in one form for one dish and for several, and the packed suggestion carries the same flag.
    /// <summary>Keeps the fallback as useful as the model's wording.</summary>
    [Fact]
    public void Reply_OverPlan_InvitesAdding()
    {
        // STEP-01: Create dish as Dish.
        var dish = new Dish { Name = "Bún Chả", Price = 45000, Restaurant = new Domain.Entities.Restaurant { Name = "Quán A" } };
        const string invitation = "Muốn cho vào lịch thì nhắn mình ngày và bữa nhé.";

        // STEP-02: Assert the replies and the packed flag.
        AgentDishSuggestionPolicy.Reply([dish], false, hasPlan: true).Should().EndWith(invitation);
        AgentDishSuggestionPolicy.Reply([dish, dish], false, hasPlan: true).Should().EndWith(invitation);
        AgentDishSuggestionPolicy.Reply([dish], false).Should().NotContain(invitation);
        AgentDishSuggestionPolicy.Reply([], false, hasPlan: true).Should().Be(AgentDishSuggestionPolicy.NothingFound);
        AgentDishSuggestionPolicy.Suggestion([dish], false, false, hasPlan: true).HasPlan.Should().BeTrue();
    }

    // TEST-05: The fixed reply names the place searched and the place not found, states meals unless a meal was asked for, and gives every dish its address; the packed facts match.
    /// <summary>The fallback must not be less clear than the model's wording.</summary>
    [Fact]
    public void Reply_StatesAreaMealsAndAddress()
    {
        // STEP-01: Create breakfast as a dish tagged for one meal, and other as a dish tagged for every main meal.
        static DishTag Meal(string code) => new() { Tag = new Tag { Code = code, TagType = TagType.MealTime } };
        var breakfast = new Dish { Name = "Bún Chả", Price = 45000, Restaurant = new Domain.Entities.Restaurant { Name = "Quán A", AddressLine = "1 Hàng Mành" }, DishTags = [Meal("breakfast")] };
        var anyMeal = new Dish { Name = "Phở Gà", Price = 50000, Restaurant = new Domain.Entities.Restaurant { Name = "Quán B", AddressLine = "2 Lý Quốc Sư" }, DishTags = [Meal("breakfast"), Meal("lunch"), Meal("dinner")] };

        // STEP-02: Assert the wording for an area, a place not found, meals and addresses.
        AgentDishSuggestionPolicy.Reply([breakfast], false, area: "Cầu Giấy").Should().Contain("Bún Chả (hợp bữa sáng) ở Quán A quanh Cầu Giấy").And.Contain("Địa chỉ: 1 Hàng Mành");
        AgentDishSuggestionPolicy.Reply([breakfast], false, mealAsked: true).Should().NotContain("hợp bữa");
        AgentDishSuggestionPolicy.Reply([breakfast, anyMeal], false).Should().Contain("Địa chỉ: 1 Hàng Mành").And.Contain("Địa chỉ: 2 Lý Quốc Sư").And.Contain("- Phở Gà ở Quán B");

        // STEP-03: Assert the packed facts carry the same meals, area and missing place.
        var packed = AgentDishSuggestionPolicy.Suggestion([breakfast, anyMeal], false, false, area: "Cầu Giấy", areaNotFound: null);
        packed.Dishes[0].Meals.Should().Be("bữa sáng");
        packed.Dishes[1].Meals.Should().BeNull();
        packed.Area.Should().Be("Cầu Giấy");
        AgentDishSuggestionPolicy.Suggestion([breakfast], false, false, mealAsked: true).Dishes[0].Meals.Should().BeNull();
    }

    private static readonly AgentDishSuggestion One = new([new("Bún Chả", "Quán A", 45000, "1 Hàng Mành")], false, false, "Mình gợi ý Bún Chả.");
    private static readonly AgentDishSuggestion Two = new([new("Bún Chả", "Quán A", 45000, null), new("Phở Gà", "Quán B", 50000, null)], false, false, "Mình gợi ý vài món.");

    /// <summary>Builds a turn whose only trusted facts are the suggestion's own.</summary>
    private static AgentContext Context(AgentDishSuggestion suggestion)
    {
        var context = AgentTestData.Context();
        context.Request.Content = "gợi ý món ăn";
        context.State = new AgentState();
        context.DishSuggestion = suggestion;
        return context;
    }

    // TEST-06: A suggestion by meal: the model's {dishes} becomes the list under each meal's label, and Cheapest sums the cheapest dish of each meal so the reply can
    // say whether an amount covers them ("100k có ăn được cả sáng và tối không"). A meal with no dish leaves no total.
    /// <summary>{dishes} lists by meal; Cheapest is the sum of each meal's cheapest dish.</summary>
    [Fact]
    public void ByMealSuggestion_ListsByMeal_AndSumsCheapest()
    {
        // STEP-01: Breakfast with two dishes, dinner with one.
        var breakfast = new AgentDishSuggestion([new("Phở Bò", "Phở Hùng", 65000, null), new("Xôi", "Xôi Yến", 30000, null)], false, false, "");
        var dinner = new AgentDishSuggestion([new("Bún Chả", "Quán B", 45000, null)], false, false, "");
        var both = AgentDishSuggestionPolicy.ByMeal([("breakfast", breakfast), ("dinner", dinner)]);

        // STEP-02: The model's words stay, the list is grouped by meal.
        AgentDishSuggestionPolicy.FillSlots("Được nhé: {dishes}", both).Should().Be(
            "Được nhé:\nBữa sáng:\n- Phở Bò ở Phở Hùng, khoảng 65.000 đồng\n- Xôi ở Xôi Yến, khoảng 30.000 đồng\n\nBữa tối:\n- Bún Chả ở Quán B, khoảng 45.000 đồng");

        // STEP-03: The cheapest of each meal and their sum; none when a meal found nothing.
        var cheapest = AgentDishSuggestionPolicy.Cheapest(both)!.Value;
        cheapest.Meals.Should().Equal(("breakfast", 30000m), ("dinner", 45000m));
        cheapest.Total.Should().Be(75000m);
        var empty = new AgentDishSuggestion([], false, false, "");
        AgentDishSuggestionPolicy.Cheapest(AgentDishSuggestionPolicy.ByMeal([("breakfast", breakfast), ("dinner", empty)])).Should().BeNull();
    }

    // TEST-07: Slots the model wrote with spaces ("{ name1 }") are filled like the plain ones, so the user never sees an empty slot.
    /// <summary>"{ name1 } — { restaurant1 }" is filled, never shown as written.</summary>
    [Fact]
    public void FillSlots_SlotsWithSpaces_AreFilled()
    {
        // STEP-01: Prepare suggestion.
        var suggestion = new AgentDishSuggestion([new("Phở Bò", "Phở Hùng", 65000, "12 Lĩnh Nam")], false, false, "");

        // STEP-02: Assert the result of AgentDishSuggestionPolicy.FillSlots.
        AgentDishSuggestionPolicy.FillSlots("{ name1 } — { restaurant1 }, khoảng { price1 } đồng", suggestion)
            .Should().Be("Phở Bò — Phở Hùng (12 Lĩnh Nam), khoảng 65.000 đồng");
    }

    // TEST-08: A {perMealCap} the model wrote is filled with the per-meal share of the trip budget the search used.
    /// <summary>"mỗi bữa sẽ có khoảng {perMealCap} đồng" never reaches the user unfilled.</summary>
    [Fact]
    public void FillSlots_PerMealCap_IsFilled()
    {
        // STEP-01: Prepare suggestion.
        var suggestion = new AgentDishSuggestion([new("Phở Bò", "Phở Hùng", 65000, null)], false, false, "") { PerMealCap = 222000 };

        // STEP-02: Assert the result of AgentDishSuggestionPolicy.FillSlots.
        AgentDishSuggestionPolicy.FillSlots("Mỗi bữa sẽ có khoảng {perMealCap} đồng.", suggestion).Should().Be("Mỗi bữa sẽ có khoảng 222.000 đồng.");
    }

    // TEST-09: A reply that leaves out {addressN} gets the address after that dish's restaurant; a dish without an address and a reply that has the slot stay as written.
    /// <summary>Keeps the prompt's promise that the user always learns where to go (Round 3, AG-62).</summary>
    [Fact]
    public void FillSlots_MissingAddress_IsAddedAfterRestaurant()
    {
        // STEP-01: Pack two dishes, one with an address and one without.
        var suggestion = new AgentDishSuggestion([new("Phở Bò", "Phở Hùng", 65000, "12 Lĩnh Nam"), new("Bún Chả", "Quán B", 45000, null)], false, false, "");

        // STEP-02: Assert the address is added only where it is missing and known, in the list several dishes always become.
        AgentDishSuggestionPolicy.FillSlots("Bạn thử {name1} ở {restaurant1}, khoảng {price1}; hoặc {name2} ở {restaurant2}.", suggestion)
            .Should().Be("Bạn thử:\n- Phở Bò ở Phở Hùng (12 Lĩnh Nam), khoảng 65.000 đồng\n- Bún Chả ở Quán B, khoảng 45.000 đồng");
        var one = suggestion with { Dishes = suggestion.Dishes[..1] };
        AgentDishSuggestionPolicy.FillSlots("{name1} ở {restaurant1}, {address1}.", one).Should().Be("Phở Bò ở Phở Hùng, 12 Lĩnh Nam.");
        AgentDishSuggestionPolicy.FillSlots("Bạn thử {name1} ở {restaurant1}, khoảng {price1} nhé.", one).Should().Be("Bạn thử Phở Bò ở Phở Hùng (12 Lĩnh Nam), khoảng 65.000 đồng nhé.");
    }

    // TEST-10: Several dishes are one line each starting with "- ", from the {dishes} slot or from the dishes' own slots joined on one line, so the chat shows a
    // list; the model's opening and closing words stay. Dishes joined by ";" in one block are laid out as lines.
    /// <summary>The list is laid out from the facts; no word of the model is replaced.</summary>
    [Fact]
    public void FillSlots_SeveralDishes_AreOneLineEach()
    {
        // STEP-01: Prepare suggestion.
        var suggestion = new AgentDishSuggestion([new("Phở Bò", "Phở Hùng", 65000, "12 Lĩnh Nam"), new("Bún Chả", "Quán B", 45000, null)], false, false, "");

        // STEP-02: Assert the result of AgentDishSuggestionPolicy.FillSlots.
        AgentDishSuggestionPolicy.FillSlots("Mình tìm được vài quán quanh đó nè: {dishes} Muốn món khác cứ nhắn mình nhé.", suggestion)
            .Should().Be("Mình tìm được vài quán quanh đó nè:\n- Phở Bò ở Phở Hùng (12 Lĩnh Nam), khoảng 65.000 đồng\n- Bún Chả ở Quán B, khoảng 45.000 đồng\nMuốn món khác cứ nhắn mình nhé.");
        AgentDishSuggestionPolicy.FillSlots("Quanh Bạch Mai nhé. Bạn thử {name1} ở {restaurant1}, khoảng {price1} ({address1}); {name2} ở {restaurant2}, khoảng {price2}. Muốn đổi cứ nhắn.", suggestion)
            .Should().Be("Quanh Bạch Mai nhé. Bạn thử:\n- Phở Bò ở Phở Hùng (12 Lĩnh Nam), khoảng 65.000 đồng\n- Bún Chả ở Quán B, khoảng 45.000 đồng\nMuốn đổi cứ nhắn.");
    }

    // TEST-11: A broad suggestion is shown by basis under labels the backend writes: the user's taste, the community's likes,
    // then the dishes the model named from common knowledge, those on ANGI with their catalog facts and the others for reference only.
    /// <summary>The model writes only the opening, {dishes} and the closing; every label, fact and note comes from the backend.</summary>
    [Fact]
    public void FillSlots_MixedSuggestion_GroupsDishesByBasis()
    {
        // STEP-01: Prepare suggestion.
        var suggestion = new AgentDishSuggestion([
            new("Bún Chả", "Quán A", 45000, null, DishId: 1, Basis: AgentSuggestionBasis.Personalized),
            new("Phở Gà", "Quán B", 50000, null, DishId: 2, Basis: AgentSuggestionBasis.Community),
            new("Chả Cá", "Quán C", 120000, null, DishId: 3, Basis: AgentSuggestionBasis.AiKnowledge, Note: "cá nướng nghệ nổi tiếng")], true, false, "")
        { Mixed = true, AiOnly = [new("Bún thang", "món cầu kỳ của Hà Nội xưa"), new("Phở gà", "món sáng quen thuộc", OnAngi: true)] };

        // STEP-02: Run FillSlots and keep reply.
        var reply = AgentDishSuggestionPolicy.FillSlots("Hà Nội có nhiều món ngon nè: {dishes} Bạn muốn lập lịch từ các món này không?", suggestion);

        // STEP-03: Prepare NL.
        const string NL = "\n";
        // STEP-04: Assert reply and the result of AgentDishSuggestionPolicy.FillSlots.
        reply.Should().Be("Hà Nội có nhiều món ngon nè:" + NL +
            AgentDishSuggestionPolicy.PersonalizedLabel + NL + "- Bún Chả ở Quán A, khoảng 45.000 đồng" + NL + NL +
            AgentDishSuggestionPolicy.CommunityLabel + NL + "- Phở Gà ở Quán B, khoảng 50.000 đồng" + NL + NL +
            AgentDishSuggestionPolicy.AiLabel + NL + "- Chả Cá ở Quán C, khoảng 120.000 đồng (cá nướng nghệ nổi tiếng; có trên ANGI)" + NL +
            "- Bún thang: món cầu kỳ của Hà Nội xưa (chưa có trên ANGI, chỉ để tham khảo)" + NL + "- Phở gà: món sáng quen thuộc (có trên ANGI, xem ở trên)" + NL +
            "Bạn muốn lập lịch từ các món này không?");
        // With no taste profile there is no taste group: a note says why instead of an empty label.
        AgentDishSuggestionPolicy.FillSlots("{dishes}", suggestion with { Dishes = [suggestion.Dishes[1]], AiOnly = [], NoTasteProfile = true })
            .Should().Be(AgentDishSuggestionPolicy.NoTasteNote + NL + NL + AgentDishSuggestionPolicy.CommunityLabel + NL + "- Phở Gà ở Quán B, khoảng 50.000 đồng");
        // A user with a profile whose taste ranking failed (reco error) gets no taste group and no note that would say they have no profile.
        AgentDishSuggestionPolicy.FillSlots("{dishes}", suggestion with { Dishes = [suggestion.Dishes[1]], AiOnly = [] })
            .Should().Be(AgentDishSuggestionPolicy.CommunityLabel + NL + "- Phở Gà ở Quán B, khoảng 50.000 đồng");
    }

    // TEST-12: A province ANGI has no restaurant in shows only the AI group, marked as not on ANGI, with no empty group or taste note.
    /// <summary>A province without data shows only the AI group, marked as not on ANGI.</summary>
    [Fact]
    public void FillSlots_NoDataProvince_ShowsOnlyAiGroup()
    {
        // STEP-01: Prepare suggestion.
        var suggestion = new AgentDishSuggestion([], false, false, "", AreaNotFound: "Hưng Yên")
            { Mixed = true, AiWanted = true, Province = "Hưng Yên", AiOnly = [new("Nhãn lồng", "đặc sản nổi tiếng của Hưng Yên"), new("Chả gà Tiểu Quan", "chả gà giã tay")] };

        // STEP-02: Assert the result of AgentDishSuggestionPolicy.FillSlots.
        AgentDishSuggestionPolicy.FillSlots("ANGI chưa có quán ở Hưng Yên, nhưng nơi này nổi tiếng với: {dishes} Bạn muốn tìm ở Hà Nội không?", suggestion)
            .Should().Be("ANGI chưa có quán ở Hưng Yên, nhưng nơi này nổi tiếng với:\n" + AgentDishSuggestionPolicy.AiLabel +
                "\n- Nhãn lồng: đặc sản nổi tiếng của Hưng Yên (chưa có trên ANGI, chỉ để tham khảo)\n- Chả gà Tiểu Quan: chả gà giã tay (chưa có trên ANGI, chỉ để tham khảo)\nBạn muốn tìm ở Hà Nội không?");
    }

    // TEST-13: Dishes with no taste ranking and no community backing are listed under their own label after the community group.
    /// <summary>The catalog group has its own label and never borrows the community's.</summary>
    [Fact]
    public void FillSlots_CatalogDishes_ShowUnderTheirOwnLabel()
    {
        // STEP-01: Prepare a mixed suggestion with one community dish and one catalog dish.
        var suggestion = new AgentDishSuggestion([new("Phở bò", "Quán A", 50000, null, Basis: AgentSuggestionBasis.Community),
            new("Bún chả", "Quán B", 45000, null, Basis: AgentSuggestionBasis.Catalog)], false, false, "") { Mixed = true };

        // STEP-02: Fill the list into a reply.
        var reply = AgentDishSuggestionPolicy.FillSlots("Mình gợi ý nhé: {dishes}", suggestion);

        // STEP-03: Assert each group's label and that the catalog group follows the community group.
        reply.Should().Contain($"{AgentDishSuggestionPolicy.CommunityLabel}\n- Phở bò ở Quán A, khoảng 50.000 đồng")
            .And.Contain($"{AgentDishSuggestionPolicy.CatalogLabel}\n- Bún chả ở Quán B, khoảng 45.000 đồng");
        reply.IndexOf(AgentDishSuggestionPolicy.CatalogLabel, StringComparison.Ordinal).Should().BeGreaterThan(reply.IndexOf(AgentDishSuggestionPolicy.CommunityLabel, StringComparison.Ordinal));
    }

    // TEST-14: A specialty suggestion is one list under the specialty label, whatever each dish's basis: each line starts with its specialty and ends with
    // what backs the dish, and a dish with nothing behind it has no mark; the specialties ANGI lacks follow under their own label.
    /// <summary>Specialties are never split into taste, community and catalog groups.</summary>
    [Fact]
    public void FillSlots_Specialties_OneListWithMarks()
    {
        // STEP-01: Prepare a specialty suggestion with a liked dish that fits the taste, a dish with no backing, and a name ANGI lacks.
        var suggestion = new AgentDishSuggestion([
            new("Phở bò chín", "Phở Thúy", 45000, null, Basis: AgentSuggestionBasis.Community, Specialty: "Phở", Marks: "👍 2 lượt thích · 🎯 hợp khẩu vị của bạn"),
            new("Bún chả chấm", "Yến Bún Chả", 45000, null, Basis: AgentSuggestionBasis.Catalog, Specialty: "Bún chả")], true, false, "")
            { Mixed = true, Specialty = true, AiOnly = [new("Bún thang", "Bún nước thanh")] };

        // STEP-02: Fill the list into a reply.
        var reply = AgentDishSuggestionPolicy.FillSlots("Đặc sản nè: {dishes}", suggestion);

        // STEP-03: Assert the single list, each line's specialty and mark, no basis group and the AI names after it.
        reply.Should().Contain($"{AgentDishSuggestionPolicy.SpecialtyLabel}\n- Phở: Phở bò chín ở Phở Thúy, khoảng 45.000 đồng (👍 2 lượt thích · 🎯 hợp khẩu vị của bạn)" +
            "\n- Bún chả: Bún chả chấm ở Yến Bún Chả, khoảng 45.000 đồng\n\n" + AgentDishSuggestionPolicy.SpecialtyAiLabel);
        reply.Should().NotContain(AgentDishSuggestionPolicy.PersonalizedLabel).And.NotContain(AgentDishSuggestionPolicy.CommunityLabel)
            .And.NotContain(AgentDishSuggestionPolicy.CatalogLabel);
    }
}
