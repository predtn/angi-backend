using ANGI.Application.Common.Models.Agent;
using ANGI.Application.UseCases.Validators.Agent;
using FluentAssertions;

namespace ANGI.UnitTests.Application.UseCases.Validators.Agent;

/// <summary>Exercises every structured trip boundary before it can reach tools or the database.</summary>
public sealed class AgentStateValidatorTests
{
    // TEST-01: Several dishes named with no day or meal are one entry each, with or without a picked dishId, which the backend places on meals of their own;
    // the same dish twice still competes for one scope (conversations 11 and 12: "lập lịch có 2 món trên", "có cơm rang thập cẩm với cơm bò bát đá").
    /// <summary>Two picked dishes were refused as two requests for one scope, and the plan then left both out.</summary>
    [Theory]
    [InlineData(126, 127, true)]
    [InlineData(126, 126, false)]
    [InlineData(null, null, true)]
    public void Validate_PickedDishesWithoutMeal_AreOneEntryEach(int? first, int? second, bool valid)
    {
        // STEP-01: Prepare state.
        var state = new AgentState { NumDays = 3, MealRequests = [new(null, null, "Cơm Rang Thập Cẩm", "Phở Thúy", [], false, 66, first),
            new(null, null, "Cơm Rang Dưa Bò", "Phở Thúy", [], false, 66, second)] };

        // STEP-02: Assert new AgentStateValidator.
        new AgentStateValidator().Validate(state).IsValid.Should().Be(valid);
        // A picked dish with its restaurant id but no restaurant name is valid: the dish names its restaurant.
        new AgentStateValidator().Validate(state with { MealRequests = [new(3, "dinner", "Cơm thố sườn nướng", null, [], false, 149, 990)] }).IsValid.Should().BeTrue();
        // The same name twice, or a request without any name beside a named one, is still one scope asked twice.
        new AgentStateValidator().Validate(state with { MealRequests = [new(null, null, "Phở", null, []), new(null, null, "phở", null, [])] }).IsValid.Should().BeFalse();
        new AgentStateValidator().Validate(state with { MealRequests = [new(null, null, "Phở", null, []), new(null, null, null, null, [1])] }).IsValid.Should().BeFalse();
    }

    // TEST-02: Reject invalid trip fields, monetary precision, lists, focus and coordinate combinations.
    /// <summary>Verifies all invalid structured-state equivalence classes.</summary>
    [Theory]
    [InlineData("schema")][InlineData("province-empty")][InlineData("province-long")][InlineData("days-zero")][InlineData("days-large")]
    [InlineData("title-null")][InlineData("title-empty")][InlineData("title-long")][InlineData("budget-negative")][InlineData("budget-fraction")]
    [InlineData("budget-large")][InlineData("price-negative")][InlineData("price-fraction")][InlineData("price-large")]
    [InlineData("tags-null")][InlineData("tags-zero")][InlineData("tags-duplicate")][InlineData("tags-large")]
    [InlineData("exclude-null")][InlineData("exclude-negative")][InlineData("exclude-duplicate")][InlineData("exclude-large")]
    [InlineData("origin-null")][InlineData("origin-invalid")][InlineData("latitude-low")][InlineData("latitude-high")]
    [InlineData("longitude-low")][InlineData("longitude-high")][InlineData("origin-half")][InlineData("pinned-empty")]
    [InlineData("none-coordinates")][InlineData("label-long")][InlineData("radius-low")][InlineData("radius-high")][InlineData("radius-no-origin")]
    [InlineData("note-long")][InlineData("question-long")][InlineData("focus-zero")][InlineData("focus-large")][InlineData("meal-invalid")]
    [InlineData("meal-without-day")][InlineData("date-overflow")]
    public void Validate_InvalidFields_Fails(string area)
    {
        // STEP-01: Create baseline as AgentState and derive state from the expected value.
        var baseline = new AgentState { NumDays = 2 };
        var state = area switch
        {
            "schema" => baseline with { SchemaVersion = 2 }, "province-empty" => baseline with { Province = " " },
            "province-long" => baseline with { Province = new('x', 101) }, "days-zero" => baseline with { NumDays = 0 },
            "days-large" => baseline with { NumDays = 8 }, "title-null" => baseline with { Title = null! },
            "title-empty" => baseline with { Title = " " }, "title-long" => baseline with { Title = new('x', 201) },
            "budget-negative" => baseline with { BudgetAmount = -1 }, "budget-fraction" => baseline with { BudgetAmount = 0.5m },
            "budget-large" => baseline with { BudgetAmount = AgentStateValidator.MaxMoney + 1 },
            "price-negative" => baseline with { MaxPricePerMeal = -1 }, "price-fraction" => baseline with { MaxPricePerMeal = 0.5m },
            "price-large" => baseline with { MaxPricePerMeal = AgentStateValidator.MaxMoney + 1 },
            "tags-null" => baseline with { TagIds = null! }, "tags-zero" => baseline with { TagIds = [0] },
            "tags-duplicate" => baseline with { TagIds = [1, 1] }, "tags-large" => baseline with { TagIds = Enumerable.Range(1, 101).Select(x => (short)x).ToArray() },
            "exclude-null" => baseline with { ExcludeTagIds = null! }, "exclude-negative" => baseline with { ExcludeTagIds = [-1] },
            "exclude-duplicate" => baseline with { ExcludeTagIds = [1, 1] }, "exclude-large" => baseline with { ExcludeTagIds = Enumerable.Range(1, 101).Select(x => (short)x).ToArray() },
            "origin-null" => baseline with { OriginMode = null! }, "origin-invalid" => baseline with { OriginMode = "auto" },
            "latitude-low" => baseline with { OriginMode = "gps", OriginLatitude = -90.1m, OriginLongitude = 0 },
            "latitude-high" => baseline with { OriginMode = "gps", OriginLatitude = 90.1m, OriginLongitude = 0 },
            "longitude-low" => baseline with { OriginMode = "gps", OriginLatitude = 0, OriginLongitude = -180.1m },
            "longitude-high" => baseline with { OriginMode = "gps", OriginLatitude = 0, OriginLongitude = 180.1m },
            "origin-half" => baseline with { OriginMode = "gps", OriginLatitude = 0 }, "pinned-empty" => baseline with { OriginMode = "pinned" },
            "none-coordinates" => baseline with { OriginLatitude = 0, OriginLongitude = 0 }, "label-long" => baseline with { OriginLabel = new('x', 201) },
            "radius-low" => baseline with { RadiusKm = 0 }, "radius-high" => baseline with { RadiusKm = 51 }, "radius-no-origin" => baseline with { RadiusKm = 10 },
            "note-long" => baseline with { Note = new('x', 501) }, "question-long" => baseline with { PendingQuestion = new('x', 1001) },
            "focus-zero" => baseline with { FocusDay = 0 }, "focus-large" => baseline with { FocusDay = 3 },
            "meal-invalid" => baseline with { FocusDay = 1, FocusMeal = "brunch" }, "meal-without-day" => baseline with { FocusMeal = "lunch" },
            _ => baseline with { StartDate = DateOnly.MaxValue }
        };
        // STEP-02: Assert the validator.Validate().IsValid is false.
        new AgentStateValidator().Validate(state).IsValid.Should().BeFalse(area);
    }

    // TEST-03: Accept inclusive trip, coordinate and monetary limits plus incomplete clarification state.
    /// <summary>Verifies legitimate minimum and maximum values remain usable.</summary>
    [Theory]
    [InlineData(1, -90, -180, 1)][InlineData(7, 90, 180, 50)]
    public void Validate_InclusiveBounds_Succeeds(short days, decimal latitude, decimal longitude, decimal radius)
    {
        // STEP-01: Create state as AgentState.
        var state = new AgentState { NumDays = days, Province = new('x', 100), Title = new('x', 200),
            BudgetAmount = AgentStateValidator.MaxMoney, MaxPricePerMeal = 0, OriginMode = "pinned", OriginLatitude = latitude,
            OriginLongitude = longitude, RadiusKm = radius, OriginLabel = new('x', 200), Note = new('x', 500),
            PendingQuestion = new('x', 1000), FocusDay = days, FocusMeal = "late_night" };
        // STEP-02: Assert the validator.Validate().IsValid is true.
        new AgentStateValidator().Validate(state).IsValid.Should().BeTrue();
        new AgentStateValidator().Validate(new AgentState()).IsValid.Should().BeTrue();
    }

    // TEST-04: Day places must fit the trip and the map; covers a valid one, day 0, a day past the trip, duplicates, blank and long labels, bad coordinates and radius limits.
    /// <summary>Ensures a client or stored state can never carry an impossible day place into the search.</summary>
    [Theory]
    [InlineData(1, "Hoàn Kiếm", 21, 105, 3, true)]
    [InlineData(2, "Hoàn Kiếm", -90, -180, 1, true)]
    [InlineData(2, "Hoàn Kiếm", 90, 180, 50, true)]
    [InlineData(0, "Hoàn Kiếm", 21, 105, 3, false)]
    [InlineData(3, "Hoàn Kiếm", 21, 105, 3, false)]
    [InlineData(1, " ", 21, 105, 3, false)]
    [InlineData(1, "Hoàn Kiếm", 91, 105, 3, false)]
    [InlineData(1, "Hoàn Kiếm", 21, 181, 3, false)]
    [InlineData(1, "Hoàn Kiếm", 21, 105, 0, false)]
    [InlineData(1, "Hoàn Kiếm", 21, 105, 51, false)]
    public void Validate_DayAreas_FollowTripAndMapLimits(int day, string label, int latitude, int longitude, int radius, bool valid)
    {
        // STEP-01: Create state as AgentState.
        var state = new AgentState { NumDays = 2, DayAreas = [new((short)day, label, latitude, longitude, radius)] };

        // STEP-02: Assert the validator.Validate().IsValid is valid.
        new AgentStateValidator().Validate(state).IsValid.Should().Be(valid);
    }

    // TEST-05: One place per day, and a label longer than the limit is refused.
    /// <summary>Ensures duplicated days and oversized labels are rejected like every other backend-owned list.</summary>
    [Fact]
    public void Validate_DayAreas_RejectDuplicatesAndLongLabels()
    {
        // STEP-01: Create area as AgentDayArea.
        var area = new AgentDayArea(1, "Hoàn Kiếm", 21m, 105m, 3m);

        // STEP-02: Assert the validator.Validate().IsValid is false and the validator.Validate().IsValid is true.
        new AgentStateValidator().Validate(new AgentState { NumDays = 2, DayAreas = [area, area] }).IsValid.Should().BeFalse();
        new AgentStateValidator().Validate(new AgentState { NumDays = 2, DayAreas = [area with { Label = new('x', 201) }] }).IsValid.Should().BeFalse();
        new AgentStateValidator().Validate(new AgentState { NumDays = 2, DayAreas = [area with { Label = new('x', 200) }] }).IsValid.Should().BeTrue();
    }

    // TEST-06: Two dish requests on one meal are refused with a message that names the cause and points to fromOffered; different dishes with no day or meal are one entry each (the backend places each on its own meal); the same dishes on their own meals pass.
    /// <summary>Conversations 558 and 560: ten trip-wide dishes got the general message, and the model guessed the wrong fix three times.</summary>
    [Fact]
    public void Validate_MealRequests_OneEntryPerScope()
    {
        // STEP-01: Create a state with two dishes on one meal, the same dishes for the whole trip, and the same dishes on their own meals.
        var shared = new AgentState { NumDays = 2, MealRequests = [new(1, "lunch", "Món A", null, []), new(1, "lunch", "Món B", null, [])] };
        var wide = shared with { MealRequests = [new(null, null, "Món A", null, []), new(null, null, "Món B", null, [])] };
        var placed = shared with { MealRequests = [new(1, "breakfast", "Món A", null, []), new(1, "lunch", "Món B", null, [])] };

        // STEP-02: Assert the shared meal fails with the scope message only, and the whole-trip and placed ones pass.
        new AgentStateValidator().Validate(shared).Errors.Should().ContainSingle().Which.ErrorMessage.Should().Contain("fromOffered");
        new AgentStateValidator().Validate(wide).IsValid.Should().BeTrue("different dishes with no day or meal are one entry each, placed on meals of their own");
        new AgentStateValidator().Validate(placed).IsValid.Should().BeTrue();
    }

    // TEST-07: New trips stop at 7 days; a roadmap stored longer may keep its length or shrink, never grow.
    /// <summary>Roadmaps created under the earlier 100-day limit stay editable without letting any trip get longer.</summary>
    [Theory]
    [InlineData(7, null, true)]
    [InlineData(8, null, false)]
    [InlineData(8, 5, false)]
    [InlineData(10, 10, true)]
    [InlineData(8, 10, true)]
    [InlineData(11, 10, false)]
    [InlineData(100, 100, true)]
    public void Validate_NumDays_FollowsTheRoadmapBeingEdited(short days, int? roadmapDays, bool valid) =>
        new AgentStateValidator(roadmapDays).Validate(new AgentState { NumDays = days }).IsValid.Should().Be(valid);
}
