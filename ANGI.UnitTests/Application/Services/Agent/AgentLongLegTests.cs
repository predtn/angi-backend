using ANGI.Application.Common.Models.Agent;
using ANGI.Application.Services.Agent;
using FluentAssertions;

namespace ANGI.UnitTests.Application.Services.Agent;

/// <summary>
/// Checks the long-leg guard (conversation 168): a draft that swaps one meal of a day the backend arranged close together for a dish about 25 km away
/// is caught, while a day the backend could not arrange closer, or did not arrange this turn, is left alone.
/// </summary>
public sealed class AgentLongLegTests
{
    // Hoài Đức (Phở Thúy area) and Sơn Tây (Đường Lâm), about 25 km apart; a second Hoài Đức point about 1 km away.
    private const decimal HoaiDucLat = 21.0250m, HoaiDucLng = 105.7100m, HoaiDuc2Lat = 21.0300m, HoaiDuc2Lng = 105.7180m;
    private const decimal SonTayLat = 21.1400m, SonTayLng = 105.5000m;

    private static AgentItem Item(string meal, int dishId, string name, decimal lat, decimal lng) =>
        new($"1-{meal}", null, 1, meal, 0, dishId, DishName: name, Latitude: lat, Longitude: lng);

    // TEST-01: Hoài Đức → Sơn Tây → Hoài Đức on a day arranged with 1–4 km legs reports both long legs with names and km.
    [Fact]
    public void LongLegs_ReportsZigzagOnArrangedDay()
    {
        var items = new[]
        {
            Item("breakfast", 122, "Phở Bò Tái Lăn", HoaiDucLat, HoaiDucLng),
            Item("lunch", 802, "Chả ốc hấp lá bưởi", SonTayLat, SonTayLng),
            Item("dinner", 19, "Tiết Canh Dê", HoaiDuc2Lat, HoaiDuc2Lng)
        };

        var legs = AgentOrchestrator.LongLegs(items, new Dictionary<short, double> { [1] = 4.4 });

        legs.Should().HaveCount(2);
        legs[0].Should().StartWith("Ngày 1: từ bữa sáng (Phở Bò Tái Lăn) tới bữa trưa (Chả ốc hấp lá bưởi) cách khoảng").And.EndWith("km.");
        legs[1].Should().Contain("bữa trưa (Chả ốc hấp lá bưởi) tới bữa tối (Tiết Canh Dê)");
    }

    // TEST-02: The same draft passes when the backend's own arrangement already had a leg that long (no closer dish existed).
    [Fact]
    public void LongLegs_AllowsLegNoLongerThanArrangement()
    {
        var items = new[]
        {
            Item("breakfast", 122, "Phở Bò Tái Lăn", HoaiDucLat, HoaiDucLng),
            Item("lunch", 802, "Chả ốc hấp lá bưởi", SonTayLat, SonTayLng)
        };

        AgentOrchestrator.LongLegs(items, new Dictionary<short, double> { [1] = 30 }).Should().BeEmpty();
    }

    // TEST-03: A day the backend did not arrange this turn (an edit the user asked for) is never checked.
    [Fact]
    public void LongLegs_IgnoresDaysNotArrangedThisTurn()
    {
        var items = new[]
        {
            Item("breakfast", 122, "Phở Bò Tái Lăn", HoaiDucLat, HoaiDucLng),
            Item("lunch", 802, "Chả ốc hấp lá bưởi", SonTayLat, SonTayLng)
        };

        AgentOrchestrator.LongLegs(items, new Dictionary<short, double>()).Should().BeEmpty();
    }

    // TEST-05: Conversation 173: the refetch arranged lunch 8 km from Sơn Tây, the draft kept the old lunch in Hoài Đức about 25 km away; it is caught.
    // The same draft passes when the arrangement itself started that far, or when the day has no named place.
    [Fact]
    public void FarStarts_DraftFartherThanArrangement_IsReported()
    {
        var items = new[] { Item("lunch", 18, "Nem nướng", HoaiDucLat, HoaiDucLng), Item("dinner", 19, "Ốc", HoaiDuc2Lat, HoaiDuc2Lng) };
        (double, double)? sonTay = ((double)SonTayLat, (double)SonTayLng);

        AgentOrchestrator.FarStarts(items, new Dictionary<short, double> { [1] = 8.2 }, _ => sonTay).Should().ContainSingle()
            .Which.Should().StartWith("Ngày 1: bữa trưa (Nem nướng) cách nơi người dùng chọn khoảng");
        AgentOrchestrator.FarStarts(items, new Dictionary<short, double> { [1] = 26 }, _ => sonTay).Should().BeEmpty();
        AgentOrchestrator.FarStarts(items, new Dictionary<short, double> { [1] = 8.2 }, _ => null).Should().BeEmpty();
    }

    // TEST-06: Conversation 175: breakfast was taken out of mealSlots and day 1 arranged again; the old breakfast row copied into the draft is dropped,
    // while a breakfast the model newly chose, a meal still listed, or a day not arranged this turn stays.
    [Fact]
    public void LeftoverRows_DropsOnlyOldRowsOfRemovedMeal()
    {
        var oldBreakfast = Item("breakfast", 122, "Cơm Rang Dưa Bò", HoaiDucLat, HoaiDucLng);
        var oldLunch = Item("lunch", 18, "Nem nướng", HoaiDucLat, HoaiDucLng);
        var source = new AgentSnapshot(new AgentState { MealSlots = ["breakfast", "lunch", "dinner"] }, [oldBreakfast, oldLunch], []);
        var state = new AgentState { MealSlots = ["lunch", "dinner"] };
        var newLunch = Item("lunch", 172, "Cá Chép Om Dưa", SonTayLat, SonTayLng);

        AgentOrchestrator.LeftoverRows(source, state, [oldBreakfast, newLunch], [1]).Should().Equal(oldBreakfast);
        AgentOrchestrator.LeftoverRows(source, state, [oldBreakfast with { DishId = 999 }, newLunch], [1]).Should().BeEmpty();
        AgentOrchestrator.LeftoverRows(source, state, [oldBreakfast, oldLunch], []).Should().BeEmpty();
        AgentOrchestrator.LeftoverRows(source, source.State, [oldBreakfast, oldLunch], [1]).Should().BeEmpty();
    }

    // TEST-04: Close meals on an arranged day pass.
    [Fact]
    public void LongLegs_AllowsCloseMeals()
    {
        var items = new[]
        {
            Item("breakfast", 122, "Phở Bò Tái Lăn", HoaiDucLat, HoaiDucLng),
            Item("dinner", 19, "Tiết Canh Dê", HoaiDuc2Lat, HoaiDuc2Lng)
        };

        AgentOrchestrator.LongLegs(items, new Dictionary<short, double> { [1] = 1.1 }).Should().BeEmpty();
    }
}
