using System.Text.Json;
using ANGI.Application.Common.Exceptions;
using ANGI.Application.Common.Interfaces.Repositories.Agent;
using ANGI.Application.Common.Interfaces.Repositories.Discovery;
using ANGI.Application.Common.Interfaces.Services;
using ANGI.Application.Common.Interfaces.Services.Agent;
using ANGI.Application.Common.Interfaces.Services.Recommendation;
using ANGI.Application.Common.Models.Agent;
using ANGI.Application.Common.Models.Discovery;
using ANGI.Application.Common.Models.Recommendation;
using ANGI.Application.Services.Agent;
using ANGI.Application.Services.Agent.Conversation;
using ANGI.Application.Services.Agent.Places;
using ANGI.Domain.Entities;
using FluentAssertions;
using Moq;
using ANGI.Domain.Enums;
using ANGI.Application.Services.Agent.Constraints;

namespace ANGI.UnitTests.Application.Services.Agent;

/// <summary>Verifies tool allowlisting, trusted identity, filtering, reco-result validation and ordering dishes around a named place.</summary>
public sealed class AgentToolExecutorTests
{
    // TEST-01: A generic phrase is not looked up as a dish, because "không tìm thấy món ăn bất kì" answers nothing the user asked.
    /// <summary>Sends the model to suggest_dish instead of the catalog.</summary>
    [Fact]
    public async Task ExecuteAsync_GenericName_AsksForSuggestion()
    {
        // STEP-01: Create fixture through AgentTestData.Validator, get context from AgentTestData.Context, create tools as AgentToolExecutor and 1 more.
        var fixture = AgentTestData.Validator();
        var context = AgentTestData.Context();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var call = new AgentToolCall("s", "search_catalog", JsonSerializer.SerializeToElement(new AgentCatalogInput("dish", "món ăn bất kì"), AgentJson.Options));

        // STEP-02: Run tools.ExecuteAsync with context and call and keep result.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert result.status is "invalid_arguments" and context.ToolNotice is null.
        result.GetProperty("status").GetString().Should().Be("invalid_arguments");
        context.ToolNotice.Should().BeNull();
    }

    // TEST-02: A state the validator rejects (a meal slot without its day) goes back to the model as a tool error, so the turn
    // continues and the model can ask which day, instead of ending with the previous, often empty, reply.
    /// <summary>Returns invalid_arguments naming the rule and keeps the turn's state.</summary>
    [Fact]
    public async Task ExecuteAsync_RecommendationWithInvalidState_ReturnsErrorToModel()
    {
        // STEP-01: Run ExecuteAsync and keep fixture, context and before.
        var fixture = AgentTestData.Validator();
        var context = AgentTestData.Context();
        var before = context.State;
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var invalid = before with { MealRequests = [new AgentMealRequest(null, "lunch", "Bánh Cuốn Chay Nấm Hương", null, [])] };
        var result = await tools.ExecuteAsync(context, Call(Input() with { State = invalid }), CancellationToken.None);

        // STEP-02: Assert the result of result.GetProperty and context.State.
        result.GetProperty("status").GetString().Should().Be("invalid_arguments");
        result.GetProperty("warnings")[0].GetString().Should().Contain("MealRequests").And.Contain("dayNumber");
        context.State.Should().BeSameAs(before);
    }

    // TEST-03: Starter buttons carry their whole meaning: the backend fixes the tool and every argument, so nothing is left for the model to guess.
    /// <summary>plan_trip plans the whole trip with three meals; suggest_lunch caps lunch at the trip budget shared over every meal.</summary>
    [Fact]
    public async Task StarterCallAsync_FixesToolAndArguments()
    {
        // STEP-01: Prepare fixture, tools and context.
        var fixture = AgentTestData.Validator();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var context = AgentTestData.Context();
        context.State = context.State with { BudgetAmount = 600000 };

        // STEP-02: Run StarterCallAsync and keep plan, lunch and chat.
        context.Request.Command = "plan_trip";
        var plan = await tools.StarterCallAsync(context, CancellationToken.None);
        context.Request.Command = "suggest_lunch";
        var lunch = await tools.StarterCallAsync(context, CancellationToken.None);
        context.Request.Command = "chat";
        var chat = await tools.StarterCallAsync(context, CancellationToken.None);

        // STEP-03: Assert plan!.Name, the result of plan.Arguments.GetProperty and context.State.MealSlots.
        plan!.Name.Should().Be("get_recommendation");
        plan.Arguments.GetProperty("scope").GetString().Should().Be("full");
        context.State.MealSlots.Should().Equal("breakfast", "lunch", "dinner");
        lunch!.Name.Should().Be("suggest_dish");
        lunch.Arguments.GetProperty("mealSlot").GetString().Should().Be("lunch");
        // 600.000 đồng cho 2 ngày x 3 bữa = 100.000 đồng mỗi bữa.
        lunch.Arguments.GetProperty("maxPrice").GetDecimal().Should().Be(100000);
        chat.Should().BeNull();
    }

    // TEST-04: Every starter call passes the same strict tool schema the model's calls pass, so no starter sends backend-owned fields the schema
    // refuses ("Cấu trúc tham số công cụ không hợp lệ").
    /// <summary>Checks each starter's arguments against the tool schema checked at the top of ExecuteAsync.</summary>
    [Theory]
    [InlineData("plan_trip")]
    [InlineData("suggest_lunch")]
    public async Task StarterCallAsync_ArgumentsPassToolSchema(string command)
    {
        // STEP-01: Prepare fixture, tools and context and stub GetTagsAsync.
        var fixture = AgentTestData.Validator();
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var context = AgentTestData.Context();
        // State với các trường backend tự quản, như sau vài lượt chat thật.
        context.State = context.State with { Preferences = new() { Initialized = true }, OfferedDishes = [new(1, "Phở", 2, "Quán A")] };
        context.Request.Command = command;

        // STEP-02: Run StarterCallAsync and keep call.
        var call = await tools.StarterCallAsync(context, CancellationToken.None);

        // STEP-03: Assert the result of AgentLlmSchema.IsValid.
        AgentLlmSchema.IsValid(call!.Arguments, AgentLlmSchema.Tools[call.Name]).Should().BeTrue();
    }

    /// <summary>Tags of the production catalogue the tests below filter on.</summary>
    private static class ProdTags
    {
        private static ANGI.Domain.Entities.Tag T(short id, string code, ANGI.Domain.Enums.TagType type) => new() { Id = id, Code = code, Name = code, TagType = type };
        public static readonly ANGI.Domain.Entities.Tag Main = T(5, "local_sf_main", ANGI.Domain.Enums.TagType.Category);
        public static readonly ANGI.Domain.Entities.Tag Specialty = T(6, "local_sf_specialty", ANGI.Domain.Enums.TagType.Category);
        public static readonly ANGI.Domain.Entities.Tag Drink = T(30, "local_sf_drink", ANGI.Domain.Enums.TagType.Category);
        public static readonly ANGI.Domain.Entities.Tag Rice = T(31, "form.mon_com_va_ngu_coc", ANGI.Domain.Enums.TagType.Category);
        public static readonly ANGI.Domain.Entities.Tag Noodle = T(32, "form.mon_soi", ANGI.Domain.Enums.TagType.Category);
        public static readonly ANGI.Domain.Entities.Tag Starter = T(40, "role.khai_vi", ANGI.Domain.Enums.TagType.MealRole);
        public static readonly ANGI.Domain.Entities.Tag DrinkRole = T(41, "role.do_uong", ANGI.Domain.Enums.TagType.MealRole);
        public static readonly ANGI.Domain.Entities.Tag Beef = T(50, "beef", ANGI.Domain.Enums.TagType.Ingredient);
        public static readonly ANGI.Domain.Entities.Tag Chicken = T(51, "ingredient.thit_ga", ANGI.Domain.Enums.TagType.Ingredient);
        public static readonly ANGI.Domain.Entities.Tag[] All = [Main, Specialty, Drink, Rice, Noodle, Starter, DrinkRole, Beef, Chicken];
    }

    private static readonly ANGI.Domain.Entities.Dish[] ProdDishes =
    [
        Named(1, "Phở bò", ProdTags.Main, ProdTags.Noodle, ProdTags.Beef),
        Named(2, "Cơm gà", ProdTags.Main, ProdTags.Rice, ProdTags.Chicken),
        Named(3, "Cơm trắng", ProdTags.Rice),
        Named(4, "Nem khai vị", ProdTags.Starter),
        Named(5, "Trà đào", ProdTags.Drink)
    ];

    /// <summary>Runs suggest_dish over the production-shaped dishes, returning the names found and the SQL filter.</summary>
    /// <param name="dishes">The catalog to search; the production-shaped dishes when null.</param>
    private static async Task<(string?[] Names, DishCandidateFilter Filter)> SuggestProd(short[] tagIds, string? nameQuery = null, string? mealSlot = null, ANGI.Domain.Entities.Dish[]? dishes = null)
    {
        dishes ??= ProdDishes;
        var fixture = AgentTestData.Validator(dishes);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        DishCandidateFilter? seen = null;
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<DishCandidateFilter, int, CancellationToken>((filter, _, _) => seen = filter).ReturnsAsync(dishes.Select(dish => dish.Id).ToArray());
        var context = AgentTestData.Context();
        context.State = new AgentState();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(MealSlot: mealSlot, TagIds: tagIds, ExcludeTagIds: [], TasteTargets: [], Count: 10, NameQuery: nameQuery), AgentJson.Options));
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);
        return (result.GetProperty("dishes").EnumerateArray().Select(dish => dish.GetProperty("name").GetString()).ToArray(), seen!);
    }

    // TEST-05: Starters and other side roles carry no main-dish tag on production, so the main-dish default must give way to them.
    /// <summary>A side role finds its dishes; a role tag beside a named dish does not narrow the name search.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestSideRole_DoesNotRequireMainDish()
    {
        // STEP-01: Run the step and keep starters and tea.
        var (starters, filter) = await SuggestProd([ProdTags.Starter.Id]);
        var (tea, _) = await SuggestProd([ProdTags.DrinkRole.Id], "trà");

        // STEP-02: Assert starters, filter.TagIds and tea.
        starters.Should().Equal("Nem khai vị");
        filter.TagIds.Should().Equal(ProdTags.Starter.Id);
        tea.Should().Equal("Trà đào");
    }

    // TEST-06: Rice and noodles are meals themselves, so asking for them means their main dishes and not plain rice.
    /// <summary>A meal kind keeps the main-dish tag; a side kind replaces it.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestMealKind_KeepsMainDish()
    {
        // STEP-01: Run the step and keep rice and drinks.
        var (rice, filter) = await SuggestProd([ProdTags.Rice.Id]);
        var (drinks, _) = await SuggestProd([ProdTags.Drink.Id]);

        // STEP-02: Assert rice, filter.TagIds and drinks.
        rice.Should().Equal("Cơm gà");
        filter.TagIds.Should().BeEquivalentTo([ProdTags.Rice.Id, ProdTags.Main.Id]);
        drinks.Should().Equal("Trà đào");
    }

    // TEST-07: Most catalog drinks carry only the snack or breakfast meal tag though their restaurants are open all day, so a drink for lunch is
    // searched by business hours alone; a main dish still needs the meal's tag.
    /// <summary>Drinks for lunch drop the meal tag rule and keep lunch hours; rice for lunch keeps both.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestDrinkForMeal_KeepsHoursOnly()
    {
        // STEP-01: Run the step for drinks and for rice at lunch.
        var (_, drinks) = await SuggestProd([ProdTags.Drink.Id], mealSlot: "lunch");
        var (_, rice) = await SuggestProd([ProdTags.Rice.Id], mealSlot: "lunch");

        // STEP-02: Assert the meal rules of both filters.
        drinks.CompatibleMealTimeCode.Should().BeNull();
        drinks.OpenForMeal.Should().Be("lunch");
        rice.CompatibleMealTimeCode.Should().Be("lunch");
        AgentScopedPlanning.AnyMeal([ProdTags.DrinkRole.Id], ProdTags.All).Should().BeTrue();
        AgentScopedPlanning.AnyMeal([ProdTags.Starter.Id, ProdTags.Main.Id], ProdTags.All).Should().BeFalse();
    }

    // TEST-08: A dish has one kind and usually one meat, so two tags of one type mean either.
    /// <summary>"Cơm hoặc bún" and "bò hoặc gà" reach the catalog as alternatives, with the main dish still required.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestTagsOfOneType_MeanAlternatives()
    {
        // STEP-01: Run the step and keep kinds and meats.
        var (kinds, filter) = await SuggestProd([ProdTags.Rice.Id, ProdTags.Noodle.Id]);
        var (meats, _) = await SuggestProd([ProdTags.Beef.Id, ProdTags.Chicken.Id]);

        // STEP-02: Assert kinds, filter.TagIds and filter.TagAnyGroups.
        kinds.Should().BeEquivalentTo("Phở bò", "Cơm gà");
        filter.TagIds.Should().Equal(ProdTags.Main.Id);
        filter.TagAnyGroups.Should().ContainSingle().Which.Should().BeEquivalentTo([ProdTags.Rice.Id, ProdTags.Noodle.Id]);
        meats.Should().BeEquivalentTo("Phở bò", "Cơm gà");
    }

    // TEST-09: The specialty button runs no fixed tool call: the turn goes to the model as if the user typed its label, so it takes the specialties path of a
    // typed "món đặc trưng Hà Nội".
    /// <summary>StarterCallAsync returns null for suggest_specialty, also with the province known.</summary>
    [Fact]
    public async Task StarterCallAsync_Specialty_RunsAsChat()
    {
        // STEP-01: Prepare fixture, tools and a context with the province known.
        var fixture = AgentTestData.Validator();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(),
            picker: Mock.Of<IAgentDishPicker>());
        var context = AgentTestData.Context();
        context.Request.Command = "suggest_specialty";

        // STEP-02: Run StarterCallAsync.
        var call = await tools.StarterCallAsync(context, CancellationToken.None);

        // STEP-03: Assert no fixed call was built.
        context.State.Province.Should().NotBeNullOrWhiteSpace();
        call.Should().BeNull();
    }

    // TEST-10: The specialty button pressed before any place is known goes back to the model to ask the place, instead of listing dishes from nowhere
    // in particular.
    /// <summary>suggest_dish under the suggest_specialty command, with no province and no area, is refused with the instruction to ask.</summary>
    [Fact]
    public async Task ExecuteAsync_SpecialtyButtonWithoutPlace_AsksThePlace()
    {
        // STEP-01: Prepare a context with no province under the specialty button.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221));
        var context = AgentTestData.Context();
        context.State = new AgentState();
        context.Request.Command = "suggest_specialty";

        // STEP-02: Run the model's suggest_dish call with no place.
        var result = await PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object).ExecuteAsync(context, SuggestCall(), CancellationToken.None);

        // STEP-03: Assert it went back with the instruction to ask the place.
        result.GetProperty("status").GetString().Should().Be("invalid_arguments");
        result.GetProperty("warnings")[0].GetString().Should().Contain("tỉnh hoặc thành phố").And.Contain("clarify");
    }

    // TEST-11: Specialties the model names are found among the filtered dishes, also without the province's name ("Phở bò Hà Nội" is "Phở bò" on
    // menus), and the ones ANGI lacks are named back; the wish step no longer picks specialties from names alone. The found ones are one list under
    // the specialty label, each line led by its specialty, with no taste or community group.
    /// <summary>suggest_dish with specialties shows the found ones as one list and lists the missing ones.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestSpecialties_FindsThemOnAngi()
    {
        // STEP-01: Prepare fixture, context and tools and stub GetTagsAsync and GetCandidateIdsAsync.
        var fixture = AgentTestData.Validator(ProdDishes);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProdDishes.Select(dish => dish.Id).ToArray());
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Thành phố Hà Nội" };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], Count: 10, Mixed: true,
            Specialties: [new AgentSpecialty("Phở Hà Nội", "Món phở nổi tiếng", ["Phở bò Hà Nội"]), new AgentSpecialty("Bún thang", "Món bún cầu kỳ", [])]), AgentJson.Options));

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the result of DishNames, the result of result.GetProperty and context.DishSuggestion!.FixedReply.
        DishNames(result).Should().Equal("Phở bò");
        result.GetProperty("specialty").GetBoolean().Should().BeTrue();
        result.GetProperty("specialtiesNotOnAngi").EnumerateArray().Select(name => name.GetString()).Should().Equal("Bún thang");
        context.DishSuggestion!.FixedReply.Should().Contain($"{AgentDishSuggestionPolicy.SpecialtyLabel}\n- Phở Hà Nội: Phở bò ở").And.Contain(AgentDishSuggestionPolicy.SpecialtyAiLabel)
            .And.NotContain(AgentDishSuggestionPolicy.CommunityLabel).And.NotContain(AgentDishSuggestionPolicy.PersonalizedLabel);
    }

    // TEST-12: Without a pick step a wish cannot be applied: the list is the ordinary ranking and the result says wishApplied=false, so the reply
    // never calls those dishes specialties.
    /// <summary>suggest_dish with a wish and no picker returns dishes with wishApplied=false.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestWishWithoutPicker_IsNotApplied()
    {
        // STEP-01: Prepare fixture, context and tools and stub GetTagsAsync and GetCandidateIdsAsync.
        var fixture = AgentTestData.Validator(WishDishes);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WishDishes.Select(dish => dish.Id).ToArray());
        var context = AgentTestData.Context();
        context.State = new AgentState();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], Count: 5,
            Wish: "món đặc trưng Hà Nội"), AgentJson.Options));

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the result of DishNames and the result of result.GetProperty.
        DishNames(result).Should().HaveCount(5);
        result.GetProperty("wishApplied").GetBoolean().Should().BeFalse();
    }

    /// <summary>Six main dishes for the wish tests: ids 11-16.</summary>
    private static readonly ANGI.Domain.Entities.Dish[] WishDishes =
        Enumerable.Range(11, 6).Select(id => Named(id, $"Món {id}", ProdTags.Main)).ToArray();

    /// <summary>Runs suggest_dish with a wish over WishDishes, the picker answering as given; returns the result, the picker and the request it saw.</summary>
    private static async Task<(JsonElement Result, Mock<IAgentDishPicker> Picker, AgentDishPickRequest? Seen)> SuggestWish(AgentDishPick? pick, string? wish = "món đặc trưng Hà Nội")
    {
        var fixture = AgentTestData.Validator(WishDishes);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WishDishes.Select(dish => dish.Id).ToArray());
        AgentDishPickRequest? seen = null;
        var picker = new Mock<IAgentDishPicker>();
        picker.Setup(x => x.PickAsync(It.IsAny<AgentDishPickRequest>(), It.IsAny<CancellationToken>()))
            .Callback<AgentDishPickRequest, CancellationToken>((request, _) => seen = request).ReturnsAsync(pick);
        var context = AgentTestData.Context();
        context.State = new AgentState();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(),
            picker: picker.Object);
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], Count: 5, Wish: wish), AgentJson.Options));
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);
        return (result, picker, seen);
    }

    /// <summary>The dish names of a suggestion result, in order.</summary>
    private static string?[] DishNames(JsonElement result) => result.GetProperty("dishes").EnumerateArray().Select(dish => dish.GetProperty("name").GetString()).ToArray();

    // TEST-13: A wish is answered only with dishes the picker chose from the filtered list: ids it invented are dropped, a repeated id counts once,
    // clear matches come first, nothing that did not fit is added to fill the count, and the picks are still shown in the taste and community groups.
    /// <summary>Shows best then good picks, drops unknown and repeated ids, and reports the wish as applied.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestWish_ShowsOnlyValidPicks()
    {
        // STEP-01: Run the step and keep result.
        var (result, _, seen) = await SuggestWish(new AgentDishPick([14, 999, 12], [12, 15, 15]));

        // STEP-02: Assert seen!.Wish, the result of seen.Candidates.Select and seen.MaxPicks.
        seen!.Wish.Should().Be("món đặc trưng Hà Nội");
        seen.Candidates.Select(dish => dish.Id).Should().BeEquivalentTo([11, 12, 13, 14, 15, 16]);
        seen.MaxPicks.Should().Be(5);
        DishNames(result).Should().Equal("Món 14", "Món 12", "Món 15");
        result.GetProperty("wishApplied").GetBoolean().Should().BeTrue();
        result.GetProperty("wish").GetString().Should().Be("món đặc trưng Hà Nội");
        result.GetProperty("basis").GetString().Should().Be("mixed");
    }

    // TEST-14: When no dish fits the wish the answer is nothing found, never the plain ranking; when the pick step fails the list is ranked as
    // before and the reply is told the wish was not applied, so it cannot call those dishes specialties.
    /// <summary>An empty pick gives nothing_found with wishApplied=true; a failed pick gives the ranked list with wishApplied=false.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestWish_EmptyOrFailedPick()
    {
        // STEP-01: Run the step and keep empty and failed.
        var (empty, _, _) = await SuggestWish(new AgentDishPick([], []));
        var (failed, _, _) = await SuggestWish(null);

        // STEP-02: Assert the result of empty.GetProperty, the result of failed.GetProperty and the result of DishNames.
        empty.GetProperty("status").GetString().Should().Be("nothing_found");
        empty.GetProperty("wishApplied").GetBoolean().Should().BeTrue();
        failed.GetProperty("status").GetString().Should().Be("suggested");
        DishNames(failed).Should().HaveCount(5);
        failed.GetProperty("wishApplied").GetBoolean().Should().BeFalse();
    }

    /// <summary>Plans lunch for the 2-day test trip over WishDishes with the picker answering as given; returns the result and the tools for further calls.</summary>
    private static async Task<(JsonElement Result, AgentContext Context, AgentToolExecutor Tools, Mock<IAgentDishPicker> Picker)> PlanWish(AgentDishPick? pick, string? wish)
    {
        var fixture = AgentTestData.Validator(WishDishes);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WishDishes.Select(dish => dish.Id).ToArray());
        var picker = new Mock<IAgentDishPicker>();
        picker.Setup(x => x.PickAsync(It.IsAny<AgentDishPickRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(pick);
        var context = AgentTestData.Context();
        context.State = context.State with { MealSlots = ["lunch"] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(),
            picker: picker.Object);
        var result = await tools.ExecuteAsync(context, Call(Input() with { Wish = wish }), CancellationToken.None);
        return (result, context, tools, picker);
    }

    // TEST-15: A plan wish ("món đặc trưng Hà Nội") limits each meal to the dishes picked for it when they are enough for its days, is kept on the trip
    // for later replans, and is dropped only by an empty wish.
    /// <summary>Lunch offers only the picks; the wish stays in state for a call without one and is cleared by an empty one.</summary>
    [Fact]
    public async Task ExecuteAsync_PlanWish_LimitsMealsAndPersists()
    {
        // STEP-01: Run the step and keep result.
        var (result, context, tools, picker) = await PlanWish(new AgentDishPick([14, 999], [12]), "món đặc trưng Hà Nội");

        // STEP-02: Assert the result of result.GetProperty and context.State.PlanWish.
        result.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("dishId").GetInt32()).Should().BeEquivalentTo([14, 12]);
        result.GetProperty("wishApplied").GetBoolean().Should().BeTrue();
        result.GetProperty("wishShortMeals").ValueKind.Should().Be(JsonValueKind.Null);
        context.State.PlanWish.Should().Be("món đặc trưng Hà Nội");

        // STEP-03: Run ExecuteAsync.
        // Next turn: one day ranked again with no wish keeps the trip's wish.
        context.FirstRecommendation = null;
        await tools.ExecuteAsync(context, Call(Input() with { Scope = "day", DayNumber = 1 }), CancellationToken.None);
        // STEP-04: Assert context.State.PlanWish.
        context.State.PlanWish.Should().Be("món đặc trưng Hà Nội");
        // STEP-05: Run ExecuteAsync.
        // Next turn: the whole trip ranked with no wish means none ("không cần theo đặc trưng Hà Nội" sent none and the old wish stayed).
        context.FirstRecommendation = null;
        await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);
        // STEP-06: Assert context.State.PlanWish and verify PickAsync calls.
        context.State.PlanWish.Should().BeNull();
        picker.Verify(x => x.PickAsync(It.IsAny<AgentDishPickRequest>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    // TEST-16: Within one turn the first accepted ranking call decides earlier suggestions and the wish: a later call cannot switch the plan to
    // them.
    /// <summary>A second call of the same turn asking for offered dishes and a wish gets neither.</summary>
    [Fact]
    public async Task ExecuteAsync_SecondRankingOfTurn_KeepsFirstChoice()
    {
        // STEP-01: Run the step and keep _.
        var (_, context, tools, picker) = await PlanWish(new AgentDishPick([14], [12]), null);

        // STEP-02: Run ExecuteAsync.
        await tools.ExecuteAsync(context, Call(Input() with { FromOffered = true, Wish = "món đặc trưng Hà Nội" }), CancellationToken.None);

        // STEP-03: Assert context.State.PlanWish and context.FirstRecommendation!.FromOffered and verify PickAsync calls.
        context.State.PlanWish.Should().BeNull();
        context.FirstRecommendation!.FromOffered.Should().BeFalse();
        picker.Verify(x => x.PickAsync(It.IsAny<AgentDishPickRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // TEST-17: Too few dishes fit the wish for a meal's days: the meal keeps every dish with the fitting one first, so no day is left empty, and the
    // result names the meal for the reply.
    /// <summary>One pick for a 2-day lunch: the pick leads, other dishes stay, and lunch is in wishShortMeals.</summary>
    [Fact]
    public async Task ExecuteAsync_PlanWishShort_KeepsOtherDishesAfterPicks()
    {
        // STEP-01: Run the step and keep result.
        var (result, _, _, _) = await PlanWish(new AgentDishPick([15], []), "món đặc trưng Hà Nội");

        // STEP-02: Prepare ids.
        var ids = result.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("dishId").GetInt32()).ToArray();
        // STEP-03: Assert ids, ids[0] and the result of result.GetProperty.
        ids.Should().HaveCountGreaterThan(1);
        ids[0].Should().Be(15);
        result.GetProperty("wishShortMeals").EnumerateArray().Select(meal => meal.GetString()).Should().Equal("lunch");
    }

    // TEST-18: A request with no wish never calls the pick step, so ordinary suggestions cost no extra model call.
    /// <summary>The picker is not called and the result carries no wish fields.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestWithoutWish_SkipsPicker()
    {
        // STEP-01: Run the step and keep result.
        var (result, picker, _) = await SuggestWish(new AgentDishPick([11], []), wish: null);

        // STEP-02: Assert the result of DishNames and the result of result.GetProperty and verify PickAsync calls.
        picker.Verify(x => x.PickAsync(It.IsAny<AgentDishPickRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        DishNames(result).Should().NotBeEmpty(); // a broad request is now shown in groups (conversation 193), one restaurant capped per group
        result.GetProperty("wishApplied").ValueKind.Should().Be(JsonValueKind.Null);
        result.GetProperty("wish").ValueKind.Should().Be(JsonValueKind.Null);
    }

    // TEST-19: A planned meal follows the same rules as a suggestion.
    /// <summary>A starter search for lunch drops the main-dish tag; a rice search keeps it.</summary>
    [Theory]
    [InlineData(40, false)]
    [InlineData(31, true)]
    public async Task ExecuteAsync_PlanWithKindTag_AppliesMainDishRule(short tagId, bool needsMain)
    {
        // STEP-01: Prepare fixture, seen and context and stub GetTagsAsync and GetCandidateIdsAsync.
        var fixture = AgentTestData.Validator(ProdDishes);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        DishCandidateFilter? seen = null;
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<DishCandidateFilter, int, CancellationToken>((filter, _, _) => seen = filter).ReturnsAsync(Array.Empty<int>());
        var context = AgentTestData.Context();
        context.State = context.State with { MealSlots = ["lunch"] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Run ExecuteAsync twice: a side kind over the whole trip is first sent back once, and the same call again runs.
        await tools.ExecuteAsync(context, Call(Input() with { TagIds = [tagId] }), CancellationToken.None);
        await tools.ExecuteAsync(context, Call(Input() with { TagIds = [tagId] }), CancellationToken.None);

        // STEP-03: Assert the result of seen!.TagIds.Contains.
        seen!.TagIds.Contains(ProdTags.Main.Id).Should().Be(needsMain);
    }

    /// <summary>Runs a one-day suggestion over main dishes that carry the given meal tags.</summary>
    private static async Task<AgentContext> SuggestMeals(ANGI.Domain.Entities.Dish[] dishes, string[] meals, int count = 2)
    {
        var fixture = AgentTestData.Validator(dishes);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => dishes
                .Where(dish => dish.DishTags.Any(tag => tag.Tag.Code == filter.CompatibleMealTimeCode)).Select(dish => dish.Id).ToArray());
        var context = AgentTestData.Context();
        context.State = new AgentState();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var input = new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], Count: count, MealSlots: meals);
        var arguments = JsonSerializer.SerializeToElement(input, AgentJson.Options);
        AgentLlmSchema.IsValid(arguments, AgentLlmSchema.Tools["suggest_dish"]).Should().BeTrue();
        await tools.ExecuteAsync(context, new AgentToolCall("s", "suggest_dish", arguments), CancellationToken.None);
        return context;
    }

    /// <summary>A meal tag with the given id and code.</summary>
    private static ANGI.Domain.Entities.Tag MealTag(short id, string code) => new() { Id = id, Code = code, Name = code, TagType = ANGI.Domain.Enums.TagType.MealTime };

    // TEST-20: "Gợi ý bữa sáng, trưa, tối" is one day of ideas: two dishes per meal under each meal's name, none repeated between meals.
    /// <summary>Groups the reply by meal in meal order and keeps a dish of breakfast out of lunch.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestSeveralMeals_GroupsDishesByMealWithoutRepeats()
    {
        // STEP-01: Prepare breakfast and dishes.
        ANGI.Domain.Entities.Tag breakfast = MealTag(1, "breakfast"), lunch = MealTag(2, "lunch"), dinner = MealTag(3, "dinner");
        var dishes = new[]
        {
            Named(1, "Phở", ProdTags.Main, breakfast, lunch, dinner), Named(2, "Xôi", ProdTags.Main, breakfast), Named(3, "Bún chả", ProdTags.Main, lunch),
            Named(4, "Cơm gà", ProdTags.Main, lunch, dinner), Named(5, "Lẩu", ProdTags.Main, dinner), Named(6, "Cá kho", ProdTags.Main, dinner)
        };

        // STEP-02: Run the step and keep context.
        var context = await SuggestMeals(dishes, ["dinner", "breakfast", "lunch"]);

        // STEP-03: Prepare suggestion.
        var suggestion = context.DishSuggestion!;
        // STEP-04: Assert suggestion.ByMeal, the result of suggestion.Dishes.Select and the result of suggestion.FixedReply.IndexOf.
        suggestion.ByMeal.Should().BeTrue();
        suggestion.Dishes.Select(dish => dish.Name).Should().Equal("Phở", "Xôi", "Bún chả", "Cơm gà", "Lẩu", "Cá kho");
        suggestion.FixedReply.IndexOf("Bữa sáng:", StringComparison.Ordinal).Should().BeLessThan(suggestion.FixedReply.IndexOf("Bữa trưa:", StringComparison.Ordinal));
        suggestion.FixedReply.IndexOf("Bữa trưa:", StringComparison.Ordinal).Should().BeLessThan(suggestion.FixedReply.IndexOf("Bữa tối:", StringComparison.Ordinal));
        context.Suggested!.MealSlots.Should().Equal("breakfast", "lunch", "dinner");
        context.Suggested.Count.Should().Be(2);
    }

    // TEST-21: Each meal shows as many dishes as a single-meal suggestion: ten when the user states no number.
    /// <summary>Keeps ten dishes for every meal.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestSeveralMeals_ShowsTenDishesPerMeal()
    {
        // STEP-01: Prepare breakfast and dishes.
        ANGI.Domain.Entities.Tag breakfast = MealTag(1, "breakfast"), lunch = MealTag(2, "lunch");
        var dishes = Enumerable.Range(1, 24).Select(id => Named(id, $"Món {id}", ProdTags.Main, id <= 12 ? breakfast : lunch)).ToArray();
        foreach (var dish in dishes) dish.RestaurantId = dish.Id;

        // STEP-02: Run the step and keep context.
        var context = await SuggestMeals(dishes, ["breakfast", "lunch"], 10);

        // STEP-03: Assert context.DishSuggestion!.Dishes and context.Suggested!.Count.
        context.DishSuggestion!.Dishes.Should().HaveCount(20);
        context.Suggested!.Count.Should().Be(10);
    }

    // TEST-22: A meal with no dish is said plainly while the other meals are still shown.
    /// <summary>Keeps the found meal and marks the empty one.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestSeveralMeals_SaysWhichMealHasNoDish()
    {
        // STEP-01: Run the step and keep context.
        var context = await SuggestMeals([Named(1, "Phở", ProdTags.Main, MealTag(1, "breakfast"))], ["breakfast", "lunch"]);

        // STEP-02: Assert context.DishSuggestion!.Dishes and context.DishSuggestion.FixedReply.
        context.DishSuggestion!.Dishes.Should().ContainSingle();
        context.DishSuggestion.FixedReply.Should().Contain("Bữa trưa:\n- Chưa có món phù hợp.");
    }

    // TEST-23: A trip stored with the full province name ("Thành phố …") keeps the ranked dishes of restaurants stored with the short name.
    // The ranked list was filtered by an exact name match, so every dish was dropped and plan_trip found nothing.
    /// <summary>Returns the ranked dish although the trip and the restaurant spell the province differently.</summary>
    [Fact]
    public async Task ExecuteAsync_FullProvinceName_KeepsRankedDishes()
    {
        // STEP-01: Prepare fixture, context and tools and stub GetCandidateIdsAsync.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221));
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 221 });
        var context = AgentTestData.Context();
        context.State = context.State with { Province = "Thành phố Da Nang" };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input() with { Province = null }), CancellationToken.None);

        // STEP-03: Assert the result of result.GetProperty.
        result.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("dishId").GetInt32()).Should().Equal(221);
    }

    // TEST-24: A starter without a known province runs as an ordinary chat turn instead of guessing a place.
    /// <summary>Returns no starter call when the trip has no province yet.</summary>
    [Fact]
    public async Task StarterCallAsync_WithoutProvince_ReturnsNull()
    {
        // STEP-01: Prepare fixture, tools and context.
        var fixture = AgentTestData.Validator();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var context = AgentTestData.Context();
        context.State = context.State with { Province = null };
        context.Request.Command = "suggest_lunch";

        // STEP-02: Assert the result of tools.StarterCallAsync.
        (await tools.StarterCallAsync(context, CancellationToken.None)).Should().BeNull();
    }

    // TEST-25: Selection scope and allowed meal slots never widen a grant; covers full, day and slot scopes.
    /// <summary>Checks that issued grants and allowedMealSlots follow the requested day/meal scope and dish meal tags.</summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData(1, null)]
    [InlineData(1, "breakfast")]
    public async Task ExecuteAsync_SelectionScopeAndMealCompatibility_DoNotWidenSlotGrants(int? dayNumber, string? mealSlot)
    {
        // STEP-01: Get dish from AgentTestData.Dish, create breakfastTag as ANGI.Domain.Entities.Tag, create lunchTag as ANGI.Domain.Entities.Tag and 2 more.
        var dish = AgentTestData.Dish(221);
        var breakfastTag = new ANGI.Domain.Entities.Tag { Id = 1, Code = "breakfast", Name = "Bữa sáng",
            TagType = ANGI.Domain.Enums.TagType.MealTime };
        var lunchTag = new ANGI.Domain.Entities.Tag { Id = 2, Code = "lunch", Name = "Bữa trưa",
            TagType = ANGI.Domain.Enums.TagType.MealTime };
        dish.DishTags.Add(new() { TagId = 1, Tag = breakfastTag });
        dish.DishTags.Add(new() { TagId = 2, Tag = lunchTag });
        var fixture = AgentTestData.Validator(dish);
        // STEP-02: Stub fixture.GetCandidateIdsAsync.
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { 221 });
        // STEP-03: Get context from AgentTestData.Context, create tools as AgentToolExecutor and derive input from a copy of Input().
        var context = AgentTestData.Context();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(),
            new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var input = Input() with { Scope = dayNumber is null ? "full" : mealSlot is null ? "day" : "slot",
            DayNumber = (short?)dayNumber, MealSlot = mealSlot };

        // STEP-04: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(input), default);

        // STEP-05: Get scope from result.GetProperty.
        var scope = result.GetProperty("selectionScope");
        // STEP-06: Assert the computed value is dayNumber, scope.mealSlot is mealSlot, EnumerateArray().Select(filtered) equals the expected value and 2 more.
        (scope.GetProperty("dayNumber").ValueKind == JsonValueKind.Null ? (int?)null : scope.GetProperty("dayNumber").GetInt32()).Should().Be(dayNumber);
        scope.GetProperty("mealSlot").GetString().Should().Be(mealSlot);
        result.GetProperty("items")[0].GetProperty("allowedMealSlots").EnumerateArray().Select(value => value.GetString())
            .Should().Equal(mealSlot is null ? new[] { "breakfast", "lunch" } : new[] { "breakfast" });
        context.Grants.Single().DayNumber.Should().Be((short?)dayNumber);
        context.Grants.Single().MealSlot.Should().Be(mealSlot);
    }

    // TEST-26: Each grant records how its dishes were chosen: with no taste to follow, the default and "likes" are both "community";
    // the preview's basis is the one its dishes share, "mixed" when they differ.
    /// <summary>Each grant and the preview say how the dishes were chosen.</summary>
    [Theory]
    [InlineData(null, AgentPlanBasis.Community)]
    [InlineData("likes", AgentPlanBasis.Community)]
    public async Task ExecuteAsync_GrantRecordsPlanBasis(string? sortBy, string expected)
    {
        // STEP-01: Prepare dish, fixture and context and stub GetCandidateIdsAsync.
        var dish = AgentTestData.Dish(221);
        var fixture = AgentTestData.Validator(dish);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 221 });
        var context = AgentTestData.Context();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(),
            new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Run ExecuteAsync.
        await tools.ExecuteAsync(context, Call(Input() with { Scope = "slot", DayNumber = 1, MealSlot = "breakfast", SortBy = sortBy }), default);

        // STEP-03: Assert the result of context.Grants.Single.
        context.Grants.Single().Basis.Should().Be(expected);
        // STEP-04: Prepare item.
        var item = new AgentItem("k1", null, 1, "breakfast", 1, 221);
        // STEP-05: Assert the result of AgentPlanBasis.Of.
        AgentPlanBasis.Of([item], context.Grants).Should().Be(expected);
        AgentPlanBasis.Of([item, item with { ItemKey = "k2", DayNumber = 2, DishId = 7 }],
            [.. context.Grants, new AgentCandidateGrant(2, "breakfast", [7], Guid.NewGuid(), new(), AgentPlanBasis.Personalized)]).Should().Be(AgentPlanBasis.Mixed);
        AgentPlanBasis.Of([item with { DishId = 9 }], context.Grants).Should().BeNull();
    }

    // TEST-27: A reco ranking is "personalized" only with a taste to follow, from the survey or said in the chat: reco also
    // ranks a new user's empty vector and answers with a request id. With neither, the plan takes the most liked dishes, not reco's or the rating's order.
    // A taste said for one day counts for that day only; covers no taste, a profile, a taste for the whole trip, for day 1 and for day 2 (the search is day 1).
    /// <summary>A reco ranking counts as personalized only with a taste to follow; otherwise the most liked dish comes first and the grant says "community".</summary>
    [Theory]
    [InlineData(false, null, AgentPlanBasis.Community, 2)]
    [InlineData(true, null, AgentPlanBasis.Personalized, 1)]
    [InlineData(false, "trip", AgentPlanBasis.Personalized, 1)]
    [InlineData(false, "day 1", AgentPlanBasis.Personalized, 1)]
    [InlineData(false, "day 2", AgentPlanBasis.Community, 2)]
    public async Task ExecuteAsync_PersonalizedBasisNeedsATaste(bool hasProfile, string? saidFor, string expected, int first)
    {
        // STEP-01: Prepare two dishes, the second more liked, that reco and the rating order both put second, and stub GetCandidateIdsAsync and RecommendConversationAsync.
        var liked = AgentTestData.Dish(2);
        liked.LikeCount = 5;
        var fixture = AgentTestData.Validator(AgentTestData.Dish(), liked);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1, 2 });
        var reco = new Mock<IRecommendationService>();
        reco.Setup(x => x.RecommendConversationAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<int>>(), It.IsAny<int>(), It.IsAny<RecommendationVector>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationResult(Guid.NewGuid(), [1, 2], [], [0.5, 0.4], "conversation"));
        var context = AgentTestData.Context();
        context.State = context.State with
        {
            Preferences = new() { Initialized = true, BaselineVector = hasProfile ? [0, 0, 0, 0, 0, 0.8, 0, 0, 0, 0, 0, 0] : null },
            TasteTargets = saidFor == "trip" ? [new("sour", 0.8)] : [],
            TasteOverrides = saidFor is "day 1" or "day 2" ? [new((short)(saidFor == "day 1" ? 1 : 2), null, [new("sour", 0.8)])] : []
        };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object, new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Run ExecuteAsync.
        await tools.ExecuteAsync(context, Call(Input() with { Scope = "slot", DayNumber = 1, MealSlot = "breakfast" }), default);

        // STEP-03: Assert the grant's basis and which dish it lists first.
        context.Grants.Single().Basis.Should().Be(expected);
        context.Grants.Single().DishIds[0].Should().Be(first);
    }

    // TEST-28: A plan of what the community likes, for a user with a taste profile, ranks every filtered candidate by likes: the most liked dish comes first even when
    // reco's taste ranking left it out of its top, because the ranking is by likes over the whole candidate list, not a re-sort of reco's picks.
    /// <summary>sortBy=likes with a profile takes the most liked candidate, not reco's top re-sorted.</summary>
    [Fact]
    public async Task ExecuteAsync_LikesWithProfile_RanksEveryCandidateByLikes()
    {
        // STEP-01: Three dishes; reco returns only 1 and 2 by taste, while 3 is the most liked.
        var liked = AgentTestData.Dish(3);
        liked.LikeCount = 9;
        var fixture = AgentTestData.Validator(AgentTestData.Dish(1), AgentTestData.Dish(2), liked);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1, 2, 3 });
        var reco = new Mock<IRecommendationService>();
        reco.Setup(x => x.RecommendConversationAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<int>>(), It.IsAny<int>(), It.IsAny<RecommendationVector>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationResult(Guid.NewGuid(), [1, 2], [], [0.5, 0.4], "conversation"));
        var context = AgentTestData.Context();
        context.State = context.State with { Preferences = new() { Initialized = true, BaselineVector = [0, 0, 0, 0, 0, 0.8, 0, 0, 0, 0, 0, 0] } };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object, new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Plan breakfast by community likes.
        await tools.ExecuteAsync(context, Call(Input() with { Scope = "slot", DayNumber = 1, MealSlot = "breakfast", SortBy = "likes" }), default);

        // STEP-03: The most liked dish comes first, the grant says "community" and carries no reco request.
        context.Grants.Single().DishIds[0].Should().Be(3);
        context.Grants.Single().Basis.Should().Be(AgentPlanBasis.Community);
        context.Grants.Single().RequestId.Should().BeNull();
    }

    // TEST-29: A day fetched again later in the same turn does not take the dishes this turn arranged for the other days: those count as used, not only the old
    // draft's dishes.
    /// <summary>The second fetch of day 2 avoids day 1's names.</summary>
    [Fact]
    public async Task ExecuteAsync_DayFetchedAfterTrip_AvoidsDishesArrangedForOtherDays()
    {
        // STEP-01: Six close dishes with different names for a two-day lunch and dinner trip.
        var fixture = AgentTestData.Validator(Enumerable.Range(1, 6).Select(id => AgentTestData.Dish(id)).ToArray());
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1, 2, 3, 4, 5, 6 });
        var context = AgentTestData.Context();
        context.State = context.State with { NumDays = 2, MealSlots = ["lunch", "dinner"] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Fetch the whole trip, then day 2 alone in the same turn.
        var trip = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);
        var dayOne = trip.GetProperty("suggestedDays")[0].GetProperty("meals").EnumerateArray().Select(meal => meal.GetProperty("dishId").GetInt32()).ToArray();
        var again = await tools.ExecuteAsync(context, Call(Input() with { Scope = "day", DayNumber = 2 }), CancellationToken.None);

        // STEP-03: Assert day 2 shares no dish with day 1.
        var dayTwo = again.GetProperty("suggestedDays")[0].GetProperty("meals").EnumerateArray().Select(meal => meal.GetProperty("dishId").GetInt32()).ToArray();
        dayOne.Should().HaveCount(2);
        dayTwo.Should().HaveCount(2).And.NotIntersectWith(dayOne);
    }

    // TEST-30: A meal the 10 km leg leaves empty under priceTier=low takes the cheapest dish within 10 km from every dish the meal could take, and the day
    // reports it as a pricier meal; with a budget the whole trip cannot meet that way, the meal stays empty (never raise the budget).
    /// <summary>An empty meal under priceTier=low takes the cheapest close dish only when the budget still fits.</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData(80000, false)]
    [InlineData(90000, true)]
    public async Task ExecuteAsync_EmptyMealUnderPriceShare_TakesCheapestNearDishWithinBudget(int? budget, bool filled)
    {
        // STEP-01: Prepare fixture, context and tools and stub GetCandidateIdsAsync.
        ANGI.Domain.Entities.Dish Make(int id, decimal price, decimal latitude) { var dish = AgentTestData.Dish(id); dish.Price = price; dish.Restaurant!.Latitude = latitude; return dish; }
        // The three cheapest dishes lie more than 10 km from each other, so only one meal can take one of them; dish 4 is pricier and next to dish 1.
        var dishes = new[] { Make(1, 30000, 16.05m), Make(2, 31000, 16.35m), Make(3, 32000, 15.75m), Make(4, 60000, 16.051m) };
        var fixture = AgentTestData.Validator(dishes);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1, 2, 3, 4 });
        var context = AgentTestData.Context();
        context.State = context.State with { NumDays = 1, MealSlots = ["lunch", "dinner"], BudgetAmount = budget };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input() with { PriceTier = "low" }), CancellationToken.None);

        // STEP-03: Prepare day and meals.
        var day = result.GetProperty("suggestedDays")[0];
        var meals = day.GetProperty("meals").EnumerateArray().Select(meal => meal.GetProperty("dishId").GetInt32()).ToArray();
        // STEP-04: Assert the outcome in each case.
        if (filled)
        {
            meals.Should().Contain([1, 4]);
            day.GetProperty("pricierMeals").GetArrayLength().Should().Be(1);
            context.Grants.Should().Contain(grant => grant.DishIds.SequenceEqual(new[] { 4 }));
        }
        else
        {
            meals.Should().HaveCount(1).And.NotContain(4);
            day.GetProperty("pricierMeals").ValueKind.Should().Be(JsonValueKind.Null);
            day.GetProperty("emptyMeals").GetArrayLength().Should().Be(1);
        }
    }

    // TEST-31: A trip without an itinerary stays around one area: the second day takes new dishes within 5 km by road of the first day's, else within 10 km with a
    // warning; farther dishes are never taken. Two groups of dishes lie 6.7 km (about 8.7 km by road) or 16.7 km apart; day 1 takes one group, day 2 the other only when it is
    // within 10 km, and otherwise repeats dishes of the first day's area.
    /// <summary>Day 2 at 6.7 km is taken with a warning; dishes 16.7 km away are not taken.</summary>
    [Theory]
    [InlineData(16.11, true)]
    [InlineData(16.2, false)]
    public async Task ExecuteAsync_TripWithoutItinerary_KeepsDaysAroundOneArea(double secondGroupLatitude, bool dayTwoFilled)
    {
        // STEP-01: Prepare two dishes near each other and two more at the given latitude.
        ANGI.Domain.Entities.Dish Make(int id, decimal latitude) { var dish = AgentTestData.Dish(id); dish.Restaurant!.Latitude = latitude; return dish; }
        var far = (decimal)secondGroupLatitude;
        var fixture = AgentTestData.Validator(Make(1, 16.05m), Make(2, 16.051m), Make(3, far), Make(4, far + 0.001m));
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1, 2, 3, 4 });
        var context = AgentTestData.Context();
        context.State = context.State with { NumDays = 2, MealSlots = ["lunch", "dinner"], DayAreas = null };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Plan both days.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-03: Assert day 2 follows the first day's area.
        var warnings = result.GetProperty("warnings").EnumerateArray().Select(x => x.GetString()).ToArray();
        var picked = result.GetProperty("suggestedDays").EnumerateArray()
            .SelectMany(day => day.GetProperty("meals").EnumerateArray().Select(meal => meal.GetProperty("dishId").GetInt32())).ToArray();
        if (dayTwoFilled)
        {
            warnings.Should().Contain(x => x!.Contains("quanh khu vực các ngày khác của chuyến đi"));
            picked.Should().BeEquivalentTo([1, 2, 3, 4]);
        }
        else picked.Should().HaveCount(4).And.Match(ids => ids.All(id => id <= 2) || ids.All(id => id >= 3));
    }

    // TEST-32: A day of an itinerary with no place of its own ("ngày 2 đi tự do") stays around the place of the day that has one: with fresh dishes
    // only 16.7 km away, day 2 repeats dishes of the first day's area rather than jumping across the province.
    /// <summary>Day 2 of "ngày 1 ở Hoàn Kiếm, ngày 2 đi tự do" once went 8–9 km to another district.</summary>
    [Fact]
    public async Task ExecuteAsync_ItineraryDayWithoutPlace_StaysNearTheNamedDay()
    {
        // STEP-01: Two dishes at day 1's place and two 16.7 km away; day 1 has a place, day 2 none, and the trip no origin.
        ANGI.Domain.Entities.Dish Make(int id, decimal latitude) { var dish = AgentTestData.Dish(id); dish.Restaurant!.Latitude = latitude; return dish; }
        var fixture = AgentTestData.Validator(Make(1, 16.05m), Make(2, 16.051m), Make(3, 16.2m), Make(4, 16.201m));
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1, 2, 3, 4 });
        var context = AgentTestData.Context();
        context.State = context.State with { NumDays = 2, MealSlots = ["lunch", "dinner"], OriginMode = "none", OriginLatitude = null, OriginLongitude = null,
            OriginLabel = null, RadiusKm = null, DayAreas = [new(1, "Hoàn Kiếm", 16.05m, 108.2m, 3m)] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Plan both days.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-03: Assert no day takes the far dishes.
        result.GetProperty("suggestedDays").EnumerateArray()
            .SelectMany(day => day.GetProperty("meals").EnumerateArray().Select(meal => meal.GetProperty("dishId").GetInt32())).Should().OnlyContain(id => id <= 2);
    }

    // TEST-33: A day search ranks each declared meal on its own pool, reports a real empty meal and clears it after a slot search.
    /// <summary>A day search ranks each declared meal on its own pool, so a popular meal cannot hide another meal; real gaps stay visible.</summary>
    [Fact]
    public async Task ExecuteAsync_DayScopeWithDeclaredMeals_RanksEachMealSeparatelyAndReportsRealGap()
    {
        // STEP-01: Create lunchTag as ANGI.Domain.Entities.Tag, get lunches from Range().Select(filtered).ToArray, get breakfast from AgentTestData.Dish and 4 more.
        var lunchTag = new ANGI.Domain.Entities.Tag { Id = 2, Code = "lunch", Name = "Bữa trưa", TagType = ANGI.Domain.Enums.TagType.MealTime };
        var lunches = Enumerable.Range(1, 12).Select(id =>
        {
            var dish = AgentTestData.Dish(id);
            dish.DishTags.Add(new() { TagId = 2, Tag = lunchTag });
            return dish;
        }).ToArray();
        var breakfast = AgentTestData.Dish(13);
        var breakfastTag = new ANGI.Domain.Entities.Tag { Id = 1, Code = "breakfast", Name = "Bữa sáng", TagType = ANGI.Domain.Enums.TagType.MealTime };
        breakfast.DishTags.Add(new() { TagId = 1, Tag = breakfastTag });
        var fixture = AgentTestData.Validator(lunches.Append(breakfast).ToArray());
        var breakfastAvailable = false;
        // STEP-02: Stub fixture.GetCandidateIdsAsync.
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => filter.CompatibleMealTimeCode == "breakfast"
                ? breakfastAvailable ? new[] { 13 } : Array.Empty<int>() : lunches.Select(dish => dish.Id).ToArray());
        // STEP-03: Get context from AgentTestData.Context, set context.State to a copy of context.State and create tools as AgentToolExecutor.
        var context = AgentTestData.Context();
        context.State = context.State with { MealSlots = ["breakfast", "lunch"] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(),
            new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-04: Run tools.ExecuteAsync with context and keep dayResult.
        var dayResult = await tools.ExecuteAsync(context, Call(Input() with { Scope = "day", DayNumber = 1 }), CancellationToken.None);

        // STEP-05: Assert dayResult.returnedCount is 3.
        // Một ngày trong phạm vi: mỗi bữa giữ tối đa 1 + 2 món khác tên.
        dayResult.GetProperty("returnedCount").GetInt32().Should().Be(3);
        // STEP-06: Get coverage from mealCoverage.EnumerateArray().ToDictionary.
        var coverage = dayResult.GetProperty("mealCoverage").EnumerateArray()
            .ToDictionary(meal => meal.GetProperty("mealSlot").GetString()!, meal => meal.GetProperty("availableCount").GetInt32());
        // STEP-07: Assert coverage equals a new Dictionary<string, int>, dayResult.coverageWarning has a value and 2 more.
        coverage.Should().Equal(new Dictionary<string, int> { ["breakfast"] = 0, ["lunch"] = 3 });
        dayResult.GetProperty("coverageWarning").GetString().Should().NotBeNullOrEmpty();
        AgentReplyBuilder.Coverage(context).Should().Contain("ngày 1, bữa sáng").And.NotContain("ngày 2");
        context.Grants.Single().MealSlot.Should().Be("lunch");

        // STEP-08: Set breakfastAvailable to true.
        breakfastAvailable = true;
        // STEP-09: Run tools.ExecuteAsync with context.
        await tools.ExecuteAsync(context, Call(Input() with { Scope = "slot", DayNumber = 1, MealSlot = "breakfast" }), CancellationToken.None);

        // STEP-10: Assert AgentReplyBuilder.CoverageGaps() is empty and context.MealCoverage has 2 item(s).
        AgentReplyBuilder.CoverageGaps(context).Should().BeEmpty();
        context.MealCoverage.Should().HaveCount(2);
    }

    // TEST-34: A full-trip search issues per-meal grants with distinct names, prefers names unused by earlier meals and returns a compact payload.
    /// <summary>A full-trip search returns per-meal grants with distinct names, prefers names unused by earlier meals and keeps the payload compact.</summary>
    [Fact]
    public async Task ExecuteAsync_FullTripWithDeclaredMeals_DeduplicatesNamesAndKeepsMealsDistinct()
    {
        // STEP-01: Create breakfastTag as ANGI.Domain.Entities.Tag, create lunchTag as ANGI.Domain.Entities.Tag, create mainTag as ANGI.Domain.Entities.Tag and 2 more.
        var breakfastTag = new ANGI.Domain.Entities.Tag { Id = 1, Code = "breakfast", Name = "Bữa sáng", TagType = ANGI.Domain.Enums.TagType.MealTime };
        var lunchTag = new ANGI.Domain.Entities.Tag { Id = 2, Code = "lunch", Name = "Bữa trưa", TagType = ANGI.Domain.Enums.TagType.MealTime };
        var mainTag = new ANGI.Domain.Entities.Tag { Id = 5, Code = "local_sf_main", Name = "Món Chính", TagType = ANGI.Domain.Enums.TagType.Category };
        var catalog = new[]
        {
            Named(1, "Bánh mì", mainTag, breakfastTag), Named(2, "Bánh mì", mainTag, breakfastTag), Named(3, "Bánh mì", mainTag, breakfastTag),
            Named(4, "Phở", mainTag, breakfastTag, lunchTag), Named(5, "Xôi", mainTag, breakfastTag),
            Named(6, "Cơm", mainTag, lunchTag), Named(7, "Cơm", mainTag, lunchTag), Named(8, "Cơm", mainTag, lunchTag),
            Named(9, "Bún chả", mainTag, lunchTag), Named(11, "Bánh mì", mainTag, lunchTag)
        };
        var fixture = AgentTestData.Validator(catalog);
        // STEP-02: Stub fixture.GetCandidateIdsAsync.
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => filter.CompatibleMealTimeCode == "breakfast"
                ? new[] { 1, 2, 3, 4, 5 } : new[] { 4, 6, 7, 8, 9, 11 });
        // STEP-03: Get context from AgentTestData.Context, set context.State to a copy of context.State and create tools as AgentToolExecutor.
        var context = AgentTestData.Context();
        context.State = context.State with { MealSlots = ["breakfast", "lunch"] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(),
            new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-04: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-05: Assert context.Grants.Select(filtered) equals ((short?)null, "breakfast", "1,4,5").
        // Hai ngày: suất 4 món/bữa. Bữa sáng chỉ có 3 tên khác nhau; bữa trưa đưa tên chưa dùng (Cơm, Bún chả) lên trước.
        context.Grants.Select(grant => (grant.DayNumber, grant.MealSlot, string.Join(',', grant.DishIds)))
            .Should().Equal(((short?)null, "breakfast", "1,4,5"), ((short?)null, "lunch", "6,9,4,11"));
        // STEP-06: Get items from result.items.EnumerateArray().ToArray.
        var items = result.GetProperty("items").EnumerateArray().ToArray();
        // STEP-07: Assert items.Select(filtered) equals 1, EnumerateArray().Select(filtered) equals "breakfast", items[0].TryGetProperty() is false and 2 more.
        items.Select(item => item.GetProperty("dishId").GetInt32()).Should().Equal(1, 4, 5, 6, 9, 11);
        items.Single(item => item.GetProperty("dishId").GetInt32() == 4).GetProperty("allowedMealSlots").EnumerateArray()
            .Select(slot => slot.GetString()).Should().Equal("breakfast", "lunch");
        items[0].TryGetProperty("latitude", out _).Should().BeFalse();
        items[0].GetProperty("tags").EnumerateArray().Select(tag => tag.GetString()).Should().Equal("local_sf_main");
        result.GetProperty("coverageWarning").ValueKind.Should().Be(JsonValueKind.Null);
    }

    // TEST-35: Exclude previous scoped dishes before ranking alternatives and preserve fallback provenance.
    /// <summary>Verifies a deliberate alternative remains distinct from a transport retry or a recommender fallback.</summary>
    [Fact]
    public async Task ExecuteAsync_Alternative_FiltersBeforeRanking()
    {
        // STEP-01: Create fixture through AgentTestData.Validator.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(2));
        // STEP-02: Declare captured to capture a call argument; mock IRecommendationService; stub fixture.GetCandidateIdsAsync and reco.RecommendAsync.
        DishCandidateFilter? captured = null;
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>()))
            .Callback<DishCandidateFilter, int, CancellationToken>((filter, _, _) => captured = filter).ReturnsAsync(new[] { 2 });
        var reco = new Mock<IRecommendationService>();
        reco.Setup(x => x.RecommendAsync(3, It.IsAny<IReadOnlyList<int>>(), 50, RecommendationContext.RoadmapAi, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationResult(null, [2], []));
        // STEP-03: Get context from AgentTestData.Context, set context.Request.Command to "alternative" and create tools as AgentToolExecutor.
        var context = AgentTestData.Context(AgentTestData.Snapshot(AgentTestData.Item())); context.Request.Command = "alternative";
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object, new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        // STEP-04: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);
        // STEP-05: Assert captured.ExcludeDishIds contains 1, result.rankingMode is "rating_fallback", context.Grants.Single().RequestId is null and 1 more.
        captured!.ExcludeDishIds.Should().Contain(1); result.GetProperty("rankingMode").GetString().Should().Be("rating_fallback");
        context.Grants.Single().RequestId.Should().BeNull(); context.Grants.Single().DishIds.Should().Equal(2);
    }

    // TEST-36: Reject unknown tools, injected user identity and a scope outside the schema enum before ranking; covers all three.
    /// <summary>Checks the backend allowlist independently of provider strict-mode promises.</summary>
    [Theory]
    [InlineData("unknown")][InlineData("identity")][InlineData("scope")]
    public async Task ExecuteAsync_InvalidTool_RejectsBeforeRanking(string area)
    {
        // STEP-01: Create fixture through AgentTestData.Validator.
        // STEP-02: Mock IRecommendationService.
        var fixture = AgentTestData.Validator(); var reco = new Mock<IRecommendationService>();
        // STEP-03: Get context from AgentTestData.Context, derive call from the expected value, when area == "identity", set call to a copy of call and 1 more.
        var context = AgentTestData.Context();
        var call = area == "unknown" ? new AgentToolCall("c", "delete_roadmap", JsonSerializer.SerializeToElement(new { })) : Call(area == "scope" ? Input() with { Scope = "unknown" } : Input());
        if (area == "identity") call = call with { Arguments = JsonSerializer.SerializeToElement(new { userId = 99, roadmapId = 1 }) };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object, new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        // STEP-04: Assert tools.ExecuteAsync() throws AppException.
        await ((Func<Task>)(async () => await tools.ExecuteAsync(context, call, CancellationToken.None))).Should().ThrowAsync<AppException>();
        // STEP-05: Verify reco receives no other calls.
        reco.VerifyNoOtherCalls();
    }

    // TEST-37: Reject out-of-candidate IDs, malformed scores and invalid request IDs in successful ranking responses.
    /// <summary>Validates the response contract before any ranked dish becomes authorized provenance.</summary>
    [Theory]
    [InlineData("foreign-id")][InlineData("foreign-ignored")][InlineData("missing-scores")][InlineData("score-count")]
    [InlineData("nonfinite-score")][InlineData("empty-request")][InlineData("fallback-scores")]
    public async Task ExecuteAsync_MalformedRanking_DoesNotIssueGrant(string area)
    {
        // STEP-01: Create fixture through AgentTestData.Validator.
        var fixture = AgentTestData.Validator(AgentTestData.Dish());
        // STEP-02: Stub fixture.GetCandidateIdsAsync.
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1 });
        // STEP-03: Create valid as RecommendationResult and derive result from the expected value.
        var valid = new RecommendationResult(Guid.NewGuid(), [1], [], [0.5], "conversation");
        var result = area switch
        {
            "foreign-id" => valid with { DishIds = [999] }, "foreign-ignored" => valid with { IgnoredDishIds = [999] },
            "missing-scores" => valid with { Scores = null }, "score-count" => valid with { Scores = [] },
            "nonfinite-score" => valid with { Scores = [double.NaN] }, "empty-request" => valid with { RequestId = Guid.Empty },
            _ => valid with { RequestId = null }
        };
        // STEP-04: Mock IRecommendationService; stub reco.RecommendConversationAsync.
        var reco = new Mock<IRecommendationService>();
        reco.Setup(x => x.RecommendConversationAsync(3, It.IsAny<IReadOnlyList<int>>(), 50,
            It.IsAny<RecommendationVector>(), It.IsAny<CancellationToken>())).ReturnsAsync(result);
        // STEP-05: Get context from AgentTestData.Context, set context.State to a copy of context.State and create tools as AgentToolExecutor.
        var context = AgentTestData.Context();
        context.State = context.State with { Preferences = new() { Initialized = true } };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object, new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        // STEP-06: Assert tools.ExecuteAsync() throws ServiceUnavailableException and context.Grants is empty.
        await ((Func<Task>)(async () => await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None))).Should().ThrowAsync<ServiceUnavailableException>();
        context.Grants.Should().BeEmpty();
    }

    // TEST-38: An empty reco response for ignored candidates returns a notice and an empty grant instead of an error.
    /// <summary>Accepts an empty reco response when all catalog candidates are ignored.</summary>
    [Fact]
    public async Task ExecuteAsync_AllCandidatesIgnored_ReturnsNoResultsNoticeWithoutError()
    {
        // STEP-01: Create fixture through AgentTestData.Validator.
        var fixture = AgentTestData.Validator(AgentTestData.Dish());
        // STEP-02: Mock IRecommendationService; stub fixture.GetCandidateIdsAsync and reco.RecommendConversationAsync.
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000,
            It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1 });
        var reco = new Mock<IRecommendationService>();
        reco.Setup(x => x.RecommendConversationAsync(3, It.IsAny<IReadOnlyList<int>>(), 50,
            It.IsAny<RecommendationVector>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationResult(null, [], [1], null, "conversation"));
        // STEP-03: Get context from AgentTestData.Context, set context.State to a copy of context.State and create tools as AgentToolExecutor.
        var context = AgentTestData.Context();
        context.State = context.State with { Preferences = new() { Initialized = true } };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object,
            new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-04: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-05: Assert result.items.length is 0, result.ignoredCount is 1, context.ToolNotice has a value, context.Grants.Single().DishIds is empty and 1 more.
        result.GetProperty("items").GetArrayLength().Should().Be(0);
        result.GetProperty("ignoredCount").GetInt32().Should().Be(1);
        context.ToolNotice.Should().NotBeNullOrWhiteSpace();
        context.Grants.Single().DishIds.Should().BeEmpty();
        context.Grants.Single().RequestId.Should().BeNull();
    }

    // TEST-39: Empty candidate sets ask for clarification without calling ranking or loosening constraints.
    /// <summary>Verifies the no-candidate business boundary.</summary>
    [Fact]
    public async Task ExecuteAsync_NoCandidates_ReturnsClarificationMetadata()
    {
        // STEP-01: Create fixture through AgentTestData.Validator.
        // STEP-02: Mock IRecommendationService; stub fixture.GetCandidateIdsAsync.
        var fixture = AgentTestData.Validator(); var reco = new Mock<IRecommendationService>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<int>());
        // STEP-03: Get context from AgentTestData.Context and create tools as AgentToolExecutor.
        var context = AgentTestData.Context();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object, new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        // STEP-04: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);
        // STEP-05: Assert result.items.length is 0 and context.Grants is empty.
        // STEP-06: Verify reco receives no other calls.
        result.GetProperty("items").GetArrayLength().Should().Be(0); context.Grants.Should().BeEmpty(); reco.VerifyNoOtherCalls();
    }

    // TEST-40: Routing arbitrary dish IDs and reading a roadmap not bound to the conversation return invalid_arguments to the model without
    // any route call or roadmap data, instead of failing the chat turn; covers both tools.
    /// <summary>Keeps ownership and candidate-source restrictions while letting the model recover from a bad read-only tool call.</summary>
    [Fact]
    public async Task ExecuteAsync_RouteAndRoadmap_RequireTrustedSources()
    {
        // STEP-01: Create fixture through AgentTestData.Validator, create tools as AgentToolExecutor, create route as AgentToolCall and create roadmap as AgentToolCall.
        var fixture = AgentTestData.Validator();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var route = new AgentToolCall("r", "estimate_day_route", JsonSerializer.SerializeToElement(new AgentRouteInput(1, [new("x", 999)]), AgentJson.Options));
        var roadmap = new AgentToolCall("m", "get_roadmap", JsonSerializer.SerializeToElement(new AgentRoadmapInput(99), AgentJson.Options));

        // STEP-02: Run tools.ExecuteAsync with route and keep routeResult.
        var routeResult = await tools.ExecuteAsync(AgentTestData.Context(), route, CancellationToken.None);
        // STEP-03: Run tools.ExecuteAsync with roadmap and keep roadmapResult.
        var roadmapResult = await tools.ExecuteAsync(AgentTestData.Context(), roadmap, CancellationToken.None);

        // STEP-04: Assert routeResult.status is "invalid_arguments", roadmapResult.status is "invalid_arguments" and roadmapResult.TryGetProperty() is false.
        routeResult.GetProperty("status").GetString().Should().Be("invalid_arguments");
        roadmapResult.GetProperty("status").GetString().Should().Be("invalid_arguments");
        roadmapResult.TryGetProperty("days", out _).Should().BeFalse();
        // STEP-05: Verify fixture receives no other calls.
        fixture.Routes.VerifyNoOtherCalls();
    }

    // TEST-41: When every declared meal has no candidate, the search returns the no-candidate notice, records zero coverage and never ranks.
    /// <summary>Verifies the per-meal search keeps the no-candidate boundary without calling Recommendation.</summary>
    [Fact]
    public async Task ExecuteAsync_PerMealSearchWithNoCandidates_ReturnsNoticeWithoutRanking()
    {
        // STEP-01: Create fixture through AgentTestData.Validator.
        // STEP-02: Mock IRecommendationService; stub fixture.GetCandidateIdsAsync.
        var fixture = AgentTestData.Validator(); var reco = new Mock<IRecommendationService>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<int>());
        // STEP-03: Get context from AgentTestData.Context, set context.State to a copy of context.State and create tools as AgentToolExecutor.
        var context = AgentTestData.Context();
        context.State = context.State with { MealSlots = ["breakfast", "lunch"] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object, new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-04: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-05: Assert result.status is "no_candidates", result.items.length is 0, context.Grants is empty, context.ToolNotice contains the expected text and 1 more.
        result.GetProperty("status").GetString().Should().Be("no_candidates");
        result.GetProperty("items").GetArrayLength().Should().Be(0);
        context.Grants.Should().BeEmpty(); context.ToolNotice.Should().Contain("ngày 1, bữa sáng");
        context.MealCoverage.Should().HaveCount(4).And.OnlyContain(meal => meal.AvailableCount == 0);
        // The result names what emptied the meals: no trip budget cap here, so the model is told the budget is not the cause.
        result.GetProperty("emptyMeals").GetArrayLength().Should().Be(4);
        result.GetProperty("budgetRemovesDishes").GetBoolean().Should().BeFalse();
        result.GetProperty("warnings")[1].GetString().Should().Contain("không phải do ngân sách");
        // STEP-06: Verify reco receives no other calls.
        reco.VerifyNoOtherCalls();
    }

    // TEST-42: A per-meal search over-requests ranking for name de-duplication up to MaxRanked while a slot search keeps the model's topK;
    // covers the reserve depth of 30 above the quota (2 days: 4 per meal x 3 = 12), a MaxRanked cap of 10 and slot scope.
    /// <summary>Checks the requested ranking size so de-duplication has headroom without exceeding the Recommendation contract.</summary>
    [Theory]
    [InlineData("full", 200, 30)][InlineData("full", 10, 10)][InlineData("slot", 200, 50)]
    public async Task ExecuteAsync_RankingSize_DependsOnScopeAndMaxRanked(string scope, int maxRanked, int expected)
    {
        // STEP-01: Create fixture through AgentTestData.Validator.
        var fixture = AgentTestData.Validator(Enumerable.Range(1, 60).Select(id => AgentTestData.Dish(id)).ToArray());
        // STEP-02: Create requested as List<int>; mock IRecommendationService; stub fixture.GetCandidateIdsAsync and reco.RecommendConversationAsync.
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(1, 60).ToArray());
        var requested = new List<int>();
        var reco = new Mock<IRecommendationService>();
        reco.Setup(x => x.RecommendConversationAsync(3, It.IsAny<IReadOnlyList<int>>(), It.IsAny<int>(), It.IsAny<RecommendationVector>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, IReadOnlyList<int> ids, int count, RecommendationVector _, CancellationToken _) =>
            {
                requested.Add(count); var selected = ids.Take(count).ToArray();
                return new RecommendationResult(Guid.NewGuid(), selected, [], selected.Select(_ => .5).ToArray(), "conversation");
            });
        // STEP-03: Get context from AgentTestData.Context, set context.State to a copy of context.State, create tools as AgentToolExecutor and 1 more.
        var context = AgentTestData.Context();
        context.State = context.State with { MealSlots = ["lunch"], Preferences = new() { Initialized = true } };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object, new(), new(fixture.Routes.Object),
            new AgentLimits { MaxRanked = maxRanked }, Mock.Of<IAgentTelemetry>());
        var input = scope == "full" ? Input() with { TopK = 10 } : Input() with { Scope = "slot", DayNumber = 1, MealSlot = "lunch" };

        // STEP-04: Run tools.ExecuteAsync with context.
        await tools.ExecuteAsync(context, Call(input), CancellationToken.None);

        // STEP-05: Assert requested equals expected.
        requested.Should().Equal(expected);
    }

    // TEST-43: A malformed ranking in a per-meal search fails the tool and issues no grant.
    /// <summary>Keeps the reco response contract enforced for every meal-specific ranking call.</summary>
    [Fact]
    public async Task ExecuteAsync_PerMealSearchMalformedRanking_DoesNotIssueGrant()
    {
        // STEP-01: Create fixture through AgentTestData.Validator.
        var fixture = AgentTestData.Validator(AgentTestData.Dish());
        // STEP-02: Mock IRecommendationService; stub fixture.GetCandidateIdsAsync and reco.RecommendConversationAsync.
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1 });
        var reco = new Mock<IRecommendationService>();
        reco.Setup(x => x.RecommendConversationAsync(3, It.IsAny<IReadOnlyList<int>>(), It.IsAny<int>(), It.IsAny<RecommendationVector>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationResult(Guid.NewGuid(), [999], [], [0.5], "conversation"));
        // STEP-03: Get context from AgentTestData.Context, set context.State to a copy of context.State and create tools as AgentToolExecutor.
        var context = AgentTestData.Context();
        context.State = context.State with { MealSlots = ["breakfast", "lunch"], Preferences = new() { Initialized = true } };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object, new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-04: Assert tools.ExecuteAsync() throws ServiceUnavailableException and context.Grants is empty.
        await ((Func<Task>)(async () => await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None))).Should().ThrowAsync<ServiceUnavailableException>();
        context.Grants.Should().BeEmpty();
    }

    // TEST-44: A dish requested by name keeps every branch with that name so the model can ask which restaurant, instead of de-duplicating.
    /// <summary>Protects named-dish requests from losing branches through name de-duplication.</summary>
    [Fact]
    public async Task ExecuteAsync_NamedDishRequest_KeepsSameNameBranches()
    {
        // STEP-01: Get first from Named, set first.RestaurantId to 10, get second from Named, set second.RestaurantId to 11 and 1 more.
        var first = Named(1, "Phở"); first.RestaurantId = 10;
        var second = Named(2, "Phở"); second.RestaurantId = 11;
        var fixture = AgentTestData.Validator(first, second);
        // STEP-02: Mock ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository; stub fixture.GetCandidateIdsAsync and catalog.SearchAsync.
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1, 2 });
        var catalog = new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>();
        catalog.Setup(x => x.SearchAsync("dish", "Phở", "Da Nang", 21, It.IsAny<CancellationToken>())).ReturnsAsync(
            [new(1, "Phở", 10, "Quán A", "Da Nang", "1 A", true), new(2, "Phở", 11, "Quán B", "Da Nang", "2 B", true)]);
        // STEP-03: Get context from AgentTestData.Context, set context.Request.Content to a test text, set context.State to a copy of context.State and 1 more.
        var context = AgentTestData.Context();
        context.Request.Content = "cả chuyến chỉ ăn Phở"; context.State = context.State with { MealSlots = ["lunch"], MealRequests = [new(null, null, "Phở", null, [])] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object);

        // STEP-04: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-05: Assert result.items.EnumerateArray().Select(filtered) equals 1 and context.Grants.Single().DishIds equals 1.
        result.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("dishId").GetInt32()).Should().Equal(1, 2);
        context.Grants.Single().DishIds.Should().Equal(1, 2);
    }

    // TEST-45: A dish picked from the chat's own suggestion by its dishId is that exact dish at that restaurant, never another branch of the same name;
    // an id of a real catalog dish picked from a catalog search counts too, and an id the catalog does not hold goes back to the model.
    /// <summary>The name is not searched at all when the dish was picked by id.</summary>
    [Theory]
    [InlineData(2, true)]
    [InlineData(1, true)]
    [InlineData(99, false)]
    public async Task ExecuteAsync_PickedDishId_IsThatExactDish(int dishId, bool offered)
    {
        // STEP-01: Two branches of "Com rang" (a dish name); the suggestion showed the second one, at Quan B.
        var first = Named(1, "Cơm rang"); first.RestaurantId = 10;
        var second = Named(2, "Cơm rang"); second.RestaurantId = 11;
        var fixture = AgentTestData.Validator(first, second);
        var filters = new List<DishCandidateFilter>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(Capture.In(filters), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 2 });
        var catalog = new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>();
        var context = AgentTestData.Context();
        context.State = context.State with { MealSlots = ["lunch"], OfferedDishes = [new AgentOfferedDish(2, "Cơm rang", 11, "Quán B")],
            MealRequests = [new(1, "lunch", "Cơm rang", "Quán B", [], false, 11, dishId)] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object);

        // STEP-02: Run tools.ExecuteAsync with the plan call.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-03: Assert the offered dish alone was searched at its own restaurant, or that an unknown id was sent back.
        catalog.Verify(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        if (!offered) { result.GetProperty("status").GetString().Should().Be("invalid_arguments"); return; }
        // Day 2's lunch has no request, so it is searched as usual; day 1's lunch searches only the picked dish.
        var restaurant = dishId == 2 ? 11 : 10;
        filters.Should().Contain(filter => filter.DishIds.SequenceEqual(new[] { dishId }) && filter.RestaurantId == restaurant);
        filters.Should().NotContain(filter => filter.DishIds.Contains(3 - dishId));
    }

    // TEST-46: Two dishes picked from a suggestion with no day or meal ("lập lịch có 2 món trên") each get a meal of their own and are both in the plan,
    // instead of being refused as one scope.
    /// <summary>Each picked dish is placed on its own meal and granted there.</summary>
    [Fact]
    public async Task ExecuteAsync_TwoPickedDishesWithoutMeal_EachGetsAMeal()
    {
        // STEP-01: Two offered dishes of Pho Thuy and an ordinary dish for the other meals.
        var first = Named(126, "Cơm Rang Thập Cẩm"); first.RestaurantId = 66;
        var second = Named(127, "Cơm Rang Dưa Bò"); second.RestaurantId = 66;
        var fixture = AgentTestData.Validator(first, second, AgentTestData.Dish(1));
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => filter.DishIds.Count > 0 ? filter.DishIds.ToArray() : new[] { 1 });
        var context = AgentTestData.Context();
        context.State = context.State with { MealSlots = ["lunch", "dinner"],
            OfferedDishes = [new AgentOfferedDish(126, "Cơm Rang Thập Cẩm", 66, "Phở Thúy"), new AgentOfferedDish(127, "Cơm Rang Dưa Bò", 66, "Phở Thúy")],
            MealRequests = [new(null, null, "Cơm Rang Thập Cẩm", "Phở Thúy", [], false, 66, 126), new(null, null, "Cơm Rang Dưa Bò", "Phở Thúy", [], false, 66, 127)] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>().Object);

        // STEP-02: Run tools.ExecuteAsync with the plan call.
        await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-03: Assert each picked dish sits on a different meal and is granted.
        var placed = context.State.MealRequests.Where(request => request.DishId is not null).ToArray();
        placed.Should().HaveCount(2).And.OnlyContain(request => request.DayNumber != null && request.MealSlot != null);
        placed.Select(request => (request.DayNumber, request.MealSlot)).Distinct().Should().HaveCount(2);
        context.Grants.SelectMany(grant => grant.DishIds).Should().Contain(new[] { 126, 127 });
    }

    // TEST-47: fromOffered with offeredMeals keeps the suggested dishes to those meals only; every other meal is searched over the whole catalog
    /// <summary>Day 1 lunch searches only the offered dishes; the other meals search everything.</summary>
    [Fact]
    public async Task ExecuteAsync_FromOfferedForSomeMeals_LimitsOnlyThoseMeals()
    {
        // STEP-01: Two offered dishes and an ordinary one; capture every search.
        var fixture = AgentTestData.Validator(Named(126, "Cơm A"), Named(127, "Cơm B"), AgentTestData.Dish(1));
        var filters = new List<DishCandidateFilter>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(Capture.In(filters), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => filter.DishIds.Count > 0 ? filter.DishIds.ToArray() : new[] { 1 });
        var context = AgentTestData.Context();
        context.State = context.State with { MealSlots = ["lunch", "dinner"],
            OfferedDishes = [new AgentOfferedDish(126, "Cơm A", 1, "Real restaurant"), new AgentOfferedDish(127, "Cơm B", 1, "Real restaurant")] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Plan the trip with only day 1 lunch from the offered dishes.
        context.Request.Content = "bữa trưa ngày 1 lấy từ mấy món trên";
        await tools.ExecuteAsync(context, Call(Input() with { Province = null, FromOffered = true, OfferedQuote = "mấy món trên", OfferedMeals = [new AgentScope(1, "lunch")] }), CancellationToken.None);

        // STEP-03: Assert only the day 1 lunch search was limited to the offered dishes.
        filters.Where(filter => filter.DishIds.Count > 0).Should().NotBeEmpty().And.OnlyContain(filter => filter.DishIds.OrderBy(id => id).SequenceEqual(new[] { 126, 127 }));
        filters.Should().Contain(filter => filter.DishIds.Count == 0, "the other meals search the whole catalog");
        context.Grants.Single(grant => grant.DayNumber == 1 && grant.MealSlot == "lunch").DishIds.Should().OnlyContain(id => id == 126 || id == 127);
    }

    // TEST-48: A dish the user names for a meal stays a candidate even when the plan already has it at another meal:
    // the no-repeat rule only covers dishes the backend picks itself.
    /// <summary>Grants the named dish for the named meal although the source plan serves it elsewhere.</summary>
    [Fact]
    public async Task ExecuteAsync_NamedDishAlreadyInPlan_StaysCandidate()
    {
        // STEP-01: Prepare fixture, catalog and context and stub GetCandidateIdsAsync and SearchAsync.
        var fixture = AgentTestData.Validator(Named(1, "Phở"));
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => filter.ExcludeDishIds.Contains(1) ? [] : new[] { 1 });
        var catalog = new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>();
        catalog.Setup(x => x.SearchAsync("dish", "Phở", "Da Nang", 21, It.IsAny<CancellationToken>())).ReturnsAsync([new(1, "Phở", 10, "Quán A", "Da Nang", "1 A", true)]);
        var context = AgentTestData.Context(AgentTestData.Snapshot(AgentTestData.Item(1, "a", 1) with { DishName = "Phở" }));
        context.State = context.State with { MealSlots = ["lunch", "dinner"], MealRequests = [new(2, "dinner", "Phở", null, [])] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object);

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input() with { Scope = "slot", DayNumber = 2, MealSlot = "dinner" }), CancellationToken.None);

        // STEP-03: Assert the result of result.GetProperty and the result of context.Grants.Single.
        result.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("dishId").GetInt32()).Should().Equal(1);
        context.Grants.Single().DishIds.Should().Equal(1);
    }

    // TEST-49: Caller cancellation during the per-meal candidate query propagates and issues no grant.
    /// <summary>Verifies the cancellation token reaches the catalog query and is not converted into a tool result.</summary>
    [Fact]
    public async Task ExecuteAsync_CallerCancellation_Propagates()
    {
        // STEP-01: Create fixture through AgentTestData.Validator.
        var fixture = AgentTestData.Validator(AgentTestData.Dish());
        // STEP-02: Stub fixture.GetCandidateIdsAsync.
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>()))
            .Returns((DishCandidateFilter _, int _, CancellationToken ct) => { ct.ThrowIfCancellationRequested(); return Task.FromResult<IReadOnlyList<int>>(new[] { 1 }); });
        // STEP-03: Get context from AgentTestData.Context, set context.State to a copy of context.State, create tools as AgentToolExecutor and 2 more.
        var context = AgentTestData.Context();
        context.State = context.State with { MealSlots = ["breakfast", "lunch"] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();

        // STEP-04: Assert tools.ExecuteAsync() throws OperationCanceledException and context.Grants is empty.
        await ((Func<Task>)(async () => await tools.ExecuteAsync(context, Call(Input()), cancellation.Token))).Should().ThrowAsync<OperationCanceledException>();
        context.Grants.Should().BeEmpty();
    }

    // TEST-50: A recommendation requested before the budget, duration or province is known returns missing_trip_details, flags the turn,
    // keeps the taste the model just accepted and never queries the catalog or reco; covers budget, days and province.
    /// <summary>Ensures missing trip values become a user question instead of a contract failure that turns the chat into HTTP 503.</summary>
    [Theory]
    [InlineData("days")][InlineData("province")]
    public async Task ExecuteAsync_TripDetailsMissing_ReturnsNoticeWithoutRanking(string missing)
    {
        // STEP-01: Create fixture through AgentTestData.Validator.
        // STEP-02: Mock IRecommendationService.
        var fixture = AgentTestData.Validator(); var reco = new Mock<IRecommendationService>();
        // STEP-03: Get context from AgentTestData.Context, set context.State to a test value, derive input from a copy of Input() and create tools as AgentToolExecutor.
        var context = AgentTestData.Context();
        context.State = missing switch
        {
            "budget" => context.State with { BudgetAmount = null },
            "days" => context.State with { NumDays = null },
            _ => context.State with { Province = null }
        };
        context.Request.Content = "chua vừa";
        var input = Input() with { State = context.State with { TasteTargets = [new("sour", .5, "chua vừa")] } };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object, new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-04: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(input), CancellationToken.None);

        // STEP-05: Assert result.status is "missing_trip_details" and result.items.length is 0.
        result.GetProperty("status").GetString().Should().Be("missing_trip_details");
        result.GetProperty("items").GetArrayLength().Should().Be(0);
        // STEP-06: Assert context.TripDetailsMissing is true, context.State.TasteTargets equals a new AgentTasteTarget and context.Grants is empty.
        context.TripDetailsMissing.Should().BeTrue();
        context.State.TasteTargets.Should().Equal(new AgentTasteTarget("sour", .5));
        context.Grants.Should().BeEmpty();
        // STEP-07: Verify GetCandidateIdsAsync is never called and reco receives no other calls.
        fixture.Dishes.Verify(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        reco.VerifyNoOtherCalls();
    }

    // TEST-51: A per-meal search grants the meal quota to the model and keeps the rest of the ranked distinct names as a reserve grant
    // for the same position, which is never returned to the model.
    /// <summary>Keeps unused ranked dishes available for backend repeat repair without enlarging the model's payload.</summary>
    [Fact]
    public async Task ExecuteAsync_PerMealSearch_KeepsRestOfRankingAsHiddenReserve()
    {
        // STEP-01: Create lunchTag as ANGI.Domain.Entities.Tag, create mainTag as ANGI.Domain.Entities.Tag, get catalog from Select().ToArray and 1 more.
        var lunchTag = new ANGI.Domain.Entities.Tag { Id = 2, Code = "lunch", Name = "Bữa trưa", TagType = ANGI.Domain.Enums.TagType.MealTime };
        var mainTag = new ANGI.Domain.Entities.Tag { Id = 5, Code = "local_sf_main", Name = "Món Chính", TagType = ANGI.Domain.Enums.TagType.Category };
        var catalog = new[] { "Phở", "Bún chả", "Cơm tấm", "Bánh xèo", "Miến", "Bún riêu" }.Select((name, index) => Named(index + 1, name, mainTag, lunchTag)).ToArray();
        var fixture = AgentTestData.Validator(catalog);
        // STEP-02: Stub fixture.GetCandidateIdsAsync.
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1, 2, 3, 4, 5, 6 });
        // STEP-03: Get context from AgentTestData.Context, set context.State to a copy of context.State and create tools as AgentToolExecutor.
        var context = AgentTestData.Context();
        context.State = context.State with { NumDays = 1, MealSlots = ["lunch"] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-04: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-05: Assert context.Grants.Single().DishIds equals 1.
        // Một ngày trong phạm vi: suất 1 + 2 = 3 món cho model, 3 món còn lại làm dự phòng.
        context.Grants.Single().DishIds.Should().Equal(1, 2, 3);
        // STEP-06: Get reserve from context.ReserveGrants.Single.
        var reserve = context.ReserveGrants.Single();
        // STEP-07: Assert reserve.DishIds equals 4, (reserve.DayNumber, reserve.MealSlot) is ((short?)null, "lunch") and 1 more.
        reserve.DishIds.Should().Equal(4, 5, 6);
        (reserve.DayNumber, reserve.MealSlot).Should().Be(((short?)null, "lunch"));
        result.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("dishId").GetInt32()).Should().Equal(1, 2, 3);
    }

    // TEST-52: A dish with the same name as a dish kept outside the edited slot is not offered again, even at another restaurant.
    /// <summary>Prevents "món khác" from returning the same dish name from a different restaurant.</summary>
    [Fact]
    public async Task ExecuteAsync_EditedSlot_ExcludesSameNameAtOtherRestaurant()
    {
        // STEP-01: Create lunchTag as ANGI.Domain.Entities.Tag and create fixture through AgentTestData.Validator.
        var lunchTag = new ANGI.Domain.Entities.Tag { Id = 2, Code = "lunch", Name = "Bữa trưa", TagType = ANGI.Domain.Enums.TagType.MealTime };
        var fixture = AgentTestData.Validator(Named(1, "Phở", lunchTag), Named(2, "Phở", lunchTag), Named(4, "Bún", lunchTag));
        // STEP-02: Stub fixture.GetCandidateIdsAsync.
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1, 2, 4 });
        // STEP-03: Get context from AgentTestData.Context and create tools as AgentToolExecutor.
        var context = AgentTestData.Context(AgentTestData.Snapshot(AgentTestData.Item(1, "a", 1) with { DishName = "Phở" }, AgentTestData.Item(3, "b", 2) with { DishName = "Cơm" }));
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-04: Run tools.ExecuteAsync with context.
        await tools.ExecuteAsync(context, Call(Input() with { Scope = "slot", DayNumber = 2, MealSlot = "lunch" }), CancellationToken.None);

        // STEP-05: Assert context.Grants.Single().DishIds equals 4.
        context.Grants.Single().DishIds.Should().Equal(4);
    }

    // TEST-53: Malformed recommendation arguments from the model come back as invalid_arguments with the reason, without ranking or failing
    // the turn; covers topK 0 and 2001, missing day, missing meal, another province, radius, fractional price, a negative
    // excluded ID, an unknown tag and a day beyond the trip.
    /// <summary>Lets the model correct a bad tool call within the turn instead of turning the chat into HTTP 503 or 409.</summary>
    [Theory]
    [InlineData("top-zero")][InlineData("top-large")][InlineData("day-missing")][InlineData("slot-missing")]
    [InlineData("province")][InlineData("radius")][InlineData("price")][InlineData("excluded-id")][InlineData("unknown-tag")][InlineData("day-beyond-trip")]
    public async Task ExecuteAsync_InvalidArguments_ReturnsErrorToModelWithoutRanking(string area)
    {
        // STEP-01: Create fixture through AgentTestData.Validator.
        // STEP-02: Mock IRecommendationService and IAgentTelemetry.
        var fixture = AgentTestData.Validator(); var reco = new Mock<IRecommendationService>(); var telemetry = new Mock<IAgentTelemetry>();
        // STEP-03: Get context from AgentTestData.Context, derive input from the expected value and create tools as AgentToolExecutor.
        var context = AgentTestData.Context();
        var input = area switch
        {
            "top-zero" => Input() with { TopK = 0 }, "top-large" => Input() with { TopK = 2001 },
            "day-missing" => Input() with { Scope = "day" },
            "slot-missing" => Input() with { Scope = "slot", DayNumber = 1 }, "province" => Input() with { Province = "Other" },
            "radius" => Input() with { RadiusKm = 51 }, "price" => Input() with { MaxPricePerMeal = 1.5m },
            "excluded-id" => Input() with { ExcludeDishIds = [-1] }, "unknown-tag" => Input() with { TagIds = [99] },
            _ => Input() with { Scope = "day", DayNumber = 9 }
        };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object, new(), new(fixture.Routes.Object), new(), telemetry.Object);

        // STEP-04: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(input), CancellationToken.None);

        // STEP-05: Assert result.status is "invalid_arguments", result.warnings[0] has a value and 1 more.
        result.GetProperty("status").GetString().Should().Be("invalid_arguments");
        result.GetProperty("warnings")[0].GetString().Should().NotBeNullOrWhiteSpace();
        if (area == "unknown-tag") result.GetProperty("warnings")[0].GetString().Should().Contain("Tag 99");
        // STEP-06: Assert context.ToolNotice is null and context.Grants is empty.
        context.ToolNotice.Should().BeNull(); context.Grants.Should().BeEmpty();
        // STEP-07: Verify reco receives no other calls and Record is called once.
        reco.VerifyNoOtherCalls();
        telemetry.Verify(x => x.Record("tool_argument_error", 7, It.IsAny<long?>(), It.IsAny<long?>(), It.IsAny<object?>()), Times.Once);
    }

    // TEST-54: A start date already past is refused to the model and leaves the trip with no start date, so the old day does not come back; no plan
    // is made in that turn, so a second ranking without the date is refused too.
    /// <summary>Keeps the state in step with a reply saying the day has passed, and asks for another day instead of planning.</summary>
    [Fact]
    public async Task ExecuteAsync_PastStartDate_RefusesAndClearsTheStartDate()
    {
        // STEP-01: Create fixture, mocks, and a context whose trip starts on 2026-12-20 with today fixed at 2026-12-11.
        var fixture = AgentTestData.Validator(); var reco = new Mock<IRecommendationService>(); var telemetry = new Mock<IAgentTelemetry>();
        var context = AgentTestData.Context();
        context.State = context.State with { StartDate = new DateOnly(2026, 12, 20) };
        var clock = new NowClock(new DateTimeOffset(2026, 12, 11, 3, 0, 0, TimeSpan.Zero));
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object, new(clock), new(fixture.Routes.Object), new(), telemetry.Object, clock: clock);

        // STEP-02: Run a ranking whose state moves the start to yesterday.
        var result = await tools.ExecuteAsync(context, Call(Input() with { State = context.State with { StartDate = new DateOnly(2026, 12, 10) } }), CancellationToken.None);

        // STEP-03: Assert the call is refused with the reason, the turn may not plan and the trip has no start date.
        result.GetProperty("status").GetString().Should().Be("past_start_date");
        result.GetProperty("instruction").GetString().Should().Contain("10/12/2026");
        context.PlanRefusal.Should().Contain("10/12/2026");
        context.State.StartDate.Should().BeNull();

        // STEP-04: Run the ranking again without a start date, as the model did, and assert it is refused too.
        var again = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);
        again.GetProperty("status").GetString().Should().Be("plan_refused");

        // STEP-05: Verify nothing was ranked.
        reco.VerifyNoOtherCalls();
    }

    // TEST-55: An exact search_catalog match is kept only as an answer fact, never as a notice that replaces a clarification, while an
    // unfound name becomes both the turn notice and the catalog notice; covers a found and an unfound restaurant.
    /// <summary>Stops "Mình tìm thấy đúng món/quán bạn hỏi trên ANGI." from being sent as the reply to an unrelated question.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_SearchCatalog_FoundIsAnswerOnlyAndUnfoundIsNotice(bool found)
    {
        // STEP-01: Create fixture through AgentTestData.Validator.
        var fixture = AgentTestData.Validator();
        // STEP-02: Mock ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository; stub catalog.SearchAsync.
        var catalog = new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>();
        catalog.Setup(x => x.SearchAsync("restaurant", "Lẩu Bò Mai", "Da Nang", 21, It.IsAny<CancellationToken>())).ReturnsAsync(found
            ? [new(575, "Lẩu Bò Mai", 575, "Lẩu Bò Mai", "Da Nang", "2 Tống Duy Tân", true)] : []);
        catalog.Setup(x => x.SearchAsync("restaurant", "Lẩu Bò Mai", null, 21, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        // STEP-03: Get context from AgentTestData.Context, create tools as AgentToolExecutor and create call as AgentToolCall.
        var context = AgentTestData.Context();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object);
        var call = new AgentToolCall("s", "search_catalog", JsonSerializer.SerializeToElement(new AgentCatalogInput("restaurant", "Lẩu Bò Mai", "Da Nang"), AgentJson.Options));

        // STEP-04: Run tools.ExecuteAsync with context and call and keep result.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-05: Assert result.status is found ? "found" : "not_found", depending on found, context.ToolNotice is null, context.CatalogNotice is null and 4 more.
        result.GetProperty("status").GetString().Should().Be(found ? "found" : "not_found");
        if (found)
        {
            context.ToolNotice.Should().BeNull(); context.CatalogNotice.Should().BeNull();
            context.CatalogAnswer.Should().StartWith("Mình tìm thấy đúng món/quán bạn hỏi trên ANGI.");
        }
        else
        {
            context.ToolNotice.Should().StartWith("Chưa tìm thấy món/quán"); context.CatalogNotice.Should().Be(context.ToolNotice);
            context.CatalogAnswer.Should().BeNull();
        }
    }

    // TEST-56: A branch whose name is longer than the name the user gave resolves once the user was asked to choose for that name;
    // covers no ID, a listed ID after the question, a listed ID the model picked before any question, and an unlisted ID.
    /// <summary>Fixes the loop where "Cháo Súp Linh Hoa" kept asking which branch (Round 2) without letting the model pick a branch unasked (Round 3, AG-22).</summary>
    [Theory]
    [InlineData(null, true, "ambiguous")]
    [InlineData(576L, true, "found")]
    [InlineData(576L, false, "ambiguous")]
    [InlineData(999L, true, "ambiguous")]
    public async Task ExecuteAsync_SearchCatalog_ChosenBranchResolves(long? selectedId, bool asked, string status)
    {
        // STEP-01: Stub catalog.SearchAsync with two branches named longer than the searched name.
        var fixture = AgentTestData.Validator();
        var catalog = new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>();
        catalog.Setup(x => x.SearchAsync("restaurant", "Cháo Linh", "Da Nang", 21, It.IsAny<CancellationToken>())).ReturnsAsync(
            [new(575, "Cháo Linh - Hoàng Văn Thái", 575, "Cháo Linh - Hoàng Văn Thái", "Da Nang", "4 Hoàng Văn Thái", true),
             new(576, "Cháo Linh - Trần Khát Chân", 576, "Cháo Linh - Trần Khát Chân", "Da Nang", "530 Trần Khát Chân", true)]);
        catalog.Setup(x => x.SearchAsync("restaurant", "Cháo Linh", null, 21, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object);
        var call = new AgentToolCall("s", "search_catalog", JsonSerializer.SerializeToElement(new AgentCatalogInput("restaurant", "Cháo Linh", "Da Nang", selectedId), AgentJson.Options));

        // STEP-02: Run tools.ExecuteAsync and keep result, with or without the name recorded as asked.
        var context = AgentTestData.Context();
        if (asked) context.State = context.State with { CatalogChoices = [AgentScopedPlanning.Normalize("Cháo Linh")!] };
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the status, that a found branch is the chosen one, and that an ambiguous name is remembered for the question.
        result.GetProperty("status").GetString().Should().Be(status);
        if (status == "found") result.GetProperty("matches").EnumerateArray().Single().GetProperty("id").GetInt64().Should().Be(576);
        else context.AmbiguousNames.Should().Contain(AgentScopedPlanning.Normalize("Cháo Linh")!);
    }

    // TEST-57: A named dish without a meal is placed on one fitting meal before ranking, so other meals keep their own candidates.
    /// <summary>Fixes "phải có món X" filtering every meal to X and ending in "no candidates for breakfast".</summary>
    [Fact]
    public async Task ExecuteAsync_NamedDishWithoutMeal_IsPlacedOnOneMeal()
    {
        // STEP-01: Create fixture through AgentTestData.Validator.
        var fixture = AgentTestData.Validator(Named(1, "Phở"), Named(2, "Bún"));
        // STEP-02: Mock ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository; stub fixture.GetCandidateIdsAsync and catalog.SearchAsync.
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => filter.DishIds.Count > 0 ? [1] : new[] { 2 });
        var catalog = new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>();
        catalog.Setup(x => x.SearchAsync("dish", "Phở", "Da Nang", 21, It.IsAny<CancellationToken>())).ReturnsAsync([new(1, "Phở", 10, "Quán A", "Da Nang", "1 A", true)]);
        // STEP-03: Get context from AgentTestData.Context, set context.Request.Content to a test text, set context.State to a copy of context.State and 1 more.
        var context = AgentTestData.Context();
        context.Request.Content = "nhất định phải có món Phở";
        context.State = context.State with { MealSlots = ["breakfast", "lunch"], MealRequests = [new(null, null, "Phở", null, [])] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object);

        // STEP-04: Run tools.ExecuteAsync with context.
        await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-05: Assert context.State.MealRequests equals a new AgentMealRequest and context.PlacedRequests equals a new AgentMealRequest.
        context.State.MealRequests.Should().Equal(new AgentMealRequest(1, "lunch", "Phở", null, []));
        context.PlacedRequests.Should().Equal(new AgentMealRequest(1, "lunch", "Phở", null, []));
    }

    // TEST-58: A budget sent without the user's words goes back asking for those words, with no "keep the old value" way out;
    // a quote the user wrote earlier in any wording ("8 lít") is accepted, since the backend only checks the user really wrote it.
    /// <summary>The refusal asks for the quote; slang copied from an earlier message passes.</summary>
    [Theory]
    [InlineData(null, "invalid_arguments")]
    [InlineData("8 lít", "ranked")]
    public async Task ExecuteAsync_BudgetQuote_AsksForUserWordsOrAcceptsEarlierSlang(string? quote, string outcome)
    {
        // STEP-01: Prepare fixture, context and tools and stub GetCandidateIdsAsync.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221));
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 221 });
        var context = AgentTestData.Context();
        context.History.Add(new("user", "ngân sách của tôi có 8 lít thôi"));
        context.Request.Content = "ok";
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input() with { State = context.State with { BudgetAmount = 800000, BudgetQuote = quote } }), CancellationToken.None);

        // STEP-03: Assert the outcome in each case.
        if (outcome == "invalid_arguments")
        {
            result.GetProperty("status").GetString().Should().Be(outcome);
            result.GetProperty("warnings")[0].GetString().Should().Contain("Chép đoạn chữ đó").And.NotContain("giữ nguyên");
        }
        else result.TryGetProperty("status", out var status).Should().BeFalse(status.ToString());
    }

    // TEST-59: "dựa vào các món like nhiều nhất" can mean an earlier list, not the latest one. offeredListIds limits the candidates to
    // the named lists (several are merged), no id means the latest list, and an id the state never stored goes back to the model.
    /// <summary>Covers one earlier list, two lists merged, the latest by default and an unknown id.</summary>
    [Theory]
    [InlineData(new[] { 1 }, new[] { 1 }, "ok")]
    [InlineData(new[] { 1, 2 }, new[] { 1, 2 }, "ok")]
    [InlineData(new int[0], new[] { 2 }, "ok")]
    [InlineData(new[] { 9 }, new int[0], "invalid_arguments")]
    public async Task ExecuteAsync_OfferedListIds_LimitToNamedLists(int[] listIds, int[] expected, string outcome)
    {
        // STEP-01: Prepare fixture, limits and context and stub GetCandidateIdsAsync.
        var fixture = AgentTestData.Validator(Named(1, "Phở"), Named(2, "Bún"));
        var limits = new List<int[]>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => { limits.Add([.. filter.DishIds]); return filter.DishIds.Count > 0 ? filter.DishIds.ToArray() : new[] { 1, 2 }; });
        var context = AgentTestData.Context();
        AgentOfferedDish pho = new(1, "Phở", 10, "Quán A"), bun = new(2, "Bún", 11, "Quán B");
        context.State = context.State with { NumDays = 1, MealSlots = ["lunch"], OfferedDishes = [bun],
            OfferedLists = [new(1, new AgentLastSuggestion(SortBy: "likes"), [pho]), new(2, new AgentLastSuggestion("dinner"), [bun])] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Run ExecuteAsync and keep result.
        context.Request.Content = "lập lịch từ mấy món trên";
        var result = await tools.ExecuteAsync(context, Call(Input() with { FromOffered = true, OfferedQuote = "mấy món trên", OfferedListIds = listIds }), CancellationToken.None);

        // STEP-03: Assert the outcome in each case.
        if (outcome == "invalid_arguments") { result.GetProperty("status").GetString().Should().Be(outcome); limits.Should().BeEmpty(); return; }
        limits[0].Should().BeEquivalentTo(expected);
    }

    // TEST-60: fromOffered ranks only the suggested dishes that fit, and a meal they cannot fill is ranked over the whole catalog with a warning; without it the catalog is used.
    /// <summary>"Dựa vào các món trên hãy lập lịch" limits the candidates to the suggestion instead of pinning each dish to a meal.</summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(true, 3)]
    public async Task ExecuteAsync_FromOffered_RanksOnlySuggestedDishes(bool fromOffered, int days)
    {
        // STEP-01: Create a catalog with a suggested dish (1) and another (2), and record the dish ids each search was limited to.
        var fixture = AgentTestData.Validator(Named(1, "Phở"), Named(2, "Bún"));
        var limits = new List<int[]>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) =>
            {
                limits.Add([.. filter.DishIds]);
                return filter.DishIds.Count > 0 ? filter.DishIds.Where(id => id == 1).ToArray() : new[] { 1, 2 };
            });
        var context = AgentTestData.Context();
        context.State = context.State with { NumDays = (short)days, MealSlots = ["lunch"], OfferedDishes = [new(1, "Phở", 10, "Quán A")] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Run tools.ExecuteAsync with context.
        context.Request.Content = "lập lịch từ mấy món trên";
        var result = await tools.ExecuteAsync(context, Call(Input() with { FromOffered = fromOffered, OfferedQuote = fromOffered ? "mấy món trên" : null }), CancellationToken.None);

        // STEP-03: Assert the search was limited to the suggestion only when the list covers the meals; one dish for three lunches is ranked over the
        // catalog with the listed dish first and a warning naming the counts.
        var tooFew = fromOffered && days == 3;
        limits[0].Should().Equal(fromOffered && !tooFew ? [1] : Array.Empty<int>());
        var warned = result.GetProperty("warnings").EnumerateArray().Any(x => x.GetString()!.StartsWith("Danh sách vừa gợi ý chỉ có 1 món cho 3 bữa"));
        warned.Should().Be(tooFew);
        if (tooFew) result.GetProperty("items")[0].GetProperty("dishId").GetInt32().Should().Be(1);
    }

    // TEST-61: A day that declares only lunch reads lunch's request, so a dish the user named for it filters the search.
    /// <summary>The scope of a whole day used to read breakfast's request first, and a dish named for lunch on a lunch-only trip was ignored.</summary>
    [Fact]
    public async Task ExecuteAsync_LunchOnlyDay_ReadsLunchRequest()
    {
        // STEP-01: Create a catalog searched by dish id and a lunch-only trip naming a dish for lunch on day 1.
        var fixture = AgentTestData.Validator(Named(1, "Phở"), Named(2, "Bún"));
        var limits = new List<int[]>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => { limits.Add([.. filter.DishIds]); return filter.DishIds.Count > 0 ? [1] : new[] { 2 }; });
        var catalog = new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>();
        catalog.Setup(x => x.SearchAsync("dish", "Phở", "Da Nang", 21, It.IsAny<CancellationToken>())).ReturnsAsync([new(1, "Phở", 10, "Quán A", "Da Nang", "1 A", true)]);
        var context = AgentTestData.Context();
        context.Request.Content = "bữa trưa ngày 1 ăn Phở";
        context.State = context.State with { MealSlots = ["lunch"], MealRequests = [new(1, "lunch", "Phở", null, [])] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object);

        // STEP-02: Run tools.ExecuteAsync with context.
        await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-03: Assert one search was limited to the named dish.
        limits.Should().Contain(ids => ids.SequenceEqual(new[] { 1 }));
    }

    // TEST-62: A request already on a meal stays on it, whatever the wording and whatever meal the restaurant usually serves.
    /// <summary>The backend no longer moves a placed request by reading the user's wording (a named dish goes on the meal it was put on).</summary>
    [Theory]
    [InlineData("đổi sang quán Lẩu Bò", "lunch")]
    [InlineData("bữa trưa ngày 1 ăn ở quán Lẩu Bò", "lunch")]
    public async Task ExecuteAsync_RequestOnAMeal_StaysOnIt(string content, string expected)
    {
        // STEP-01: Create fixture through AgentTestData.Validator.
        var fixture = AgentTestData.Validator(Named(1, "Lẩu"));
        // STEP-02: Mock ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository; stub fixture.GetCandidateIdsAsync and catalog.SearchAsync.
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => filter.CompatibleMealTimeCode == "dinner" ? [1] : Array.Empty<int>());
        var catalog = new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>();
        catalog.Setup(x => x.SearchAsync("restaurant", "Lẩu Bò", "Da Nang", 21, It.IsAny<CancellationToken>())).ReturnsAsync([new(10, "Lẩu Bò", 10, "Lẩu Bò", "Da Nang", "1 A", true)]);
        // STEP-03: Get context from AgentTestData.Context, set context.Request.Content to content, set context.State to a copy of context.State and 1 more.
        var context = AgentTestData.Context();
        context.Request.Content = content;
        context.State = context.State with { MealSlots = ["lunch", "dinner"], MealRequests = [new(1, "lunch", null, "Lẩu Bò", [])] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object);

        // STEP-04: Run tools.ExecuteAsync with context.
        await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-05: Assert context.State.MealRequests.Single().MealSlot is expected.
        context.State.MealRequests.Single().MealSlot.Should().Be(expected);
    }

    // TEST-63: An unresolved name keeps its wide request so the ranking step reports it as a catalog question.
    /// <summary>Ensures placement never hides a dish the catalog does not have.</summary>
    [Fact]
    public async Task ExecuteAsync_UnknownNamedDish_StaysUnplacedAndAsks()
    {
        // STEP-01: Create fixture through AgentTestData.Validator.
        var fixture = AgentTestData.Validator();
        // STEP-02: Mock ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository; stub catalog.SearchAsync.
        var catalog = new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>();
        catalog.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), 21, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        // STEP-03: Get context from AgentTestData.Context, set context.Request.Content to a test text, set context.State to a copy of context.State and 1 more.
        var context = AgentTestData.Context();
        context.Request.Content = "phải có món Phở Sao Hỏa";
        context.State = context.State with { MealSlots = ["lunch"], MealRequests = [new(null, null, "Phở Sao Hỏa", null, [])] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object);

        // STEP-04: Run tools.ExecuteAsync with context.
        await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-05: Assert context.PlacedRequests is empty and context.ToolNotice contains the expected text.
        context.PlacedRequests.Should().BeEmpty();
        context.ToolNotice.Should().Contain("Phở Sao Hỏa");
    }

    // TEST-64: Pointing words are refused as a catalog name before any lookup and never become a "not found" notice.
    /// <summary>Stops "cái này" from producing a false claim that the dish is not in the catalog.</summary>
    [Fact]
    public async Task ExecuteAsync_SearchPointingWords_ReturnsArgumentErrorWithoutLookup()
    {
        // STEP-01: Create fixture through AgentTestData.Validator.
        var fixture = AgentTestData.Validator();
        // STEP-02: Mock ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository.
        var catalog = new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>();
        // STEP-03: Get context from AgentTestData.Context, create tools as AgentToolExecutor and create call as AgentToolCall.
        var context = AgentTestData.Context();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object);
        var call = new AgentToolCall("s", "search_catalog", JsonSerializer.SerializeToElement(new AgentCatalogInput("dish", "cái này"), AgentJson.Options));

        // STEP-04: Run tools.ExecuteAsync with context and call and keep result.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-05: Assert result.status is "invalid_arguments" and context.ToolNotice is null.
        result.GetProperty("status").GetString().Should().Be("invalid_arguments");
        context.ToolNotice.Should().BeNull();
        // STEP-06: Verify catalog receives no other calls.
        catalog.VerifyNoOtherCalls();
    }

    // TEST-65: Dishes the user replaced earlier are not ranked again; when they are the only candidates they are still offered.
    /// <summary>Prevents repeated "món khác" from cycling back while never leaving a meal without candidates.</summary>
    [Theory]
    [InlineData(new[] { "Bún" }, new[] { 1 })]
    [InlineData(new[] { "Phở", "Bún" }, new[] { 1, 2 })]
    public async Task ExecuteAsync_ReplacedDishes_ExcludedUnlessOnlyChoice(string[] replaced, int[] expected)
    {
        // STEP-01: Create fixture through AgentTestData.Validator.
        var fixture = AgentTestData.Validator(Named(1, "Phở"), Named(2, "Bún"));
        // STEP-02: Stub fixture.GetCandidateIdsAsync.
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1, 2 });
        // STEP-03: Get context from AgentTestData.Context, set context.State to a copy of context.State and create tools as AgentToolExecutor.
        var context = AgentTestData.Context();
        context.State = context.State with { MealSlots = ["lunch"], ReplacedDishNames = replaced };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-04: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-05: Assert result.items.EnumerateArray().Select(filtered) equals expected.
        result.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("dishId").GetInt32()).Should().Equal(expected);
    }

    // TEST-66: One full search splits days with different places, each searched around its own place, while a day without one searches the whole province and keeps its own grant.
    /// <summary>Ensures the model needs one call for the whole itinerary and that candidates of one day never authorize another.</summary>
    [Fact]
    public async Task ExecuteAsync_ItineraryDays_SearchEachDayAroundItsPlace()
    {
        // STEP-01: Create fixture through AgentTestData.Validator and create filters as List<DishCandidateFilter>.
        var fixture = AgentTestData.Validator(Named(1, "Phở"), Named(2, "Bún"), Named(3, "Cơm"));
        var filters = new List<DishCandidateFilter>();
        // STEP-02: Stub fixture.GetCandidateIdsAsync.
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>()))
            .Callback((DishCandidateFilter filter, int _, CancellationToken _) => filters.Add(filter))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => filter.Area?.Latitude == 16.05m ? new[] { 1 } : filter.Area?.Latitude == 16.06m ? new[] { 2 } : new[] { 3 });
        // STEP-03: Get context from AgentTestData.Context, set context.State to a copy of context.State and create tools as AgentToolExecutor.
        var context = AgentTestData.Context();
        context.State = context.State with { NumDays = 3, MealSlots = ["lunch"], DayAreas = [new(1, "A", 16.05m, 108.2m, 3m), new(2, "B", 16.06m, 108.2m, 5m)] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-04: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-05: Assert filters.Select(filtered) equals 3m, context.Grants.Select(filtered) equals ((short?)1, 1) and result.scopedResults.length is 3.
        filters.Select(filter => filter.Area?.RadiusKm).Should().Equal(3m, 5m, null);
        context.Grants.Select(grant => (grant.DayNumber, grant.DishIds.Single())).Should().Equal(((short?)1, 1), ((short?)2, 2), ((short?)3, 3));
        result.GetProperty("scopedResults").GetArrayLength().Should().Be(3);
    }

    // TEST-67: A place the itinerary holds is refused as a catalog name before any lookup, so the reply never claims it is "not found"; other names are still searched.
    /// <summary>Stops the failure of the reported conversation, where "Hoàn Kiếm" was searched as a restaurant name.</summary>
    [Fact]
    public async Task ExecuteAsync_SearchItineraryPlace_ReturnsArgumentErrorWithoutLookup()
    {
        // STEP-01: Create fixture through AgentTestData.Validator.
        var fixture = AgentTestData.Validator();
        // STEP-02: Mock ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository.
        var catalog = new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>();
        // STEP-03: Get context from AgentTestData.Context, set context.State to a copy of context.State, create tools as AgentToolExecutor and 1 more.
        var context = AgentTestData.Context();
        context.State = context.State with { DayAreas = [new(1, "Hoàn Kiếm", 16.05m, 108.2m, 3m)] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object);
        var call = new AgentToolCall("s", "search_catalog", JsonSerializer.SerializeToElement(new AgentCatalogInput("restaurant", "hoàn kiếm"), AgentJson.Options));

        // STEP-04: Run tools.ExecuteAsync with context and call and keep result.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-05: Assert result.status is "invalid_arguments" and context.ToolNotice is null.
        result.GetProperty("status").GetString().Should().Be("invalid_arguments");
        context.ToolNotice.Should().BeNull();
        // STEP-06: Verify catalog receives no other calls.
        catalog.VerifyNoOtherCalls();
    }

    // TEST-68: A named place offers the nearer of two dishes with nearly equal scores first, asks reco for the deep list, and keeps a clearly better taste on top; covers a day of the itinerary and a whole-trip area.
    /// <summary>Ensures the near-first rule reaches the model's list and the grant order the backend repairs from.</summary>
    [Theory]
    [InlineData("day")]
    [InlineData("trip")]
    public async Task ExecuteAsync_NamedPlace_PrefersNearerAmongNearlyEqual(string area)
    {
        // STEP-01: Unpack (tools, reco, context) from NearbyScenario(), set context.State to a copy of context.State and set context.State to a test value.
        var (tools, reco, context) = NearbyScenario();
        context.State = context.State with { MealSlots = ["lunch"], NumDays = 1 };
        context.State = area == "day"
            ? context.State with { DayAreas = [new(1, "Hoàn Kiếm", 16.05m, 108.2m, 5m)] }
            : context.State with { OriginMode = "pinned", OriginLatitude = 16.05m, OriginLongitude = 108.2m, OriginLabel = "Hoàn Kiếm", RadiusKm = 5m, NamedAreaLabel = "Hoàn Kiếm" };

        // STEP-02: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-03: Assert result.items.EnumerateArray().Select(filtered) equals 2 and context.Grants.Single().DishIds equals 2.
        result.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("dishId").GetInt32()).Should().Equal(2, 1, 3);
        context.Grants.Single().DishIds.Should().Equal(2, 1, 3);
        // STEP-04: Verify RecommendConversationAsync is called once.
        reco.Verify(x => x.RecommendConversationAsync(3, It.IsAny<IReadOnlyList<int>>(), new AgentLimits().MaxRanked, It.IsAny<RecommendationVector>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // TEST-69: Every case already handled keeps reco's order and depth; covers the whole province, GPS, a pinned map origin and a label that no longer matches the origin.
    /// <summary>Guards the user's rule that this new case must not change what the system already does.</summary>
    [Theory]
    [InlineData("province")]
    [InlineData("gps")]
    [InlineData("pinned")]
    [InlineData("stale-label")]
    public async Task ExecuteAsync_NoNamedPlace_KeepsRecoOrder(string area)
    {
        // STEP-01: Unpack (tools, reco, context) from NearbyScenario(), set context.State to a copy of context.State and set context.State to a test value.
        var (tools, reco, context) = NearbyScenario();
        context.State = context.State with { MealSlots = ["lunch"], NumDays = 1 };
        context.State = area switch
        {
            "gps" => context.State with { OriginMode = "gps", OriginLatitude = 16.05m, OriginLongitude = 108.2m, OriginLabel = "Vị trí hiện tại", RadiusKm = 5m },
            "pinned" => context.State with { OriginMode = "pinned", OriginLatitude = 16.05m, OriginLongitude = 108.2m, OriginLabel = "Nhà", RadiusKm = 5m },
            "stale-label" => context.State with { OriginMode = "gps", OriginLatitude = 16.05m, OriginLongitude = 108.2m, OriginLabel = "Vị trí hiện tại", RadiusKm = 5m, NamedAreaLabel = "Hoàn Kiếm" },
            _ => context.State
        };

        // STEP-02: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-03: Assert result.items.EnumerateArray().Select(filtered) equals 1.
        result.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("dishId").GetInt32()).Should().Equal(1, 2, 3);
        // STEP-04: Verify RecommendConversationAsync is called once.
        reco.Verify(x => x.RecommendConversationAsync(3, It.IsAny<IReadOnlyList<int>>(), 30, It.IsAny<RecommendationVector>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // TEST-70: A rating fallback has no taste score to compare, so a named place keeps its order.
    /// <summary>Ensures distance never replaces the rating order when reco did not rank the dishes.</summary>
    [Fact]
    public async Task ExecuteAsync_NamedPlaceWithRatingFallback_KeepsOrder()
    {
        // STEP-01: Unpack (tools, _, context) from NearbyScenario() and set context.State to a copy of context.State.
        var (tools, _, context) = NearbyScenario();
        context.State = context.State with { MealSlots = ["lunch"], NumDays = 1, Preferences = null, DayAreas = [new(1, "Hoàn Kiếm", 16.05m, 108.2m, 5m)] };

        // STEP-02: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-03: Assert result.items.EnumerateArray().Select(filtered) equals 1.
        result.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("dishId").GetInt32()).Should().Equal(1, 2, 3);
    }

    // TEST-71: A named place sends reco the nearest branch of a dish; without one the first-rated branch stays, as before.
    /// <summary>Ensures the same dish is offered close to the user only in the new case.</summary>
    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task ExecuteAsync_SameDishBranches_NearestOnlyForNamedPlace(bool named, int expected)
    {
        // STEP-01: Get far from Named, set far.Restaurant.Latitude to 16.08m, get near from Named, set near.Restaurant.Latitude to 16.051m and 1 more.
        var far = Named(1, "Phở"); far.Restaurant.Latitude = 16.08m;
        var near = Named(2, "Phở"); near.Restaurant.Latitude = 16.051m;
        var fixture = AgentTestData.Validator(far, near);
        // STEP-02: Stub fixture.GetCandidateIdsAsync.
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1, 2 });
        // STEP-03: Get context from AgentTestData.Context, set context.State to a copy of context.State and create tools as AgentToolExecutor.
        var context = AgentTestData.Context();
        context.State = context.State with { MealSlots = ["lunch"], NumDays = 1, DayAreas = named ? [new(1, "Hoàn Kiếm", 16.05m, 108.2m, 5m)] : null };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-04: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-05: Assert result.items.EnumerateArray().Single().dishId is expected.
        result.GetProperty("items").EnumerateArray().Single().GetProperty("dishId").GetInt32().Should().Be(expected);
    }

    // TEST-72: With no province said, the web search for a dish ANGI lacks looks in the only province ANGI has data for; with several, it guesses none
    // (the web looks across Việt Nam) unless the user's location points to one.
    /// <summary>Taking the first province in alphabetical order would send a Hà Nội user's search to Bắc Ninh once both have data.</summary>
    [Theory]
    [InlineData(new[] { "Hà Nội" }, false, "Hà Nội")]
    [InlineData(new[] { "Bắc Ninh", "Hà Nội" }, false, null)]
    [InlineData(new[] { "Bắc Ninh", "Hà Nội" }, true, "Hà Nội")]
    public async Task ExecuteAsync_MissingDishWithoutProvince_WebLooksInAKnownProvinceOnly(string[] provinces, bool located, string? expected)
    {
        // STEP-01: No dish holds the name; the catalog has the given provinces; the user may have shared a location in Hanoi.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221));
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 221 });
        var catalog = new Mock<IAgentCatalogRepository>();
        catalog.Setup(x => x.GetDishTextsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        catalog.Setup(x => x.GetProvincesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(provinces);
        catalog.Setup(x => x.NearestProvinceAsync(It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<CancellationToken>())).ReturnsAsync("Hà Nội");
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(),
            Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object);
        var context = AgentTestData.Context();
        context.State = located ? new AgentState { OriginLatitude = 21.03m, OriginLongitude = 105.85m } : new AgentState();
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(
            new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], NameQuery: "bánh cuốn"), AgentJson.Options));

        // STEP-02: Ask for the missing dish.
        await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the province the web will search.
        context.MissingDish!.Value.Province.Should().Be(expected);
    }

    // TEST-73: A day whose place has no ANGI restaurant within 2 km takes the nearest ones, and the model is told to say so with the distance; the turn
    // then adds what the web knows about that place.
    /// <summary>"Ngày 2 đi Tây Hồ" took Cửa Bắc 4 km away and the reply said nothing about Tây Hồ having no restaurant.</summary>
    [Theory]
    [InlineData(16.08, true)]
    [InlineData(16.051, false)]
    public async Task ExecuteAsync_PlaceWithoutRestaurant_IsToldAndMarked(double latitude, bool empty)
    {
        // STEP-01: A breakfast and a lunch dish, both 3.3 km or 0.1 km from the day's place.
        var pho = Named(1, "Phở"); pho.Restaurant.Latitude = (decimal)latitude;
        var bun = Named(2, "Bún"); bun.Restaurant.Latitude = (decimal)latitude;
        var fixture = AgentTestData.Validator(pho, bun);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => new[] { filter.CompatibleMealTimeCode == "lunch" ? 2 : 1 });
        var context = AgentTestData.Context();
        context.State = context.State with { MealSlots = ["breakfast", "lunch"], NumDays = 1, DayAreas = [new(1, "Hoàn Kiếm", 16.05m, 108.2m, 5m)] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Run the plan call.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-03: Assert the day is marked and the warning names the place only when no restaurant lies within 2 km.
        context.EmptyPlaces.ContainsKey(1).Should().Be(empty);
        System.Text.RegularExpressions.Regex.Unescape(result.GetRawText()).Contains("ANGI chưa có quán nào ở Hoàn Kiếm").Should().Be(empty);
    }

    // TEST-74: One meal with no dish in its named place refuses the whole plan, though another meal of the day has one: no meal is searched wider,
    // nothing is recorded as widened, the result says why, and a second ranking in the turn is refused too.
    /// <summary>Implements the chosen rule: a place too thin for every meal gets no plan, never dishes from the areas around it.</summary>
    [Fact]
    public async Task ExecuteAsync_MealWithoutDishInNamedPlace_RefusesTheWholePlan()
    {
        // STEP-01: Unpack (tools, filters, context) from WideningScenario() and set context.State to a copy of context.State.
        var (tools, filters, context) = WideningScenario((filter) => filter.CompatibleMealTimeCode == "lunch" || filter.Area?.RadiusKm >= 8m ? new[] { filter.CompatibleMealTimeCode == "lunch" ? 2 : 1 } : []);
        context.State = context.State with { NumDays = 1, MealSlots = ["breakfast", "lunch"], DayAreas = [new(1, "Hoàn Kiếm", 16.05m, 108.2m, 3m)] };

        // STEP-02: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-03: Assert each meal was searched once at 3 km, nothing widened, and the refusal.
        filters.Where(filter => filter.CompatibleMealTimeCode == "breakfast").Select(filter => filter.Area!.RadiusKm).Should().Equal(3m);
        filters.Where(filter => filter.CompatibleMealTimeCode == "lunch").Select(filter => filter.Area!.RadiusKm).Should().Equal(3m);
        context.State.WidenedMeals.Should().BeNull();
        result.GetProperty("status").GetString().Should().Be("place_too_few_restaurants");
        result.GetProperty("place").GetString().Should().Be("Hoàn Kiếm");

        // STEP-04: Run the ranking again and assert it is refused for the same reason.
        var again = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);
        again.GetProperty("status").GetString().Should().Be("plan_refused");
    }

    /// <summary>The refusal names the days of the plan asked in this call: a one-day plan asked over a three-day trip is refused as one day.</summary>
    [Fact]
    public async Task ExecuteAsync_ShortPlaceAfterLongerTrip_StatesTheAskedDays()
    {
        // STEP-01: A three-day trip; the call asks one day in a place with no breakfast.
        var (tools, _, context) = WideningScenario(filter => filter.CompatibleMealTimeCode == "lunch" ? [2] : []);
        var asked = context.State with { NumDays = 1, MealSlots = ["breakfast", "lunch"] };
        context.State = context.State with { NumDays = 3, MealSlots = ["breakfast", "lunch"], DayAreas = [new(1, "Sơn Tây", 16.05m, 108.2m, 3m)] };

        // STEP-02: Run the one-day plan call.
        var result = await tools.ExecuteAsync(context, Call(Input() with { State = asked }), CancellationToken.None);

        // STEP-03: Assert the refusal says one day and the trip keeps its three days.
        result.GetProperty("status").GetString().Should().Be("place_too_few_restaurants");
        context.PlanRefusal.Should().Contain("lập lịch 1 ngày").And.NotContain("3 ngày");
        context.State.NumDays.Should().Be(3);
    }

    // TEST-75: The same search keeps the old behaviour everywhere else; covers the whole province, GPS and a map origin.
    /// <summary>Guards the user's rule that the new case must not change meals already handled: they report a gap instead of widening.</summary>
    [Theory]
    [InlineData("province")]
    [InlineData("gps")]
    [InlineData("pinned")]
    public async Task ExecuteAsync_EmptyMealWithoutNamedPlace_DoesNotWiden(string area)
    {
        // STEP-01: Unpack (tools, filters, context) from WideningScenario(), set context.State to a copy of context.State and set context.State to a test value.
        var (tools, filters, context) = WideningScenario(_ => []);
        context.State = context.State with { NumDays = 1, MealSlots = ["breakfast"] };
        context.State = area switch
        {
            "gps" => context.State with { OriginMode = "gps", OriginLatitude = 16.05m, OriginLongitude = 108.2m, OriginLabel = "Vị trí hiện tại", RadiusKm = 3m },
            "pinned" => context.State with { OriginMode = "pinned", OriginLatitude = 16.05m, OriginLongitude = 108.2m, OriginLabel = "Nhà", RadiusKm = 3m },
            _ => context.State
        };

        // STEP-02: Run tools.ExecuteAsync with context.
        await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-03: Assert filters has exactly one matching item and context.State.WidenedMeals is null.
        filters.Should().ContainSingle();
        context.State.WidenedMeals.Should().BeNull();
    }

    // TEST-76: A plan whose only meal has no dish in the day's named place is refused: the place is searched once, no wider radius is recorded, the trip
    // stays as it was, and with no web search set up the instruction says so and asks for well-known dishes instead.
    /// <summary>A named place with no dish for a meal never gets dishes from around it.</summary>
    [Fact]
    public async Task ExecuteAsync_NoDishInNamedPlace_RefusesThePlan()
    {
        // STEP-01: Unpack (tools, filters, context) from WideningScenario() and set context.State to a copy of context.State.
        var (tools, filters, context) = WideningScenario(_ => []);
        context.State = context.State with { NumDays = 1, MealSlots = ["breakfast"], DayAreas = [new(1, "Hoàn Kiếm", 16.05m, 108.2m, 30m)] };

        // STEP-02: Run tools.ExecuteAsync with context.
        await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-03: Assert the one search, the refusal with its reason, the unchanged trip and no web search.
        filters.Select(filter => filter.Area!.RadiusKm).Should().Equal(30m);
        context.State.WidenedMeals.Should().BeNull();
        context.PlanRefusal.Should().StartWith("ANGI mới có 0 quán ở Hoàn Kiếm, chưa đủ để lập lịch 1 ngày");
        context.NoDataWeb.Should().BeNull();
        context.ArrangedPicks.Should().BeEmpty();
    }

    // TEST-77: A later search that finds dishes inside the radius drops the recorded widening, and only for that meal.
    /// <summary>Ensures a stale wider radius cannot keep allowing far dishes once nearer ones exist.</summary>
    [Fact]
    public async Task ExecuteAsync_DishesBackInRadius_ClearsThatMealsWidening()
    {
        // STEP-01: Unpack (tools, _, context) from WideningScenario() and set context.State to a copy of context.State.
        var (tools, _, context) = WideningScenario(_ => new[] { 1 });
        context.State = context.State with { NumDays = 1, MealSlots = ["lunch"], DayAreas = [new(1, "Hoàn Kiếm", 16.05m, 108.2m, 3m)],
            WidenedMeals = [new(1, "lunch", 8m), new(1, "dinner", 12m)] };

        // STEP-02: Run tools.ExecuteAsync with context.
        await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-03: Assert context.State.WidenedMeals equals a new AgentWidenedMeal.
        context.State.WidenedMeals.Should().Equal(new AgentWidenedMeal(1, "dinner", 12m));
    }

    // TEST-78: A dish requested by name is not searched further out, because a wider circle cannot make a different dish the one the user asked for.
    /// <summary>Keeps the existing "thiếu món" answer for named dishes inside a named place.</summary>
    [Fact]
    public async Task ExecuteAsync_NamedDishMissingInPlace_DoesNotWiden()
    {
        // STEP-01: Create fixture through AgentTestData.Validator and create filters as List<DishCandidateFilter>.
        var fixture = AgentTestData.Validator(Named(1, "Phở"));
        var filters = new List<DishCandidateFilter>();
        // STEP-02: Mock ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository; stub fixture.GetCandidateIdsAsync and catalog.SearchAsync.
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>()))
            .Callback((DishCandidateFilter filter, int _, CancellationToken _) => filters.Add(filter)).ReturnsAsync(Array.Empty<int>());
        var catalog = new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>();
        catalog.Setup(x => x.SearchAsync("dish", "Phở", It.IsAny<string?>(), 21, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentCatalogMatch(1, "Phở", 1, "Quán", "Da Nang", "Địa chỉ", true)]);
        // STEP-03: Get context from AgentTestData.Context, set context.State to a copy of context.State and create tools as AgentToolExecutor.
        var context = AgentTestData.Context();
        context.State = context.State with { NumDays = 1, MealSlots = ["breakfast", "lunch"], DayAreas = [new(1, "Hoàn Kiếm", 16.05m, 108.2m, 3m)], MealRequests = [new(1, "lunch", "Phở", null, [])] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object);

        // STEP-04: Run tools.ExecuteAsync with context.
        await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-05: Assert filters.Where(filtered).Select(filtered) equals 3m and context.State.WidenedMeals ?? [] holds no matching item.
        filters.Where(filter => filter.Area is not null && filter.DishIds.Contains(1)).Select(filter => filter.Area!.RadiusKm).Should().Equal(3m);
        (context.State.WidenedMeals ?? []).Should().NotContain(meal => meal.MealSlot == "lunch");
    }

    /// <summary>Builds a search that answers from the given rule and records every filter it received.</summary>
    private static (AgentToolExecutor Tools, List<DishCandidateFilter> Filters, AgentContext Context) WideningScenario(Func<DishCandidateFilter, int[]> answer)
    {
        var fixture = AgentTestData.Validator(Named(1, "Phở"), Named(2, "Bún"));
        var filters = new List<DishCandidateFilter>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>()))
            .Callback((DishCandidateFilter filter, int _, CancellationToken _) => filters.Add(filter))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => answer(filter));
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        return (tools, filters, AgentTestData.Context());
    }

    /// <summary>Builds dishes 1 (far, best), 2 (near, nearly equal) and 3 (near, clearly worse) with a personalized reco result.</summary>
    private static (AgentToolExecutor Tools, Mock<IRecommendationService> Reco, AgentContext Context) NearbyScenario()
    {
        var far = Named(1, "Phở"); far.Restaurant.Latitude = 16.08m;
        var near = Named(2, "Bún"); near.Restaurant.Latitude = 16.051m;
        var worse = Named(3, "Cơm"); worse.Restaurant.Latitude = 16.05m;
        var fixture = AgentTestData.Validator(far, near, worse);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), 2000, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1, 2, 3 });
        var reco = new Mock<IRecommendationService>();
        reco.Setup(x => x.RecommendConversationAsync(3, It.IsAny<IReadOnlyList<int>>(), It.IsAny<int>(), It.IsAny<RecommendationVector>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationResult(Guid.NewGuid(), [1, 2, 3], [], [.9, .87, .6], "conversation"));
        var context = AgentTestData.Context();
        // A taste profile, so the plan follows the taste ranking and its scores (a plan with no taste takes the most liked dishes instead).
        context.State = context.State with { Preferences = new() { Initialized = true, BaselineVector = [0, 0, 0, 0, 0, 0.8, 0, 0, 0, 0, 0, 0] } };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object, new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        return (tools, reco, context);
    }

    /// <summary>Builds a public dish with a fixed name and the given tags, for name de-duplication and meal-pool cases.</summary>
    private static ANGI.Domain.Entities.Dish Named(int id, string name, params ANGI.Domain.Entities.Tag[] tags)
    {
        var dish = AgentTestData.Dish(id); dish.Name = name;
        foreach (var tag in tags) dish.DishTags.Add(new() { TagId = tag.Id, Tag = tag });
        return dish;
    }

    // TEST-79: A level other than the default that the user never stated is refused before any catalog read or ranking and leaves the state unchanged; covers no quote, a quote nobody wrote and a quote naming only the taste.
    /// <summary>A level the model invents is refused; the model is told to quote the user and use the default level, never to ask.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("cay vừa")]
    [InlineData("thích ăn cay")]
    public async Task ExecuteAsync_TasteLevelNotStated_IsRefusedWithoutRanking(string? quote)
    {
        // STEP-01: Create fixture through AgentTestData.Validator, get context from AgentTestData.Context and set its message.
        var fixture = AgentTestData.Validator();
        var context = AgentTestData.Context();
        context.Request.Content = "tôi thích ăn cay";
        var before = context.State;
        // STEP-02: Derive input from a copy of Input() and create tools as AgentToolExecutor.
        var input = Input() with { State = context.State with { TasteTargets = [new("spicy", 1, quote)] } };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-03: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(input), CancellationToken.None);

        // STEP-04: Assert result.status is "invalid_arguments", the warning tells the model to ask and context.State is unchanged.
        result.GetProperty("status").GetString().Should().Be("invalid_arguments");
        result.GetProperty("warnings")[0].GetString().Should().Contain("levelQuote").And.NotContain("taste_intensity");
        context.State.Should().BeSameAs(before);
        // STEP-05: Verify GetCandidateIdsAsync is never called.
        fixture.Dishes.Verify(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // TEST-80: A taste the user wrote with no level is ranked at the default moderate level instead of being refused; covers liking wording and a bare taste.
    /// <summary>"ưu tiên đồ cay" plans at once instead of asking "cay nhẹ, vừa, nhiều hay rất nhiều, cả chuyến hay một bữa?".</summary>
    [Theory]
    [InlineData("ưu tiên đồ cay")]
    [InlineData("thích ăn cay")]
    public async Task ExecuteAsync_TasteWithoutLevel_RanksAtDefault(string quote)
    {
        // STEP-01: Get context with the user's message and an input quoting it at the default level.
        var fixture = AgentTestData.Validator(Named(1, "Bún"));
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([1]);
        var context = AgentTestData.Context();
        context.Request.Content = $"lập lịch giúp tôi, {quote}";
        var input = Input() with { State = context.State with { TasteTargets = [new("spicy", ANGI.Application.Services.Agent.Constraints.AgentConstraintGuard.DefaultTasteLevel, quote)] } };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Run tools.ExecuteAsync with context and keep result.
        var result = await tools.ExecuteAsync(context, Call(input), CancellationToken.None);

        // STEP-03: Assert the call was not refused and the taste reached the state.
        (result.TryGetProperty("status", out var status) ? status.GetString() : null).Should().NotBe("invalid_arguments");
        context.State.TasteTargets.Should().ContainSingle(x => x.Dimension == "spicy" && x.Target == ANGI.Application.Services.Agent.Constraints.AgentConstraintGuard.DefaultTasteLevel);
    }

    // TEST-81: An unknown taste dimension is refused by the strict schema before any catalog read or ranking.
    /// <summary>Stops a made-up dimension from reaching the vector, where it has no position.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestDishUnknownDimension_IsRefused()
    {
        // STEP-01: Create fixture through AgentTestData.Validator and create tools as AgentToolExecutor.
        var fixture = AgentTestData.Validator();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        // STEP-02: Create call stating a dimension outside the ontology.
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [new("smoky", 1)]), AgentJson.Options));

        // STEP-03: Wrap tools.ExecuteAsync in act.
        var act = () => tools.ExecuteAsync(AgentTestData.Context(), call, CancellationToken.None);

        // STEP-04: Assert act throws ServiceUnavailableException.
        await act.Should().ThrowAsync<ServiceUnavailableException>();
        // STEP-05: Verify GetCandidateIdsAsync is never called.
        fixture.Dishes.Verify(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // TEST-82: A price ceiling written in thousands goes back to the model before any catalog read; covers a suggestion and a recommendation.
    /// <summary>Run as given, "50" for 50k filters out every dish and the user is told nothing fits.</summary>
    [Theory]
    [InlineData("suggest_dish")]
    [InlineData("get_recommendation")]
    public async Task ExecuteAsync_PriceInThousands_IsSentBack(string tool)
    {
        // STEP-01: Create fixture through AgentTestData.Validator and create tools as AgentToolExecutor.
        var fixture = AgentTestData.Validator();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var context = AgentTestData.Context();
        // STEP-02: Create the call with a ceiling of 50.
        var call = tool == "suggest_dish"
            ? new AgentToolCall("s", tool, JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], MaxPrice: 50, TasteTargets: []), AgentJson.Options))
            : Call(Input() with { MaxPricePerMeal = 50m });

        // STEP-03: Run tools.ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);
        // STEP-04: Assert the model is told the unit, nothing was suggested and the catalog was not read.
        result.GetProperty("status").GetString().Should().Be("invalid_arguments");
        result.GetProperty("warnings")[0].GetString().Should().Contain("50k là 50000");
        context.DishSuggestion.Should().BeNull();
        fixture.Dishes.Verify(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // TEST-83: A relaxed condition the model sends with get_recommendation is applied at once, with nothing staged and no exception that would turn into a fixed backend reply.
    /// <summary>Keeps the tool path in line with the model's own state, which is applied as written.</summary>
    [Fact]
    public async Task ExecuteAsync_RelaxedStateInRecommendation_IsAppliedWithoutStaging()
    {
        // STEP-01: Create fixture through AgentTestData.Validator, create tools, and a context whose trip excludes tag 5.
        var fixture = AgentTestData.Validator(AgentTestData.Dish());
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<int>());
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var context = AgentTestData.Context(); context.State = context.State with { ExcludeTagIds = [5] };

        // STEP-02: Wrap tools.ExecuteAsync with a get_recommendation call that drops the excluded tag in act.
        var act = () => tools.ExecuteAsync(context, Call(Input() with { State = context.State with { ExcludeTagIds = [] } }), CancellationToken.None);

        // STEP-03: Assert act does not throw, the tag is no longer excluded and no change waits for confirmation.
        await act.Should().NotThrowAsync();
        context.State.ExcludeTagIds.Should().BeEmpty(); context.State.PendingStateChange.Should().BeNull();
    }

    // TEST-84: A suggestion counts as personalized only when the user has a taste profile and reco confirms ranking with it; covers a real vector, an empty profile, a zero vector, a rating fallback and an unavailable profile.
    /// <summary>The model may only say "theo khẩu vị của bạn" when that is what actually happened.</summary>
    [Theory]
    [InlineData("vector", "conversation", true)]
    [InlineData("none", "conversation", false)]
    [InlineData("zero", "conversation", false)]
    [InlineData("vector", null, false)]
    [InlineData("unavailable", null, false)]
    public async Task ExecuteAsync_SuggestDish_ReportsWhetherRankedByTaste(string profile, string? vectorSource, bool personalized)
    {
        // STEP-01: Get dish from AgentTestData.Dish, create fixture through AgentTestData.Validator and stub GetCandidateIdsAsync.
        var dish = AgentTestData.Dish(221);
        var fixture = AgentTestData.Validator(dish);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 221 });
        // STEP-02: Get context from AgentTestData.Context, set an empty state and mock IRecommendationService; stub GetPreferencesAsync and RecommendConversationAsync.
        var context = AgentTestData.Context();
        context.State = new AgentState();
        var reco = new Mock<IRecommendationService>();
        var vector = profile switch { "vector" => Enumerable.Repeat(0.5, 12).ToArray(), "zero" => new double[12], _ => null };
        if (profile != "unavailable") reco.Setup(x => x.GetPreferencesAsync(context.UserId, It.IsAny<CancellationToken>())).ReturnsAsync(new UserPreferenceSnapshot(context.UserId, 1, vector, null));
        reco.Setup(x => x.RecommendConversationAsync(context.UserId, It.IsAny<IReadOnlyList<int>>(), 1, It.IsAny<RecommendationVector>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationResult(null, [221], [], null, vectorSource));
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object, new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-03: Run tools.ExecuteAsync with a suggest_dish call and keep result.
        var result = await tools.ExecuteAsync(context, SuggestCall(), CancellationToken.None);

        // STEP-04: Assert the tool result and context.DishSuggestion carry the dish's facts and the expected ranking.
        result.GetProperty("status").GetString().Should().Be("suggested");
        result.GetProperty("personalized").GetBoolean().Should().Be(personalized);
        result.GetProperty("dishes")[0].GetProperty("name").GetString().Should().Be(dish.Name);
        result.GetProperty("dishes")[0].GetProperty("restaurant").GetString().Should().Be(dish.Restaurant.Name);
        result.GetProperty("dishes")[0].GetProperty("price").GetDecimal().Should().Be(dish.Price);
        context.DishSuggestion!.Personalized.Should().Be(personalized);
    }

    // TEST-85: With no dish found the tool says so to the model, carries no dish and keeps the fixed line for a failed wording; the ranking service is not asked.
    /// <summary>Tells the model there is nothing to word, instead of letting it make something up.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestDishNothingFound_ReportsNothingFound()
    {
        // STEP-01: Create fixture through AgentTestData.Validator, stub GetCandidateIdsAsync and mock IRecommendationService.
        var fixture = AgentTestData.Validator();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<int>());
        var reco = new Mock<IRecommendationService>();
        // STEP-02: Get context from AgentTestData.Context and create tools as AgentToolExecutor.
        var context = AgentTestData.Context();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object, new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-03: Run tools.ExecuteAsync with a suggest_dish call and keep result.
        var result = await tools.ExecuteAsync(context, SuggestCall(), CancellationToken.None);

        // STEP-04: Assert the status, the empty dishes and the fixed reply.
        result.GetProperty("status").GetString().Should().Be("nothing_found");
        result.GetProperty("dishes").GetArrayLength().Should().Be(0);
        context.DishSuggestion!.FixedReply.Should().Be(AgentDishSuggestionPolicy.NothingFound);
        // STEP-05: Verify RecommendConversationAsync is never called.
        reco.Verify(x => x.RecommendConversationAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<int>>(), It.IsAny<int>(), It.IsAny<RecommendationVector>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // TEST-86: A place named for a suggestion narrows the search around it inside its province, and the reply is told where it searched.
    /// <summary>Someone who says they live in Cầu Giấy gets dishes around Cầu Giấy, not elsewhere in the province.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestDishWithArea_SearchesAroundIt()
    {
        // STEP-01: Create fixture through AgentTestData.Validator and capture the filter of GetCandidateIdsAsync.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221));
        var filters = new List<DishCandidateFilter>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(Capture.In(filters), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 221 });
        var context = AgentTestData.Context();
        context.State = new AgentState();

        // STEP-02: Run tools.ExecuteAsync with a suggest_dish call naming the area.
        var result = await PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object).ExecuteAsync(context, SuggestCallIn("Cầu Giấy"), CancellationToken.None);

        // STEP-03: Assert the filter stays around the place inside its province and the result names it.
        filters.Single().Area.Should().NotBeNull();
        filters.Single().Province.Should().Be("Hà Nội");
        result.GetProperty("area").GetString().Should().Be("Cầu Giấy");
        result.GetProperty("areaNotFound").ValueKind.Should().Be(JsonValueKind.Null);
        context.DishSuggestion!.Area.Should().Be("Cầu Giấy");
        context.DishSuggestion.FixedReply.Should().Contain("quanh Cầu Giấy");
    }

    // TEST-87: A place that cannot be located searches nothing and is reported, so no dish of the trip's earlier area or of anywhere comes back as if it were
    // there; a province is no place to search around, so it searches the province as before.
    /// <summary>The user is asked for the place another way instead of getting dishes from somewhere else.</summary>
    [Theory]
    [InlineData("abcde xyz", "abcde xyz")]
    [InlineData("Hà Nội", null)]
    public async Task ExecuteAsync_SuggestDishAreaNotLocated_SearchesNothing(string area, string? notFound)
    {
        // STEP-01: Create fixture, capture the filter of GetCandidateIdsAsync, and give the trip an earlier area that must not be used.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221));
        var filters = new List<DishCandidateFilter>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(Capture.In(filters), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 221 });
        var context = AgentTestData.Context();
        context.State = new AgentState();

        // STEP-02: Run tools.ExecuteAsync with a suggest_dish call naming the area; an unknown place with no areaParts goes back once for its ward first.
        var tools = PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object);
        var result = await tools.ExecuteAsync(context, SuggestCallIn(area), CancellationToken.None);
        if (notFound is not null)
        {
            result.GetProperty("status").GetString().Should().Be("invalid_arguments");
            // The refusal leaves no suggestion behind: one left set closes the tools, so the model could never call again with the ward.
            context.DishSuggestion.Should().BeNull();
            result = await tools.ExecuteAsync(context, SuggestCallIn(area), CancellationToken.None);
        }

        // STEP-03: Assert an unknown place searched nothing and says so, while a province searched without a circle.
        context.DishSuggestion!.AreaNotFound.Should().Be(notFound);
        if (notFound is null) { filters.Single().Area.Should().BeNull(); return; }
        filters.Should().BeEmpty();
        result.GetProperty("status").GetString().Should().Be("area_not_found");
        context.DishSuggestion.Dishes.Should().BeEmpty();
    }

    // TEST-88: A dish tagged for one meal says so when the user named no meal, and stays quiet when they named one.
    /// <summary>A breakfast-only dish offered without a meal named says it is for breakfast.</summary>
    [Theory]
    [InlineData(null, "bữa sáng")]
    [InlineData("breakfast", null)]
    public async Task ExecuteAsync_SuggestDish_StatesMealsOnlyWhenNoneWasNamed(string? mealSlot, string? meals)
    {
        // STEP-01: Create dish tagged for breakfast, then fixture through AgentTestData.Validator and stub GetCandidateIdsAsync.
        var dish = AgentTestData.Dish(221);
        dish.DishTags.Add(new DishTag { TagId = 9000, Tag = new Tag { Id = 9000, Code = "breakfast", TagType = ANGI.Domain.Enums.TagType.MealTime } });
        var fixture = AgentTestData.Validator(dish);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 221 });
        var context = AgentTestData.Context();
        context.State = new AgentState();
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(MealSlot: mealSlot, TagIds: [], ExcludeTagIds: [], TasteTargets: []), AgentJson.Options));

        // STEP-02: Run tools.ExecuteAsync with the call.
        await PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object).ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert context.DishSuggestion.Dishes[0].Meals is meals.
        context.DishSuggestion!.Dishes[0].Meals.Should().Be(meals);
    }

    // TEST-89: "Right now" searches restaurants open at the Vietnam time of today and the meal that time falls in, unless the user named a meal.
    // A dish the user named keeps no meal of the time; open now still applies.
    /// <summary>The model only flags now; the backend reads the time, so 23:05 on a Monday is late night, open at 23:05 on day 1.</summary>
    [Theory]
    [InlineData(null, null, "late_night")]
    [InlineData("dinner", null, "dinner")]
    [InlineData(null, "cà phê", null)]
    public async Task ExecuteAsync_SuggestDishNow_FiltersOpenNowAndMeal(string? mealSlot, string? nameQuery, string? meal)
    {
        // STEP-01: 2026-11-16 16:05 UTC is Monday 23:05 in Vietnam; capture the candidate filter.
        var dish = AgentTestData.Dish(221); dish.Name = "Cà phê sữa";
        var fixture = AgentTestData.Validator(dish);
        var filters = new List<DishCandidateFilter>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<DishCandidateFilter, int, CancellationToken>((filter, _, _) => filters.Add(filter)).ReturnsAsync(new[] { 221 });
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(),
            Mock.Of<IAgentTelemetry>(), clock: new NowClock(new DateTimeOffset(2026, 11, 16, 16, 5, 0, TimeSpan.Zero)));
        var context = AgentTestData.Context();
        context.State = new AgentState();
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(MealSlot: mealSlot, TagIds: [], ExcludeTagIds: [], TasteTargets: [], NameQuery: nameQuery, Now: true), AgentJson.Options));

        // STEP-02: Run the call.
        var result = JsonSerializer.SerializeToElement(await tools.ExecuteAsync(context, call, CancellationToken.None), AgentJson.Options);

        // STEP-03: Assert the filter is open at 23:05 on Monday with the meal, and the result tells the model the time and meal.
        filters[0].OpenAtTime.Should().Be(new TimeOnly(23, 5));
        filters[0].OpenOnDays.Should().Equal((short)1);
        filters[0].CompatibleMealTimeCode.Should().Be(meal);
        result.GetProperty("now").GetProperty("time").GetString().Should().Be("23:05");
        result.GetProperty("now").GetProperty("meal").GetString().Should().Be(meal);
        // The trace counts the dishes before and after business hours with its own count query, not a second search.
        fixture.Dishes.Verify(x => x.CountCandidatesAsync(It.Is<DishCandidateFilter>(f => f.OpenAtTime == null), It.IsAny<CancellationToken>()), Times.Once);
        context.Suggested!.Now.Should().BeTrue();
    }

    // TEST-90: A dish name the catalog does not hold returns near names for the model to choose from, and the suggestion is not final yet.
    /// <summary>"cà phê sữa đá" lists Cà Phê Nâu Đá; a name the model makes up is refused; a chosen name searches that dish's ids.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestDishMissingName_ReturnsNearNamesThenSearchesChosen()
    {
        // STEP-01: The candidate search finds nothing by name; the catalog holds Ca Phe Nau Da as dish 221.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221));
        var filters = new List<DishCandidateFilter>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<DishCandidateFilter, int, CancellationToken>((filter, _, _) => filters.Add(filter))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => filter.DishIds.Count > 0 ? new[] { 221 } : Array.Empty<int>());
        var catalog = new Mock<IAgentCatalogRepository>();
        catalog.Setup(x => x.GetDishTextsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentDishText("Cà Phê Nâu Đá", "Cà phê phin pha sữa đặc, đá.", 30000, 1, ["Cà phê"])]);
        catalog.Setup(x => x.SearchAsync("dish", It.IsAny<string>(), It.IsAny<string?>(), 21, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string name, string? _, int _, CancellationToken _) => name == "Cà Phê Nâu Đá"
                ? [new AgentCatalogMatch(221, "Cà Phê Nâu Đá", 1, "Cafe", "Hà Nội", "21 Phan Bội Châu", true)] : []);
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(),
            Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object);
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Hà Nội" };
        AgentToolCall Call(string? nameQuery, string[]? dishNames) => new("s", "suggest_dish", JsonSerializer.SerializeToElement(
            new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], NameQuery: nameQuery, DishNames: dishNames), AgentJson.Options));

        // STEP-02: The missing name gives near names and leaves the suggestion open.
        var near = JsonSerializer.SerializeToElement(await tools.ExecuteAsync(context, Call("cà phê sữa đá", null), CancellationToken.None), AgentJson.Options);
        near.GetProperty("status").GetString().Should().Be("near_names");
        near.GetProperty("nearNames")[0].GetProperty("name").GetString().Should().Be("Cà Phê Nâu Đá");
        context.DishSuggestion.Should().BeNull();

        // STEP-03: A made-up name is refused; the exact name searches its dish id and keeps it for refinements.
        var invented = JsonSerializer.SerializeToElement(await tools.ExecuteAsync(context, Call(null, ["Cà Phê Sữa Đá Ngon"]), CancellationToken.None), AgentJson.Options);
        invented.GetProperty("status").GetString().Should().Be("invalid_arguments");
        var chosen = JsonSerializer.SerializeToElement(await tools.ExecuteAsync(context, Call(null, ["Cà Phê Nâu Đá"]), CancellationToken.None), AgentJson.Options);
        chosen.GetProperty("status").GetString().Should().Be("suggested");
        filters[^1].DishIds.Should().Equal(221);
        context.Suggested!.DishNames.Should().Equal("Cà Phê Nâu Đá");
    }

    private sealed class NowClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // TEST-91: locate_places stores what it found on the state, grows the trip for a later day, keeps the user's note for the next question and never takes coordinates from the model.
    /// <summary>The model reads the itinerary; where each place is stays the backend's.</summary>
    [Fact]
    public async Task ExecuteAsync_LocatePlaces_StoresDaysAndNote()
    {
        // STEP-01: Create fixture through AgentTestData.Validator and get context with no plan.
        var fixture = AgentTestData.Validator();
        var context = AgentTestData.Context();
        context.State = new AgentState { NumDays = 2 };
        var call = LocateCall(null, new AgentLocateStop([1], "Cầu Giấy"), new AgentLocateStop([3], null));

        // STEP-02: Run tools.ExecuteAsync with the call.
        var result = await PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object).ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the result and the stored state.
        result.GetProperty("status").GetString().Should().Be("located");
        context.State.Should().Match<AgentState>(x => x.Province == "Hà Nội" && x.NumDays == 3 && x.DayAreas!.Length == 1 && x.DayAreas[0].Label == "Cầu Giấy");
        result.GetProperty("wholeProvinceDays")[0].GetInt16().Should().Be(3);
        context.PinnedAreaEmpty.Should().BeFalse();
        result.GetProperty("dayAreas")[0].GetProperty("label").GetString().Should().Be("Cầu Giấy", "the model tells the user from these facts");
    }

    // TEST-92: An itinerary longer than the plan on screen, stated in this message ("ngày 1 Yên Sở, ngày 2 Hồ Gươm, ngày 3 Phú Thọ" over a one-day plan), moves
    // every day it names; a day past both the plan and the stated duration is still named back.
    /// <summary>Every day the message names moves, and a day past the plan and the stated duration is named back.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_LocatePlacesOverShorterPlan_TakesTheDaysThisMessageStates(bool stated)
    {
        // STEP-01: Prepare a one-day plan and what the read step heard.
        var fixture = AgentTestData.Validator();
        var plan = AgentTestData.Snapshot(AgentTestData.Item());
        var context = AgentTestData.Context(plan with { State = plan.State with { Province = "Hà Nội", NumDays = 1 } });
        context.State = context.State with { Province = "Hà Nội", NumDays = 1 };
        if (stated) context.ReadState = context.State with { NumDays = 2 };
        var call = LocateCall(null, new AgentLocateStop([1], "Cầu Giấy"), new AgentLocateStop([2], "Cầu Giấy"), new AgentLocateStop([3], "Cầu Giấy"));

        // STEP-02: Run tools.ExecuteAsync with the call.
        var result = await PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object).ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the stated days moved and the rest is named back.
        context.State.NumDays.Should().Be((short)(stated ? 2 : 1));
        context.MovedDays.Should().Equal(stated ? [1, 2] : new short[] { 1 });
        result.GetProperty("outsideTrip").EnumerateArray().Select(day => day.GetInt16()).Should().Equal(stated ? [3] : new short[] { 2, 3 });
    }

    /// <summary>A trip area alone over a shorter plan covers every day of the duration this message states ("lập lịch 2 ngày Long Biên" over a one-day plan).</summary>
    [Fact]
    public async Task ExecuteAsync_TripAreaOverShorterPlan_CoversEveryStatedDay()
    {
        // STEP-01: Prepare a one-day plan and a read that heard two days.
        var fixture = AgentTestData.Validator();
        var plan = AgentTestData.Snapshot(AgentTestData.Item());
        var context = AgentTestData.Context(plan with { State = plan.State with { Province = "Hà Nội", NumDays = 1 } });
        context.State = context.State with { Province = "Hà Nội", NumDays = 1 };
        context.ReadState = context.State with { NumDays = 2 };

        // STEP-02: Locate the trip area alone.
        var result = await PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object).ExecuteAsync(context, LocateCall("Cầu Giấy"), CancellationToken.None);

        // STEP-03: Assert both days hold the place and none is named back.
        context.State.NumDays.Should().Be(2);
        context.MovedDays.Should().Equal([1, 2]);
        context.State.DayAreas!.Select(area => area.DayNumber).Should().Equal([1, 2]);
        result.GetProperty("outsideTrip").EnumerateArray().Should().BeEmpty();
    }

    // TEST-93: A province without data sent on its own after other days of the same message were located still refuses the message: no day of it is
    // planned in the trip's province instead ("ngày 1 Yên Sở, ngày 2 Hồ Gươm, ngày 3 Phú Thọ", the model sent Phú Thọ again by itself).
    /// <summary>A lone province without data after located days refuses the turn's planning.</summary>
    [Fact]
    public async Task ExecuteAsync_ProvinceWithoutDataAfterOtherDaysLocated_RefusesTheMessage()
    {
        // STEP-01: Prepare a two-day trip with no plan.
        var fixture = AgentTestData.Validator();
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Hà Nội", NumDays = 2 };
        var tools = PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object);

        // STEP-02: Locate day 1, then send the province without data for day 2 on its own.
        await tools.ExecuteAsync(context, LocateCall(null, new AgentLocateStop([1], "Cầu Giấy")), CancellationToken.None);
        var result = await tools.ExecuteAsync(context, LocateCall(null, new AgentLocateStop([2], "Hưng Yên", "province")), CancellationToken.None);

        // STEP-03: Assert the message is refused and the turn may not plan.
        result.GetProperty("status").GetString().Should().Be("province_without_data");
        context.NoDataPlaces.Should().Equal("Hưng Yên");
        AgentToolExecutor.PlanRefused(context).Should().Contain("Hưng Yên");
    }

    // TEST-94: A whole-trip area becomes the search circle; a name nowhere on ANGI is reported as not found, changes nothing and refuses the turn's planning.
    /// <summary>"Cầu Giấy" for the whole trip and a place outside the data take different paths.</summary>
    [Theory]
    [InlineData("Cầu Giấy", "located")]
    [InlineData("Đà Nẵng", "place_not_found")]
    public async Task ExecuteAsync_LocatePlacesTripArea_SetsCircleOrReports(string area, string status)
    {
        // STEP-01: Create fixture through AgentTestData.Validator and get context with no plan.
        var fixture = AgentTestData.Validator();
        var context = AgentTestData.Context();
        context.State = new AgentState();

        // STEP-02: Run tools.ExecuteAsync with the call; a place not found with no parts first goes back once for its ward, then is reported.
        var tools = PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object);
        var result = await tools.ExecuteAsync(context, LocateCall(area), CancellationToken.None);
        if (status == "place_not_found")
        {
            result.GetProperty("status").GetString().Should().Be("invalid_arguments");
            result.GetProperty("warnings")[0].GetString().Should().Contain(area).And.Contain("parts");
            result = await tools.ExecuteAsync(context, LocateCall(area), CancellationToken.None);
        }

        // STEP-03: Assert the status, the state and whether the turn may still plan.
        result.GetProperty("status").GetString().Should().Be(status);
        context.State.OriginMode.Should().Be(status == "located" ? "pinned" : "none");
        context.State.Province.Should().Be(status == "located" ? "Hà Nội" : null);
        (context.PlanRefusal is not null).Should().Be(status == "place_not_found");
    }

    // TEST-95: A place not found whose parts only repeat its own name goes back once for its ward, as one with no parts does, so the day is not left
    // silently on the whole province. Sent again, it is reported and nothing is stored.
    /// <summary>The first call asks for parts; the same call again reports the place as not found.</summary>
    [Fact]
    public async Task ExecuteAsync_LocatePlacesPartsRepeatingTheName_AskOnceForTheWard()
    {
        // STEP-01: Create fixture and a call whose only part is the place's own name.
        var fixture = AgentTestData.Validator();
        var context = AgentTestData.Context();
        context.State = new AgentState();
        var tools = PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object);
        var call = LocateCall(null, new AgentLocateStop([1], "Bảo tàng Xyz", "landmark", ["bảo tàng xyz"]));

        // STEP-02: Run the call twice.
        var first = await tools.ExecuteAsync(context, call, CancellationToken.None);
        var second = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the first asks for parts and the second reports the place.
        first.GetProperty("status").GetString().Should().Be("invalid_arguments");
        first.GetProperty("warnings")[0].GetString().Should().Contain("Bảo tàng Xyz").And.Contain("parts");
        second.GetProperty("status").GetString().Should().Be("place_not_found");
        second.GetProperty("notFound")[0].GetString().Should().Be("Bảo tàng Xyz");
        context.State.DayAreas.Should().BeNullOrEmpty();
    }

    // TEST-96: A province ANGI has no restaurant in, the only place named ("lập lịch food tour Hưng Yên"), changes nothing and is reported
    // as province_without_data, so no plan is drafted in another province this turn.
    /// <summary>No day becomes "not found", so the model does not redraw the earlier plan.</summary>
    [Fact]
    public async Task ExecuteAsync_LocatePlacesProvinceWithoutData_ChangesNothing()
    {
        // STEP-01: Prepare fixture, context and before.
        var fixture = AgentTestData.Validator();
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Hà Nội", NumDays = 3 };
        var before = context.State;
        var call = new AgentToolCall("l", "locate_places", JsonSerializer.SerializeToElement(new AgentLocateInput("Hưng Yên", [], "province", null), AgentJson.Options));

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object).ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the result of result.GetProperty, context.NoDataPlaces and context.State.
        result.GetProperty("status").GetString().Should().Be("province_without_data");
        context.NoDataPlaces.Should().Equal("Hưng Yên");
        context.State.Should().BeSameAs(before);
    }

    // TEST-97: get_recommendation for a province ANGI has no restaurant in ("Tỉnh Hưng Yên") ranks nothing and reports province_without_data, so the model
    // does not rebuild the plan in the earlier province; a catalog province spelled otherwise is still the trip's.
    /// <summary>A province without data ranks nothing and reports province_without_data instead of the trip's plan.</summary>
    [Fact]
    public async Task ExecuteAsync_RecommendationProvinceWithoutData_RanksNothing()
    {
        // STEP-01: Prepare fixture, context and tools.
        var fixture = AgentTestData.Validator();
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Hà Nội", NumDays = 3 };
        var tools = PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object);

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input() with { Province = "Tỉnh Hưng Yên" }), CancellationToken.None);

        // STEP-03: Assert the result of result.GetProperty, context.NoDataPlaces and context.Grants.
        result.GetProperty("status").GetString().Should().Be("province_without_data");
        context.NoDataPlaces.Should().Equal("Tỉnh Hưng Yên");
        context.Grants.Should().BeEmpty();
    }

    // TEST-98: A plan put in a province without data through the trip state ("lập lịch ăn ở Sài Gòn 3 ngày") is the same fact as the call's province:
    // nothing is ranked, the trip stays as it was, and while the user has a web search left one starts for a schedule there. With none left, no search
    // starts and the instruction asks for a few known dishes and says the searches are used up.
    /// <summary>The state's province is checked too; the web search starts only with a search left.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_PlanInStateProvinceWithoutData_SearchesWebWhenLeft(bool left)
    {
        // STEP-01: Prepare a Hanoi trip, a web starter that records its query, and a call whose state moves the trip to Ho Chi Minh City.
        var fixture = AgentTestData.Validator();
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Hà Nội", NumDays = 2, MealSlots = ["breakfast", "lunch", "dinner"] };
        var before = context.State;
        string? query = null;
        context.WebStarter = (words, _) => { query = words; return Task.FromResult(new AgentWebResult("ok", [], null, 1, 0, 0, 0, 0, 1, 5)); };
        context.WebLeft = () => left;
        context.Request.Content = "lập lịch đi ăn ở Thành phố Hồ Chí Minh 3 ngày";
        var tools = PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object);

        // STEP-02: Run get_recommendation with the province only in the state.
        var result = await tools.ExecuteAsync(context, Call(Input() with { Province = null, State = before with { Province = "Thành phố Hồ Chí Minh", NumDays = 3 } }), CancellationToken.None);

        // STEP-03: Assert nothing ranked, the trip kept, and the web search started only with a search left.
        result.GetProperty("status").GetString().Should().Be("province_without_data");
        context.Grants.Should().BeEmpty();
        context.State.Province.Should().Be("Hà Nội");
        result.GetProperty("webSearch").GetBoolean().Should().Be(left);
        (context.WebTask is not null).Should().Be(left);
        context.NoDataWeb.Should().Be(left ? "Thành phố Hồ Chí Minh" : null);
        if (left) query.Should().Contain("3 ngày").And.Contain("Thành phố Hồ Chí Minh");
        else result.GetProperty("instruction").GetString().Should().Contain("hết lượt tìm trên web");
    }

    // TEST-99: Arguments outside the contract go back to the model without changing anything; covers nothing named, no days, a day out of range on each side and a name too long.
    /// <summary>Bad arguments are the model's to fix, and must not fail the turn.</summary>
    [Theory]
    [InlineData("empty")]
    [InlineData("nodays")]
    [InlineData("day0")]
    [InlineData("day101")]
    [InlineData("longname")]
    [InlineData("longarea")]
    public async Task ExecuteAsync_LocatePlacesInvalid_IsSentBack(string kind)
    {
        // STEP-01: Create fixture, context and the call of this kind.
        var fixture = AgentTestData.Validator();
        var context = AgentTestData.Context();
        context.State = new AgentState();
        var call = kind switch
        {
            "empty" => LocateCall(null), "nodays" => LocateCall(null, new AgentLocateStop([], "Cầu Giấy")),
            "day0" => LocateCall(null, new AgentLocateStop([0], "Cầu Giấy")), "day101" => LocateCall(null, new AgentLocateStop([101], "Cầu Giấy")),
            "longname" => LocateCall(null, new AgentLocateStop([1], new string('a', 101))), _ => LocateCall(new string('a', 101))
        };

        // STEP-02: Run tools.ExecuteAsync with the call.
        var result = await PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object).ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the status and that the state did not change.
        result.GetProperty("status").GetString().Should().Be("invalid_arguments");
        context.State.Province.Should().BeNull();
        context.State.DayAreas.Should().BeNull();
    }

    // TEST-100: A province the model read as one that ANGI has no restaurant in is its own status, not "place not found", searches nothing, and the place is not
    // kept in the suggestion's conditions, so the next request does not carry it.
    /// <summary>Hà Nam and Hưng Yên were answered "chưa xác định được", then stuck to later requests.</summary>
    [Theory]
    [InlineData("province", "province_without_data")]
    [InlineData(null, "area_not_found")]
    public async Task ExecuteAsync_SuggestInProvinceWithoutData_IsToldApartAndNotCarried(string? kind, string status)
    {
        // STEP-01: Create fixture, capture searches, and a suggestion in Hung Yen.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221));
        var filters = new List<DishCandidateFilter>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(Capture.In(filters), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 221 });
        var context = AgentTestData.Context();
        context.State = new AgentState();
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [],
            Area: "Hưng Yên", AreaKind: kind, NameQuery: "phở"), AgentJson.Options));

        // STEP-02: Run tools.ExecuteAsync with the call; a province outside the catalog is answered at once, a place read as another kind goes back once for its ward (areaParts).
        var tools = PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object);
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);
        if (kind is null)
        {
            result.GetProperty("status").GetString().Should().Be("invalid_arguments");
            result = await tools.ExecuteAsync(context, call, CancellationToken.None);
        }

        // STEP-03: Assert the status, that nothing was searched and that the place is not a condition to keep.
        result.GetProperty("status").GetString().Should().Be(status);
        filters.Should().BeEmpty();
        context.Suggested!.Area.Should().BeNull();
        context.Suggested.NameQuery.Should().Be("phở");
    }

    // TEST-101: A suggestion in a province without data searches the web in the same turn, as a plan there does; with no search left it says so and keeps
    // the dishes known from the model's knowledge. A place that could not be located never searches the web.
    /// <summary>suggest_dish in a province without data starts the web search only with a search left.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_SuggestInProvinceWithoutData_SearchesWebWhenLeft(bool left)
    {
        // STEP-01: Prepare a suggestion in Hung Yen read as a province and a web starter that records its query.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221));
        var context = AgentTestData.Context();
        context.State = new AgentState();
        string? query = null;
        context.WebStarter = (words, _) => { query = words; return Task.FromResult(new AgentWebResult("ok", [], null, 1, 0, 0, 0, 0, 1, 5)); };
        context.WebLeft = () => left;
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [],
            Area: "Hưng Yên", AreaKind: "province"), AgentJson.Options));

        // STEP-02: Run the suggestion.
        var result = await PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object).ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the web search started only with a search left, and the used-up flag otherwise.
        result.GetProperty("status").GetString().Should().Be("province_without_data");
        context.NoDataWeb.Should().Be(left ? "Hưng Yên" : null);
        if (left) query.Should().Contain("Hưng Yên");
        else result.GetProperty("webSearchesUsedUp").GetBoolean().Should().BeTrue();
    }

    // TEST-102: A town the backend cannot find by its name is placed by the ward the model read it as, in areaParts ("thị xã Sơn Tây" → "Phường Sơn Tây"),
    // also when the model labelled it a province: no "ANGI has no data there", no call sent back, and the user's name stays the label.
    /// <summary>Read as a province or as a ward, the suggestion searches around the ward in areaParts.</summary>
    [Theory]
    [InlineData("province")]
    [InlineData("ward")]
    public async Task ExecuteAsync_SuggestInTownWithWardParts_SearchesAroundTheWard(string kind)
    {
        // STEP-01: Create fixture, capture searches, and a suggestion in a town the catalog addresses never name, with the ward the model gave.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221));
        var filters = new List<DishCandidateFilter>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(Capture.In(filters), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 221 });
        var context = AgentTestData.Context();
        context.State = new AgentState();
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [],
            Area: "Thị xã Sơn Tây", AreaKind: kind, AreaParts: ["Không Có Phường", "Phường Dịch Vọng"]), AgentJson.Options));

        // STEP-02: Run the call once.
        var result = await PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object).ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert it searched around the ward, under the trip's province, and reported no missing place.
        new[] { "invalid_arguments", "area_not_found", "province_without_data" }.Should().NotContain(result.GetProperty("status").GetString());
        filters.Single().Area.Should().NotBeNull();
        context.DishSuggestion!.AreaNotFound.Should().BeNull();
        context.SuggestionProvince.Should().Be("Hà Nội");
    }

    // TEST-103: A suggestion around a located place gives the trip its province; a province outside the catalog sent as the province is "no data" at once,
    // with the catalog provinces, not a search and not a refusal first.
    /// <summary>"nội thành Hà Nội" sets Hà Nội without asking the province again, and a bare "Hưng Yên" is no data, not "không tìm thấy món".</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestionProvince_IsKeptOrToldWithoutData()
    {
        // STEP-01: Create fixture and two suggestions: one around Cau Giay, one with the province Hung Yen.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221));
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 221 });
        var tools = PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object);
        var around = AgentTestData.Context(); around.State = new AgentState();
        var elsewhere = AgentTestData.Context(); elsewhere.State = new AgentState();

        // STEP-02: Run both suggestions.
        await tools.ExecuteAsync(around, SuggestCallIn("Cầu Giấy"), CancellationToken.None);
        var hungYen = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(
            new AgentSuggestionInput(Province: "Hưng Yên", TagIds: [], ExcludeTagIds: [], TasteTargets: [], NameQuery: "phở"), AgentJson.Options));
        // The first call is answered at once as no data, with the catalog provinces, so the model can resend another name for one of them.
        var result = await tools.ExecuteAsync(elsewhere, hungYen, CancellationToken.None);

        // STEP-03: Assert the located province is kept for the trip and the unknown province is told as having no data, with the catalog provinces.
        around.SuggestionProvince.Should().Be("Hà Nội");
        result.GetProperty("status").GetString().Should().Be("province_without_data");
        result.GetProperty("catalogProvinces").EnumerateArray().Select(name => name.GetString()).Should().Contain(name => name!.Contains("Hà Nội"));
    }

    // TEST-104: A suggestion around a named point is searched once, within PointRadiusKm, whatever the number of restaurants around; with nothing inside
    // it says how far it looked and never reaches into the areas around. Covers a dish inside the point's radius and one only farther out.
    /// <summary>Dishes outside a named place are never shown as "quanh" that place.</summary>
    [Theory]
    [InlineData(25, 1, "suggested")]
    [InlineData(25, 8, "nothing_found")]
    [InlineData(5, 99, "nothing_found")]
    public async Task ExecuteAsync_SuggestAroundPlace_SearchesOnlyThePlace(int restaurants, double foundFromKm, string status)
    {
        // STEP-01: Restaurants at Cau Giay, and dishes that only appear once the circle is wide enough.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221));
        var radii = new List<decimal>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => { radii.Add(filter.Area!.RadiusKm); return filter.Area.RadiusKm >= (decimal)foundFromKm ? new[] { 221 } : Array.Empty<int>(); });
        var catalog = new Mock<IAgentCatalogRepository>();
        catalog.Setup(x => x.GetProvincesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(["Hà Nội"]);
        catalog.Setup(x => x.GetPublicPlacesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Enumerable.Range(0, restaurants)
            .Select(_ => new AgentCatalogPlace("Hà Nội", "1 Trần Thái Tông, P. Dịch Vọng, Cầu Giấy, Hà Nội", 21.03m, 105.79m)).ToArray());
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(),
            Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object, places: new AgentPlaceResolver(catalog.Object));
        var context = AgentTestData.Context();
        context.State = new AgentState();

        // STEP-02: Run tools.ExecuteAsync with a suggest_dish call around Cau Giay.
        var result = await tools.ExecuteAsync(context, SuggestCallIn("Cầu Giấy"), CancellationToken.None);

        // STEP-03: Assert the one radius searched, the status and that the result never says it reached further.
        radii.Should().Equal(AgentPlaceResolver.PointRadiusKm);
        result.GetProperty("status").GetString().Should().Be(status);
        result.GetProperty("widenedKm").ValueKind.Should().Be(JsonValueKind.Null);
        if (status == "nothing_found") result.GetProperty("searchedKm").GetDecimal().Should().Be(AgentPlaceResolver.PointRadiusKm);
    }

    // TEST-105: A whole-trip zone stores all its circles and leaves the wording to the model; a zone with no place found is reported as not found and
    // stores nothing.
    /// <summary>"Nội đô Hà Nội" read as several places searches all of them; when none is found nothing changes and the turn may not plan.</summary>
    [Theory]
    [InlineData(new[] { "Cầu Giấy", "Hoàn Kiếm" }, "located")]
    [InlineData(new[] { "abcde xyz" }, "place_not_found")]
    public async Task ExecuteAsync_LocatePlacesZone_StoresCirclesOrKeepsProvince(string[] parts, string status)
    {
        // STEP-01: Create fixture and context with no plan, and the call of a zone.
        var fixture = AgentTestData.Validator();
        var context = AgentTestData.Context();
        context.State = new AgentState();
        var call = new AgentToolCall("l", "locate_places", JsonSerializer.SerializeToElement(new AgentLocateInput("nội đô Hà Nội", [], "zone", parts), AgentJson.Options));

        // STEP-02: Run tools.ExecuteAsync with the call.
        var result = await ZoneTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object).ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the status, the stored zone and the report the model words.
        result.GetProperty("status").GetString().Should().Be(status);
        context.State.Province.Should().Be(status == "located" ? "Hà Nội" : null);
        var zone = result.GetProperty("zones")[0];
        zone.GetProperty("searchScope").GetString().Should().Be(status == "located" ? "zone" : "province");
        context.State.OriginZone?.Length.Should().Be(status == "located" ? 2 : null);
        context.State.OriginMode.Should().Be(status == "located" ? "pinned" : "none");
    }

    // TEST-106: A suggestion around a zone searches every located place of it and reports them for the reply.
    /// <summary>The model listed the places of the zone; the filter holds one circle per place.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestDishInZone_SearchesEveryPlace()
    {
        // STEP-01: Create fixture and capture the filter of GetCandidateIdsAsync.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221));
        var filters = new List<DishCandidateFilter>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(Capture.In(filters), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 221 });
        var context = AgentTestData.Context();
        context.State = new AgentState();
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [],
            Area: "trung tâm", AreaKind: "zone", AreaParts: ["Cầu Giấy", "Hoàn Kiếm"]), AgentJson.Options));

        // STEP-02: Run tools.ExecuteAsync with the call.
        var result = await ZoneTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object).ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the filter holds both places and the result reports them.
        filters.Single().Area!.Circles().Should().HaveCount(2);
        result.GetProperty("zone").GetProperty("located").GetArrayLength().Should().Be(2);
        (context.DishSuggestion!.Dishes.Single().Address ?? "").Should().NotContain("cách", "a distance from a zone means nothing to the user");
    }

    // TEST-107: A zone sent with no places goes back to the model to list them, for a suggestion and for a trip, and changes nothing.
    /// <summary>On the real model "nội đô Hà Nội" came as kind=zone with areaParts=[], which searched nowhere and said it could not find the place.</summary>
    [Theory]
    [InlineData("suggest_dish")]
    [InlineData("locate_places")]
    public async Task ExecuteAsync_ZoneWithoutParts_IsSentBack(string tool)
    {
        // STEP-01: Create fixture and context, and the call of a zone with no places.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221));
        var context = AgentTestData.Context();
        context.State = new AgentState();
        object input = tool == "suggest_dish"
            ? new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], Area: "nội đô Hà Nội", AreaKind: "zone", AreaParts: [])
            : new AgentLocateInput("nội đô Hà Nội", [], "zone", []);

        // STEP-02: Run tools.ExecuteAsync with the call.
        var result = await ZoneTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object)
            .ExecuteAsync(context, new AgentToolCall("z", tool, JsonSerializer.SerializeToElement(input, AgentJson.Options)), CancellationToken.None);

        // STEP-03: Assert the model is asked for the places and nothing was searched or stored.
        result.GetProperty("status").GetString().Should().Be("invalid_arguments");
        result.GetProperty("warnings")[0].GetString().Should().Contain("parts");
        context.DishSuggestion.Should().BeNull();
        context.State.Province.Should().BeNull();
    }

    /// <summary>Builds tools over a catalog with restaurants in Cầu Giấy and in Hoàn Kiếm, whose ward is stored apart from a street-only address.</summary>
    private static AgentToolExecutor ZoneTools(IDishRepository dishes, ITagRepository tags, IRouteService routes)
    {
        var catalog = new Mock<IAgentCatalogRepository>();
        catalog.Setup(x => x.GetProvincesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(["Hà Nội"]);
        catalog.Setup(x => x.GetPublicPlacesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Enumerable.Range(0, 25)
            .Select(_ => new AgentCatalogPlace("Hà Nội", "1 Trần Thái Tông, P. Dịch Vọng, Cầu Giấy, Hà Nội", 21.03m, 105.79m))
            .Concat(Enumerable.Range(0, 25).Select(_ => new AgentCatalogPlace("Hà Nội", "Phố Hàng Khay", 21.025m, 105.852m, "Phường Hoàn Kiếm"))).ToArray());
        return new AgentToolExecutor(dishes, tags, Mock.Of<IRecommendationService>(), new(), new(routes), new(), Mock.Of<IAgentTelemetry>(),
            catalogSearch: catalog.Object, places: new AgentPlaceResolver(catalog.Object));
    }

    /// <summary>Builds tools over a catalog with enough restaurants in Cầu Giấy, Hà Nội, and no map service.</summary>
    private static AgentToolExecutor PlaceTools(IDishRepository dishes, ITagRepository tags, IRouteService routes)
    {
        var catalog = new Mock<IAgentCatalogRepository>();
        catalog.Setup(x => x.GetProvincesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(["Hà Nội"]);
        catalog.Setup(x => x.GetPublicPlacesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Enumerable.Range(0, 25)
            .Select(_ => new AgentCatalogPlace("Hà Nội", "1 Trần Thái Tông, P. Dịch Vọng, Cầu Giấy, Hà Nội", 21.03m, 105.79m)).ToArray());
        return new AgentToolExecutor(dishes, tags, Mock.Of<IRecommendationService>(), new(), new(routes), new(), Mock.Of<IAgentTelemetry>(),
            catalogSearch: catalog.Object, places: new AgentPlaceResolver(catalog.Object));
    }

    /// <summary>Builds the suggest_dish call a model makes around a place.</summary>
    private static AgentToolCall SuggestCallIn(string area) => new("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], Area: area), AgentJson.Options));

    /// <summary>Builds the locate_places call a model makes.</summary>
    private static AgentToolCall LocateCall(string? tripArea, params AgentLocateStop[] stops) => new("l", "locate_places", JsonSerializer.SerializeToElement(new AgentLocateInput(tripArea, stops), AgentJson.Options));

    /// <summary>Builds the suggest_dish call a model makes with no condition.</summary>
    private static AgentToolCall SuggestCall() => new("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: []), AgentJson.Options));

    /// <summary>Returns valid strict recommendation arguments with explicit empty lists.</summary>
    private static AgentRecommendationInput Input() => new(null, "Da Nang", "full", null, null, [], [], []);
    /// <summary>Serializes a complete strict tool call using the public camel-case contract.</summary>
    /// <remarks>A null dishId is left out of stored JSON, so it is added back here as the model, bound by the strict schema, always sends it.</remarks>
    private static AgentToolCall Call(AgentRecommendationInput input)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(input, AgentJson.Options))!;
        foreach (var request in node["state"]?["mealRequests"]?.AsArray() ?? [])
            if (request is System.Text.Json.Nodes.JsonObject entry && !entry.ContainsKey("dishId")) entry["dishId"] = null;
        return new("c", "get_recommendation", JsonSerializer.SerializeToElement(node, AgentJson.Options));
    }

    private static readonly NearbyArea Center = new(21.03m, 105.85m, 5m);

    // TEST-108: Inside one band the nearer dish comes first; a dish clearly better on taste stays ahead however far it is.
    /// <summary>Ensures the rule the user chose: a near dish only overtakes a dish of about the same taste.</summary>
    [Fact]
    public void OrderNearby_NearlyEqualScores_NearerFirst_ClearlyBetterTasteStaysAhead()
    {
        // STEP-01: Get far from At, get near from At, get clearlyWorseButNext from At and get ordered from AgentToolExecutor.OrderNearby.
        var far = At(1, 0.04m);
        var near = At(2, 0.001m);
        var clearlyWorseButNext = At(3, 0m);

        var ordered = AgentToolExecutor.OrderNearby([far, near, clearlyWorseButNext], new Dictionary<int, double> { [1] = .90, [2] = .87, [3] = .70 }, Center);

        // STEP-02: Assert ordered.Select(filtered) equals 2.
        ordered.Select(dish => dish.Id).Should().Equal(2, 1, 3);
    }

    // TEST-109: The band edge: exactly under the limit shares a band with the best dish, at the limit starts the next band; covers the boundary both ways.
    /// <summary>Pins the meaning of "gần bằng nhau" so a later change to it is deliberate.</summary>
    [Theory]
    [InlineData(.9, new[] { 2, 1 })]
    [InlineData(.851, new[] { 2, 1 })]
    [InlineData(.84, new[] { 1, 2 })]
    public void OrderNearby_BandEdge_DecidesWhetherDistanceCounts(double second, int[] expected)
    {
        // STEP-01: Get ordered from AgentToolExecutor.OrderNearby.
        var ordered = AgentToolExecutor.OrderNearby([At(1, 0.04m), At(2, 0.001m)], new Dictionary<int, double> { [1] = .9, [2] = second }, Center);

        // STEP-02: Assert ordered.Select(filtered) equals expected.
        ordered.Select(dish => dish.Id).Should().Equal(expected);
    }

    // TEST-110: Equal scores, as for an account with no taste survey, are ordered by distance alone; equal distance keeps the ranking.
    /// <summary>Ensures long ties cannot hide a near restaurant, and the order stays stable when distance cannot decide.</summary>
    [Fact]
    public void OrderNearby_AllTied_UsesDistanceThenKeepsRanking()
    {
        // STEP-01: Create scores as Dictionary<int, double>.
        var scores = new Dictionary<int, double> { [1] = .44, [2] = .44, [3] = .44 };

        // STEP-02: Assert AgentToolExecutor.OrderNearby().Select(filtered) equals 2 and AgentToolExecutor.OrderNearby().Select(filtered) equals 1.
        AgentToolExecutor.OrderNearby([At(1, 0.03m), At(2, 0.01m), At(3, 0.02m)], scores, Center).Select(dish => dish.Id).Should().Equal(2, 3, 1);
        AgentToolExecutor.OrderNearby([At(1, 0.01m), At(2, 0.01m)], new Dictionary<int, double> { [1] = .44, [2] = .44 }, Center).Select(dish => dish.Id).Should().Equal(1, 2);
    }

    // TEST-111: Dishes with no score stay after scored ones in their order; a list with none is returned unchanged; an empty list stays empty.
    /// <summary>Ensures missing data never invents a position.</summary>
    [Fact]
    public void OrderNearby_MissingScores_StayLastInOrder()
    {
        // STEP-01: Create scores as Dictionary<int, double>.
        var scores = new Dictionary<int, double> { [3] = .5 };

        // STEP-02: Assert AgentToolExecutor.OrderNearby().Select(filtered) equals 3, AgentToolExecutor.OrderNearby().Select(filtered) equals 1 and 1 more.
        AgentToolExecutor.OrderNearby([At(1, 0m), At(2, 0m), At(3, 0.04m)], scores, Center).Select(dish => dish.Id).Should().Equal(3, 1, 2);
        AgentToolExecutor.OrderNearby([At(1, 0.04m), At(2, 0m)], new Dictionary<int, double>(), Center).Select(dish => dish.Id).Should().Equal(1, 2);
        AgentToolExecutor.OrderNearby([], new Dictionary<int, double>(), Center).Should().BeEmpty();
    }

    // TEST-112: Branches of one dish reduce to the nearest while the dish keeps its first position; different dishes are untouched.
    /// <summary>Ensures "Phở" near the place is offered rather than the better-rated branch across the city.</summary>
    [Fact]
    public void NearestBranches_KeepsNearestAtFirstPosition()
    {
        // STEP-01: Get farBranch from At, set farBranch.Name to a test text, get other from At, set other.Name to a test text and 2 more.
        var farBranch = At(1, 0.04m); farBranch.Name = "Phở";
        var other = At(2, 0.02m); other.Name = "Bún";
        var nearBranch = At(3, 0.001m); nearBranch.Name = "Phở";

        // STEP-02: Assert NearestBranches(filtered).Select(filtered) equals 3.
        AgentToolExecutor.NearestBranches([farBranch, other, nearBranch], dish => dish.Name, Center).Select(dish => dish.Id).Should().Equal(3, 2);
    }

    // TEST-113: A taste stated in the request reaches reco for this ranking only, over the trip's taste and the profile; a level off the scale is dropped, state stays, and a user with no profile is not called personalized.
    /// <summary>"Gợi ý món chua" must change the ranking without changing the trip or claiming a match reco would not make for a user with no interactions.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_SuggestDishWithTaste_RanksByItWithoutSaving(bool hasProfile)
    {
        // STEP-01: Get dish from AgentTestData.Dish, create fixture through AgentTestData.Validator and stub GetCandidateIdsAsync.
        var dish = AgentTestData.Dish(221);
        var fixture = AgentTestData.Validator(dish);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 221 });
        // STEP-02: Get context from AgentTestData.Context with a trip taste, mock IRecommendationService and keep the vector it receives.
        var context = AgentTestData.Context();
        context.State = new AgentState { TasteTargets = [new("spicy", .25)] };
        var before = context.State;
        var reco = new Mock<IRecommendationService>();
        reco.Setup(x => x.GetPreferencesAsync(context.UserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserPreferenceSnapshot(context.UserId, 1, hasProfile ? Enumerable.Repeat(0.2, 12).ToArray() : null, null));
        RecommendationVector? sent = null;
        reco.Setup(x => x.RecommendConversationAsync(context.UserId, It.IsAny<IReadOnlyList<int>>(), 1, It.IsAny<RecommendationVector>(), It.IsAny<CancellationToken>()))
            .Callback<int, IReadOnlyList<int>, int, RecommendationVector, CancellationToken>((_, _, _, vector, _) => sent = vector)
            .ReturnsAsync(new RecommendationResult(null, [221], [], null, "conversation"));
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object, new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        // STEP-03: Create call stating spicy and sour, plus a level off the scale.
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [],
            TasteTargets: [new("spicy", .75), new("sour", .5), new("sweet", .3)]), AgentJson.Options));

        // STEP-04: Run tools.ExecuteAsync with context and call and keep result.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-05: Assert the vector carries the stated values, the rest keep a tenth of the profile, and the off-scale level is dropped.
        var values = sent!.UserVectorOverride!;
        values[Array.IndexOf(AgentTasteOntology.Dimensions, "spicy")].Should().Be(.75);
        values[Array.IndexOf(AgentTasteOntology.Dimensions, "sour")].Should().BeApproximately(.15, 1e-9);
        values[Array.IndexOf(AgentTasteOntology.Dimensions, "sweet")].Should().BeApproximately(hasProfile ? 0.02 : 0, 1e-9);
        // STEP-06: Assert result.personalized follows the profile and context.State is unchanged.
        result.GetProperty("personalized").GetBoolean().Should().Be(hasProfile);
        context.State.Should().BeSameAs(before);
    }

    // TEST-114: A dish already in the plan is left out of a suggestion unless nothing else fits, and the tool says a plan exists; with no plan it says so.
    /// <summary>"Gợi ý 1 món" right after planning used to name a dish the plan already holds.</summary>
    [Theory]
    [InlineData(new[] { 1 }, 2, true)]
    [InlineData(new[] { 1, 2 }, 1, true)]
    [InlineData(new int[0], 1, false)]
    public async Task ExecuteAsync_SuggestDish_LeavesOutThePlansDishes(int[] planned, int expected, bool hasPlan)
    {
        // STEP-01: Create catalog of two dishes, create fixture through AgentTestData.Validator and stub GetCandidateIdsAsync.
        var catalog = new[] { AgentTestData.Dish(1), AgentTestData.Dish(2) };
        var fixture = AgentTestData.Validator(catalog);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1, 2 });
        // STEP-02: Get context from a plan holding the planned dishes and create tools as AgentToolExecutor.
        var items = planned.Select(id => AgentTestData.Item() with { DishId = id, DishName = $"Dish {id}" }).ToArray();
        var context = AgentTestData.Context(hasPlan ? AgentTestData.Snapshot(items) : null);
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-03: Run tools.ExecuteAsync with a suggest_dish call and keep result.
        var result = await tools.ExecuteAsync(context, SuggestCall(), CancellationToken.None);

        // STEP-04: Assert the dish named and hasPlan.
        result.GetProperty("dishes")[0].GetProperty("name").GetString().Should().Be($"Dish {expected}");
        result.GetProperty("hasPlan").GetBoolean().Should().Be(hasPlan);
    }

    // TEST-115: The lunch button suggests at once with no price cap whether the budget is unknown or left open, so it never costs the user a turn.
    /// <summary>suggest_lunch runs suggest_dish uncapped both when no budget is known and when the user left it open.</summary>
    [Fact]
    public async Task StarterCallAsync_LunchWithoutBudget_SuggestsWithoutCap()
    {
        // STEP-01: Prepare fixture, tools and context.
        var fixture = AgentTestData.Validator();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var context = AgentTestData.Context();
        context.Request.Command = "suggest_lunch";
        context.State = context.State with { BudgetAmount = null, MaxPricePerMeal = null, BudgetUnrestricted = false };

        // STEP-02: Run StarterCallAsync and keep unknown and open.
        var unknown = await tools.StarterCallAsync(context, CancellationToken.None);
        context.State = context.State with { BudgetUnrestricted = true };
        var open = await tools.StarterCallAsync(context, CancellationToken.None);

        // STEP-03: Assert both calls are suggest_dish for lunch with no maxPrice.
        foreach (var call in new[] { unknown, open })
        {
            call!.Name.Should().Be("suggest_dish");
            call.Arguments.GetProperty("mealSlot").GetString().Should().Be("lunch");
            call.Arguments.GetProperty("maxPrice").ValueKind.Should().Be(JsonValueKind.Null);
        }
    }

    // TEST-116: "Tôi muốn phở khô" matches dish names, ignores the category the model guessed, and still skips a dish shown before unless no other matches.
    // A dish holding the words apart ("Phở Trộn Khô Bò") counts only when the model judges it the same dish.
    /// <summary>A named kind of dish keeps only dishes of that kind; dishes already suggested stay out while another fits.</summary>
    [Theory]
    [InlineData(new[] { 1, 2, 3 }, false, false, "Phở Khô Gia Lai")]
    [InlineData(new[] { 1, 2, 3 }, true, true, "Phở Trộn Khô Bò")]
    [InlineData(new[] { 1, 2, 3 }, true, false, "Phở Khô Gia Lai")]
    [InlineData(new[] { 1, 3 }, true, true, "Phở Khô Gia Lai")]
    public async Task ExecuteAsync_SuggestDishByName_KeepsTheKindAndSkipsShown(int[] pool, bool shownBefore, bool modelSaysSame, string expected)
    {
        // STEP-01: Prepare dry, other and noodle and stub GetCandidateIdsAsync.
        var dry = AgentTestData.Dish(1); dry.Name = "Phở Khô Gia Lai"; dry.Price = 60000;
        var other = AgentTestData.Dish(2); other.Name = "Phở Trộn Khô Bò"; other.Price = 60000;
        var noodle = AgentTestData.Dish(3); noodle.Name = "Mì Quảng Ếch";
        var fixture = AgentTestData.Validator(dry, other, noodle);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(pool);
        var context = AgentTestData.Context();
        context.State = new AgentState();
        if (shownBefore) context.History.Add(new("assistant", "Bạn thử Phở Khô Gia Lai ở Real restaurant nhé."));
        var picker = new Mock<IAgentDishPicker>();
        picker.Setup(x => x.PickAsync(It.IsAny<AgentDishPickRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AgentDishPick(modelSaysSame ? [2] : [], []));
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(),
            picker: picker.Object);
        // The model also guesses the noodle category beside the name; the name decides the kind.
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [13], ExcludeTagIds: [], TasteTargets: [], Count: 1,
            NameQuery: "phở khô"), AgentJson.Options));

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the result of result.GetProperty.
        result.GetProperty("dishes").EnumerateArray().Select(dish => dish.GetProperty("name").GetString()).Should().NotContain("Mì Quảng Ếch");
        result.GetProperty("dishes")[0].GetProperty("name").GetString().Should().Be(expected);
    }

    // TEST-117: "Phở khô" is nameQuery "phở" with dishForm dry: the catalog's dish form filters the search, so phở trộn, cuốn and xào stay and soups go.
    /// <summary>dishForm reaches the catalog filter as the domain enum; an unknown form goes back to the model.</summary>
    [Theory]
    [InlineData("dry", ANGI.Domain.Enums.DishForm.Dry)]
    [InlineData("soup", ANGI.Domain.Enums.DishForm.Soup)]
    [InlineData(null, null)]
    public async Task ExecuteAsync_SuggestDishForm_FiltersCatalogByDishForm(string? form, ANGI.Domain.Enums.DishForm? expected)
    {
        // STEP-01: Prepare dish, fixture and filters and stub GetCandidateIdsAsync.
        var dish = AgentTestData.Dish(1); dish.Name = "Phở Cuốn Ngũ Xã";
        var fixture = AgentTestData.Validator(dish);
        var filters = new List<DishCandidateFilter>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<DishCandidateFilter, int, CancellationToken>((filter, _, _) => filters.Add(filter)).ReturnsAsync(new[] { 1 });
        var context = AgentTestData.Context();
        context.State = new AgentState();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [],
            NameQuery: "phở", DishForm: form), AgentJson.Options));

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the result of filters.Single, the result of result.GetProperty and the result of AgentLlmSchema.IsValid.
        filters.Single().DishForm.Should().Be(expected);
        result.GetProperty("dishes")[0].GetProperty("name").GetString().Should().Be("Phở Cuốn Ngũ Xã");
        AgentLlmSchema.IsValid(call.Arguments, AgentLlmSchema.Tools["suggest_dish"]).Should().BeTrue();
    }

    // TEST-118: Planning, a place or a catalog lookup ends the suggestion as the topic; another suggestion replaces it.
    /// <summary>LastSuggestion is cleared before get_recommendation, locate_places and search_catalog run, so a later budget belongs to the trip.</summary>
    [Theory]
    [InlineData("get_recommendation")]
    [InlineData("locate_places")]
    [InlineData("search_catalog")]
    public async Task ExecuteAsync_OtherTool_ClearsLastSuggestion(string tool)
    {
        // STEP-01: Prepare fixture, context and call.
        var fixture = AgentTestData.Validator();
        var context = AgentTestData.Context();
        context.State = context.State with { LastSuggestion = new("lunch", [], [], BudgetShare: true) };
        var call = tool switch
        {
            "get_recommendation" => Call(Input()),
            "locate_places" => LocateCall("Cầu Giấy"),
            _ => new AgentToolCall("c", "search_catalog", JsonSerializer.SerializeToElement(new AgentCatalogInput("dish", "Phở Bò"), AgentJson.Options))
        };

        // STEP-02: Assert try { await PlaceTools.
        try { await PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object).ExecuteAsync(context, call, CancellationToken.None); }
        catch (Exception) { /* Only the clearing before the tool runs is under test here. */ }

        context.State.LastSuggestion.Should().BeNull();
    }

    // TEST-119: "Món được like nhiều nhất" / "rate cao nhất" return the true top by the catalog's counts, dishes already shown included.
    /// <summary>likes orders by likes minus dislikes; rating by the restaurant score, restaurants with too few reviews last.</summary>
    [Theory]
    [InlineData("likes", new[] { 2, 3, 1 })]
    [InlineData("rating", new[] { 3, 1, 2 })]
    public async Task ExecuteAsync_SuggestDishSortBy_ReturnsTrueTopIncludingShown(string sortBy, int[] expected)
    {
        // STEP-01: Prepare one, two and three and stub GetCandidateIdsAsync.
        var one = AgentTestData.Dish(1); one.LikeCount = 1; one.Restaurant.RatingAvg = 4.2m; one.Restaurant.RatingCount = 10;
        var two = AgentTestData.Dish(2); two.LikeCount = 5; two.DislikeCount = 1; two.Restaurant = new Restaurant { Name = "B", ProvinceName = "Da Nang", RatingAvg = 5m, RatingCount = 1 };
        var three = AgentTestData.Dish(3); three.LikeCount = 3; three.Restaurant = new Restaurant { Name = "C", ProvinceName = "Da Nang", RatingAvg = 4.8m, RatingCount = 20 };
        var fixture = AgentTestData.Validator(one, two, three);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1, 2, 3 });
        var context = AgentTestData.Context();
        context.State = new AgentState();
        context.History.Add(new("assistant", "Bạn thử Dish 2 và Dish 3 nhé."));
        var reco = new Mock<IRecommendationService>();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object, new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], Count: 10, SortBy: sortBy), AgentJson.Options));

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the result of context.DishSuggestion!.Dishes.Select and the result of result.GetProperty and verify RecommendConversationAsync calls.
        context.DishSuggestion!.Dishes.Select(dish => dish.DishId).Should().Equal(expected);
        result.GetProperty("sortedBy").GetString().Should().Be(sortBy);
        result.GetProperty("personalized").GetBoolean().Should().BeFalse();
        reco.Verify(x => x.RecommendConversationAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<int>>(), It.IsAny<int>(), It.IsAny<RecommendationVector>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // TEST-120: "Món đúng 32000" is searched as exactly that price; when none exists the nearest prices below and above are returned.
    /// <summary>An exact price filters both bounds and nothing found says what does exist.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestDishExactPrice_NothingFoundGivesNearestPrices()
    {
        // STEP-01: Prepare cheap, dear and fixture and stub GetCandidateIdsAsync.
        var cheap = AgentTestData.Dish(1); cheap.Price = 30000;
        var dear = AgentTestData.Dish(2); dear.Price = 35000;
        var fixture = AgentTestData.Validator(cheap, dear);
        var filters = new List<DishCandidateFilter>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<DishCandidateFilter, int, CancellationToken>((filter, _, _) => filters.Add(filter))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => filter.MinPrice is null ? new[] { 1, 2 } : Array.Empty<int>());
        var context = AgentTestData.Context();
        context.State = new AgentState();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [],
            MinPrice: 32000, MaxPrice: 32000), AgentJson.Options));

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert filters[0].MinPrice, filters[0].MaxPrice and the result of result.GetProperty.
        filters[0].MinPrice.Should().Be(32000);
        filters[0].MaxPrice.Should().Be(32000);
        result.GetProperty("status").GetString().Should().Be("nothing_found");
        result.GetProperty("nearestPriceBelow").GetDecimal().Should().Be(30000);
        result.GetProperty("nearestPriceAbove").GetDecimal().Should().Be(35000);
    }

    // TEST-121: A minimum above the maximum goes back to the model instead of searching.
    /// <summary>minPrice over maxPrice is the model's to fix.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestDishMinAboveMax_IsSentBack()
    {
        // STEP-01: Prepare fixture, context and tools.
        var fixture = AgentTestData.Validator();
        var context = AgentTestData.Context();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [],
            MinPrice: 50000, MaxPrice: 30000), AgentJson.Options));

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the result of result.GetProperty and context.DishSuggestion.
        result.GetProperty("status").GetString().Should().Be("invalid_arguments");
        context.DishSuggestion.Should().BeNull();
    }

    // TEST-122: "Toàn món đắt nhất" keeps the priciest third of a meal, never fewer than its days plus two; "low" the cheapest; no tier changes nothing.
    /// <summary>The share keeps rank order and only reads prices.</summary>
    [Fact]
    public void PriceTierShare_KeepsPriciestOrCheapestShareInOrder()
    {
        // STEP-01: Prepare dishes.
        var dishes = Enumerable.Range(1, 9).Select(id => { var dish = AgentTestData.Dish(id); dish.Price = id * 10000; return dish; }).Reverse().ToArray();
        dishes = [.. dishes.Where(dish => dish.Id % 2 == 0), .. dishes.Where(dish => dish.Id % 2 == 1)];

        // STEP-02: Assert the result of AgentToolExecutor.PriceTierShare.
        AgentToolExecutor.PriceTierShare(dishes, "high", 1).Select(dish => dish.Id).Should().Equal(8, 9, 7);
        AgentToolExecutor.PriceTierShare(dishes, "low", 1).Select(dish => dish.Id).Should().Equal(2, 3, 1);
        AgentToolExecutor.PriceTierShare(dishes, "high", 3).Should().HaveCount(5);
        AgentToolExecutor.PriceTierShare(dishes, null, 1).Should().Equal(dishes);
        // "Món đắt nhất trong ngân sách": with 55.000 đồng per meal the dearest three within it, not the dearest overall.
        AgentToolExecutor.PriceTierShare(dishes, "high", 1, 55000).Select(dish => dish.Id).Should().Equal(4, 5, 3);
        // Too few within the share: the cheapest above it fill the rest.
        AgentToolExecutor.PriceTierShare(dishes, "high", 1, 15000).Select(dish => dish.Id).Should().Equal(2, 3, 1);
        // A large meal keeps its priciest quarter, up to MinAffordable, not only days plus two, so lunch and dinner across the days have enough dishes not to repeat.
        var many = Enumerable.Range(1, 200).Select(id => { var dish = AgentTestData.Dish(id); dish.Price = id * 1000; return dish; }).ToArray();
        AgentToolExecutor.PriceTierShare(many, "high", 3).Should().HaveCount(AgentToolExecutor.MinAffordable).And.OnlyContain(dish => dish.Price > 170000);
        AgentToolExecutor.PriceTierShare(many[..40], "high", 3).Should().HaveCount(10);
    }

    // TEST-123: A low budget used to reorder a pool of dearer top picks and find nothing cheap; now reco ranks the dishes the budget affords,
    // topped up with the cheapest above it when too few fit, and nothing changes without a budget.
    /// <summary>Covers enough affordable dishes, too few (filled from the cheapest above, order kept) and no budget.</summary>
    [Fact]
    public void AffordableShare_KeepsWhatTheBudgetAffords_FillsFromCheapest()
    {
        // STEP-01: Prepare dishes.
        var dishes = Enumerable.Range(1, 40).Select(id => { var dish = AgentTestData.Dish(id); dish.Price = id * 10000; return dish; }).Reverse().ToArray();

        // STEP-02: Assert a large share keeps the 175–350k dishes first, then the dearest below 175k until 30, never above the share.
        var large = AgentToolExecutor.AffordableShare(dishes, 350000, 3);
        large.Should().HaveCount(AgentToolExecutor.MinAffordable);
        large.Select(dish => dish.Price).Should().OnlyContain(price => price <= 350000 && price >= 60000);
        // A share with 30 dishes between half of it and itself keeps only those.
        var many = Enumerable.Range(1, 100).Select(id => { var dish = AgentTestData.Dish(id); dish.Price = id * 10000; return dish; }).ToArray();
        AgentToolExecutor.AffordableShare(many, 800000, 3).Select(dish => dish.Price).Should().OnlyContain(price => price >= 400000 && price <= 800000).And.HaveCount(41);
        // STEP-03: Prepare topped.
        var topped = AgentToolExecutor.AffordableShare(dishes, 100000, 3);
        // STEP-04: Assert topped, the result of topped.Max and the result of topped.Select.
        topped.Should().HaveCount(AgentToolExecutor.MinAffordable);
        topped.Max(dish => dish.Price).Should().Be(300000);
        topped.Select(dish => dish.Id).Should().BeInDescendingOrder();
        AgentToolExecutor.AffordableShare(dishes, null, 3).Should().Equal(dishes);
    }

    // TEST-124: "Lập lịch với ngân sách 2 củ" after a spicy plan came as newPlan, which dropped the spicy taste and gave a cheaper plan than before. A new plan
    // whose only change is the budget keeps the plan's conditions; any other change (a new taste) is a new plan. Quotes and the title are no conditions.
    /// <summary>OnlyBudgetChanged holds for a budget alone and fails when anything else changed or the budget did not.</summary>
    [Fact]
    public void OnlyBudgetChanged_BudgetAloneIsTheSamePlan()
    {
        // STEP-01: Prepare a spicy plan without a budget.
        var spicy = new AgentState { Province = "Hà Nội", NumDays = 3, Title = "Lịch cay", TasteTargets = [new("spicy", 0.75)] };

        // STEP-02: Assert the cases.
        AgentToolExecutor.OnlyBudgetChanged(spicy, spicy with { BudgetAmount = 2000000, BudgetQuote = "2 củ", Title = "Lịch 2 củ",
            TasteTargets = [new("spicy", 0.75, "đi cay")] }).Should().BeTrue();
        AgentToolExecutor.OnlyBudgetChanged(spicy, spicy with { BudgetAmount = 2000000, TasteTargets = [new("sweet", 0.75, "ngọt")] }).Should().BeFalse();
        AgentToolExecutor.OnlyBudgetChanged(spicy, spicy with { Title = "Khác" }).Should().BeFalse();
    }

    // TEST-125: A whole new plan starts without the dishes swapped out of earlier plans: they used to be excluded from every later plan, so the candidates
    // shrank plan after plan. The flag tells the orchestrator not to add the earlier plan's dishes either.
    /// <summary>newPlan on the full trip clears ReplacedDishNames and sets NewWholePlan.</summary>
    [Fact]
    public async Task ExecuteAsync_NewWholePlan_ClearsReplacedNames()
    {
        // STEP-01: Prepare a trip that remembers replaced dishes.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(1));
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1 });
        var context = AgentTestData.Context();
        context.State = context.State with { ReplacedDishNames = ["Phở bò", "Bún chả"] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Run a whole new plan.
        await tools.ExecuteAsync(context, Call(Input() with { NewPlan = true }), CancellationToken.None);

        // STEP-03: Assert the names are gone and the flag is set.
        context.State.ReplacedDishNames.Should().BeNull();
        context.NewWholePlan.Should().BeTrue();
    }

    // TEST-126: get_recommendation with a low budget ranks only the affordable dishes: reco receives the cheap ones, not the dearer top of the catalog.
    /// <summary>The candidates sent to reco follow the budget per meal.</summary>
    [Fact]
    public async Task ExecuteAsync_RecommendationWithLowBudget_RanksAffordableDishes()
    {
        // STEP-01: Prepare catalog, fixture and context and stub GetCandidateIdsAsync.
        var catalog = Enumerable.Range(1, 40).Select(id => { var dish = AgentTestData.Dish(id); dish.Name = $"Dish {id}"; dish.Price = (41 - id) * 10000; return dish; }).ToArray();
        var fixture = AgentTestData.Validator(catalog);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(catalog.Select(dish => dish.Id).ToArray());
        var context = AgentTestData.Context();
        // 2 days x 3 meals = 6 meals; 600.000 đồng gives 100.000 đồng per meal.
        context.State = context.State with { BudgetAmount = 600000 };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-03: Prepare prices.
        var prices = result.GetProperty("items").EnumerateArray().Select(item => catalog.Single(dish => dish.Id == item.GetProperty("dishId").GetInt32()).Price).ToArray();
        // STEP-04: Assert prices.
        prices.Should().NotBeEmpty().And.OnlyContain(price => price <= 300000);
        prices.Should().Contain(price => price <= 100000);
    }

    // TEST-127: The result names the kept prices and the meal's range on ANGI, so the model can say whether the plan holds ANGI's dearest dishes.
    /// <summary>priceTier=high keeps days plus two dearest dishes and reports keptFrom..keptTo, dearestOnAngi and atTop.</summary>
    [Fact]
    public async Task ExecuteAsync_RecommendationPriceTier_ReportsKeptRange()
    {
        // STEP-01: Prepare catalog, fixture and context and stub GetCandidateIdsAsync.
        var catalog = Enumerable.Range(1, 6).Select(id => { var dish = AgentTestData.Dish(id); dish.Name = $"Dish {id}"; dish.Price = id * 10000; return dish; }).ToArray();
        var fixture = AgentTestData.Validator(catalog);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(catalog.Select(dish => dish.Id).ToArray());
        var context = AgentTestData.Context();
        context.State = context.State with { BudgetAmount = null, BudgetUnrestricted = true };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, Call(Input() with { PriceTier = "high" }), CancellationToken.None);

        // STEP-03: Prepare tier.
        var tier = result.GetProperty("priceTiers")[0];
        // STEP-04: Assert the result of tier.GetProperty and the result of result.GetProperty.
        tier.GetProperty("kept").GetInt32().Should().Be(4);
        tier.GetProperty("keptFrom").GetDecimal().Should().Be(30000);
        tier.GetProperty("keptTo").GetDecimal().Should().Be(60000);
        tier.GetProperty("dearestOnAngi").GetDecimal().Should().Be(60000);
        tier.GetProperty("atTop").GetBoolean().Should().BeTrue();
        result.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("dishId").GetInt32()).Should().NotContain([1, 2]);
    }

    // TEST-128: Around a named place each address says how far the dish is.
    /// <summary>The distance goes into the address the reply shows.</summary>
    [Fact]
    public void Suggestion_AroundNamedPlace_AddsDistanceToAddress()
    {
        // STEP-01: Prepare dish.
        var dish = At(1, 0.01m);
        dish.Restaurant.AddressLine = "127 Hàng Buồm";

        // STEP-02: Prepare suggestion.
        var suggestion = AgentDishSuggestionPolicy.Suggestion([dish], false, false, area: "Hồ Gươm", distanceKm: _ => 0.77);

        // STEP-03: Assert suggestion.Dishes[0].Address and the result of AgentDishSuggestionPolicy.Suggestion.
        suggestion.Dishes[0].Address.Should().Be("127 Hàng Buồm, cách Hồ Gươm khoảng 0,8 km");
        AgentDishSuggestionPolicy.Suggestion([dish], false, false).Dishes[0].Address.Should().Be("127 Hàng Buồm");
    }

    /// <summary>Builds a dish whose restaurant lies the given degrees north of the centre.</summary>
    private static ANGI.Domain.Entities.Dish At(int id, decimal offset)
    {
        var dish = AgentTestData.Dish(id);
        dish.Restaurant.Latitude = Center.Latitude + offset;
        dish.Restaurant.Longitude = Center.Longitude;
        return dish;
    }

    // TEST-129: The dishes the model names from common knowledge are looked up in the suggestion's province: one the catalog holds becomes an ai_knowledge dish
    // with the catalog's own facts, one the list already shows or the catalog lacks stays a name with its reason. Nothing is added unless asked for.
    /// <summary>Bún chả is found, phở gà is already in the list, bún thang is not on ANGI.</summary>
    [Fact]
    public async Task WithAiDishesAsync_LooksUpTheModelsNames()
    {
        // STEP-01: Prepare fixture, catalog and tools and stub SearchAsync.
        var fixture = AgentTestData.Validator(Named(7, "Bún Chả Hàng Mành"), Named(8, "Phở Gà"), Named(9, "Cafe trứng"));
        var catalog = new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>();
        catalog.Setup(x => x.SearchAsync("dish", "Bún chả", "Hà Nội", 10, It.IsAny<CancellationToken>())).ReturnsAsync([new(7, "Bún Chả Hàng Mành", 10, "Quán A", "Hà Nội", "1 A", true)]);
        catalog.Setup(x => x.SearchAsync("dish", "Phở gà", "Hà Nội", 10, It.IsAny<CancellationToken>())).ReturnsAsync([new(8, "Phở Gà", 11, "Quán B", "Hà Nội", "2 B", true)]);
        catalog.Setup(x => x.SearchAsync("dish", "Bún thang", "Hà Nội", 10, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        // The catalog writes "Cafe trứng": the model's name finds nothing, the spelling it gave beside it does.
        catalog.Setup(x => x.SearchAsync("dish", "Cà phê trứng", "Hà Nội", 10, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        catalog.Setup(x => x.SearchAsync("dish", "Cafe trứng", "Hà Nội", 10, It.IsAny<CancellationToken>())).ReturnsAsync([new(9, "Cafe trứng", 12, "Quán C", "Hà Nội", "3 C", true)]);
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object);
        var suggestion = new AgentDishSuggestion([new("Phở Gà", "Quán B", 50000, null, DishId: 8, Basis: AgentSuggestionBasis.Community)], false, false, "")
            { Mixed = true, AiWanted = true, Province = "Hà Nội" };
        AgentAiDish[] named = [new("Bún chả", "nướng than đặc trưng"), new("Phở gà", "món sáng"), new("Bún thang", "món cầu kỳ"), new("Cà phê trứng", "kem trứng béo", Aliases: ["Cafe trứng"])];

        // STEP-02: Run WithAiDishesAsync and keep result.
        var result = await tools.WithAiDishesAsync(AgentTestData.Context(null), suggestion, named, CancellationToken.None);

        // STEP-03: Assert result.Dishes, result.Dishes[2] and result.Dishes[1].
        result.Dishes.Should().HaveCount(3);
        result.Dishes[2].Should().Match<AgentSuggestedDish>(dish => dish.DishId == 9 && dish.Basis == AgentSuggestionBasis.AiKnowledge);
        result.Dishes[1].Should().Match<AgentSuggestedDish>(dish => dish.DishId == 7 && dish.Basis == AgentSuggestionBasis.AiKnowledge && dish.Note == "nướng than đặc trưng");
        result.AiOnly.Should().BeEquivalentTo(new[] { new AgentAiDish("Phở gà", "món sáng", OnAngi: true), new AgentAiDish("Bún thang", "món cầu kỳ") });
        (await tools.WithAiDishesAsync(AgentTestData.Context(null), suggestion with { AiWanted = false }, named, CancellationToken.None)).Dishes.Should().HaveCount(1);
    }

    // TEST-130: Around a place the user named, a dish the model names counts as on ANGI only when its
    // restaurant is inside that place: the same dish elsewhere in the province stays a name for reference.
    /// <summary>Gà mía is sold inside the area and is added; chè lam is only sold 55 km away and stays a name.</summary>
    [Fact]
    public async Task WithAiDishesAsync_AroundPlace_TakesOnlyRestaurantsInside()
    {
        // STEP-01: Prepare inside, outside and fixture and stub SearchAsync.
        var inside = At(7, 0m); inside.Name = "Gà mía Đường Lâm";
        var outside = At(9, 0.5m); outside.Name = "Chè lam";
        var fixture = AgentTestData.Validator(inside, outside);
        var catalog = new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>();
        catalog.Setup(x => x.SearchAsync("dish", "Gà mía", "Hà Nội", 30, It.IsAny<CancellationToken>())).ReturnsAsync([new(7, "Gà mía Đường Lâm", 10, "Quán A", "Hà Nội", "1 A", true)]);
        catalog.Setup(x => x.SearchAsync("dish", "Chè lam", "Hà Nội", 30, It.IsAny<CancellationToken>())).ReturnsAsync([new(9, "Chè lam", 11, "Quán B", "Hà Nội", "2 B", true)]);
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object);
        var suggestion = new AgentDishSuggestion([], false, false, "", Area: "Sơn Tây") { Mixed = true, AiWanted = true, Province = "Hà Nội", AiArea = Center };

        // STEP-02: Run WithAiDishesAsync and keep result.
        var result = await tools.WithAiDishesAsync(AgentTestData.Context(null), suggestion, [new("Gà mía", "gà đặc sản Đường Lâm"), new("Chè lam", "bánh truyền thống")], CancellationToken.None);

        // STEP-03: Assert result.Dishes, result.AiOnly and the result of AgentDishSuggestionPolicy.FillSlots.
        result.Dishes.Should().ContainSingle(dish => dish.DishId == 7 && dish.Basis == AgentSuggestionBasis.AiKnowledge);
        result.AiOnly.Should().BeEquivalentTo(new[] { new AgentAiDish("Chè lam", "bánh truyền thống") });
        AgentDishSuggestionPolicy.FillSlots("{dishes}", result).Should().Contain("- Chè lam: bánh truyền thống (ANGI chưa có quán quanh đây, chỉ để tham khảo)");
    }

    // TEST-131: The backend, not the model, decides the taste/community/AI groups, so "gợi ý bữa trưa 100k" sent with mixed=false still keeps them.
    // Every suggestion is grouped, a dish name included; a suggestion over several meals keeps its per-meal lists, and a ranking question (likes,
    // rating) is one list in that order.
    /// <summary>Broad for meal/price/taste/wish/name, narrow for several meals and for a likes or rating order.</summary>
    [Fact]
    public void IsBroadSuggestion_SeveralMealsAndRankingNarrow()
    {
        // STEP-01: Assert the result of AgentToolExecutor.IsBroadSuggestion.
        AgentToolExecutor.IsBroadSuggestion(new AgentSuggestionInput(MealSlot: "lunch", MaxPrice: 100000, Count: 10)).Should().BeTrue();
        AgentToolExecutor.IsBroadSuggestion(new AgentSuggestionInput(Count: 10, TasteTargets: [new AgentTasteTarget("sweet", 0.75)])).Should().BeTrue();
        AgentToolExecutor.IsBroadSuggestion(new AgentSuggestionInput(Count: 10, NameQuery: "phở")).Should().BeTrue();
        AgentToolExecutor.IsBroadSuggestion(new AgentSuggestionInput(Count: 10, MealSlots: ["breakfast", "lunch"])).Should().BeFalse();
        AgentToolExecutor.IsBroadSuggestion(new AgentSuggestionInput(Count: 10, SortBy: "likes")).Should().BeFalse();
        AgentToolExecutor.IsBroadSuggestion(new AgentSuggestionInput(Count: 10, SortBy: "rating")).Should().BeFalse();
        AgentToolExecutor.IsBroadSuggestion(new AgentSuggestionInput(Count: 10, Wish: "món Huế")).Should().BeTrue();
    }

    // TEST-132: A spelling that is a shorter part of the specialty's own name means another dish: "Chả cá Hà Nội" for "Chả cá Lã Vọng" became
    // "Chả cá" without the province and matched "Chả cá hàn quốc" (all75-1203i). The name without the province ("Phở bò Hà Nội" → "Phở bò") still counts.
    /// <summary>Chả cá Lã Vọng is not found as Chả cá hàn quốc; Phở bò Hà Nội is found as Phở bò.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestSpecialties_ShorterSpellingNeverMatchesAnotherDish()
    {
        // STEP-01: Prepare dishes, fixture and context and stub GetTagsAsync and GetCandidateIdsAsync.
        ANGI.Domain.Entities.Dish[] dishes = [Named(1, "Phở bò", ProdTags.Main, ProdTags.Noodle, ProdTags.Beef), Named(6, "Chả cá hàn quốc", ProdTags.Main)];
        var fixture = AgentTestData.Validator(dishes);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(dishes.Select(dish => dish.Id).ToArray());
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Thành phố Hà Nội" };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], Count: 10,
            Specialties: [new AgentSpecialty("Phở bò Hà Nội", "Món phở nổi tiếng", []), new AgentSpecialty("Chả cá Lã Vọng", "Cá nướng thì là", ["Chả cá Hà Nội"])]), AgentJson.Options));

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the result of DishNames and the result of result.GetProperty.
        DishNames(result).Should().Equal("Phở bò");
        result.GetProperty("specialtiesNotOnAngi").EnumerateArray().Select(name => name.GetString()).Should().Equal("Chả cá Lã Vọng");
    }

    // TEST-133: None of the specialties named is on ANGI in a province with dishes: the ordinary suggestion is shown with the specialties as reference names, never
    // an empty answer that reads as "ANGI chưa có món đặc trưng ở Hà Nội".
    /// <summary>Bánh cuốn Thanh Trì and Bún thang are not on ANGI; Phở bò is still suggested and the two names are listed for reference.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestSpecialties_NoneFound_ShowsOrdinaryDishesAndNames()
    {
        // STEP-01: Prepare a Hanoi catalog without the named specialties.
        ANGI.Domain.Entities.Dish[] dishes = [Named(1, "Phở bò", ProdTags.Main, ProdTags.Noodle, ProdTags.Beef), Named(2, "Cơm rang dưa bò", ProdTags.Main)];
        var fixture = AgentTestData.Validator(dishes);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(dishes.Select(dish => dish.Id).ToArray());
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Thành phố Hà Nội" };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], Count: 10,
            Specialties: [new AgentSpecialty("Bánh cuốn Thanh Trì", "Bánh cuốn mỏng", []), new AgentSpecialty("Bún thang", "Bún nhiều thành phần", [])]), AgentJson.Options));

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert ANGI dishes are suggested and the specialties appear as reference names.
        result.GetProperty("status").GetString().Should().Be("suggested");
        DishNames(result).Should().NotBeEmpty();
        context.DishSuggestion!.AiOnly.Select(dish => dish.Name).Should().Contain(["Bánh cuốn Thanh Trì", "Bún thang"]);
        context.DishSuggestion.FixedReply.Should().Contain("Bún thang").And.Contain("chưa có trên ANGI");
    }

    // TEST-134: The specialties named for a province ANGI has no data in are its reference group, and the fixed reply says where ANGI has no data instead of an
    // opening over an empty list.
    /// <summary>Đặc sản Huế: no ANGI dish, the specialties listed under the specialty AI label.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestSpecialtiesInProvinceWithoutData_ListsThemForReference()
    {
        // STEP-01: Prepare a catalog with only Hanoi and a specialty call for Hue read as a province.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221));
        var filters = new List<DishCandidateFilter>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(Capture.In(filters), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 221 });
        var context = AgentTestData.Context();
        context.State = new AgentState();
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [],
            Area: "Huế", AreaKind: "province", Wish: "đặc sản Huế", Specialties: [new AgentSpecialty("Cơm hến", "Cơm trộn hến", []), new AgentSpecialty("Bún bò Huế", "Bún bò cay thơm", [])]), AgentJson.Options));
        var tools = PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object);

        // STEP-02: Run the call once; a province outside the catalog is answered at once.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert no data, no search, the specialties listed and a fixed reply that names Hue.
        result.GetProperty("status").GetString().Should().Be("province_without_data");
        filters.Should().BeEmpty();
        result.GetProperty("specialtiesNotOnAngi").EnumerateArray().Select(name => name.GetString()).Should().Equal("Cơm hến", "Bún bò Huế");
        context.DishSuggestion!.FixedReply.Should().StartWith("ANGI chưa có quán ở Huế").And.Contain(AgentDishSuggestionPolicy.SpecialtyAiLabel).And.Contain("Cơm hến");
    }

    // TEST-135: The most specific spelling is tried first: "Chả cá" with the alias "chả cá Lã Vọng" finds Chả cá Lã Vọng, never the Korean fish cake
    // the bare name also holds (target-1203j).
    /// <summary>A longer alias wins over the bare name when it finds a dish.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestSpecialties_LongerAliasTriedBeforeBareName()
    {
        // STEP-01: Prepare dishes, fixture and context and stub GetTagsAsync and GetCandidateIdsAsync.
        ANGI.Domain.Entities.Dish[] dishes = [Named(6, "Chả cá hàn quốc", ProdTags.Main), Named(7, "Chả cá Lã Vọng", ProdTags.Main)];
        var fixture = AgentTestData.Validator(dishes);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(dishes.Select(dish => dish.Id).ToArray());
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Thành phố Hà Nội" };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], Count: 10,
            Specialties: [new AgentSpecialty("Chả cá", "Cá nướng thì là", ["chả cá Lã Vọng", "Chả cá Hà Nội"])]), AgentJson.Options));

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the result of DishNames.
        DishNames(result).Should().Equal("Chả cá Lã Vọng");
    }

    // TEST-136: A suggestion call that sends the trip's earlier province instead of the place the read step heard goes back once naming it, and the next
    // call is taken as it is. A call that names the place, or another place of its own spelling, passes at once.
    /// <summary>Hưng Yên heard, the trip's Hà Nội sent: sent back once, accepted the second time; Đà Nẵng heard, "Da Nang" sent: accepted; Sài Gòn heard,
    /// "Thành phố Hồ Chí Minh" sent on a Hà Nội trip: accepted.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestLeavesOutTheReadPlace_GoesBackOnce()
    {
        // STEP-01: Prepare the production catalog, a context whose read step heard "Hung Yen", and a call for Hanoi.
        var fixture = AgentTestData.Validator(ProdDishes);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(ProdDishes.Select(dish => dish.Id).ToArray());
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var context = AgentTestData.Context();
        context.State = context.State with { Province = "Thành phố Hà Nội" };
        context.ReadPlace = "Hưng Yên";
        AgentToolCall Suggest(string province) => new("s", "suggest_dish", JsonSerializer.SerializeToElement(
            new AgentSuggestionInput(Province: province, TagIds: [], ExcludeTagIds: [], TasteTargets: [], Count: 5), AgentJson.Options));

        // STEP-02: Run the call twice.
        var first = await tools.ExecuteAsync(context, Suggest("Thành phố Hà Nội"), CancellationToken.None);
        var second = await tools.ExecuteAsync(context, Suggest("Thành phố Hà Nội"), CancellationToken.None);

        // STEP-03: Assert the first goes back naming Hung Yen and the second is answered.
        first.GetProperty("status").GetString().Should().Be("invalid_arguments");
        first.GetProperty("warnings")[0].GetString().Should().Contain("\"Hưng Yên\"");
        context.ReadPlaceChecked.Should().BeTrue();
        second.GetProperty("status").GetString().Should().NotBe("invalid_arguments");

        // STEP-04: Assert a call naming the heard place in another spelling is answered at once.
        var named = AgentTestData.Context();
        named.ReadPlace = "Đà Nẵng";
        (await tools.ExecuteAsync(named, Suggest("Da Nang"), CancellationToken.None)).GetProperty("status").GetString().Should().NotBe("invalid_arguments");
        named.ReadPlaceChecked.Should().BeFalse();

        // STEP-05: Assert a call naming another place than the trip's, spelled its own way, is answered at once.
        var other = AgentTestData.Context();
        other.State = other.State with { Province = "Thành phố Hà Nội" };
        other.ReadPlace = "Sài Gòn";
        (await tools.ExecuteAsync(other, Suggest("Thành phố Hồ Chí Minh"), CancellationToken.None)).GetProperty("status").GetString().Should().NotBe("invalid_arguments");
        other.ReadPlaceChecked.Should().BeFalse();
    }

    // TEST-137: A place kind with no place goes back when no province is sent either, so "… Hà Nam" sent as areaKind=province alone does not get the trip's
    // Hà Nội dishes; beside a province the empty kind is dropped and the call is answered.
    /// <summary>areaKind alone is refused with the rule; areaKind beside a province is answered.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestAreaKindWithoutArea_GoesBackUnlessAProvinceIsSent()
    {
        // STEP-01: Prepare the production catalog and tools.
        var fixture = AgentTestData.Validator(ProdDishes);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(ProdDishes.Select(dish => dish.Id).ToArray());
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        AgentToolCall Suggest(string? province) => new("s", "suggest_dish", JsonSerializer.SerializeToElement(
            new AgentSuggestionInput(Province: province, AreaKind: "province", TagIds: [], ExcludeTagIds: [], TasteTargets: [], Count: 5), AgentJson.Options));

        // STEP-02: Run the call without and with a province.
        var alone = await tools.ExecuteAsync(AgentTestData.Context(), Suggest(null), CancellationToken.None);
        var withProvince = await tools.ExecuteAsync(AgentTestData.Context(), Suggest("Da Nang"), CancellationToken.None);

        // STEP-03: Assert the first goes back with the rule and the second is answered.
        alone.GetProperty("status").GetString().Should().Be("invalid_arguments");
        alone.GetProperty("warnings")[0].GetString().Should().StartWith("areaKind cần area");
        withProvince.GetProperty("status").GetString().Should().NotBe("invalid_arguments");
    }

    // TEST-138: The plan's price wish stands until it is dropped, so a replan after "3 củ, tiêu xả láng" that sends no priceTier keeps the dear dishes.
    // A ranking without one keeps it; a new budget, "none" or a new plan drop it.
    /// <summary>"high" is kept by a plain replan and dropped by a budget change, by "none" and by newPlan.</summary>
    [Fact]
    public async Task ExecuteAsync_PlanPriceTier_KeptUntilDropped()
    {
        // STEP-01: Plan with priceTier=high.
        var (_, context, tools, _) = await PlanWish(null, null);
        context.FirstRecommendation = null;
        await tools.ExecuteAsync(context, Call(Input() with { PriceTier = "high" }), CancellationToken.None);
        context.State.PlanPriceTier.Should().Be("high");

        // STEP-02: Assert a replan of one day without a tier keeps it.
        context.FirstRecommendation = null;
        await tools.ExecuteAsync(context, Call(Input() with { Scope = "day", DayNumber = 1 }), CancellationToken.None);
        context.State.PlanPriceTier.Should().Be("high");

        // STEP-03: Assert a replan that changes the budget drops it.
        context.FirstRecommendation = null;
        context.History.Add(new("user", "nâng lên 900k nhé"));
        await tools.ExecuteAsync(context, Call(Input() with { State = AgentTestData.State() with { BudgetAmount = 900000, BudgetQuote = "900k", MealSlots = ["lunch"] } }), CancellationToken.None);
        context.State.PlanPriceTier.Should().BeNull();

        // STEP-04: Assert "none" and a new plan drop it too.
        foreach (var drop in new[] { Input() with { PriceTier = "none" }, Input() with { NewPlan = true } })
        {
            context.FirstRecommendation = null;
            await tools.ExecuteAsync(context, Call(Input() with { PriceTier = "high" }), CancellationToken.None);
            context.State.PlanPriceTier.Should().Be("high");
            context.FirstRecommendation = null;
            await tools.ExecuteAsync(context, Call(drop), CancellationToken.None);
            context.State.PlanPriceTier.Should().BeNull();
        }
    }

    // TEST-139: The community order of a plan stands like its price wish, so changing one day does not turn the plan personalized. A ranking without
    // sortBy keeps "likes"; a new plan drops it.
    /// <summary>"likes" is kept by a one-day replan and dropped by newPlan.</summary>
    [Fact]
    public async Task ExecuteAsync_PlanSortBy_KeptUntilNewPlan()
    {
        // STEP-01: Plan what the community likes.
        var (_, context, tools, _) = await PlanWish(null, null);
        context.FirstRecommendation = null;
        await tools.ExecuteAsync(context, Call(Input() with { SortBy = "likes", NewPlan = true }), CancellationToken.None);
        context.State.PlanSortBy.Should().Be("likes");

        // STEP-02: Assert a replan of one day without sortBy keeps it.
        context.FirstRecommendation = null;
        await tools.ExecuteAsync(context, Call(Input() with { Scope = "day", DayNumber = 1 }), CancellationToken.None);
        context.State.PlanSortBy.Should().Be("likes");

        // STEP-03: Assert a new plan without sortBy drops it.
        context.FirstRecommendation = null;
        await tools.ExecuteAsync(context, Call(Input() with { NewPlan = true }), CancellationToken.None);
        context.State.PlanSortBy.Should().BeNull();
    }

    // TEST-140: A spelling whose search hits are all filtered out does not end the lookup: the next spelling is tried ("Cà phê trứng Giảng" hits
    // "Cà phê muối" loosely, and "Cafe trứng" must still be searched).
    /// <summary>The alias finds Cafe trứng after the name's loose hit is filtered out.</summary>
    [Fact]
    public async Task WithAiDishesAsync_FilteredOutSpelling_TriesTheNext()
    {
        // STEP-01: Prepare a catalog where the model's name only hits another dish and the alias hits the right one.
        var fixture = AgentTestData.Validator(Named(5, "Cà phê muối"), Named(9, "Cafe trứng"));
        var catalog = new Mock<IAgentCatalogRepository>();
        catalog.Setup(x => x.SearchAsync("dish", "Cà phê trứng Giảng", "Hà Nội", 10, It.IsAny<CancellationToken>())).ReturnsAsync([new(5, "Cà phê muối", 10, "Quán A", "Hà Nội", "1 A", true)]);
        catalog.Setup(x => x.SearchAsync("dish", "Cafe trứng", "Hà Nội", 10, It.IsAny<CancellationToken>())).ReturnsAsync([new(9, "Cafe trứng", 12, "Quán C", "Hà Nội", "3 C", true)]);
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object);
        var suggestion = new AgentDishSuggestion([], false, false, "") { Mixed = true, AiWanted = true, Province = "Hà Nội" };

        // STEP-02: Look up the model's dish.
        var result = await tools.WithAiDishesAsync(AgentTestData.Context(null), suggestion, [new("Cà phê trứng Giảng", "kem trứng béo", Aliases: ["Cafe trứng"])], CancellationToken.None);

        // STEP-03: Assert Cafe trung is shown as an ai_knowledge dish and nothing is left as a name.
        result.Dishes.Should().ContainSingle(dish => dish.DishId == 9 && dish.Basis == AgentSuggestionBasis.AiKnowledge);
        result.AiOnly.Should().BeEmpty();
    }

    // TEST-141: A dish found for one AI name counts as shown for the next, and a name with spaces around it is not dropped by the length limit
    // ("Bún chả" and "Bún chả Hà Nội" must not list Bún Chả twice from two restaurants).
    /// <summary>Bún Chả is listed once; the second name stays a name marked as already on ANGI.</summary>
    [Fact]
    public async Task WithAiDishesAsync_SameDishForTwoNames_ListsItOnce()
    {
        // STEP-01: Prepare two restaurants selling Bun Cha, found by both names.
        var cheap = Named(7, "Bún Chả"); cheap.Price = 40000;
        var fixture = AgentTestData.Validator(cheap, Named(8, "Bún Chả"));
        var catalog = new Mock<IAgentCatalogRepository>();
        catalog.Setup(x => x.SearchAsync("dish", It.IsAny<string>(), "Hà Nội", 10, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        catalog.Setup(x => x.SearchAsync("dish", "Bún chả", "Hà Nội", 10, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new(7, "Bún Chả", 10, "Quán A", "Hà Nội", "1 A", true), new(8, "Bún Chả", 11, "Quán B", "Hà Nội", "2 B", true)]);
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object);
        var suggestion = new AgentDishSuggestion([], false, false, "") { Mixed = true, AiWanted = true, Province = "Hà Nội" };
        var padded = "  Bún chả Hà Nội" + new string(' ', 100);

        // STEP-02: Look up both names.
        var result = await tools.WithAiDishesAsync(AgentTestData.Context(null), suggestion, [new("Bún chả", "nướng than"), new(padded, "món trưa")], CancellationToken.None);

        // STEP-03: Assert the cheaper Bun Cha is listed once and the second name is kept as already on ANGI.
        result.Dishes.Should().ContainSingle().Which.DishId.Should().Be(7);
        result.AiOnly.Should().BeEquivalentTo(new[] { new AgentAiDish("Bún chả Hà Nội", "món trưa", OnAngi: true) });
    }

    private static readonly Tag Drink = new() { Id = 40, Name = "Đồ uống", Code = "drink", TagType = TagType.Category };
    private static readonly Tag Main = new() { Id = 41, Name = "Món chính", Code = AgentScopedPlanning.MainTagCode, TagType = TagType.Category };

    // TEST-142: A kind on a day with no meal named goes on one meal of that day, main meals first, instead of a question ("vừa làm vừa hỏi");
    // the reply says which meal so the user can move it. A drink goes on lunch, not breakfast.
    /// <summary>One addition, on lunch of that day, with every other dish kept.</summary>
    [Fact]
    public async Task Add_KindWithoutMeal_GoesOnOneMainMeal()
    {
        // STEP-01: Prepare tools.
        var (tools, context) = Setup();

        // STEP-02: Run ExecuteAsync and keep result.
        context.Request.Content = "thêm vào ngày 1";
        var result = await tools.ExecuteAsync(context, Call(new AgentEditOp("add", DayNumber: 1, KindTagIds: [40], PlaceQuote: "ngày 1")), CancellationToken.None);

        // STEP-03: Assert the result of result.GetProperty.
        result.GetProperty("status").GetString().Should().Be("ready");
        // STEP-04: Prepare change.
        var change = context.PreparedChanges.Should().ContainSingle().Subject;
        // STEP-05: Assert change.Type and change.Item.
        change.Type.Should().Be("add");
        change.Item.Should().Match<AgentItem>(item => item.DayNumber == 1 && item.MealSlot == "lunch" && item.DishId == 5);
    }

    // TEST-143: A replacement described in words no tag or name covers ("món Hàn") is picked for those words by the meal's pick step, not as a plain
    // main dish.
    /// <summary>The pick step reads the op's wish and the replacement is the dish it picked.</summary>
    [Fact]
    public async Task Replace_WithWish_PicksForTheWish()
    {
        // STEP-01: Prepare seen, picker and tools and stub PickAsync.
        AgentDishPickRequest? seen = null;
        var picker = new Mock<IAgentDishPicker>();
        picker.Setup(x => x.PickAsync(It.IsAny<AgentDishPickRequest>(), It.IsAny<CancellationToken>()))
            .Callback<AgentDishPickRequest, CancellationToken>((request, _) => seen = request).ReturnsAsync(new AgentDishPick([6], []));
        var (tools, context) = Setup(picker: picker.Object);

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, Call(new AgentEditOp("replace", TargetItemKey: "l", Wish: "món Hàn")), CancellationToken.None);

        // STEP-03: Assert the result of result.GetProperty, seen!.Wish and context.PreparedChanges.
        result.GetProperty("status").GetString().Should().Be("ready");
        seen!.Wish.Should().Be("món Hàn");
        context.PreparedChanges.Should().ContainSingle().Which.Item!.DishId.Should().Be(6);
    }

    // TEST-144: An add whose wish no candidate fits is no_dish with the hint to call again with the kind's tag; the plan is not changed and no other
    // dish is added in its place.
    /// <summary>Ensures a wish with no fitting dish leaves the plan as it was and tells the model how to ask again.</summary>
    [Fact]
    public async Task Add_WishNoDishFits_ReportsNoDishWithoutAChange()
    {
        // STEP-01: Prepare a pick step that judges no offered dish to fit.
        var picker = new Mock<IAgentDishPicker>();
        picker.Setup(x => x.PickAsync(It.IsAny<AgentDishPickRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AgentDishPick([], []));
        var (tools, context) = Setup(picker: picker.Object);
        var before = context.State;

        // STEP-02: Run ExecuteAsync with the wish and no kind tag.
        var result = await tools.ExecuteAsync(context, Call(new AgentEditOp("add", DayNumber: 1, MealSlot: "lunch", Wish: "đồ uống")), CancellationToken.None);

        // STEP-03: Assert no_dish with the tag hint, no change and the state as it was.
        result.GetProperty("status").GetString().Should().Be("needs_input");
        var op = result.GetProperty("results")[0];
        op.GetProperty("status").GetString().Should().Be("no_dish");
        op.GetProperty("reason").GetString().Should().Contain("kindTagIds");
        context.PreparedChanges.Should().BeNullOrEmpty();
        context.State.Should().BeEquivalentTo(before);
    }

    // TEST-145: Most catalog drinks carry only the snack meal tag though their restaurants are open all day. The SQL search already drops the meal tag
    // rule for a side kind; the in-memory check after it must do the same, or only the few drinks tagged lunch are left for every lunch.
    /// <summary>A drink tagged only for snacks is added to lunch.</summary>
    [Fact]
    public async Task Add_DrinkTaggedSnackOnly_GoesOnLunch()
    {
        // STEP-01: Prepare a plan whose only drink carries the snack meal tag, and a drink kind the catalog treats as a side kind.
        var drinkKind = new Tag { Id = 30, Name = "Đồ uống", Code = "local_sf_drink", TagType = TagType.Category };
        var snack = new Tag { Id = 50, Name = "Bữa phụ", Code = "snack", TagType = TagType.MealTime };
        var drink = AgentTestData.Dish(5); drink.Name = "Trà chanh";
        drink.DishTags.Add(new() { TagId = drinkKind.Id, Tag = drinkKind });
        drink.DishTags.Add(new() { TagId = snack.Id, Tag = snack });
        var lunch = AgentTestData.Dish(2); lunch.DishTags.Add(new() { TagId = Main.Id, Tag = Main });
        var fixture = AgentTestData.Validator(AgentTestData.Dish(1), lunch, AgentTestData.Dish(3), drink);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { drinkKind, snack, Main });
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => filter.TagIds.Contains(drinkKind.Id) && filter.CompatibleMealTimeCode is null ? new[] { 5 } : Array.Empty<int>());
        var context = AgentTestData.Context(AgentTestData.Snapshot(AgentTestData.Item(1, "b", 1, "breakfast"), AgentTestData.Item(2, "l", 1, "lunch"), AgentTestData.Item(3, "d", 1, "dinner")));
        context.State = context.State with { MealSlots = ["breakfast", "lunch", "dinner"] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>().Object);

        // STEP-02: Add a drink to lunch of day 1.
        context.Request.Content = "thêm vào bữa trưa ngày 1";
        var result = await tools.ExecuteAsync(context, Call(new AgentEditOp("add", DayNumber: 1, MealSlot: "lunch", KindTagIds: [30], PlaceQuote: "bữa trưa ngày 1")), CancellationToken.None);

        // STEP-03: Assert the drink is placed on lunch.
        result.GetProperty("status").GetString().Should().Be("ready");
        context.PreparedChanges.Should().ContainSingle().Which.Item.Should().Match<AgentItem>(item => item.DishId == 5 && item.MealSlot == "lunch");
    }

    // TEST-146: A dish we choose beside a meal's dish (a drink with lunch) is eaten at that meal, so it is taken within 5 km of it first. With nothing that
    // close one within 10 km is taken and the result says so; with nothing within 10 km the meal is kept as it is and the result says how far the nearest is.
    /// <summary>A drink 2 km from lunch is added; one 7 km away is added with a distance note; one 11 km away is no_dish.</summary>
    [Theory]
    [InlineData(0.018, "ready", null)]
    [InlineData(0.063, "ready", "đã lấy món trong 10 km")]
    [InlineData(0.1, "needs_input", "kể cả nới tới 10 km quanh các món khác của bữa này")]
    public async Task Add_DrinkBesideMeal_StaysWithinFiveKm(double northDegrees, string status, string? note)
    {
        // STEP-01: Prepare a plan whose lunch sits at the test restaurant and a drink shop north of it.
        var drinkKind = new Tag { Id = 30, Name = "Đồ uống", Code = "local_sf_drink", TagType = TagType.Category };
        var drink = AgentTestData.Dish(5); drink.Name = "Trà chanh";
        drink.DishTags.Add(new() { TagId = drinkKind.Id, Tag = drinkKind });
        drink.Restaurant.Latitude += (decimal)northDegrees;
        var fixture = AgentTestData.Validator(AgentTestData.Dish(1), AgentTestData.Dish(2), AgentTestData.Dish(3), drink);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { drinkKind, Main });
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => filter.TagIds.Contains(drinkKind.Id) ? new[] { 5 } : Array.Empty<int>());
        AgentItem At(AgentItem item) => item with { Latitude = 16.05m, Longitude = 108.2m };
        var context = AgentTestData.Context(AgentTestData.Snapshot(At(AgentTestData.Item(1, "b", 1, "breakfast")), At(AgentTestData.Item(2, "l", 1, "lunch")), At(AgentTestData.Item(3, "d", 1, "dinner"))));
        context.State = context.State with { MealSlots = ["breakfast", "lunch", "dinner"] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>().Object);

        // STEP-02: Add a drink to lunch of day 1.
        context.Request.Content = "thêm vào bữa trưa ngày 1";
        var result = await tools.ExecuteAsync(context, Call(new AgentEditOp("add", DayNumber: 1, MealSlot: "lunch", KindTagIds: [30], PlaceQuote: "bữa trưa ngày 1")), CancellationToken.None);

        // STEP-03: Assert the drink is placed within 5 km, else within 10 km with a note, else not at all.
        result.GetProperty("status").GetString().Should().Be(status);
        var first = result.GetProperty("results")[0];
        var text = first.TryGetProperty("reason", out var reason) ? reason.GetString() : first.TryGetProperty("distanceNote", out var shown) && shown.ValueKind == JsonValueKind.String ? shown.GetString() : null;
        if (note is null) text.Should().BeNull();
        else text.Should().Contain(note);
    }

    // TEST-147: A kind on a named meal is the best dish of that kind there, added next to the meal's dish with a grant under the unchanged state.
    /// <summary>The state's meal requests stay as they were, so a later replan never turns the meal into a drink only.</summary>
    [Fact]
    public async Task Add_KindOnMeal_PlacesBesideTheMealWithoutTouchingState()
    {
        // STEP-01: Prepare tools and before.
        var (tools, context) = Setup();
        var before = context.State;

        // STEP-02: Run ExecuteAsync and keep result.
        context.Request.Content = "thêm vào bữa trưa ngày 1";
        var result = await tools.ExecuteAsync(context, Call(new AgentEditOp("add", DayNumber: 1, MealSlot: "lunch", KindTagIds: [40], PlaceQuote: "bữa trưa ngày 1")), CancellationToken.None);

        // STEP-03: Assert the result of result.GetProperty.
        result.GetProperty("status").GetString().Should().Be("ready");
        // STEP-04: Prepare change.
        var change = context.PreparedChanges.Should().ContainSingle().Subject;
        // STEP-05: Assert change.Type, change.Item and context.State.MealRequests.
        change.Type.Should().Be("add");
        change.Item.Should().Match<AgentItem>(item => item.DayNumber == 1 && item.MealSlot == "lunch" && item.DishId == 5 && item.ItemKey == "" && item.SortOrder == 1);
        context.State.MealRequests.Should().BeEquivalentTo(before.MealRequests);
        // STEP-06: Prepare grant.
        var grant = context.Grants.Should().ContainSingle().Subject;
        // STEP-07: Assert grant.DishIds and the result of AgentScopedPlanning.Fingerprint.
        grant.DishIds.Should().Equal(5);
        AgentScopedPlanning.Fingerprint(grant.Constraints, 1, "lunch").Should().Be(AgentScopedPlanning.Fingerprint(context.State, 1, "lunch"));
    }

    // TEST-148: An add with a stray targetItemKey is still placed: a key that is no dish of the plan is left out, and a dish's key only tells the meal;
    // the meal's dish stays. Covers a meal-like key beside a day and meal, and a real item's key with no day or meal.
    /// <summary>Ensures a stray key on an add never blocks a change whose day, meal and kind are given.</summary>
    [Theory]
    [InlineData("d1-lunch", (short)1, "lunch")]
    [InlineData("l", null, null)]
    public async Task Add_KindWithAStrayKey_PlacesBesideTheMeal(string key, short? day, string? meal)
    {
        // STEP-01: Prepare tools and context.
        var (tools, context) = Setup();

        // STEP-02: Run ExecuteAsync with the key on an add.
        context.Request.Content = "thêm vào bữa trưa ngày 1";
        var result = await tools.ExecuteAsync(context, Call(new AgentEditOp("add", TargetItemKey: key, DayNumber: day, MealSlot: meal, KindTagIds: [40], PlaceQuote: day is null ? null : "bữa trưa ngày 1")), CancellationToken.None);

        // STEP-03: Assert the drink is added to lunch of day 1 and nothing is replaced.
        result.GetProperty("status").GetString().Should().Be("ready");
        var change = context.PreparedChanges.Should().ContainSingle().Subject;
        change.Type.Should().Be("add");
        change.Item.Should().Match<AgentItem>(item => item.DayNumber == 1 && item.MealSlot == "lunch" && item.DishId == 5);
    }

    // TEST-149: An addition that names no dish ("thêm 1 món do bạn đề xuất vào bữa trưa ngày 2") gets one the backend picks for that meal, next to its dish.
    /// <summary>The op is not refused, so the model does not fall back to suggesting a dish.</summary>
    [Fact]
    public async Task Add_NoDishNamed_BackendPicksOneForTheMeal()
    {
        // STEP-01: Prepare tools.
        var (tools, context) = Setup();

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, Call(new AgentEditOp("add", DayNumber: 1, MealSlot: "lunch")), CancellationToken.None);

        // STEP-03: Assert the result of result.GetProperty.
        result.GetProperty("status").GetString().Should().Be("ready");
        // STEP-04: Prepare change.
        var change = context.PreparedChanges.Should().ContainSingle().Subject;
        // STEP-05: Assert change.Type and change.Item.
        change.Type.Should().Be("add");
        change.Item.Should().Match<AgentItem>(item => item.DayNumber == 1 && item.MealSlot == "lunch" && item.ItemKey == "");
    }

    // TEST-150: "đồ uống" sent as a dish name is pointed back to its catalog tag instead of being searched as a dish.
    /// <summary>The comparison is with catalog tag names, never with the user's wording.</summary>
    [Fact]
    public async Task Add_KindNameAsDishName_IsSentBackToItsTag()
    {
        // STEP-01: Prepare tools.
        var (tools, context) = Setup();

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, Call(new AgentEditOp("add", DayNumber: 1, MealSlot: "lunch", DishName: "đồ uống")), CancellationToken.None);

        // STEP-03: Assert the result of result.GetProperty and context.PreparedChanges.
        result.GetProperty("status").GetString().Should().Be("invalid_arguments");
        result.GetProperty("warnings")[0].GetString().Should().Contain("kindTagIds=[40]");
        context.PreparedChanges.Should().BeNull();
    }

    // TEST-151: An op's shape is checked, and only a plan can be edited.
    /// <summary>A double target, a removal naming two dishes or a dish beside whole=true, whole on an addition and a chat with no plan are sent back to the model.</summary>
    [Fact]
    public async Task BadOps_AreSentBack()
    {
        // STEP-01: Prepare tools.
        var (tools, context) = Setup();
        // STEP-02: Assert the result of tools.ExecuteAsync.
        (await tools.ExecuteAsync(context, Call(new AgentEditOp("add", DayNumber: 1, MealSlot: "lunch", DishId: 6, KindTagIds: [40])), CancellationToken.None))
            .GetProperty("status").GetString().Should().Be("invalid_arguments");
        (await tools.ExecuteAsync(context, Call(new AgentEditOp("remove", DayNumber: 1, MealSlot: "lunch", DishId: 6, DishName: "Cơm thố")), CancellationToken.None))
            .GetProperty("status").GetString().Should().Be("invalid_arguments");
        (await tools.ExecuteAsync(context, Call(new AgentEditOp("remove", DayNumber: 1, MealSlot: "lunch", DishName: "Trà đá", Whole: true)), CancellationToken.None))
            .GetProperty("status").GetString().Should().Be("invalid_arguments");
        (await tools.ExecuteAsync(context, Call(new AgentEditOp("add", DayNumber: 1, MealSlot: "lunch", DishId: 6, Whole: true)), CancellationToken.None))
            .GetProperty("status").GetString().Should().Be("invalid_arguments");

        // STEP-03: Prepare noPlanTools.
        var (noPlanTools, noPlan) = Setup(withPlan: false);
        // STEP-04: Assert the result of noPlanTools.ExecuteAsync.
        (await noPlanTools.ExecuteAsync(noPlan, Call(new AgentEditOp("add", DayNumber: 1, MealSlot: "lunch", DishId: 6)), CancellationToken.None))
            .GetProperty("status").GetString().Should().Be("invalid_arguments");
    }

    // TEST-152: A dish picked by id is that exact dish, never another dish ranked in; with no meal it goes to the meal it fits on that day, main meals
    // first; a longer trip with no day is asked.
    /// <summary>Dish 6 fits lunch and dinner and is put on lunch; with no day the result asks for one.</summary>
    [Fact]
    public async Task Add_DishWithoutMeal_IsThatDishOnTheMealItFits_AndNoDayIsAsked()
    {
        // STEP-01: Prepare tools.
        var (tools, context) = Setup();

        // STEP-02: Run ExecuteAsync and keep placed.
        context.Request.Content = "thêm vào ngày 1";
        var placed = await tools.ExecuteAsync(context, Call(new AgentEditOp("add", DayNumber: 1, DishId: 6, PlaceQuote: "ngày 1")), CancellationToken.None);
        // STEP-03: Assert the result of placed.GetProperty and context.PreparedChanges.
        placed.GetProperty("status").GetString().Should().Be("ready");
        context.PreparedChanges.Should().ContainSingle().Which.Item.Should().Match<AgentItem>(item => item.MealSlot == "lunch" && item.DishId == 6);

        // STEP-04: Run ExecuteAsync and keep noDay.
        var noDay = await tools.ExecuteAsync(context, Call(new AgentEditOp("add", DishId: 6)), CancellationToken.None);
        // STEP-05: Assert the result of noDay.GetProperty and context.PreparedChanges.
        noDay.GetProperty("results")[0].GetProperty("status").GetString().Should().Be("needs_day");
        context.PreparedChanges.Should().BeNull();
    }

    // TEST-153: Replacing the meal's only main dish by a named dish keeps its key and stores the request, so a replan still serves it.
    /// <summary>The replacement change targets lunch's item; the state gains the lunch request and the grant is issued under that state.</summary>
    [Fact]
    public async Task Replace_MainDishByName_KeepsKeyAndStoresTheRequest()
    {
        // STEP-01: Prepare tools.
        var (tools, context) = Setup();

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, Call(new AgentEditOp("replace", DayNumber: 1, MealSlot: "lunch", DishId: 6)), CancellationToken.None);

        // STEP-03: Assert the result of result.GetProperty.
        result.GetProperty("status").GetString().Should().Be("ready");
        // STEP-04: Prepare change.
        var change = context.PreparedChanges.Should().ContainSingle().Subject;
        // STEP-05: Assert change and context.State.MealRequests.
        change.Should().Match<AgentChange>(c => c.Type == "replace" && c.TargetItemKey == "l" && c.Item!.ItemKey == "l" && c.Item.DishId == 6);
        context.State.MealRequests.Should().ContainSingle(request => request.DayNumber == 1 && request.MealSlot == "lunch" && request.DishId == 6);
        // STEP-06: Prepare grant.
        var grant = context.Grants.Should().ContainSingle().Subject;
        // STEP-07: Assert the result of AgentScopedPlanning.Fingerprint.
        AgentScopedPlanning.Fingerprint(grant.Constraints, 1, "lunch").Should().Be(AgentScopedPlanning.Fingerprint(context.State, 1, "lunch"));
    }

    // TEST-154: A replacement in a meal with several dishes is asked about (which dish), and a removal takes the key, the meal, the day or the meal on every day.
    /// <summary>needs_target lists the meal's dishes; removals list exactly the items that go.</summary>
    [Fact]
    public async Task Replace_InMealWithTwoDishes_AsksWhich_AndRemovalsTakeWhatTheyName()
    {
        // STEP-01: Prepare tools.
        var (tools, context) = Setup(extra: AgentTestData.Item(5, "l2", 1, "lunch") with { SortOrder = 1 });

        // STEP-02: Run ExecuteAsync and keep which.
        var which = await tools.ExecuteAsync(context, Call(new AgentEditOp("replace", DayNumber: 1, MealSlot: "lunch")), CancellationToken.None);
        // STEP-03: Assert the result of which.GetProperty and context.PreparedChanges.
        which.GetProperty("results")[0].GetProperty("status").GetString().Should().Be("needs_target");
        which.GetProperty("results")[0].GetProperty("dishes").GetArrayLength().Should().Be(2);
        context.PreparedChanges.Should().BeNull();

        // STEP-04: Run ExecuteAsync.
        await tools.ExecuteAsync(context, Call(new AgentEditOp("remove", TargetItemKey: "l2")), CancellationToken.None);
        // STEP-05: Assert the result of context.PreparedChanges!.Select.
        context.PreparedChanges!.Select(change => change.TargetItemKey).Should().Equal("l2");
        // STEP-06: Run ExecuteAsync.
        await tools.ExecuteAsync(context, Call(new AgentEditOp("remove", DayNumber: 1, MealSlot: "lunch", Whole: true)), CancellationToken.None);
        // STEP-07: Assert the result of context.PreparedChanges!.Select.
        context.PreparedChanges!.Select(change => change.TargetItemKey).Should().BeEquivalentTo(new[] { "l", "l2" });
        // STEP-08: Run ExecuteAsync.
        await tools.ExecuteAsync(context, Call(new AgentEditOp("remove", DayNumber: 1, Whole: true)), CancellationToken.None);
        // STEP-09: Assert context.PreparedChanges!.
        context.PreparedChanges!.Should().HaveCount(4).And.OnlyContain(change => change.Type == "remove");
        // STEP-10: Run ExecuteAsync.
        await tools.ExecuteAsync(context, Call(new AgentEditOp("remove", MealSlot: "dinner", Whole: true)), CancellationToken.None);
        // STEP-11: Assert the result of context.PreparedChanges!.Select.
        context.PreparedChanges!.Select(change => change.TargetItemKey).Should().Equal("d");
    }

    // TEST-155: A removal that names a dish by name, id or kind takes only that dish ("xóa trà đá" never takes the rice of the same meal); one that names
    // nothing in a meal of two dishes is asked about instead of emptying the meal.
    /// <summary>By name, by kind and by id only the drink goes; with nothing named the result is needs_target and nothing changes.</summary>
    [Fact]
    public async Task Remove_InMealWithTwoDishes_TakesOnlyTheNamedDish_OrAsks()
    {
        // STEP-01: Prepare tools.
        var (tools, context) = Setup(extra: AgentTestData.Item(5, "l2", 1, "lunch") with { SortOrder = 1 });

        // STEP-02: Run ExecuteAsync and keep byName.
        var byName = await tools.ExecuteAsync(context, Call(new AgentEditOp("remove", DayNumber: 1, MealSlot: "lunch", DishName: "tra da")), CancellationToken.None);
        // STEP-03: Assert the result of byName.GetProperty and the result of context.PreparedChanges!.Select.
        byName.GetProperty("status").GetString().Should().Be("ready");
        context.PreparedChanges!.Select(change => change.TargetItemKey).Should().Equal("l2");

        // STEP-04: Run ExecuteAsync.
        await tools.ExecuteAsync(context, Call(new AgentEditOp("remove", DayNumber: 1, KindTagIds: [40])), CancellationToken.None);
        // STEP-05: Assert the result of context.PreparedChanges!.Select.
        context.PreparedChanges!.Select(change => change.TargetItemKey).Should().Equal("l2");

        // STEP-06: Run ExecuteAsync.
        await tools.ExecuteAsync(context, Call(new AgentEditOp("remove", DayNumber: 1, MealSlot: "lunch", DishId: 5)), CancellationToken.None);
        // STEP-07: Assert the result of context.PreparedChanges!.Select.
        context.PreparedChanges!.Select(change => change.TargetItemKey).Should().Equal("l2");

        // STEP-08: Run ExecuteAsync and keep ask.
        var ask = await tools.ExecuteAsync(context, Call(new AgentEditOp("remove", DayNumber: 1, MealSlot: "lunch")), CancellationToken.None);
        // STEP-09: Assert the result of ask.GetProperty and context.PreparedChanges.
        ask.GetProperty("results")[0].GetProperty("status").GetString().Should().Be("needs_target");
        ask.GetProperty("results")[0].GetProperty("dishes").GetArrayLength().Should().Be(2);
        context.PreparedChanges.Should().BeNull();

        // STEP-10: Run ExecuteAsync and keep missing.
        var missing = await tools.ExecuteAsync(context, Call(new AgentEditOp("remove", DayNumber: 1, MealSlot: "lunch", DishName: "bún chả")), CancellationToken.None);
        // STEP-11: Assert the result of missing.GetProperty and context.PreparedChanges.
        missing.GetProperty("results")[0].GetProperty("status").GetString().Should().Be("nothing_there");
        context.PreparedChanges.Should().BeNull();
    }

    // TEST-156: A meal's only dish needs no whole flag, and a dish named with no day is found on the trip.
    /// <summary>Dinner of day 1 holds one dish and goes; "Trà đá" with no day or meal is the one lunch drink.</summary>
    [Fact]
    public async Task Remove_OnlyDishOfMeal_AndNamedDishWithoutDay_AreTaken()
    {
        // STEP-01: Prepare tools.
        var (tools, context) = Setup(extra: AgentTestData.Item(5, "l2", 1, "lunch") with { SortOrder = 1 });

        // STEP-02: Run ExecuteAsync.
        await tools.ExecuteAsync(context, Call(new AgentEditOp("remove", DayNumber: 1, MealSlot: "dinner")), CancellationToken.None);
        // STEP-03: Assert the result of context.PreparedChanges!.Select.
        context.PreparedChanges!.Select(change => change.TargetItemKey).Should().Equal("d");

        // STEP-04: Run ExecuteAsync.
        await tools.ExecuteAsync(context, Call(new AgentEditOp("remove", DishName: "Trà đá")), CancellationToken.None);
        // STEP-05: Assert the result of context.PreparedChanges!.Select.
        context.PreparedChanges!.Select(change => change.TargetItemKey).Should().Equal("l2");
    }

    // TEST-157: A replacement the user did not name stays within 10 km of breakfast and dinner: with every candidate about 39 km away the meal is kept and
    // the result says how far the nearest is; a dish the user named is taken however far it is, and one named only by name says how far it is.
    /// <summary>The hard leg between meals holds in edits too.</summary>
    [Fact]
    public async Task Replace_Unnamed_StaysWithinHardLeg_NamedIsTaken()
    {
        // STEP-01: Prepare tools.
        var (tools, context) = Setup(farCandidates: true);
        context.Source = context.Source! with { Items = [.. context.Source.Items.Select(item => item with { Latitude = 16.05m, Longitude = 108.2m })] };

        // STEP-02: Run ExecuteAsync and keep far and op.
        var far = await tools.ExecuteAsync(context, Call(new AgentEditOp("replace", TargetItemKey: "l")), CancellationToken.None);
        var op = far.GetProperty("results")[0];
        // STEP-03: Assert the result of op.GetProperty and context.PreparedChanges ?? []).
        op.GetProperty("status").GetString().Should().Be("no_dish");
        op.GetProperty("reason").GetString().Should().Contain("10 km").And.Contain("gần nhất cách");
        (context.PreparedChanges ?? []).Should().BeEmpty();

        // STEP-04: Run ExecuteAsync and keep named.
        var named = await tools.ExecuteAsync(context, Call(new AgentEditOp("replace", TargetItemKey: "l", DishId: 6)), CancellationToken.None);
        // STEP-05: Assert the result of named.GetProperty.
        named.GetProperty("status").GetString().Should().Be("ready");

        // STEP-06: Prepare a catalog that knows "Com tho" (a dish name) by name, run ExecuteAsync with the dish named only by its name and keep byName.
        var catalog = new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>();
        catalog.Setup(x => x.SearchAsync("dish", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentCatalogMatch(6, "Cơm thố", 1, "Quán", "Da Nang", "Địa chỉ", true)]);
        var (byNameTools, byNameContext) = Setup(farCandidates: true, catalog: catalog.Object);
        byNameContext.Source = byNameContext.Source! with { Items = [.. byNameContext.Source.Items.Select(item => item with { Latitude = 16.05m, Longitude = 108.2m })] };
        var byName = await byNameTools.ExecuteAsync(byNameContext, Call(new AgentEditOp("replace", TargetItemKey: "l", DishName: "Cơm thố")), CancellationToken.None);
        // STEP-07: Assert the named dish is still taken and the result says how far the nearest restaurant is.
        var taken = byName.GetProperty("results")[0];
        taken.GetProperty("status").GetString().Should().Be("ready");
        taken.GetProperty("distanceNote").GetString().Should().Contain("gần nhất cách");
    }

    // TEST-158: A replacement the user did not name never brings back the dish it replaces from another restaurant: the same name under another id is
    // the same dish to the user. The dish the user names is still theirs to choose.
    /// <summary>The ranking's first dish shares the replaced dish's name, so the next one is taken.</summary>
    [Fact]
    public async Task Replace_Unnamed_NeverPicksTheSameDishElsewhere()
    {
        // STEP-01: Prepare tools and give lunch the name of dish 1, the ranking's first candidate, as if served by another restaurant.
        var (tools, context) = Setup();
        var sameName = AgentTestData.Dish(1).Name;
        context.Source = context.Source! with { Items = [.. context.Source.Items.Select(item => item.ItemKey == "l" ? item with { DishName = sameName } : item)] };

        // STEP-02: Replace lunch with nothing named, as the model sent it.
        var result = await tools.ExecuteAsync(context, Call(new AgentEditOp("replace", TargetItemKey: "l")), CancellationToken.None);

        // STEP-03: Assert the replacement is the other candidate, not the same dish name again.
        result.GetProperty("status").GetString().Should().Be("ready");
        context.PreparedChanges.Should().ContainSingle().Which.Item!.DishId.Should().Be(6);
    }

    /// <summary>A two-day trip with breakfast 1, lunch 2 (a main dish) and dinner 3 on day 1; dish 5 is a drink, dish 6 a main dish serving lunch and dinner.
    /// With <paramref name="farCandidates"/> the restaurants of dishes 1 and 6 are about 39 km north of the default one.</summary>
    private static (AgentToolExecutor Tools, AgentContext Context) Setup(bool withPlan = true, AgentItem? extra = null, IAgentDishPicker? picker = null, bool farCandidates = false, bool firstIsMain = false,
        ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository? catalog = null)
    {
        var drink = AgentTestData.Dish(5); drink.Name = "Trà đá"; drink.DishTags.Add(new() { TagId = Drink.Id, Tag = Drink });
        var main = AgentTestData.Dish(6); main.Name = "Cơm thố"; main.DishTags.Add(new() { TagId = Main.Id, Tag = Main });
        var first = AgentTestData.Dish(1);
        if (firstIsMain) first.DishTags.Add(new() { TagId = Main.Id, Tag = Main });
        if (farCandidates) { main.Restaurant.Latitude = 16.40m; first.Restaurant.Latitude = 16.40m; }
        var lunch = AgentTestData.Dish(2); lunch.DishTags.Add(new() { TagId = Main.Id, Tag = Main });
        var fixture = AgentTestData.Validator(first, lunch, AgentTestData.Dish(3), drink, main);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { Drink, Main });
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) =>
                filter.DishIds.Count > 0 ? filter.CompatibleMealTimeCode is null or "lunch" or "dinner" ? filter.DishIds.ToArray() : []
                : filter.TagIds.Contains(Drink.Id) ? new[] { 5 } : new[] { 1, 6 });
        AgentItem[] items = [AgentTestData.Item(1, "b", 1, "breakfast"), AgentTestData.Item(2, "l", 1, "lunch"), AgentTestData.Item(3, "d", 1, "dinner"), .. extra is null ? Array.Empty<AgentItem>() : [extra]];
        var context = AgentTestData.Context(withPlan ? AgentTestData.Snapshot(items) : null);
        context.State = context.State with { MealSlots = ["breakfast", "lunch", "dinner"] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>(), catalogSearch: catalog ?? new Mock<ANGI.Application.Common.Interfaces.Repositories.Agent.IAgentCatalogRepository>().Object, picker: picker);
        return (tools, context);
    }

    /// <summary>Serializes the strict edit_plan call: every op field present, kindTagIds an empty array when unused.</summary>
    private static AgentToolCall Call(params AgentEditOp[] ops) => new("e", "edit_plan", JsonSerializer.SerializeToElement(new
    {
        ops = ops.Select(op => new { op = op.Op, targetItemKey = op.TargetItemKey, dayNumber = op.DayNumber, mealSlot = op.MealSlot, dishId = op.DishId, dishName = op.DishName, kindTagIds = op.KindTagIds ?? [], wish = op.Wish, whole = op.Whole, toDayNumber = op.ToDayNumber, toMealSlot = op.ToMealSlot, placeQuote = op.PlaceQuote })
    }));

    private static readonly AgentOfferedDish[] Shown = Enumerable.Range(1, 10).Select(id => new AgentOfferedDish(id, $"Món {id}", id, $"Quán {id}", "community")).ToArray();

    private static AgentState Known => new() { NumDays = 3, MealSlots = ["breakfast", "lunch", "dinner"], OfferedDishes = Shown, OfferedLists = [new(4, null, Shown)] };

    /// <summary>A ranking whose state pins the first shown dishes as requests, plus an optional extra request.</summary>
    private static AgentRecommendationInput Copy(int count, AgentMealRequest? extra = null) => new(State: new AgentState
    {
        NumDays = 3,
        MealRequests = [.. Shown.Take(count).Select(dish => new AgentMealRequest(null, null, null, null, [], DishId: dish.DishId)), .. extra is null ? [] : new[] { extra }]
    });

    // TEST-159: Ten shown dishes for nine meals become fromOffered on the list holding them, with no pinned requests.
    /// <summary>A shown list longer than the meals becomes a plan from that list.</summary>
    [Fact]
    public void WholeListForFewerMeals_BecomesPlanFromList()
    {
        // STEP-01: Prepare pooled.
        var pooled = AgentToolExecutor.OfferedListAsPool(Copy(10), Known);

        // STEP-02: Assert pooled, pooled!.FromOffered and pooled.OfferedListIds.
        pooled.Should().NotBeNull();
        pooled!.FromOffered.Should().BeTrue();
        pooled.OfferedListIds.Should().Equal(4);
        pooled.State!.MealRequests.Should().BeEmpty();
    }

    // TEST-160: offeredQuote must be the user's own words (accents and case aside), in this message or the waiting plan request; a quote the user never
    // wrote, or none, does not count.
    /// <summary>offeredQuote counts only when the user wrote it.</summary>
    [Fact]
    public void OfferedQuoted_OnlyUserWords()
    {
        // STEP-01: Prepare context.
        var context = new AgentContext
        {
            ConversationId = 1, UserId = 1,
            State =new AgentState { PendingPlanningRequest = new(["Lập lịch cho tôi các món mà cộng đồng thích"]) },
            Request = new ANGI.Application.DTOs.Agent.SendAgentMessageRequestDto { ClientMessageId = 1, ExpectedConversationVersion = 1, Content = "3 ngày" }
        };

        // STEP-02: Assert the result of AgentToolExecutor.OfferedQuoted.
        AgentToolExecutor.OfferedQuoted(context, "các món mà cộng đồng thích").Should().BeTrue();
        AgentToolExecutor.OfferedQuoted(context, "cac mon ma cong dong thich").Should().BeTrue();
        AgentToolExecutor.OfferedQuoted(context, "mấy món trên").Should().BeFalse();
        AgentToolExecutor.OfferedQuoted(context, null).Should().BeFalse();
    }

    // TEST-161: Two shown dishes ("lập lịch có 2 món trên"), a request placed on a day, or a dish the chat never showed stay as the model sent them.
    /// <summary>Requests that are not the whole shown list stay as the model sent them.</summary>
    [Fact]
    public void PinnedRequests_AreLeftAlone()
    {
        // STEP-01: Assert the result of AgentToolExecutor.OfferedListAsPool.
        AgentToolExecutor.OfferedListAsPool(Copy(2), Known).Should().BeNull();
        AgentToolExecutor.OfferedListAsPool(Copy(9, new AgentMealRequest(2, "lunch", null, null, [], DishId: 10)), Known).Should().BeNull();
        AgentToolExecutor.OfferedListAsPool(Copy(9, new AgentMealRequest(null, null, null, null, [], DishId: 99)), Known).Should().BeNull();
    }

    // TEST-162: Pointing words are not catalog names; covers "cái này", "món đó", a real dish and empty text.
    /// <summary>Stops a lookup that could only report a false "not found".</summary>
    [Theory]
    [InlineData("cái này", true)]
    [InlineData("món đó", true)]
    [InlineData("Phở Gà", false)]
    [InlineData("  ", false)]
    public void IsPointingOnly_ReadsWords(string name, bool expected)
    {
        // STEP-01: Assert AgentToolExecutor.IsPointingOnly() is expected.
        AgentToolExecutor.IsPointingOnly(name).Should().Be(expected);
    }

    // TEST-163: A meal left empty because nothing was close enough is open again once a later ranking arranges a close dish for it, so a cheaper plan
    // that follows does not keep it empty.
    /// <summary>The far meal is skipped after the first ranking and open again after the second, when a close dish exists.</summary>
    [Fact]
    public async Task ExecuteAsync_DistanceSkippedMeal_IsOpenAgainWhenACloseDishIsArranged()
    {
        // STEP-01: Prepare two dishes 33 km apart for a one-day lunch and dinner, and a third one next to the first that the catalog adds later.
        ANGI.Domain.Entities.Dish Make(int id, decimal latitude) { var dish = AgentTestData.Dish(id); dish.Restaurant!.Latitude = latitude; return dish; }
        var fixture = AgentTestData.Validator(Make(1, 16.05m), Make(2, 16.35m), Make(3, 16.051m));
        int[] ids = [1, 2];
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => ids);
        var context = AgentTestData.Context();
        context.State = context.State with { NumDays = 1, MealSlots = ["lunch", "dinner"] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Rank once and assert one meal is skipped for distance.
        await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);
        context.State.DistanceSkippedMeals.Should().ContainSingle();
        context.State.SkippedMeals.Should().Equal(context.State.DistanceSkippedMeals);

        // STEP-03: Rank again once the close dish exists and assert the meal is open again.
        ids = [1, 2, 3];
        context.FirstRecommendation = null;
        context.ArrangedPicks.Clear();
        context.FarMeals.Clear();
        await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);
        context.State.DistanceSkippedMeals.Should().BeNull();
        context.State.SkippedMeals.Should().BeNull();
    }

    // TEST-164: One amount for lunch and dinner together (mealsBudget 100k) limits each meal to the amount minus the other meal's cheapest dish, so no
    // 150k dish shows; the cheapest of each meal and their sum say the amount fits, and each meal lists its dishes, none liked yet, under the label of
    // other dishes on ANGI rather than the community's.
    /// <summary>Lunch is capped at 55k and dinner at 60k; cheapestTotal is 85k and fits; the list keeps its basis labels per meal.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestSeveralMealsWithOneAmount_CapsEachMealByTheOthersCheapest()
    {
        // STEP-01: Prepare lunch and dinner dishes at several prices and a catalog search that honours the price cap.
        ANGI.Domain.Entities.Tag lunch = MealTag(2, "lunch"), dinner = MealTag(3, "dinner");
        ANGI.Domain.Entities.Dish Priced(int id, string name, decimal price, ANGI.Domain.Entities.Tag meal) { var dish = Named(id, name, ProdTags.Main, meal); dish.Price = price; return dish; }
        var dishes = new[]
        {
            Priced(1, "Cơm rang", 40000, lunch), Priced(2, "Bún chả", 50000, lunch), Priced(3, "Lẩu cua", 150000, lunch),
            Priced(4, "Bánh xèo", 45000, dinner), Priced(5, "Nem lụi", 60000, dinner), Priced(6, "Lẩu dê", 200000, dinner)
        };
        var fixture = AgentTestData.Validator(dishes);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => dishes
                .Where(dish => dish.DishTags.Any(tag => tag.Tag.Code == filter.CompatibleMealTimeCode) && (filter.MaxPrice is null || dish.Price <= filter.MaxPrice))
                .Select(dish => dish.Id).ToArray());
        var context = AgentTestData.Context();
        context.State = new AgentState();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var arguments = JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], Count: 5, MealSlots: ["lunch", "dinner"], MealsBudget: 100000), AgentJson.Options);
        AgentLlmSchema.IsValid(arguments, AgentLlmSchema.Tools["suggest_dish"]).Should().BeTrue();

        // STEP-02: Run the suggestion.
        var result = await tools.ExecuteAsync(context, new AgentToolCall("s", "suggest_dish", arguments), CancellationToken.None);

        // STEP-03: Assert each meal kept only the dishes under its cap and the cheapest facts say 85k fits in 100k.
        context.DishSuggestion!.Dishes.Select(dish => dish.Name).Should().Equal("Cơm rang", "Bún chả", "Bánh xèo", "Nem lụi");
        result.GetProperty("cheapestTotal").GetDecimal().Should().Be(85000);
        result.GetProperty("mealsBudgetFits").GetBoolean().Should().BeTrue();
        result.GetProperty("capByMeal").EnumerateArray().Select(meal => meal.GetProperty("maxPrice").GetDecimal()).Should().Equal(55000, 60000);

        // STEP-04: Assert the list shows each meal under its label with the group label of other dishes on ANGI inside.
        var reply = AgentDishSuggestionPolicy.FillSlots("Được nhé. {dishes}", context.DishSuggestion);
        reply.Should().Contain("Bữa trưa:").And.Contain("Bữa tối:").And.Contain(AgentDishSuggestionPolicy.CatalogLabel)
            .And.NotContain(AgentDishSuggestionPolicy.CommunityLabel).And.NotContain("150.000");
    }

    // TEST-165: A dish name matches only when its words stand together and in order; a query without accents is compared without them.
    /// <summary>"bánh cuốn" is not "Bánh tráng phơi sương cuốn cá kèo", whose words only appear apart.</summary>
    [Theory]
    [InlineData("Bánh cuốn nóng Thanh Trì", "bánh cuốn", true)]
    [InlineData("Bánh tráng phơi sương cuốn cá kèo", "bánh cuốn", false)]
    [InlineData("Bánh cuốn nóng", "banh cuon", true)]
    [InlineData("Bánh cuốn nóng", "bánh cuộn", false)]
    [InlineData("Phở bò", "", false)]
    public void HasPhrase_WordsTogetherInOrder(string dishName, string query, bool expected)
    {
        // STEP-01: Assert the result of AgentToolExecutor.HasPhrase.
        AgentToolExecutor.HasPhrase(dishName, query).Should().Be(expected);
    }

    // TEST-166: A name whose words only appear apart in the catalog ("bánh cuốn" in "Bánh tráng phơi sương cuốn cá kèo") is not suggested as that dish.
    /// <summary>"Gợi ý bánh cuốn" once listed every rolled dish while ANGI holds no bánh cuốn.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestByName_WordsApartAreNotTheDish()
    {
        // STEP-01: Prepare a catalog with only a rice-paper roll and stub GetCandidateIdsAsync.
        var roll = AgentTestData.Dish(1); roll.Name = "Bánh tráng phơi sương cuốn cá kèo";
        var fixture = AgentTestData.Validator(roll);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1 });
        var context = AgentTestData.Context();
        context.State = new AgentState();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], Count: 5,
            NameQuery: "bánh cuốn"), AgentJson.Options));

        // STEP-02: Run ExecuteAsync and keep result.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert nothing is suggested under that name.
        result.GetProperty("status").GetString().Should().NotBe("suggested");
        (context.DishSuggestion?.Dishes ?? []).Should().BeEmpty();
    }

    // TEST-167: A name chosen from nearNames that only shares a word with the asked one ("Bánh Mỳ Thịt" for "bánh cuốn") is not that dish: the pick step
    // decides, and with none kept the model is told ANGI does not have it instead of listing other dishes.
    /// <summary>"Gợi ý bánh cuốn" once listed bánh canh, bánh mỳ and bánh bao as near names.</summary>
    [Theory]
    [InlineData(false, "not_same_dish")]
    [InlineData(true, "suggested")]
    public async Task ExecuteAsync_SuggestNearName_OnlyTheSameDishIsKept(bool same, string status)
    {
        // STEP-01: The catalog holds no banh cuon, only Banh My Thit as dish 221; the pick step says whether it is the asked dish.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221));
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => filter.DishIds.Count > 0 ? new[] { 221 } : Array.Empty<int>());
        var catalog = new Mock<IAgentCatalogRepository>();
        catalog.Setup(x => x.GetDishTextsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentDishText("Bánh Mỳ Thịt", "Bánh mỳ kẹp thịt.", 30000, 1, ["Bánh mỳ"])]);
        catalog.Setup(x => x.SearchAsync("dish", It.IsAny<string>(), It.IsAny<string?>(), 21, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string name, string? _, int _, CancellationToken _) => name == "Bánh Mỳ Thịt"
                ? [new AgentCatalogMatch(221, "Bánh Mỳ Thịt", 1, "Quán", "Hà Nội", "1 Hàng Bạc", true)] : []);
        var picker = new Mock<IAgentDishPicker>();
        picker.Setup(x => x.PickAsync(It.IsAny<AgentDishPickRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AgentDishPick(same ? [0] : [], []));
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(),
            Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object, picker: picker.Object);
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Hà Nội" };
        AgentToolCall Call(string? nameQuery, string[]? dishNames) => new("s", "suggest_dish", JsonSerializer.SerializeToElement(
            new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], NameQuery: nameQuery, DishNames: dishNames), AgentJson.Options));

        // STEP-02: Ask for the missing name, then choose the near name.
        var near = JsonSerializer.SerializeToElement(await tools.ExecuteAsync(context, Call("bánh cuốn", null), CancellationToken.None), AgentJson.Options);
        var chosen = JsonSerializer.SerializeToElement(await tools.ExecuteAsync(context, Call(null, ["Bánh Mỳ Thịt"]), CancellationToken.None), AgentJson.Options);

        // STEP-03: Assert the near names came back and the choice stands only when the pick step called it the same dish.
        near.GetProperty("status").GetString().Should().Be("near_names");
        chosen.GetProperty("status").GetString().Should().Be(status);
    }

    // TEST-168: Another name the model tries for a dish ANGI lacks counts only when the pick step calls it the same dish, and a call with no name lists
    // no other dishes in its place; otherwise the asked dish stays
    // missing, so the turn still adds what the web knows about it.
    /// <summary>"Gợi ý bánh cuốn" was retried as "nem rán", which found dishes and dropped the web search.</summary>
    [Theory]
    [InlineData(false, "not_same_dish", true)]
    [InlineData(true, "suggested", false)]
    public async Task ExecuteAsync_SuggestOtherName_OnlyTheSameDishCounts(bool same, string status, bool stillMissing)
    {
        // STEP-01: The catalog holds only Nem ran as dish 221; no catalog name shares a word with "banh cuon" (a dish name); the pick step says whether it is that dish.
        var nem = AgentTestData.Dish(221); nem.Name = "Nem rán";
        var fixture = AgentTestData.Validator(nem);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 221 });
        var catalog = new Mock<IAgentCatalogRepository>();
        catalog.Setup(x => x.GetDishTextsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentDishText("Nem rán", "Nem rán giòn.", 5000, 1, ["Nem rán"])]);
        var picker = new Mock<IAgentDishPicker>();
        picker.Setup(x => x.PickAsync(It.IsAny<AgentDishPickRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AgentDishPick(same ? [0] : [], []));
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(),
            Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object, picker: picker.Object);
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Hà Nội" };
        AgentToolCall Call(string nameQuery) => new("s", "suggest_dish", JsonSerializer.SerializeToElement(
            new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], NameQuery: nameQuery), AgentJson.Options));

        // STEP-02: Ask for the missing name, then try the other name.
        var missing = JsonSerializer.SerializeToElement(await tools.ExecuteAsync(context, Call("bánh cuốn"), CancellationToken.None), AgentJson.Options);
        var other = JsonSerializer.SerializeToElement(await tools.ExecuteAsync(context, Call("nem rán"), CancellationToken.None), AgentJson.Options);

        // STEP-03: Assert the other name stands only when it is the same dish, and the asked dish stays missing otherwise.
        missing.GetProperty("status").GetString().Should().Be("not_on_angi");
        other.GetProperty("status").GetString().Should().Be(status);
        (context.MissingDish is not null).Should().Be(stillMissing);
        // A later call with no dish name in the same turn does not list other dishes in place of the missing one.
        if (stillMissing)
        {
            var generic = JsonSerializer.SerializeToElement(await tools.ExecuteAsync(context, new AgentToolCall("s", "suggest_dish",
                JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: []), AgentJson.Options)), CancellationToken.None), AgentJson.Options);
            generic.GetProperty("status").GetString().Should().Be("not_on_angi");
            context.MissingDish.Should().NotBeNull();
        }
    }

    // TEST-169: Removing a whole day of a longer trip takes the day away: its dishes go, the next day's dishes move one day earlier and the trip is one day shorter.
    /// <summary>Removing day 1 of a two-day trip leaves a one-day trip holding day 2's dish.</summary>
    [Fact]
    public async Task Remove_WholeDay_ShortensTheTrip()
    {
        // STEP-01: Prepare a two-day plan with three dishes on day 1 and one on day 2.
        var (tools, context) = Setup(extra: AgentTestData.Item(6, "x", 2, "lunch"));
        context.State = context.State with { NumDays = 2 };

        // STEP-02: Remove the whole of day 1.
        var result = await tools.ExecuteAsync(context, Call(new AgentEditOp("remove", DayNumber: 1, Whole: true)), CancellationToken.None);

        // STEP-03: Assert day 1's dishes are removed, day 2's dish moves to day 1 and the trip has one day.
        result.GetProperty("status").GetString().Should().Be("ready");
        context.PreparedChanges!.Where(change => change.Type == "remove").Select(change => change.TargetItemKey).Should().BeEquivalentTo(["b", "l", "d"]);
        context.PreparedChanges!.Should().ContainSingle(change => change.Type == "move").Which.Item!.DayNumber.Should().Be(1);
        context.State.NumDays.Should().Be((short)1);
    }

    // TEST-170: A whole-day removal renumbers the days after it, so it is refused next to another op in the same call.
    /// <summary>Another op's day number would point at the wrong day once the days move.</summary>
    [Fact]
    public async Task Remove_WholeDayWithAnotherOp_IsRefused()
    {
        // STEP-01: Prepare a two-day plan.
        var (tools, context) = Setup(extra: AgentTestData.Item(6, "x", 2, "lunch"));
        context.State = context.State with { NumDays = 2 };

        // STEP-02: Remove day 1 and add a drink to day 2 in one call.
        var result = await tools.ExecuteAsync(context, Call(new AgentEditOp("remove", DayNumber: 1, Whole: true), new AgentEditOp("add", DayNumber: 2, MealSlot: "lunch", KindTagIds: [Drink.Id])), CancellationToken.None);

        // STEP-03: Assert the call is refused and nothing is prepared.
        result.GetProperty("status").GetString().Should().Be("invalid_arguments");
        result.GetProperty("warnings")[0].GetString().Should().Contain("gửi riêng một lệnh");
        (context.PreparedChanges ?? []).Should().BeEmpty();
    }

    // TEST-171: Two replacements in one call never land on the same dish: the second takes the next candidate.
    /// <summary>Lunch and dinner are both replaced with nothing named; the two new dishes differ.</summary>
    [Fact]
    public async Task Replace_TwoMealsInOneCall_NeverPickTheSameDish()
    {
        // STEP-01: Prepare tools where both candidates (dishes 1 and 6) are main dishes.
        var (tools, context) = Setup(firstIsMain: true);

        // STEP-02: Replace lunch and dinner of day 1, as the model sent "đổi bữa trưa với bữa tối" before swap existed.
        var result = await tools.ExecuteAsync(context, Call(new AgentEditOp("replace", 1, "lunch"), new AgentEditOp("replace", 1, "dinner")), CancellationToken.None);

        // STEP-03: Assert both are ready and the two dishes differ.
        result.GetProperty("status").GetString().Should().Be("ready");
        context.PreparedChanges.Should().HaveCount(2);
        context.PreparedChanges!.Select(change => change.Item!.DishId).Should().OnlyHaveUniqueItems();
    }

    // TEST-172: A swap trades two meals' dishes as they are, without ranking new ones.
    /// <summary>Swapping lunch and dinner of day 1 moves dish 2 to dinner and dish 3 to lunch, keeping their keys.</summary>
    [Fact]
    public async Task Swap_TradesTheDishesOfTwoMeals()
    {
        // STEP-01: Prepare tools.
        var (tools, context) = Setup();

        // STEP-02: Swap lunch with dinner of day 1.
        var result = await tools.ExecuteAsync(context, Call(new AgentEditOp("swap", 1, "lunch", ToMealSlot: "dinner")), CancellationToken.None);

        // STEP-03: Assert two moves, each dish now on the other meal.
        result.GetProperty("status").GetString().Should().Be("ready");
        context.PreparedChanges.Should().HaveCount(2).And.OnlyContain(change => change.Type == "move");
        context.PreparedChanges!.Single(change => change.TargetItemKey == "l").Item!.Should().Match<AgentItem>(item => item.MealSlot == "dinner" && item.DishId == 2);
        context.PreparedChanges!.Single(change => change.TargetItemKey == "d").Item!.Should().Match<AgentItem>(item => item.MealSlot == "lunch" && item.DishId == 3);
    }

    // TEST-173: A swap that would put a dish on a meal it is not served at changes nothing and says why.
    /// <summary>Dish 2 serves only lunch and dinner in this fixture, so swapping it to breakfast is refused without a change.</summary>
    [Fact]
    public async Task Swap_DishNotServedAtTheOtherMeal_ChangesNothing()
    {
        // STEP-01: Prepare tools.
        var (tools, context) = Setup();

        // STEP-02: Swap breakfast with lunch of day 1.
        var result = await tools.ExecuteAsync(context, Call(new AgentEditOp("swap", 1, "breakfast", ToMealSlot: "lunch")), CancellationToken.None);

        // STEP-03: Assert nothing is prepared and the op reports not_for_meal.
        result.GetProperty("status").GetString().Should().Be("needs_input");
        result.GetProperty("results")[0].GetProperty("status").GetString().Should().Be("not_for_meal");
        context.PreparedChanges.Should().BeNull();
    }

    // TEST-174: Asking where to eat a named dish keeps one entry per restaurant selling it, counting branches of one restaurant once; a search with no name keeps one entry per dish name.
    /// <summary>Ensures two restaurants selling the same dish both stay for a named-dish search, while the list search shows the dish once.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestNamedDish_KeepsEachRestaurant()
    {
        // STEP-01: Prepare the same main dish at two restaurants and at a second branch of the first.
        ANGI.Domain.Entities.Dish At(int id, string restaurant)
        {
            var dish = Named(id, "Bún chả", ProdTags.Main, ProdTags.Noodle);
            dish.Restaurant.Name = restaurant;
            return dish;
        }
        ANGI.Domain.Entities.Dish[] dishes = [At(1, "Ô BunCha"), At(2, "Yến Bún Chả"), At(3, "Ô BunCha - Chi nhánh 2")];

        // STEP-02: Run suggest_dish with the dish's name, then with its tag only.
        var (named, _) = await SuggestProd([], "bún chả", dishes: dishes);
        var (listed, _) = await SuggestProd([ProdTags.Noodle.Id], dishes: dishes);

        // STEP-03: Assert the named search shows two restaurants and the list one dish.
        named.Should().HaveCount(2);
        listed.Should().HaveCount(1);
    }

    // TEST-175: A restaurant's brand is its name before a " - " that names the branch; different names stay different.
    /// <summary>Ensures branches share a brand, case and accents are ignored, and a name without a branch part is its own brand.</summary>
    [Theory]
    [InlineData("Ô BunCha - Chi nhánh 2", "Ô BunCha", true)]
    [InlineData("KFC – Hàng Bài", "kfc", true)]
    [InlineData("Ô BunCha", "Yến Bún Chả", false)]
    [InlineData("Bún chả Hương-Liên", "Bún chả Hương", false)]
    public void RestaurantBrand_Branches_ShareOneBrand(string first, string second, bool same)
    {
        (AgentToolExecutor.RestaurantBrand(first) == AgentToolExecutor.RestaurantBrand(second)).Should().Be(same);
    }

    // TEST-176: Adding a main meal on every day of a plan made for fewer meals makes it one of the trip's meals; added on one day only it stays a one-off dish.
    /// <summary>Ensures breakfast added on both days of a dinner-only plan joins mealSlots, lunch added on day 1 only does not.</summary>
    [Fact]
    public void WithAddedMeals_MealOnEveryDay_JoinsTripMeals()
    {
        // STEP-01: Build a 2-day dinner-only plan and ops adding breakfast on days 1 and 2 and lunch on day 1.
        var state = AgentTestData.State() with { MealSlots = ["dinner"] };
        var source = new AgentSnapshot(state, [AgentTestData.Item(1, "d1", 1, "dinner"), AgentTestData.Item(2, "d2", 2, "dinner")], []);
        AgentEditOp[] ops = [new("add", 1, "breakfast"), new("add", 2, "breakfast"), new("add", 1, "lunch")];

        // STEP-02: Assert breakfast joins the trip meals in meal order and lunch does not.
        AgentToolExecutor.WithAddedMeals(state, source, ops).MealSlots.Should().Equal("breakfast", "dinner");
    }

    // TEST-177: A plan with no meal list already means the three main meals, so adds leave it as it is.
    /// <summary>Ensures an empty mealSlots stays empty after adds.</summary>
    [Fact]
    public void WithAddedMeals_EmptyMealSlots_Unchanged()
    {
        // STEP-01: Build a 1-day plan with no meal list and an op adding lunch.
        var state = AgentTestData.State() with { NumDays = 1, MealSlots = [] };
        var source = new AgentSnapshot(state, [AgentTestData.Item()], []);

        // STEP-02: Assert mealSlots stays empty.
        AgentToolExecutor.WithAddedMeals(state, source, [new("add", 1, "lunch")]).MealSlots.Should().BeEmpty();
    }

    // TEST-178: When the read step names only day 1 but the tool fetches the whole trip, day 2 keeps its dishes, so day 1 does not take their names.
    /// <summary>Ensures dishes of a day outside the read scopes count as used while the whole trip is arranged.</summary>
    [Fact]
    public async Task ExecuteAsync_WholeTripFetchedForOneDay_AvoidsKeptDayNames()
    {
        // STEP-01: A 2-day lunch and dinner plan; day 2 holds Dish 3 and Dish 4, which come first in the candidate order.
        var fixture = AgentTestData.Validator(Enumerable.Range(1, 6).Select(id => AgentTestData.Dish(id)).ToArray());
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 3, 4, 1, 2, 5, 6 });
        var items = new[] { (1, "a", (short)1, "lunch"), (2, "b", (short)1, "dinner"), (3, "c", (short)2, "lunch"), (4, "d", (short)2, "dinner") }
            .Select(x => AgentTestData.Item(x.Item1, x.Item2, x.Item3, x.Item4) with { DishName = $"Dish {x.Item1}" }).ToArray();
        var context = AgentTestData.Context(AgentTestData.Snapshot(items));
        context.State = context.State with { NumDays = 2, MealSlots = ["lunch", "dinner"] };
        context.ReadScopes = [new AgentScope(1, null)];
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Fetch the whole trip.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-03: Assert day 1 takes neither of day 2's dishes.
        var dayOne = result.GetProperty("suggestedDays").EnumerateArray().First(day => day.GetProperty("dayNumber").GetInt32() == 1)
            .GetProperty("meals").EnumerateArray().Select(meal => meal.GetProperty("dishId").GetInt32()).ToArray();
        dayOne.Should().HaveCount(2).And.NotIntersectWith([3, 4]);
    }

    // TEST-179: Adding a named dish needs the user's own words for its day or meal; a day the model chose itself, or a quote the user never wrote, is asked.
    /// <summary>The quote must appear in the user's message; without it a three-day trip asks for the day.</summary>
    [Theory]
    [InlineData("thêm cơm thố", null, "needs_day")]
    [InlineData("thêm cơm thố", "ngày 1", "needs_day")]
    [InlineData("thêm cơm thố vào ngày 1", "ngày 1", "ready")]
    public async Task Add_NamedDish_PlacedOnlyWhereTheUserSaid(string message, string? quote, string status)
    {
        // STEP-01: Prepare a three-day plan and the user's message.
        var (tools, context) = Setup();
        context.State = context.State with { NumDays = 3 };
        context.Request.Content = message;

        // STEP-02: Add dish 6 on day 1 with the given quote.
        var result = await tools.ExecuteAsync(context, Call(new AgentEditOp("add", DayNumber: 1, DishId: 6, PlaceQuote: quote)), CancellationToken.None);

        // STEP-03: Assert the day is asked unless the user named it.
        var got = result.GetProperty("status").GetString() == "ready" ? "ready" : result.GetProperty("results")[0].GetProperty("status").GetString();
        got.Should().Be(status);
        if (status != "ready") context.PreparedChanges.Should().BeNull();
    }

    // TEST-180: A meal limit belongs to the plan it was asked for: a new whole plan keeps it only when this request names the meals (mealsQuote).
    /// <summary>A dinner-only state stays dinner-only for a day replan or a quoted new plan, and gets the three main meals for an unquoted new plan.</summary>
    [Theory]
    [InlineData("Lập lịch 2 ngày, 800k cả chuyến", true, null, new[] { "breakfast", "lunch", "dinner" })]
    [InlineData("Lập lịch 2 ngày, 800k cả chuyến", true, "chỉ bữa tối", new[] { "breakfast", "lunch", "dinner" })]
    [InlineData("Lập lịch 2 ngày, chỉ bữa tối", true, "chỉ bữa tối", new[] { "dinner" })]
    [InlineData("Lập lịch 2 ngày, 800k cả chuyến", false, null, new[] { "dinner" })]
    public async Task ExecuteAsync_NewPlan_KeepsMealLimitOnlyWhenQuoted(string message, bool newPlan, string? quote, string[] meals)
    {
        // STEP-01: A plan limited to dinner, and the user's new message.
        var (_, context, tools, _) = await PlanWish(null, null);
        context.State = context.State with { MealSlots = ["dinner"] };
        context.Request.Content = message;
        context.FirstRecommendation = null;

        // STEP-02: Rank the whole trip.
        await tools.ExecuteAsync(context, Call(Input() with { NewPlan = newPlan, MealsQuote = quote }), CancellationToken.None);

        // STEP-03: Assert the meals of the plan.
        context.State.MealSlots.Should().Equal(meals);
    }

    // TEST-181: A suggestion around the user's GPS position reaches as far as one around a named place: dishes within 5 km by road, never one across town.
    /// <summary>Three dishes of different names lie within 2 km of the user; one 9 km away by road is left out though the 10 km search found it first.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestAroundGps_KeepsDishesWithinFiveKmByRoad()
    {
        // STEP-01: The user's position and four dishes north of it.
        var dishes = new[] { (231, 0.0), (232, 0.005), (233, 0.01), (234, 0.062) }.Select(pair =>
        {
            var dish = AgentTestData.Dish(pair.Item1);
            dish.Name = $"Món {pair.Item1}";
            dish.Restaurant.Latitude = 21.03m + (decimal)pair.Item2;
            dish.Restaurant.Longitude = 105.85m;
            return dish;
        }).ToArray();
        var fixture = AgentTestData.Validator(dishes);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 234, 231, 232, 233 });
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Hà Nội", OriginMode = "gps", OriginLatitude = 21.03m, OriginLongitude = 105.85m, OriginLabel = "Vị trí hiện tại", RadiusKm = 10m };

        // STEP-02: Suggest with no place named.
        var result = await tools.ExecuteAsync(context, SuggestCall(), CancellationToken.None);

        // STEP-03: Assert the far dish is left out and the near ones carry their distance from the user.
        var shown = DishNames(result);
        shown.Should().NotBeEmpty().And.NotContain("Món 234").And.BeSubsetOf(["Món 231", "Món 232", "Món 233"]);
        result.GetProperty("area").GetString().Should().Be(AgentToolExecutor.CurrentPositionLabel);
    }

    // TEST-182: Around the user's GPS position with no ANGI restaurant within 10 km by road, no catalog dish is shown as near: the web is searched around
    // that position instead, and the search covers 10 km whatever smaller radius the state holds.
    /// <summary>Only a dish 15 km away exists; the result lists nothing and the turn starts a web search near the user's coordinates.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestAroundGps_NothingWithinTenKm_SearchesTheWeb()
    {
        // STEP-01: One dish about 15 km by road north of the user, a state radius of 3 km and a web search ready.
        var far = AgentTestData.Dish(241);
        far.Restaurant.Latitude = 21.03m + 0.104m;
        far.Restaurant.Longitude = 105.85m;
        var fixture = AgentTestData.Validator(far);
        var radii = new List<decimal>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => { radii.Add(filter.Area!.RadiusKm); return new[] { 241 }; });
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Hà Nội", OriginMode = "gps", OriginLatitude = 21.03m, OriginLongitude = 105.85m, OriginLabel = "Vị trí hiện tại", RadiusKm = 3m };
        string? query = null;
        context.WebStarter = (words, _) => { query = words; return Task.FromResult(new AgentWebResult("ok", [], null, 1, 0, 0, 0, 0, 1, 5)); };

        // STEP-02: Suggest with no place named.
        var result = await tools.ExecuteAsync(context, SuggestCall(), CancellationToken.None);

        // STEP-03: Assert the 10 km search, no dish shown and a web search around the coordinates.
        radii.Should().OnlyContain(radius => radius == 10m);
        DishNames(result).Should().BeEmpty();
        context.NoDataWeb.Should().Be(AgentToolExecutor.CurrentPositionLabel);
        query.Should().Contain("21.0300, 105.8500");
        AgentOrchestrator.NoDataWebReply(context.NoDataWeb!).Should().StartWith("ANGI chưa có quán nào trong vòng 10 km quanh vị trí hiện tại của bạn");
    }

    // TEST-183: Each found specialty is marked with what backs it, in one list: a dish with likes says how many and keeps the community basis, a dish
    // with neither likes nor a well-reviewed restaurant has no mark and the catalog basis.
    /// <summary>Phở bò with likes is marked with its likes; Bún chả with none has no mark.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestSpecialties_MarksWhatBacksEachDish()
    {
        // STEP-01: Prepare a liked and an unliked specialty, each at its own restaurant, and tools with no taste profile.
        var liked = Named(1, "Phở bò", ProdTags.Main, ProdTags.Noodle); liked.LikeCount = 2; liked.RestaurantId = 1;
        var unliked = Named(2, "Bún chả", ProdTags.Main, ProdTags.Noodle); unliked.RestaurantId = 2;
        var fixture = AgentTestData.Validator(liked, unliked);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([1, 2]);
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Thành phố Hà Nội" };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], Count: 10, Mixed: true,
            Specialties: [new AgentSpecialty("Phở bò", "Món phở nổi tiếng", []), new AgentSpecialty("Bún chả", "Thịt nướng ăn với bún", [])]), AgentJson.Options));

        // STEP-02: Run the suggestion.
        await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert each dish's basis and mark, both lines in the one specialty list.
        context.DishSuggestion!.Dishes.Should().Contain(dish => dish.Name == "Phở bò" && dish.Basis == AgentSuggestionBasis.Community && dish.Marks == "👍 2 lượt thích")
            .And.Contain(dish => dish.Name == "Bún chả" && dish.Basis == AgentSuggestionBasis.Catalog && dish.Marks == null);
        context.DishSuggestion.FixedReply.Should().Contain("- Phở bò: Phở bò ở").And.Contain("(👍 2 lượt thích)").And.Contain("- Bún chả: Bún chả ở")
            .And.NotContain(AgentDishSuggestionPolicy.CommunityLabel);
    }

    // TEST-184: An ordinary suggestion of several dishes puts under the community label only dishes with more likes than dislikes or a restaurant
    // reviewed well by at least 3 people; covers a liked dish, a dish of a well-reviewed restaurant, and a dish with neither, which is shown apart.
    /// <summary>The community group is backed by likes or reviews; the rest of the list is labelled as other dishes on ANGI.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestMixed_CommunityGroupHoldsOnlyBackedDishes()
    {
        // STEP-01: Prepare three main dishes at three restaurants: one liked, one at a well-reviewed restaurant, one with neither.
        var liked = Named(1, "Phở bò", ProdTags.Main); liked.LikeCount = 1; liked.RestaurantId = 1;
        var reviewed = Named(2, "Cơm gà", ProdTags.Main); reviewed.RestaurantId = 2; reviewed.Restaurant.RatingCount = 5; reviewed.Restaurant.RatingAvg = 4.5m;
        var plain = Named(3, "Bún riêu", ProdTags.Main); plain.RestaurantId = 3; plain.Restaurant.RatingCount = 5; plain.Restaurant.RatingAvg = 3.5m;
        var fixture = AgentTestData.Validator(liked, reviewed, plain);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([1, 2, 3]);
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Thành phố Hà Nội" };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], Count: 3), AgentJson.Options));

        // STEP-02: Run the suggestion.
        await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the liked and the well-reviewed dish are the community's and the third is shown as another dish on ANGI.
        context.DishSuggestion!.Dishes.Where(dish => dish.Basis == AgentSuggestionBasis.Community).Select(dish => dish.Name).Should().BeEquivalentTo(["Phở bò", "Cơm gà"]);
        context.DishSuggestion.Dishes.Should().ContainSingle(dish => dish.Basis == AgentSuggestionBasis.Catalog).Which.Name.Should().Be("Bún riêu");
    }

    // TEST-185: A place the model says lies in a province without data ("Quận 1" of Thành phố Hồ Chí Minh) refuses the whole itinerary, even beside a day
    // located in the trip's province, and stores nothing; a town the model read as a province but placed in a catalog province is located as usual.
    /// <summary>Covers a no-data district next to a located day, and a town read as a province inside Hà Nội.</summary>
    [Theory]
    [InlineData("Quận 1", "ward", "Thành phố Hồ Chí Minh", "province_without_data")]
    [InlineData("Thị xã Giấy", "province", "Hà Nội", "located")]
    public async Task ExecuteAsync_LocatePlacesInProvinceWithoutData_RefusesTheItinerary(string place, string kind, string province, string status)
    {
        // STEP-01: Prepare a two-day trip with no plan, and stops for the place and for Cầu Giấy.
        var fixture = AgentTestData.Validator();
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Hà Nội", NumDays = 2 };
        var before = context.State;
        var call = LocateCall(null, new AgentLocateStop([1], place, kind, ["Cầu Giấy"], province), new AgentLocateStop([2], "Cầu Giấy", "ward", null, "Hà Nội"));

        // STEP-02: Run the call.
        var result = await PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object).ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the status, and that a refusal stores nothing and blocks planning while a located town stores both days.
        result.GetProperty("status").GetString().Should().Be(status);
        if (status == "province_without_data")
        {
            result.GetProperty("provincesWithoutData").EnumerateArray().Select(name => name.GetString()).Should().Equal("Quận 1 (Thành phố Hồ Chí Minh)");
            context.State.Should().BeSameAs(before);
            AgentToolExecutor.PlanRefused(context).Should().NotBeNull();
        }
        else
        {
            context.State.DayAreas!.Select(area => area.DayNumber).Should().BeEquivalentTo(new short[] { 1, 2 });
            AgentToolExecutor.PlanRefused(context).Should().BeNull();
        }
    }

    // TEST-186: Once a turn may not plan (a place not found), get_recommendation and edit_plan answer plan_refused with the instruction and rank nothing,
    // so the model cannot fall back to dishes from the whole province.
    /// <summary>Both planning tools are refused after a place the turn could not find.</summary>
    [Fact]
    public async Task ExecuteAsync_PlanningToolsAfterPlaceNotFound_AreRefused()
    {
        // STEP-01: Prepare tools over a mocked ranking and a context whose turn could not find a place.
        var fixture = AgentTestData.Validator(); var reco = new Mock<IRecommendationService>();
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, reco.Object, new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var context = AgentTestData.Context();
        context.PlanRefusal = string.Format(System.Globalization.CultureInfo.InvariantCulture, AgentToolExecutor.PlaceNotFoundRefusal, "phố Hoa Hồng Vàng", "");

        // STEP-02: Call get_recommendation and edit_plan.
        var ranking = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);
        var edit = await tools.ExecuteAsync(context, Call(new AgentEditOp("add", DayNumber: 1, MealSlot: "lunch", DishName: "Phở bò")), CancellationToken.None);

        // STEP-03: Assert both are refused with the instruction naming the place.
        foreach (var result in new[] { ranking, edit })
        {
            result.GetProperty("status").GetString().Should().Be("plan_refused");
            result.GetProperty("instruction").GetString().Should().Contain("phố Hoa Hồng Vàng");
        }

        // STEP-04: Verify nothing was ranked.
        reco.VerifyNoOtherCalls();
    }
    // TEST-187: A specialty named with its province ("Phở Hà Nội") is found by the single word left without the province, only in dish names that word
    // begins, so a dish merely holding it ("Bánh phở chiên") is not that specialty.
    /// <summary>"Phở Hà Nội" finds Phở bò chín, not Bánh phở chiên, and is not listed as missing from ANGI.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestSpecialties_ProvinceNameLeavesOneWord()
    {
        // STEP-01: Prepare a phở dish and a dish only holding the word, at different restaurants.
        var pho = Named(1, "Phở bò chín", ProdTags.Main, ProdTags.Noodle); pho.RestaurantId = 1;
        var fried = Named(2, "Bánh phở chiên", ProdTags.Main, ProdTags.Noodle); fried.RestaurantId = 2;
        var fixture = AgentTestData.Validator(pho, fried);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([1, 2]);
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Thành phố Hà Nội" };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], Count: 10, Mixed: true,
            Specialties: [new AgentSpecialty("Phở Hà Nội", "Món phở nổi tiếng", [])]), AgentJson.Options));

        // STEP-02: Run the suggestion.
        var result = await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert only the phở dish is shown under its specialty and nothing is listed as missing.
        DishNames(result).Should().Equal("Phở bò chín");
        context.DishSuggestion!.Dishes.Single().Specialty.Should().Be("Phở Hà Nội");
        result.GetProperty("specialtiesNotOnAngi").EnumerateArray().Should().BeEmpty();
    }

    // TEST-188: Each specialty shows at most two restaurants, chosen by likes, then the restaurant's rating; a second dish of a restaurant already shown
    // for that specialty is skipped, and a dish with neither likes nor rating waits behind them.
    /// <summary>Phở: the liked dish, then the well-rated restaurant; the same restaurant's other phở and the unrated phở are left out.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestSpecialties_TwoRestaurantsByLikesThenRating()
    {
        // STEP-01: Prepare four phở dishes: liked at restaurant 1, another at restaurant 1, one at a well-rated restaurant 2, one at an unrated restaurant 3.
        var liked = Named(1, "Phở bò chín", ProdTags.Main, ProdTags.Noodle); liked.RestaurantId = 1; liked.LikeCount = 3;
        var sameRestaurant = Named(2, "Phở bò tái", ProdTags.Main, ProdTags.Noodle); sameRestaurant.RestaurantId = 1; sameRestaurant.LikeCount = 1;
        var rated = Named(3, "Phở gà", ProdTags.Main, ProdTags.Noodle); rated.RestaurantId = 2; rated.Restaurant.RatingAvg = 4.5m; rated.Restaurant.RatingCount = 10;
        var plain = Named(4, "Phở trộn", ProdTags.Main, ProdTags.Noodle); plain.RestaurantId = 3;
        var fixture = AgentTestData.Validator(plain, rated, sameRestaurant, liked);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([4, 3, 2, 1]);
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Thành phố Hà Nội" };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [], Count: 10, Mixed: true,
            Specialties: [new AgentSpecialty("Phở", "Món phở nổi tiếng", [])]), AgentJson.Options));

        // STEP-02: Run the suggestion.
        await tools.ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the two dishes shown, in order, with what backs each.
        context.DishSuggestion!.Dishes.Select(dish => dish.Name).Should().Equal("Phở bò chín", "Phở gà");
        context.DishSuggestion.Dishes.Select(dish => dish.Marks).Should().Equal("👍 3 lượt thích", "⭐ quán 4,5/5, 10 đánh giá");
    }

    // TEST-189: A plan refused because its named place has too few restaurants starts a web search for that place when one is left, and the turn's reply
    // opens with the reason instead of saying ANGI has no data there.
    /// <summary>The refusal says how many restaurants ANGI has there and searches the web for the place.</summary>
    [Fact]
    public async Task ExecuteAsync_PlaceTooFewRestaurants_SearchesTheWeb()
    {
        // STEP-01: Prepare a one-day plan at Hoan Kiem whose breakfast has no dish there, and a web search that records its words.
        var (tools, _, context) = WideningScenario(filter => filter.CompatibleMealTimeCode == "lunch" ? [2] : []);
        context.State = context.State with { Province = "Da Nang", NumDays = 1, MealSlots = ["breakfast", "lunch"], DayAreas = [new(1, "Hoàn Kiếm", 16.05m, 108.2m, 3m)] };
        string? query = null;
        context.WebStarter = (words, _) => { query = words; return Task.FromResult(new AgentWebResult("ok", [], null, 1, 0, 0, 0, 0, 1, 5)); };

        // STEP-02: Run the ranking.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-03: Assert the web search for the place and the reply's opening.
        result.GetProperty("webSearch").GetBoolean().Should().BeTrue();
        query.Should().Contain("Hoàn Kiếm, Da Nang");
        context.NoDataWeb.Should().Be("Hoàn Kiếm");
        context.NoDataWebOpening.Should().StartWith("ANGI mới có 0 quán ở Hoàn Kiếm, chưa đủ để lập lịch 1 ngày").And.EndWith("mình tìm tham khảo trên web cho bạn nè:");
    }

    // TEST-190: A plan in a province without data searches the web for the days asked, read first from what the read step heard, then from the call's
    // state even when the model left the state's province empty; days past the web's three are still stated, so its note can say only the first are shown.
    // Covers 2 and 4 days in the state with the province only in the call, and 1 day heard over 3 in the state.
    /// <summary>The web schedule for a province without data covers the days asked, not a fixed three.</summary>
    [Theory]
    [InlineData(null, 2, 2)]
    [InlineData(null, 4, 4)]
    [InlineData(1, 3, 1)]
    public async Task ExecuteAsync_PlanInProvinceWithoutData_SearchesWebForTheAskedDays(int? heardDays, int stateDays, int askedDays)
    {
        // STEP-01: Prepare a Hanoi trip of three days, what the read heard, and a web starter that records its words and days.
        var fixture = AgentTestData.Validator();
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Hà Nội", NumDays = 3, MealSlots = ["breakfast", "lunch", "dinner"] };
        context.ReadTrip = (null, (short?)heardDays);
        var before = context.State;
        string? query = null;
        short? days = null;
        context.WebStarter = (words, asked) => { query = words; days = asked; return Task.FromResult(new AgentWebResult("ok", [], null, 1, 0, 0, 0, 0, 1, 5)); };
        var tools = PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object);

        // STEP-02: Run get_recommendation for Da Nang with the province only in the call and the days in a state without province.
        var result = await tools.ExecuteAsync(context, Call(Input() with { Province = "Thành phố Đà Nẵng", State = before with { Province = null, NumDays = (short)stateDays } }),
            CancellationToken.None);

        // STEP-03: Assert the web search states the asked days and passes them on, and the trip stays as it was.
        result.GetProperty("status").GetString().Should().Be("province_without_data");
        query.Should().StartWith($"Lịch ăn uống {askedDays} ngày ở Thành phố Đà Nẵng");
        days.Should().Be((short)askedDays);
        context.State.Province.Should().Be("Hà Nội");
    }

    // TEST-191: A suggestion at a place the user named that holds no ANGI restaurant at all searches the web there, with the province, and the reply
    // opens by saying ANGI has no restaurant there; a place whose restaurants only miss the conditions keeps the plain nothing_found without a search.
    /// <summary>suggest_dish searches the web only for a named place with no ANGI restaurant inside.</summary>
    [Theory]
    [InlineData("Long Biên", true)]
    [InlineData("Cầu Giấy", false)]
    public async Task ExecuteAsync_SuggestAtPlaceWithoutRestaurants_SearchesTheWeb(string area, bool searched)
    {
        // STEP-01: Prepare restaurants only at Cau Giay, a map that places Long Bien about 10 km away, no dish matching anywhere, and a recording web starter.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221));
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<int>());
        var catalog = new Mock<IAgentCatalogRepository>();
        catalog.Setup(x => x.GetProvincesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(["Hà Nội"]);
        catalog.Setup(x => x.GetPublicPlacesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Enumerable.Range(0, 25)
            .Select(_ => new AgentCatalogPlace("Hà Nội", "1 Trần Thái Tông, P. Dịch Vọng, Cầu Giấy, Hà Nội", 21.03m, 105.79m)).ToArray());
        var map = new Mock<IPlaceSearchService>();
        map.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<decimal?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AgentPlaceCandidate("Long Biên", "Hà Nội, Việt Nam", "locality", 21.05m, 105.89m)]);
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(),
            Mock.Of<IAgentTelemetry>(), catalogSearch: catalog.Object, places: new AgentPlaceResolver(catalog.Object, map.Object));
        var context = AgentTestData.Context();
        context.State = new AgentState();
        string? query = null;
        context.WebStarter = (words, _) => { query = words; return Task.FromResult(new AgentWebResult("ok", [], null, 1, 0, 0, 0, 0, 1, 5)); };

        // STEP-02: Run tools.ExecuteAsync with a suggest_dish call at the place.
        var result = await tools.ExecuteAsync(context, SuggestCallIn(area), CancellationToken.None);

        // STEP-03: Assert the status, and the web search with its opening only for the place without restaurants.
        result.GetProperty("status").GetString().Should().Be("nothing_found");
        (context.WebTask is not null).Should().Be(searched);
        context.NoDataWeb.Should().Be(searched ? area : null);
        if (searched)
        {
            query.Should().Be("Món ngon nên ăn ở Long Biên, Hà Nội và quán nên thử.");
            result.GetProperty("webSearch").GetBoolean().Should().BeTrue();
            context.NoDataWebOpening.Should().Be("ANGI chưa có quán nào trong vòng 2 km quanh Long Biên, mình tìm tham khảo trên web cho bạn nè:");
        }
    }

    // TEST-192: Over a trip with a 1 km area, a suggestion with no place stays in that area, and when it finds nothing the result names the area searched
    // and how many matching dishes the whole province has; areaKind=province beside the trip's province searches the whole province with no circle.
    /// <summary>suggest_dish reports the trip area it searched and covers the whole province only when the model asks for it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_SuggestDishOverTripArea_ReportsAreaOrSearchesProvince(bool wholeProvince)
    {
        // STEP-01: Create fixture where the trip's circle holds nothing and the province holds dish 221, and capture every filter.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221));
        var filters = new List<DishCandidateFilter>();
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(Capture.In(filters), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DishCandidateFilter filter, int _, CancellationToken _) => filter.Area is null ? new[] { 221 } : Array.Empty<int>());
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Hà Nội", OriginMode = "pinned", OriginLatitude = 21.01m, OriginLongitude = 105.82m, OriginLabel = "Đống Đa",
            RadiusKm = 1m, NamedAreaLabel = "Đống Đa" };

        // STEP-02: Run suggest_dish with no place, or with the trip's province read as areaKind=province.
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [],
            Province: wholeProvince ? "Hà Nội" : null, AreaKind: wholeProvince ? "province" : null), AgentJson.Options));
        var result = await PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object).ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert the whole province was searched without a circle, or the empty result names the trip area and the province count.
        if (wholeProvince)
        {
            filters.Should().OnlyContain(filter => filter.Area == null);
            result.GetProperty("status").GetString().Should().Be("suggested");
        }
        else
        {
            filters.First().Area.Should().NotBeNull();
            result.GetProperty("status").GetString().Should().Be("nothing_found");
            result.GetProperty("searchedTripArea").GetString().Should().Be("1 km quanh Đống Đa");
            result.GetProperty("matchesInProvince").GetInt32().Should().Be(1);
        }
    }

    // TEST-193: A ranking question ("món cộng đồng thích", sortBy=likes) is one list in likes order, with no taste group on top and no AI group,
    // even with ten dishes asked and mixed=false sent by the model.
    /// <summary>suggest_dish with sortBy=likes returns a single community list.</summary>
    [Fact]
    public async Task ExecuteAsync_SuggestDishByLikes_ReturnsOneCommunityList()
    {
        // STEP-01: Create fixture with two dishes and a trip in Hà Nội.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(221), AgentTestData.Dish(222));
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 221, 222 });
        var context = AgentTestData.Context();
        context.State = new AgentState { Province = "Hà Nội" };

        // STEP-02: Run suggest_dish with sortBy=likes and ten dishes.
        var call = new AgentToolCall("s", "suggest_dish", JsonSerializer.SerializeToElement(new AgentSuggestionInput(TagIds: [], ExcludeTagIds: [], TasteTargets: [],
            Count: 10, SortBy: "likes"), AgentJson.Options));
        var result = await PlaceTools(fixture.Dishes.Object, fixture.Tags.Object, fixture.Routes.Object).ExecuteAsync(context, call, CancellationToken.None);

        // STEP-03: Assert one community list, no mixed groups and no AI group wanted.
        result.GetProperty("basis").GetString().Should().NotBe("mixed");
        result.GetProperty("aiDishesWanted").ValueKind.Should().Be(JsonValueKind.Null);
        result.GetProperty("dishes").EnumerateArray().Should().NotBeEmpty().And.OnlyContain(dish => dish.GetProperty("basis").GetString() == AgentSuggestionBasis.Community);
    }

    // TEST-194: A day or meal answer split over two messages ("bữa sáng", then "ngày 1" after "ngày nào?") counts as the user's words when each piece of the
    // quote, two words or more, stands whole in one message; a piece of one word, or words the user never wrote, does not count.
    /// <summary>OfferedQuoted accepts a quote joined from the previous and the current message.</summary>
    [Fact]
    public void OfferedQuoted_QuoteSplitOverTwoMessages_Counts()
    {
        // STEP-01: Prepare a context whose previous message names the meal and whose current message names the day.
        var context = new AgentContext
        {
            ConversationId = 1, UserId = 1, State = new AgentState(),
            Request = new ANGI.Application.DTOs.Agent.SendAgentMessageRequestDto { ClientMessageId = 1, ExpectedConversationVersion = 1, Content = "ngày 1" }
        };
        context.History.Add(new("user", "thêm đồ uống vào bữa sáng"));

        // STEP-02: Assert the joined quote counts, while a one-word piece or unwritten words do not.
        AgentToolExecutor.OfferedQuoted(context, "bữa sáng ngày 1").Should().BeTrue();
        AgentToolExecutor.OfferedQuoted(context, "ngày 1").Should().BeTrue();
        AgentToolExecutor.OfferedQuoted(context, "bữa sáng 1").Should().BeFalse();
        AgentToolExecutor.OfferedQuoted(context, "bữa tối ngày 1").Should().BeFalse();
    }

    // TEST-195: A side kind (drinks) newly sent on a whole-trip ranking is sent back once with the way to add it to one meal, and the trip keeps its tags;
    // the same call sent again runs, for a user who does want every meal that kind.
    /// <summary>get_recommendation scope=full with a drink tag is refused once, then runs.</summary>
    [Fact]
    public async Task ExecuteAsync_SideKindOnWholePlan_IsSentBackOnce()
    {
        // STEP-01: Prepare fixture with the production tags and a one-day lunch trip.
        var fixture = AgentTestData.Validator(ProdDishes);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 5 });
        var context = AgentTestData.Context();
        context.State = context.State with { MealSlots = ["lunch"] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Run the whole-trip ranking with the drink tag, then the same call again.
        var first = await tools.ExecuteAsync(context, Call(Input() with { TagIds = [ProdTags.Drink.Id] }), CancellationToken.None);
        var tagsAfterRefusal = context.State.TagIds;
        var second = await tools.ExecuteAsync(context, Call(Input() with { TagIds = [ProdTags.Drink.Id] }), CancellationToken.None);

        // STEP-03: Assert the first call is sent back naming edit_plan with the trip's tags untouched, and the second runs.
        first.GetProperty("status").GetString().Should().Be("invalid_arguments");
        System.Text.RegularExpressions.Regex.Unescape(first.GetRawText()).Should().Contain("edit_plan op add");
        tagsAfterRefusal.Should().NotContain(ProdTags.Drink.Id);
        second.TryGetProperty("status", out _).Should().BeFalse();
    }

    // TEST-196: A plan in a named place whose meals are emptied by a side kind the trip asks for is not refused as a place with too few restaurants:
    // the restaurant count is no reason when the kind is what is missing.
    /// <summary>A drink-only trip with no drink for a meal gets no "ANGI mới có N quán" refusal.</summary>
    [Fact]
    public async Task ExecuteAsync_SideKindEmptiesNamedPlace_IsNotRefusedAsShortPlace()
    {
        // STEP-01: Prepare a trip already holding the drink tag in a named place where no meal finds a dish.
        var fixture = AgentTestData.Validator(ProdDishes);
        fixture.Tags.Setup(x => x.GetTagsAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(ProdTags.All);
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<int>());
        var context = AgentTestData.Context();
        context.State = context.State with { NumDays = 1, MealSlots = ["breakfast", "lunch"], TagIds = [ProdTags.Drink.Id], DayAreas = [new(1, "Đống Đa", 16.05m, 108.2m, 1m)] };
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(), new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Run the whole-trip ranking.
        var result = await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);

        // STEP-03: Assert no place refusal and no web search.
        result.TryGetProperty("status", out var status).Should().BeTrue();
        status.GetString().Should().NotBe("place_too_few_restaurants");
        context.PlanRefusal.Should().BeNull();
        context.WebTask.Should().BeNull();
    }

    // TEST-197: A place refusal states the days the read step heard in this message, even when the model's call state still carries the trip's earlier
    // duration ("lập lịch 1 ngày ở Sơn Tây" over a 3-day trip, call state numDays 3).
    /// <summary>The refusal says one day when the read step heard one day.</summary>
    [Fact]
    public async Task ExecuteAsync_ShortPlaceWithStaleCallDays_StatesTheHeardDays()
    {
        // STEP-01: A three-day trip in a place with no breakfast; the read step heard one day, the call state keeps three.
        var (tools, _, context) = WideningScenario(filter => filter.CompatibleMealTimeCode == "lunch" ? [2] : []);
        var stale = context.State with { NumDays = 3, MealSlots = ["breakfast", "lunch"] };
        context.State = context.State with { NumDays = 3, MealSlots = ["breakfast", "lunch"], DayAreas = [new(1, "Sơn Tây", 16.05m, 108.2m, 3m)] };
        context.ReadTrip = (null, 1);

        // STEP-02: Run the plan call with the stale three-day state.
        var result = await tools.ExecuteAsync(context, Call(Input() with { State = stale }), CancellationToken.None);

        // STEP-03: Assert the refusal says one day.
        result.GetProperty("status").GetString().Should().Be("place_too_few_restaurants");
        context.PlanRefusal.Should().Contain("lập lịch 1 ngày").And.NotContain("3 ngày");
    }

    // TEST-198: A whole new plan drops the earlier plan's places unless the read step heard that same place in this message ("lập lịch 3 ngày ở Đống Đa"
    // over a Đống Đa trip with no locate_places this turn): the place stays; with no place heard it goes as before.
    /// <summary>newPlan keeps the trip's place only when the message names it again.</summary>
    [Theory]
    [InlineData("Đống Đa", true)]
    [InlineData(null, false)]
    public async Task ExecuteAsync_NewPlanNamingTheTripPlace_KeepsIt(string? heard, bool kept)
    {
        // STEP-01: Prepare a trip with a day place and the place the read step heard.
        var fixture = AgentTestData.Validator(AgentTestData.Dish(1));
        fixture.Dishes.Setup(x => x.GetCandidateIdsAsync(It.IsAny<DishCandidateFilter>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { 1 });
        var context = AgentTestData.Context();
        context.State = context.State with { DayAreas = [new(1, "Đống Đa", 16.05m, 108.2m, 5m)] };
        context.ReadPlace = heard;
        var tools = new AgentToolExecutor(fixture.Dishes.Object, fixture.Tags.Object, Mock.Of<IRecommendationService>(), new(),
            new(fixture.Routes.Object), new(), Mock.Of<IAgentTelemetry>());

        // STEP-02: Run a whole new plan without locate_places.
        await tools.ExecuteAsync(context, Call(Input() with { NewPlan = true }), CancellationToken.None);

        // STEP-03: Assert the day place is kept only when it was heard again.
        (context.State.DayAreas is { Length: > 0 }).Should().Be(kept);
    }

    // TEST-199: Adding a dish the named day already holds ("thêm Bún cá cay vào ngày 1" with it on day 1's dinner) changes nothing and says where it is,
    // instead of a filter reason that does not apply; a dish the day does not hold is added as before.
    /// <summary>edit_plan add of a dish already on that day returns already_in_plan with its meal.</summary>
    [Theory]
    [InlineData(3, "already_in_plan")]
    [InlineData(6, "ready")]
    public async Task Add_DishAlreadyOnThatDay_SaysWhereItIs(int dishId, string status)
    {
        // STEP-01: Prepare a three-day plan whose day 1 dinner is dish 3, and a message naming day 1.
        var (tools, context) = Setup();
        context.State = context.State with { NumDays = 3 };
        context.Request.Content = "thêm món này vào ngày 1";

        // STEP-02: Add the dish on day 1.
        var result = await tools.ExecuteAsync(context, Call(new AgentEditOp("add", DayNumber: 1, DishId: dishId, PlaceQuote: "ngày 1")), CancellationToken.None);

        // STEP-03: Assert a dish already on day 1 is reported at its meal with nothing changed, and another dish is added.
        var got = result.GetProperty("status").GetString() == "ready" ? "ready" : result.GetProperty("results")[0].GetProperty("status").GetString();
        got.Should().Be(status);
        if (status == "already_in_plan")
        {
            result.GetProperty("results")[0].GetProperty("mealSlot").GetString().Should().Be("dinner");
            context.PreparedChanges.Should().BeNull();
        }
    }

    // TEST-200: sortBy=taste takes a plan ordered by community likes back to the user's taste; a ranking with no sortBy still keeps the likes order.
    /// <summary>"Sửa lịch hợp khẩu vị" after a likes plan drops PlanSortBy only through sortBy=taste.</summary>
    [Fact]
    public async Task ExecuteAsync_PlanSortByTaste_DropsLikes()
    {
        // STEP-01: Plan what the community likes.
        var (_, context, tools, _) = await PlanWish(null, null);
        context.FirstRecommendation = null;
        await tools.ExecuteAsync(context, Call(Input() with { SortBy = "likes", NewPlan = true }), CancellationToken.None);

        // STEP-02: Replan without sortBy and assert likes stays.
        context.FirstRecommendation = null;
        await tools.ExecuteAsync(context, Call(Input()), CancellationToken.None);
        context.State.PlanSortBy.Should().Be("likes");

        // STEP-03: Replan with sortBy=taste and assert the plan follows taste again.
        context.FirstRecommendation = null;
        await tools.ExecuteAsync(context, Call(Input() with { SortBy = "taste" }), CancellationToken.None);
        context.State.PlanSortBy.Should().BeNull();
    }
}
