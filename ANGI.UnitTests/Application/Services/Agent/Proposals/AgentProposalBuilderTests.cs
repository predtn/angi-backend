using ANGI.Application.Common.Exceptions;
using ANGI.Application.Common.Models.Agent;
using ANGI.Application.Services.Agent.Proposals;
using FluentAssertions;

namespace ANGI.UnitTests.Application.Services.Agent.Proposals;

/// <summary>Verifies deterministic source identity, delta operations and scope preservation.</summary>
public sealed class AgentProposalBuilderTests
{
    // TEST-01: A meal with no day is refused with a message naming the whole-trip scope to use instead.
    /// <summary>Fixes the repair of "Bỏ bữa trưa toàn chuyến" repeating {mealSlot:lunch} until the turn failed with 503 (AG-29).</summary>
    [Fact]
    public void ValidateScope_MealWithoutDay_NamesWholeTripScope()
    {
        // STEP-01: Get context from AgentTestData.Context.
        var context = AgentTestData.Context();

        // STEP-02: Assert the meal-only scope throws with the guidance and the whole-trip scope passes.
        FluentActions.Invoking(() => AgentProposalBuilder.ValidateScope(context, new AgentScope(null, "lunch")))
            .Should().Throw<ConflictException>().WithMessage("*để scope trống (cả chuyến)*");
        FluentActions.Invoking(() => AgentProposalBuilder.ValidateScope(context, new AgentScope())).Should().NotThrow();
    }

    // TEST-02: A new plan whose item keys are blank, repeated or too long still builds, each item getting its own usable key.
    /// <summary>Stops the "Khóa món bị trùng" refusal that ended first-message plans with 503 (Round 3, AG-14/AG-20).</summary>
    [Fact]
    public void Build_NewPlanWithUnusableKeys_GivesEachItemItsOwnKey()
    {
        // STEP-01: Build a new plan whose items carry a blank, a repeated and an over-long key.
        var context = AgentTestData.Context();
        var output = new AgentOutput { Action = "create_proposal", Reply = "Selection", Items =
            [AgentTestData.Item(1, "", 1, "breakfast"), AgentTestData.Item(2, "", 1, "lunch"), AgentTestData.Item(3, "k", 2, "breakfast"),
             AgentTestData.Item(4, "k", 2, "lunch"), AgentTestData.Item(5, new string('x', 101), 2, "dinner")] };

        var result = new AgentProposalBuilder().Build(context, output);

        // STEP-02: Assert every item is kept with a distinct, non-blank key of at most 100 characters.
        result.Items.Should().HaveCount(5);
        result.Items.Select(item => item.ItemKey).Should().OnlyHaveUniqueItems().And.OnlyContain(key => !string.IsNullOrWhiteSpace(key) && key.Length <= 100);
    }

    // TEST-03: With no plan yet, a first draft of one meal of a longer trip is sent back for the whole trip; a whole-trip first draft builds.
    /// <summary>A three-day trip is never shown as a plan of one lunch.</summary>
    [Fact]
    public void Build_FirstDraftOfOneMeal_IsSentBackForTheWholeTrip()
    {
        // STEP-01: A two-day trip with no plan.
        var context = AgentTestData.Context();

        // STEP-02: Assert a one-meal first draft is refused and a whole-trip one builds.
        FluentActions.Invoking(() => new AgentProposalBuilder().Build(context, new AgentOutput { Action = "create_proposal", Reply = "Selection",
                Scope = new(1, "lunch"), Items = [AgentTestData.Item(1, "a", 1, "lunch")] }))
            .Should().Throw<ConflictException>().WithMessage("*cả chuyến*");
        new AgentProposalBuilder().Build(context, new AgentOutput { Action = "create_proposal", Reply = "Selection",
            Items = [AgentTestData.Item(1, "a", 1, "lunch"), AgentTestData.Item(2, "b", 2, "lunch")] }).Items.Should().HaveCount(2);
    }

    // TEST-04: The draft add_dishes prepares (one "add" change per placed dish, with a blank key) keeps every dish of the plan: the new dish joins the meal.
    /// <summary>"Thêm cơm thố vào ngày 3" adds to lunch; an add change never takes a kept dish's place.</summary>
    [Fact]
    public void Build_PreparedAddition_KeepsEveryDishAndAddsTheNewOne()
    {
        // STEP-01: A plan with lunch dish 1 and dinner dish 2 on day 1, and the patch the orchestrator makes from add_dishes: dish 5 at lunch.
        var lunch = AgentTestData.Item(1, "l1", 1, "lunch") with { SourceItemId = 10 };
        var dinner = AgentTestData.Item(2, "d1", 1, "dinner") with { SourceItemId = 11 };
        var context = AgentTestData.Context(AgentTestData.Snapshot(lunch, dinner));
        context.ProposalVersion = 1;
        var patch = new AgentOutput { Action = "patch_proposal", Reply = "Selection", BaseProposalVersion = 1, Scope = new(),
            Changes = [new("add", null, new AgentItem("", null, 1, "lunch", 1, 5))] };

        // STEP-02: Build it.
        var result = new AgentProposalBuilder().Build(context, patch);

        // STEP-03: Assert both kept dishes stay and dish 5 is added at lunch.
        result.Items.Select(item => item.DishId).Should().BeEquivalentTo(new[] { 1, 2, 5 });
        result.Items.Where(item => item.MealSlot == "lunch").Select(item => item.DishId).Should().BeEquivalentTo(new[] { 1, 5 });
    }

    // TEST-05: A trip made shorter this turn drops the dishes of the days it no longer has instead of keeping them outside the scope ("lập lịch 1 ngày ở Sơn Tây"
    // over a 3-day plan), so the draft passes the day-number check.
    /// <summary>A shorter trip drops the dishes of its removed days so the draft passes the day-number check.</summary>
    [Fact]
    public void Build_ShorterTripOverSource_DropsTheDaysItNoLongerHas()
    {
        // STEP-01: Prepare a 3-day source and a state cut to one day.
        var context = AgentTestData.Context(AgentTestData.Snapshot(AgentTestData.Item(1, "d1", 1), AgentTestData.Item(2, "d2", 2), AgentTestData.Item(3, "d3", 3)));
        context.State = context.State with { NumDays = 1 };

        // STEP-02: Build the one-day draft.
        var result = new AgentProposalBuilder().Build(context, new AgentOutput { Action = "create_proposal", Reply = "Sơn Tây",
            Scope = new(1), Items = [AgentTestData.Item(4, "new", 1)] });
        // A whole-trip draft that still carries dishes for the dropped days keeps only the days the trip has.
        var whole = new AgentProposalBuilder().Build(context, new AgentOutput { Action = "create_proposal", Reply = "Sơn Tây",
            Items = [AgentTestData.Item(5, "n1", 1), AgentTestData.Item(6, "n2", 2), AgentTestData.Item(7, "n3", 3)] });

        // STEP-03: Assert only day 1 is left, with the new dish.
        result.Items.Should().ContainSingle().Which.Should().Match<AgentItem>(item => item.DayNumber == 1 && item.DishId == 4);
        whole.Items.Should().ContainSingle().Which.Should().Match<AgentItem>(item => item.DayNumber == 1 && item.DishId == 5);
    }

    // TEST-06: A complete selection over a source roadmap merges into its scope, keeps items outside the scope and retains stable item keys.
    /// <summary>Ensures a scoped rebuild changes only its scope and keeps item identities stable for later edits.</summary>
    [Fact]
    public void Build_CompleteSelectionOverSource_MergesScopeAndRetainsStableKeys()
    {
        // STEP-01: Derive outside from a copy of AgentTestData.Item(), derive changed from a copy of AgentTestData.Item(), get side from AgentTestData.Item and 3 more.
        var outside = AgentTestData.Item() with { SourceItemId = 10 };
        var changed = AgentTestData.Item(2, "existing-lunch", 2) with { SourceItemId = 20 };
        var side = AgentTestData.Item(3, "outside-dinner", 2, "dinner");
        var context = AgentTestData.Context(AgentTestData.Snapshot(outside, changed, side));
        context.ProposalVersion = 3;

        var result = new AgentProposalBuilder().Build(context, new AgentOutput { Action = "create_proposal", Reply = "Selection",
            Scope = new(2, "lunch"), Items = [AgentTestData.Item(4, "model-new-key", 2)] });

        // STEP-02: Assert result.Items has 3 item(s), result.Items.Single(filtered) is outside, result.Items.Single(filtered) is side and 5 more.
        result.Items.Should().HaveCount(3);
        result.Items.Single(item => item.ItemKey == outside.ItemKey).Should().Be(outside);
        result.Items.Single(item => item.ItemKey == side.ItemKey).Should().Be(side);
        result.Items.Single(item => item.ItemKey == changed.ItemKey).DishId.Should().Be(4);
        result.Items.Single(item => item.ItemKey == changed.ItemKey).SourceItemId.Should().BeNull();
        result.Changes.Should().ContainSingle().Which.Type.Should().Be("replace");
        result.RetainedItems.Should().BeEquivalentTo(new[] { outside, side });
    }

    // TEST-07: A complete selection built on a stale base proposal version is rejected.
    /// <summary>Prevents a proposal built on an outdated version from overwriting newer changes.</summary>
    [Fact]
    public void Build_CompleteSelectionWithStaleBaseVersion_Rejects()
    {
        // STEP-01: Get context from AgentTestData.Context and set context.ProposalVersion to 3.
        var context = AgentTestData.Context(AgentTestData.Snapshot(AgentTestData.Item()));
        context.ProposalVersion = 3;
        // STEP-02: Wrap new AgentProposalBuilder().Build with context and AgentOutput { Action, Reply, BaseProposalVersion, ... } in act so its outcome can be asserted.
        var act = () => new AgentProposalBuilder().Build(context, new AgentOutput { Action = "create_proposal", Reply = "Selection",
            BaseProposalVersion = 2, Items = [AgentTestData.Item(2)] });

        // STEP-03: Assert act throws ConflictException and the thrown exception.ErrorCode is "PROPOSAL_VERSION_CONFLICT".
        act.Should().Throw<ConflictException>().Which.ErrorCode.Should().Be("PROPOSAL_VERSION_CONFLICT");
    }

    // TEST-08: A selected-item edit preserves the other rows and rejects a replacement wider than the selected item.
    /// <summary>Ensures editing one item cannot silently rewrite rows the user did not select.</summary>
    [Fact]
    public void Build_SelectedItemSnapshot_PreservesOtherRowsAndRejectsWiderReplacement()
    {
        // STEP-01: Get selected from AgentTestData.Item, derive side from a copy of AgentTestData.Item(), get context from AgentTestData.Context and 3 more.
        var selected = AgentTestData.Item();
        var side = AgentTestData.Item(2, "side") with { SortOrder = 1 };
        var context = AgentTestData.Context(AgentTestData.Snapshot(selected, side));
        context.Request.SelectedItemKey = selected.ItemKey;
        var output = new AgentOutput { Action = "create_proposal", Reply = "Selection", Items = [AgentTestData.Item(3)] };

        var result = new AgentProposalBuilder().Build(context, output);

        // STEP-02: Assert result.Items.Single(filtered) is side, result.Items.Single(filtered).DishId is 3 and 1 more.
        result.Items.Single(item => item.ItemKey == "side").Should().Be(side);
        result.Items.Single(item => item.ItemKey == selected.ItemKey).DishId.Should().Be(3);
        ((Action)(() => new AgentProposalBuilder().Build(context, output with { Items = [AgentTestData.Item(3), side] })))
            .Should().Throw<ConflictException>();
    }

    // TEST-09: Replace day-two lunch while retaining all other days and meals byte-for-byte.
    /// <summary>Verifies the main scoped-edit acceptance case and clears inherited feedback identity on replacement.</summary>
    [Fact]
    public void Build_ScopedReplacement_PreservesEverythingElse()
    {
        // STEP-01: Derive a from a copy of AgentTestData.Item(), derive b from a copy of AgentTestData.Item(), get source from AgentTestData.Snapshot and 3 more.
        var a = AgentTestData.Item() with { SourceItemId = 100 };
        var b = AgentTestData.Item(2, "b", 2) with { SourceItemId = 200 };
        var source = AgentTestData.Snapshot(a, b, AgentTestData.Item(3, "c", 2, "dinner"));
        var context = AgentTestData.Context(source); context.ProposalVersion = 3;
        var result = new AgentProposalBuilder().Build(context, new AgentOutput { Action = "patch_proposal", Reply = "Updated",
            BaseProposalVersion = 3, Scope = new(2, "lunch"), Changes = [new("replace", "b", b with { DishId = 4, SourceItemId = 999 })] });
        // STEP-02: Assert result.Items.Single(filtered) is a, result.Items.Single(filtered) is source.Items[2] and 3 more.
        result.Items.Single(x => x.ItemKey == "a").Should().Be(a);
        result.Items.Single(x => x.ItemKey == "c").Should().Be(source.Items[2]);
        result.Items.Single(x => x.ItemKey == "b").SourceItemId.Should().BeNull();
        result.Items.Select(x => x.ItemKey).Should().Equal("a", "b", "c");
        source.Items.Single(x => x.ItemKey == "b").DishId.Should().Be(2);
    }

    // TEST-10: Preserve feedback identity while moving an unchanged dish inside the permitted full scope.
    /// <summary>Verifies that moving an item never creates or transfers feedback to a different dish.</summary>
    [Fact]
    public void Build_Move_PreservesSourceIdentity()
    {
        // STEP-01: Derive item from a copy of AgentTestData.Item(), get context from AgentTestData.Context and create result through new AgentProposalBuilder().Build.
        var item = AgentTestData.Item() with { SourceItemId = 55 };
        var context = AgentTestData.Context(AgentTestData.Snapshot(item));
        var result = new AgentProposalBuilder().Build(context, new AgentOutput { Action = "patch_proposal", Reply = "Moved",
            Changes = [new("move", "a", item with { DayNumber = 2 })] });
        // STEP-02: Assert result.Items.Single().SourceItemId is 55 and result.Items.Single().DayNumber is 2.
        result.Items.Single().SourceItemId.Should().Be(55);
        result.Items.Single().DayNumber.Should().Be(2);
    }

    // TEST-11: Reject invalid delta types, ambiguous keys, scope escape, duplicate keys and stale proposal versions.
    /// <summary>Exercises rejection boundaries before a snapshot can be marked ready.</summary>
    [Theory]
    [InlineData("unknown")][InlineData("missing")][InlineData("outside")][InlineData("move-dish")][InlineData("duplicate")]
    [InlineData("stale")][InlineData("bad-scope")][InlineData("bad-meal")][InlineData("focus")][InlineData("wrong-selection")][InlineData("clear-ui-focus")]
    public void Build_InvalidDelta_Rejects(string area)
    {
        // STEP-01: Get item from AgentTestData.Item, get context from AgentTestData.Context, set context.ProposalVersion to 2, create output as AgentOutput and 1 more.
        var item = AgentTestData.Item();
        var context = AgentTestData.Context(AgentTestData.Snapshot(item));
        context.ProposalVersion = 2;
        var output = new AgentOutput { Action = "patch_proposal", Reply = "x", BaseProposalVersion = 2,
            Changes = [new("replace", "a", item with { DishId = 2 })] };
        switch (area)
        {
            case "unknown": output = output with { Changes = [new("delete_roadmap", "a", null)] }; break;
            case "missing": output = output with { Changes = [new("remove", "unknown", null)] }; break;
            case "outside": output = output with { Scope = new(2, "lunch") }; break;
            case "move-dish": output = output with { Changes = [new("move", "a", item with { DishId = 2 })] }; break;
            case "duplicate": output = output with { Changes = [new("add", null, item)] }; break;
            case "stale": output = output with { BaseProposalVersion = 1 }; break;
            case "bad-scope": output = output with { Scope = new(3) }; break;
            case "bad-meal": output = output with { Scope = new(null, "lunch") }; break;
            case "focus": context.State = context.State with { FocusDay = 2 }; break;
            case "wrong-selection": context.Request.SelectedItemKey = "foreign"; break;
            case "clear-ui-focus": context.Request.ConfirmedState = context.State with { FocusDay = 2, FocusMeal = "lunch" }; break;
        }
        // STEP-02: Wrap new AgentProposalBuilder().Build with context and output in act so its outcome can be asserted.
        var act = () => new AgentProposalBuilder().Build(context, output);
        // STEP-03: Assert act throws ConflictException.
        act.Should().Throw<ConflictException>();
    }

    // TEST-12: Explicit alternatives exclude the previous scoped dishes and preserve items outside the scope.
    /// <summary>Rejects an alternative that merely repeats the previous proposal's dishes.</summary>
    [Fact]
    public void Build_AlternativeCannotRepeatPreviousDish()
    {
        // STEP-01: Get context from AgentTestData.Context, set context.Request.Command to "alternative" and create output as AgentOutput.
        var context = AgentTestData.Context(AgentTestData.Snapshot(AgentTestData.Item())); context.Request.Command = "alternative";
        var output = new AgentOutput { Action = "create_proposal", Reply = "Alternative", Items = [AgentTestData.Item()] };
        // STEP-02: Wrap new AgentProposalBuilder().Build with context and output in act so its outcome can be asserted.
        var act = () => new AgentProposalBuilder().Build(context, output);
        // STEP-03: Assert act throws ConflictException.
        act.Should().Throw<ConflictException>();
        // STEP-04: Set output to a copy of output.
        output = output with { Items = [AgentTestData.Item(2)] };
        // STEP-05: Assert Build().Items.Single().DishId is 2.
        new AgentProposalBuilder().Build(context, output).Items.Single().DishId.Should().Be(2);
    }

    // TEST-13: Move an unsaved item across days without reranking and retain backend source proof for later create confirmation.
    /// <summary>Verifies changing position does not lose authorization when the original candidate grant was scoped to another day.</summary>
    [Fact]
    public async Task Build_MoveUnsavedItem_PreservesConfirmationProvenance()
    {
        // STEP-01: Get grant from AgentTestData.Grant, derive item from a copy of AgentTestData.Item(), create source as AgentSnapshot and 2 more.
        var grant = AgentTestData.Grant([1], 1, "lunch");
        var item = AgentTestData.Item() with { RequestId = grant.RequestId, Price = 50000 };
        var source = new AgentSnapshot(AgentTestData.State(), [item], [grant]);
        var context = AgentTestData.Context(source);
        var snapshot = new AgentProposalBuilder().Build(context, new AgentOutput { Action = "patch_proposal", Reply = "Moved",
            Changes = [new("move", item.ItemKey, item with { DayNumber = 2 })] });
        // STEP-02: Assert snapshot.RetainedItems has exactly one matching item and snapshot.RetainedItems.DishId is 1.
        snapshot.RetainedItems.Should().ContainSingle().Which.DishId.Should().Be(1);
        // STEP-03: Derive validator from AgentTestData.Validator().Validator.
        var validator = AgentTestData.Validator(AgentTestData.Dish()).Validator;
        // STEP-04: Validate snapshot and keep ready.
        var ready = await validator.ValidateAsync(snapshot, source, false, true, CancellationToken.None, []);
        // STEP-05: Read serialized from the response; assert ready.Validation.Errors is empty.
        ready.Validation.Errors.Should().BeEmpty();
        var serialized = AgentJson.Read<AgentSnapshot>(AgentJson.Write(ready.Snapshot));
        // STEP-06: Validate serialized and keep confirm.
        var confirm = await validator.ValidateAsync(serialized, null, true, false, CancellationToken.None);
        // STEP-07: Assert confirm.Validation.Errors is empty and confirm.Snapshot.Items.Single().RequestId is grant.RequestId.
        confirm.Validation.Errors.Should().BeEmpty();
        confirm.Snapshot.Items.Single().RequestId.Should().Be(grant.RequestId);
    }

    // TEST-14: Discard model-supplied price, names, request IDs and source identity on new items.
    /// <summary>Verifies catalog facts and provenance cannot be supplied by the model.</summary>
    [Fact]
    public void Build_NewItem_DropsUntrustedMetadata()
    {
        // STEP-01: Create output as AgentOutput and get result from Build().Items.Single.
        var output = new AgentOutput { Action = "create_proposal", Reply = "Preview", Items = [AgentTestData.Item() with
            { Price = 1, DishName = "Fake", RestaurantName = "Fake", SourceItemId = 900, RequestId = Guid.NewGuid() }] };
        var result = new AgentProposalBuilder().Build(AgentTestData.Context(), output).Items.Single();
        // STEP-02: Assert result.Price is 0, result.DishName is null, result.SourceItemId is null and result.RequestId is null.
        result.Price.Should().Be(0); result.DishName.Should().BeNull(); result.SourceItemId.Should().BeNull(); result.RequestId.Should().BeNull();
    }

    // TEST-15: A confirmed replan returns a complete replacement ordered chronologically.
    /// <summary>Ensures a confirmed replan replaces the whole plan in chronological order.</summary>
    [Fact]
    public void Build_ConfirmedReplan_ReturnsCompleteChronologicalReplacement()
    {
        // STEP-01: Get context from AgentTestData.Context, set context.ReplanAfterConfirmation to true and create result through new AgentProposalBuilder().Build.
        var context = AgentTestData.Context(AgentTestData.Snapshot(AgentTestData.Item()));
        context.ReplanAfterConfirmation = true;
        var result = new AgentProposalBuilder().Build(context, new AgentOutput { Action = "create_proposal", Reply = "Updated",
            Items = [AgentTestData.Item(3, "dinner", 2, "dinner"), AgentTestData.Item(2, "breakfast", 1, "breakfast")] });
        // STEP-02: Assert result.Items.Select(filtered) equals "breakfast" and result.Items holds no matching item.
        result.Items.Select(item => item.ItemKey).Should().Equal("breakfast", "dinner");
        result.Items.Should().NotContain(item => item.ItemKey == "a");
    }

    // TEST-16: The checked delta target owns the row key even when the model invents a replacement suffix.
    /// <summary>Retains the preview identity while preserving move feedback and clearing replacement feedback identity.</summary>
    [Theory]
    [InlineData("replace")]
    [InlineData("move")]
    public void Build_ModelRenamesReplacement_UsesCheckedTargetKey(string action)
    {
        // STEP-01: Derive item from a copy of AgentTestData.Item(), get other from AgentTestData.Item, get context from AgentTestData.Context and 2 more.
        var item = AgentTestData.Item() with { SourceItemId = 55 };
        var other = AgentTestData.Item(3, "other", 2, "dinner");
        var context = AgentTestData.Context(AgentTestData.Snapshot(item, other));
        var changed = item with { ItemKey = "a_alt", SourceItemId = 999,
            DishId = action == "replace" ? 2 : item.DishId, DayNumber = action == "move" ? (short)2 : item.DayNumber };
        var snapshot = new AgentProposalBuilder().Build(context, new AgentOutput { Action = "patch_proposal", Reply = "Edit",
            Changes = [new(action, item.ItemKey, changed)] });
        // STEP-02: Assert snapshot.Items holds no matching item, snapshot.Items.Single(filtered).SourceItemId is action == "move" ? 55 : null and 1 more.
        snapshot.Items.Should().NotContain(candidate => candidate.ItemKey == "a_alt");
        snapshot.Items.Single(candidate => candidate.ItemKey == item.ItemKey).SourceItemId.Should().Be(action == "move" ? 55 : null);
        snapshot.Items.Single(candidate => candidate.ItemKey == "other").Should().Be(other);
    }

    // TEST-17: Backend-recorded chat alternative scope permits a full replacement without a frontend alternative command.
    /// <summary>Preserves explicit scope authorization for both patch and replacement forms of a natural-language alternative.</summary>
    [Fact]
    public void Build_ChatAlternative_AllowsOnlyGrantedReplacementScope()
    {
        // STEP-01: Get context from AgentTestData.Context, add new(1, "lunch") to context.AlternativeScopes and create output as AgentOutput.
        var context = AgentTestData.Context(AgentTestData.Snapshot(AgentTestData.Item()));
        context.AlternativeScopes.Add(new(1, "lunch"));
        var output = new AgentOutput { Action = "create_proposal", Reply = "Alternative", Scope = new(1, "lunch"),
            Items = [AgentTestData.Item(2, "new-alternative")] };
        // STEP-02: Assert Build().Items.Single().DishId is 2.
        new AgentProposalBuilder().Build(context, output).Items.Single().DishId.Should().Be(2);
        // STEP-03: Derive ungranted from a copy of output.
        var ungranted = output with { Scope = new() };
        // STEP-04: Assert new AgentProposalBuilder().Build() throws ConflictException.
        ((Action)(() => new AgentProposalBuilder().Build(context, ungranted))).Should().Throw<ConflictException>();
    }

    // TEST-18: With no plan yet, an alternative fetched for one meal never blocks the first whole-trip draft (all75-1203i: refused twice, then 503).
    /// <summary>A first draft for the whole trip is built although an alternative scope was recorded.</summary>
    [Fact]
    public void Build_FirstPlanAfterAlternativeFetch_IsNotLimitedToThatMeal()
    {
        // STEP-01: Prepare context and output.
        var context = AgentTestData.Context();
        context.AlternativeScopes.Add(new(1, "dinner"));
        var output = new AgentOutput { Action = "create_proposal", Reply = "Plan", Scope = new(), Items = [AgentTestData.Item(2, "d1d")] };

        // STEP-02: Assert new AgentProposalBuilder.
        new AgentProposalBuilder().Build(context, output).Items.Should().ContainSingle(item => item.DishId == 2);
    }

    // TEST-19: A broad alternative search answered with a narrow patch keeps the other meals and the side dish unchanged.
    /// <summary>Ensures a narrow change after a broad search does not drop unrelated meals or side dishes.</summary>
    [Fact]
    public void Build_BroadAlternativeSearch_NarrowPatchPreservesOtherMealsAndSideDish()
    {
        // STEP-01: Get main from AgentTestData.Item, derive drink from a copy of AgentTestData.Item(), get outside from AgentTestData.Item and 3 more.
        var main = AgentTestData.Item(1, "main", 2);
        var drink = AgentTestData.Item(2, "drink", 2) with { SortOrder = 1 };
        var outside = AgentTestData.Item(3, "outside", 1, "dinner");
        var context = AgentTestData.Context(AgentTestData.Snapshot(outside, main, drink));
        context.AlternativeScopes.Add(new());
        var result = new AgentProposalBuilder().Build(context, new AgentOutput { Action = "patch_proposal", Reply = "Updated",
            Scope = new(2, "lunch"), Changes = [new("replace", "main", main with { DishId = 4 })] });
        // STEP-02: Assert result.Items has 3 item(s), result.Items.Single(filtered) is outside, result.Items.Single(filtered) is drink and 1 more.
        result.Items.Should().HaveCount(3);
        result.Items.Single(item => item.ItemKey == "outside").Should().Be(outside);
        result.Items.Single(item => item.ItemKey == "drink").Should().Be(drink);
        result.Items.Single(item => item.ItemKey == "main").DishId.Should().Be(4);
    }

    // TEST-20: A day-scoped selection that also copies unchanged rows of other days is accepted: the copies are ignored and only the
    // scoped day changes.
    /// <summary>Stops a harmless model habit (copying the untouched days into a day edit) from failing the whole edit.</summary>
    [Fact]
    public void Build_ScopedSelectionWithUnchangedCopies_IgnoresCopies()
    {
        // STEP-01: Get day1 from AgentTestData.Item, get day2 from AgentTestData.Item, get context from AgentTestData.Context and 1 more.
        var day1 = AgentTestData.Item(1, "d1", 1);
        var day2 = AgentTestData.Item(2, "d2", 2);
        var context = AgentTestData.Context(AgentTestData.Snapshot(day1, day2));

        var result = new AgentProposalBuilder().Build(context, new AgentOutput { Action = "create_proposal", Reply = "Selection",
            Scope = new(2, null), Items = [day1, AgentTestData.Item(5, "d2", 2)] });

        // STEP-02: Assert result.Items.Single(filtered) is day1, result.Items.Single(filtered).DishId is 5, result.Changes has exactly one matching item and 1 more.
        result.Items.Single(item => item.ItemKey == "d1").Should().Be(day1);
        result.Items.Single(item => item.ItemKey == "d2").DishId.Should().Be(5);
        result.Changes.Should().ContainSingle().Which.Type.Should().Be("replace");
    }

    // TEST-21: A day-scoped selection that changes a row of another day is rejected with feedback naming that day and meal.
    /// <summary>Keeps edits outside the requested scope forbidden while telling the model exactly what to remove.</summary>
    [Fact]
    public void Build_ScopedSelectionChangingOtherDay_RejectsWithSpecificFeedback()
    {
        // STEP-01: Get context from AgentTestData.Context.
        var context = AgentTestData.Context(AgentTestData.Snapshot(AgentTestData.Item(1, "d1", 1), AgentTestData.Item(2, "d2", 2)));

        // STEP-02: Wrap new AgentProposalBuilder().Build with context and AgentOutput { Action, Reply, Scope, ... } in act so its outcome can be asserted.
        var act = () => new AgentProposalBuilder().Build(context, new AgentOutput { Action = "create_proposal", Reply = "Selection",
            Scope = new(2, null), Items = [AgentTestData.Item(9, "d1", 1), AgentTestData.Item(5, "d2", 2)] });

        // STEP-03: Assert act throws ConflictException and the thrown exception.Message contains the expected text.
        act.Should().Throw<ConflictException>().Which.Message.Should().Contain("ngày 1 bữa trưa").And.Contain("Chỉ gửi các món thuộc phạm vi");
    }

    // TEST-22: A new plan is filled from issued candidates in rank order, one dish per position, using only the grant issued for that day and meal.
    /// <summary>Ensures the backend can finish a plan without another LLM call, and that the result passes the normal builder.</summary>
    [Fact]
    public void Assemble_NewPlan_FillsEveryPositionFromItsGrant()
    {
        // STEP-01: Get context from AgentTestData.Context, set context.State to a copy of context.State, add the computed value to context.Grants and 1 more.
        var context = AgentTestData.Context();
        context.State = context.State with { MealSlots = ["dinner", "lunch"] };
        context.Grants.Add(new(1, "lunch", [1, 2], null, context.State));
        context.Grants.Add(new(1, "dinner", [3], null, context.State));
        context.Grants.Add(new(2, "lunch", [1, 4], null, context.State));
        context.Grants.Add(new(2, "dinner", [5], null, context.State));

        var output = AgentProposalBuilder.Assemble(context)!;

        // STEP-02: Assert output.Items.Select(filtered) equals ((short)1, "lunch", 1) and new AgentProposalBuilder().Build().Items has 4 item(s).
        output.Items.Select(item => (item.DayNumber, item.MealSlot, item.DishId)).Should().Equal(
            ((short)1, "lunch", 1), ((short)1, "dinner", 3), ((short)2, "lunch", 4), ((short)2, "dinner", 5));
        new AgentProposalBuilder().Build(context, output).Items.Should().HaveCount(4);
    }

    // TEST-23: Nothing is assembled when a position lacks a candidate, a grant is for other constraints, or the turn edits an existing plan, a focused day, a selected item or an alternative.
    /// <summary>Ensures the fallback never replaces what the user is editing and never leaves a meal empty.</summary>
    [Theory]
    [InlineData("missing-position")][InlineData("other-constraints")][InlineData("existing-plan")][InlineData("focus")][InlineData("selected")][InlineData("alternative")]
    public void Assemble_NotANewCompletePlan_ReturnsNull(string area)
    {
        // STEP-01: Get context from AgentTestData.Context, set context.State to a copy of context.State, derive issued from the expected value and 3 more.
        var context = AgentTestData.Context(area == "existing-plan" ? AgentTestData.Snapshot(AgentTestData.Item()) : null);
        context.State = context.State with { NumDays = 1, MealSlots = ["lunch"], FocusDay = area == "focus" ? (short)1 : null };
        var issued = area == "other-constraints" ? context.State with { TasteTargets = [new("sour", .25)] } : context.State;
        if (area != "missing-position") context.Grants.Add(new(1, "lunch", [1], null, issued));
        if (area == "selected") context.Request.SelectedItemKey = "a";
        if (area == "alternative") context.AlternativeScopes.Add(new(1, "lunch"));

        // STEP-02: Assert AgentProposalBuilder.Assemble() is null.
        AgentProposalBuilder.Assemble(context).Should().BeNull();
    }

    // TEST-24: A long plan reaches the model cut to the days the read step said the message is about, never to days or dish names read from the
    // message's words; a scope with no day and no reading keep no day. This keeps each call on a long plan affordable.
    /// <summary>Resending hundreds of items on every call would cost more than the edit itself and exceed the context limit.</summary>
    [Fact]
    public void PromptSource_LongPlan_KeepsOnlyTheDaysTheReadStepNamed()
    {
        // STEP-01: Prepare a 25-day plan whose message names day 12 in words only.
        var context = AgentTestData.Context(Long(25));
        context.State = context.Source!.State;
        context.Request.Content = "đổi bữa trưa ngày 12";

        // STEP-02: Assert no day is kept before the read step, day 12 after it named day 12 lunch, and none for a meal of every day.
        AgentProposalBuilder.PromptSource(context)!.Items.Should().BeEmpty();
        context.ReadScopes = [new AgentScope(12, "lunch")];
        var prompt = AgentProposalBuilder.PromptSource(context)!;
        prompt.Items.Select(item => item.DayNumber).Distinct().Should().Equal((short)12);
        prompt.Grants.Should().BeEmpty();
        context.ReadScopes = [new AgentScope(null, "lunch")];
        AgentProposalBuilder.PromptSource(context)!.Items.Should().BeEmpty();

        // STEP-03: Assert the whole source stays untouched.
        context.Source!.Items.Should().HaveCount(25 * 3);
    }

    // TEST-25: A plan that fits is sent whole, exactly as before.
    /// <summary>Short plans must not change behaviour.</summary>
    [Fact]
    public void PromptSource_ShortPlan_IsNull()
    {
        // STEP-01: Get context from AgentTestData.Context and set context.State to context.Source.State.
        var context = AgentTestData.Context(Long(7));
        context.State = context.Source!.State;

        // STEP-02: Assert AgentProposalBuilder.PromptSource() is null.
        AgentProposalBuilder.PromptSource(context).Should().BeNull();
    }

    // TEST-26: Over a source, a full-scope selection that also changes a meal outside editMeals keeps that meal from the source and records it;
    // with no editMeals, or an edit staying inside them, nothing is put back.
    /// <summary>The model reads which meals to change; the backend makes sure no other meal of a saved plan is touched, without rejecting the turn.</summary>
    [Theory]
    [InlineData("stray")]
    [InlineData("inside")]
    [InlineData("none")]
    public void Build_EditMeals_KeepsEveryOtherMealFromSource(string area)
    {
        // STEP-01: A plan of day 1 breakfast and dinner and day 2 lunch; the user named day 1 dinner and day 2 lunch.
        var breakfast = AgentTestData.Item(1, "b1", 1, "breakfast");
        var dinner = AgentTestData.Item(2, "d1", 1, "dinner");
        var lunch = AgentTestData.Item(3, "l2", 2, "lunch");
        var context = AgentTestData.Context(AgentTestData.Snapshot(breakfast, dinner, lunch));
        AgentScope[] edits = area == "none" ? [] : [new(1, "dinner"), new(2, "lunch")];

        // STEP-02: Build a full-scope selection replacing dinner and lunch, and also breakfast unless area is "inside".
        var result = new AgentProposalBuilder().Build(context, new AgentOutput { Action = "create_proposal", Reply = "Selection", EditMeals = edits,
            Items = [area == "inside" ? breakfast : AgentTestData.Item(7, "b1", 1, "breakfast"), AgentTestData.Item(8, "d1", 1, "dinner"), AgentTestData.Item(9, "l2", 2, "lunch")] });

        // STEP-03: Assert breakfast is kept only when editMeals leave it out, both named meals change, and what was put back is recorded.
        result.Items.Single(item => item.ItemKey == "b1").DishId.Should().Be(area == "none" ? 7 : 1);
        result.Items.Single(item => item.ItemKey == "d1").DishId.Should().Be(8);
        result.Items.Single(item => item.ItemKey == "l2").DishId.Should().Be(9);
        result.Changes.Should().HaveCount(area == "none" ? 3 : 2);
        context.RestoredMeals.Should().Equal(area == "stray" ? [new AgentScope(1, "breakfast")] : Array.Empty<AgentScope>());
    }

    // TEST-27: Candidates fetched per named meal (alternative slot scopes) allow a full-scope output whose editMeals stay inside them, and changes sent
    // under create_proposal with no items are applied as a patch.
    /// <summary>Keeps a correct per-meal edit from failing on its action label or on a scope wider than the candidate search.</summary>
    [Theory]
    [InlineData("create_proposal")]
    [InlineData("patch_proposal")]
    public void Build_PerMealCandidatesWithEditMeals_AcceptsFullScopeEdit(string action)
    {
        // STEP-01: A plan of day 1 breakfast and dinner and day 2 lunch, with candidates fetched for day 1 dinner and day 2 lunch only.
        var breakfast = AgentTestData.Item(1, "b1", 1, "breakfast");
        var context = AgentTestData.Context(AgentTestData.Snapshot(breakfast, AgentTestData.Item(2, "d1", 1, "dinner"), AgentTestData.Item(3, "l2", 2, "lunch")));
        context.AlternativeScopes.AddRange([new(1, "dinner"), new(2, "lunch")]);

        // STEP-02: Build replace changes for both named meals under scope full.
        var result = new AgentProposalBuilder().Build(context, new AgentOutput { Action = action, Reply = "Selection", EditMeals = [new(1, "dinner"), new(2, "lunch")],
            Changes = [new("replace", "d1", AgentTestData.Item(8, "d1", 1, "dinner")), new("replace", "l2", AgentTestData.Item(9, "l2", 2, "lunch"))] });

        // STEP-03: Assert both named meals changed and breakfast stayed.
        result.Items.Single(item => item.ItemKey == "b1").Should().Be(breakfast);
        result.Items.Single(item => item.ItemKey == "d1").DishId.Should().Be(8);
        result.Items.Single(item => item.ItemKey == "l2").DishId.Should().Be(9);
    }

    // TEST-28: A draft that copies another day's dishes onto a meal the backend arranged gets the arranged dish back on that meal.
    // The row keeps its key; a meal the draft left empty gets its arranged dish; a meal already holding it and rows of other days stay as they are.
    /// <summary>Day 3 breakfast is put back to its arranged dish, dinner is added, lunch and day 1 are untouched.</summary>
    [Fact]
    public void AlignToArranged_CopiedDay_PutsTheArrangedDishesBack()
    {
        // STEP-01: Prepare a 3-day trip whose day 3 was arranged as dishes 30, 31 and 32, and a draft that copied day 1's breakfast and dropped dinner.
        var context = AgentTestData.Context();
        context.State = AgentTestData.State() with { NumDays = 3, MealSlots = ["breakfast", "lunch", "dinner"] };
        context.ArrangedPicks[(3, "breakfast")] = 30; context.ArrangedPicks[(3, "lunch")] = 31; context.ArrangedPicks[(3, "dinner")] = 32;
        var output = new AgentOutput { Action = "create_proposal", Reply = "", Items =
            [AgentTestData.Item(656, "d1b", 1, "breakfast"), AgentTestData.Item(656, "d3b", 3, "breakfast") with { DishName = "Copied", Price = 40000 }, AgentTestData.Item(31, "d3l", 3, "lunch")] };

        // STEP-02: Align the draft to the arrangement.
        var (items, changed) = AgentProposalBuilder.AlignToArranged(context, output);

        // STEP-03: Assert two meals changed, the copied row now holds dish 30 without the model's name or price, and the rest is kept.
        changed.Should().Be(2);
        items.Single(item => item.ItemKey == "d3b").Should().Match<AgentItem>(item => item.DishId == 30 && item.DishName == null && item.Price == 0);
        items.Single(item => item.ItemKey == "day3-dinner").DishId.Should().Be(32);
        items.Single(item => item.ItemKey == "d3l").Should().Be(output.Items[2]);
        items.Single(item => item.ItemKey == "d1b").Should().Be(output.Items[0]);
    }

    // TEST-29: The arrangement never overrides the user: a meal the user named a dish for keeps the model's dish, a meal outside the draft's editMeals is not
    // touched, and a skipped meal is not filled.
    /// <summary>Nothing changes when every arranged meal is named, outside the edit or skipped.</summary>
    [Fact]
    public void AlignToArranged_NamedOutsideOrSkippedMeals_StayAsTheModelSent()
    {
        // STEP-01: Arrange day 1 lunch (named "Bun cha" by the user), day 1 dinner (skipped) and day 2 lunch (outside editMeals).
        var context = AgentTestData.Context();
        context.State = AgentTestData.State() with { NumDays = 2, MealSlots = ["lunch", "dinner"],
            MealRequests = [new AgentMealRequest(1, "lunch", "Bún chả", null, [])], SkippedMeals = [new AgentScope(1, "dinner")] };
        context.ArrangedPicks[(1, "lunch")] = 30; context.ArrangedPicks[(1, "dinner")] = 31; context.ArrangedPicks[(2, "lunch")] = 32;
        var output = new AgentOutput { Action = "create_proposal", Reply = "", EditMeals = [new AgentScope(1, null)],
            Items = [AgentTestData.Item(7, "l1", 1, "lunch"), AgentTestData.Item(8, "l2", 2, "lunch")] };

        // STEP-02: Align the draft to the arrangement.
        var (items, changed) = AgentProposalBuilder.AlignToArranged(context, output);

        // STEP-03: Assert nothing changed.
        changed.Should().Be(0);
        items.Should().Equal(output.Items);
    }

    // TEST-30: When the model asks for the same ranking again instead of drafting, the backend drafts the plan from its own arrangement:
    // one arranged dish per meal of every day; no draft when a meal has none or a meal was left empty for distance.
    /// <summary>A full arrangement gives six rows; a missing meal or a far meal gives null.</summary>
    [Fact]
    public void FromArranged_FullArrangement_DraftsEveryMeal()
    {
        // STEP-01: Arrange every meal of a 2-day, 3-meal trip.
        var context = AgentTestData.Context();
        context.State = AgentTestData.State() with { NumDays = 2, MealSlots = ["breakfast", "lunch", "dinner"] };
        string[] meals = ["breakfast", "lunch", "dinner"];
        for (short day = 1; day <= 2; day++) foreach (var meal in meals) context.ArrangedPicks[(day, meal)] = day * 10 + Array.IndexOf(meals, meal);

        // STEP-02: Draft from the arrangement.
        var draft = AgentProposalBuilder.FromArranged(context);

        // STEP-03: Assert the draft is a create_proposal with each arranged dish on its own meal.
        draft!.Action.Should().Be("create_proposal");
        draft.Items.Select(item => (item.DayNumber, item.MealSlot, item.DishId)).Should().Equal(
            ((short)1, "breakfast", 10), ((short)1, "lunch", 11), ((short)1, "dinner", 12), ((short)2, "breakfast", 20), ((short)2, "lunch", 21), ((short)2, "dinner", 22));

        // STEP-04: Assert a meal with no arranged dish, then a far meal, give no draft.
        context.ArrangedPicks.Remove((2, "dinner"));
        AgentProposalBuilder.FromArranged(context).Should().BeNull();
        context.ArrangedPicks[(2, "dinner")] = 22;
        context.FarMeals.Add(new AgentFarMeal(2, "dinner", 12.5, null, "far"));
        AgentProposalBuilder.FromArranged(context).Should().BeNull();
    }

    // TEST-31: An added dish sent with no key gets a free key, one placed on a used position gets the next one; a proper key and position are kept.
    /// <summary>"Thêm một bữa ăn vặt" failed with "Có món thiếu itemKey" twice and the user got a 503 (tripfix-1).</summary>
    [Theory]
    [InlineData("", 0, "1-lunch-add1", 1)]
    [InlineData("new", 5, "new", 5)]
    public void Build_PatchAdd_GivesTheNewDishAFreeKeyAndPosition(string sentKey, short sentOrder, string key, short order)
    {
        // STEP-01: Prepare a source lunch with one dish and a patch that adds dish 2 to the same lunch.
        var source = AgentTestData.Snapshot(AgentTestData.Item());
        var context = AgentTestData.Context(source); context.ProposalVersion = 1;
        var added = AgentTestData.Item(2, sentKey) with { SortOrder = sentOrder };

        // STEP-02: Build the draft.
        var result = new AgentProposalBuilder().Build(context, new AgentOutput { Action = "patch_proposal", Reply = "Added",
            BaseProposalVersion = 1, Scope = new(1, "lunch"), Changes = [new("add", null, added)] });

        // STEP-03: Assert the kept dish is unchanged and the added one has the expected key and position.
        result.Items.Single(x => x.DishId == 1).Should().Be(source.Items[0]);
        result.Items.Single(x => x.DishId == 2).Should().Match<AgentItem>(x => x.ItemKey == key && x.SortOrder == order);
    }

    /// <summary>A plan of three dishes a day, named in order.</summary>
    private static AgentSnapshot Long(int days)
    {
        var state = AgentTestData.State() with { NumDays = (short)days, MealSlots = ["breakfast", "lunch", "dinner"] };
        var items = Enumerable.Range(0, days * 3).Select(index => AgentTestData.Item(index + 1, $"i{index}", (short)(index / 3 + 1), state.MealSlots[index % 3]) with { DishName = $"Dish {index + 1}" }).ToArray();
        return new(state, items, []);
    }

    // TEST-32: Over a long plan the backend assembles the whole trip after a full ranking only when the read step named no day or meal (context.ReadScopes)
    // and no day moved; the message's words are not read here.
    /// <summary>Whole trip without read scopes, not with one; a short trip never.</summary>
    [Fact]
    public void AssemblesWholeTrip_FollowsTheReadScopes()
    {
        // STEP-01: Prepare a 25-day plan, a full get_recommendation call and a grant, with a message naming day 3 in words only.
        var context = AgentTestData.Context(Long(25));
        context.State = context.Source!.State;
        context.Request.Content = "đổi ngày 3";
        context.Grants.Add(AgentTestData.Grant());
        context.Exchanges.Add(new([new AgentToolCall("r", "get_recommendation", System.Text.Json.JsonSerializer.SerializeToElement(new { scope = "full" }))], []));

        // STEP-02: Assert it assembles without read scopes and not once the read step named day 3.
        AgentProposalBuilder.AssemblesWholeTrip(context).Should().BeTrue();
        context.ReadScopes = [new AgentScope(3, null)];
        AgentProposalBuilder.AssemblesWholeTrip(context).Should().BeFalse();

        // STEP-03: Assert a short trip is never assembled here.
        context.ReadScopes = [];
        context.State = context.State with { NumDays = 3 };
        AgentProposalBuilder.AssemblesWholeTrip(context).Should().BeFalse();
    }

    // TEST-33: The plan the model reads never carries the grants, which only the backend reads; each holds a copy of the trip state and a long
    // conversation's grants would push the context past its limit. The stored plan keeps them.
    /// <summary>ForPrompt drops the grants of the plan and of the long-plan cut, and leaves the source untouched.</summary>
    [Fact]
    public void ForPrompt_DropsTheGrants()
    {
        // STEP-01: Prepare a plan with a grant, then the same plan cut for a long trip.
        var context = AgentTestData.Context(AgentTestData.Snapshot(AgentTestData.Item()));

        // STEP-02: Assert the prompt's plan has no grant while the source keeps it, and no plan gives null.
        AgentProposalBuilder.ForPrompt(context)!.Grants.Should().BeEmpty();
        AgentProposalBuilder.ForPrompt(context)!.Items.Should().Equal(context.Source!.Items);
        context.Source!.Grants.Should().NotBeEmpty();
        AgentProposalBuilder.ForPrompt(AgentTestData.Context()).Should().BeNull();
    }

    // TEST-34: A stored proposal keeps, per item, only the grant confirm will match, without the suggestion lists in its state, so a proposal does not
    // grow with a copy of offeredLists and offeredDishes in every grant.
    /// <summary>StoredGrants keeps the grant of each item's ranking, drops the rest and the suggestion lists, and the plan still confirms.</summary>
    [Fact]
    public async Task StoredGrants_KeepsEachItemsGrantWithoutSuggestionLists_AndThePlanStillConfirms()
    {
        // STEP-01: Prepare an earlier and a later lunch ranking that both issued dishes 1 and 2, and a dinner ranking no item uses.
        AgentOfferedDish[] offered = [new(9, "Bún", 1, "Quán")];
        var state = AgentTestData.State() with { OfferedDishes = offered, OfferedLists = [new(1, null, offered)] };
        var earlier = new AgentCandidateGrant(1, "lunch", [1, 2, 3], Guid.NewGuid(), state);
        var later = new AgentCandidateGrant(1, "lunch", [1, 2], Guid.NewGuid(), state);
        var dinner = new AgentCandidateGrant(1, "dinner", [5], Guid.NewGuid(), state);
        var dishes = new[] { AgentTestData.Dish(1), AgentTestData.Dish(2) };
        // Dish 1 was kept from the earlier ranking; dish 2 has no ranking mark, so confirm takes the last grant that issued it.
        var kept = AgentTestData.Item(1, "a") with { Price = dishes[0].Price, RequestId = earlier.RequestId, RankingFingerprint = AgentScopedPlanning.Fingerprint(state, 1, "lunch") };
        var added = AgentTestData.Item(2, "b") with { SortOrder = 1, Price = dishes[1].Price };
        var snapshot = new AgentSnapshot(state, [kept, added], [earlier, later, dinner]);

        // STEP-02: Store the grants.
        var stored = AgentProposalBuilder.StoredGrants(snapshot);

        // STEP-03: Assert each item keeps its own grant with only its dish, and no grant carries the suggestion lists.
        stored.Select(grant => (grant.RequestId, grant.DishIds.Single())).Should().Equal((earlier.RequestId, 1), (later.RequestId, 2));
        stored.Should().OnlyContain(grant => grant.Constraints.OfferedLists == null && grant.Constraints.OfferedDishes == null);

        // STEP-04: Assert the plan with the stored grants still passes the confirm check.
        var validator = AgentTestData.Validator(dishes).Validator;
        (await validator.ValidateAsync(snapshot with { Grants = stored }, null, true, false, default)).Validation.Errors.Should().BeEmpty();
    }
    // TEST-35: Removing a whole day shortens the trip in state before the draft is built, so its changes name dishes of a day the trip no longer has:
    // removing them is already done, and the dishes of later days move one day earlier.
    /// <summary>"Xóa ngày 3" and "xóa ngày 2" over a 3-day plan build a 2-day draft.</summary>
    [Theory]
    [InlineData(3)]
    [InlineData(2)]
    public void Build_WholeDayRemoved_NamesDroppedDishes(short removed)
    {
        // STEP-01: A 3-day plan, one dish a day, and a state already cut to 2 days.
        var plan = new[] { AgentTestData.Item(1, "d1", 1), AgentTestData.Item(2, "d2", 2), AgentTestData.Item(3, "d3", 3) };
        var context = AgentTestData.Context(AgentTestData.Snapshot(plan));
        context.ProposalVersion = 1;
        context.State = context.State with { NumDays = 2 };
        AgentChange[] changes = removed == 3 ? [new("remove", "d3", null)] : [new("remove", "d2", null), new("move", "d3", plan[2] with { DayNumber = 2 })];

        // STEP-02: Build the patch edit_plan prepared.
        var result = new AgentProposalBuilder().Build(context, new AgentOutput { Action = "patch_proposal", Reply = "Removed", BaseProposalVersion = 1, Scope = new(), Changes = changes });

        // STEP-03: Assert two days remain, the later dish now on day 2 when day 2 was removed.
        result.Items.Select(item => (item.DayNumber, item.DishId)).Should().Equal(removed == 3 ? [((short)1, 1), ((short)2, 2)] : [((short)1, 1), ((short)2, 3)]);
    }

    // TEST-36: A full draft over a plan that names no scope and no meals takes the meals the read step named, so the other meals keep their dishes;
    // a draft that names its own meals, a moved itinerary, a changed trip length or a patch keep the draft as it is.
    /// <summary>A taste for every dinner keeps breakfast and lunch untouched even when the draft names no meals.</summary>
    [Theory]
    [InlineData("none", true)]
    [InlineData("own-meals", false)]
    [InlineData("moved", false)]
    [InlineData("longer", false)]
    [InlineData("patch", false)]
    [InlineData("no-read-scope", false)]
    public void WithReadScopes_BoundsADraftThatNamesNoMeals(string area, bool bounded)
    {
        // STEP-01: A 3-day plan whose read step named the dinners of days 1-3.
        var plan = new[] { AgentTestData.Item(1, "d1", 1), AgentTestData.Item(2, "d2", 2), AgentTestData.Item(3, "d3", 3) };
        var context = AgentTestData.Context(AgentTestData.Snapshot(plan));
        context.State = context.Source!.State;
        AgentScope[] dinners = [new(1, "dinner"), new(2, "dinner"), new(3, "dinner")];
        context.ReadScopes = area == "no-read-scope" ? [] : dinners;
        if (area == "moved") context.MovedDays = [2];
        if (area == "longer") context.State = context.State with { NumDays = (short)((context.State.NumDays ?? 3) + 1) };
        var output = new AgentOutput
        {
            Action = area == "patch" ? "patch_proposal" : "create_proposal", Reply = "ok", Scope = new(),
            EditMeals = area == "own-meals" ? [new(1, "dinner")] : []
        };

        // STEP-02: Assert the read step's meals are taken only when the draft named none and nothing let it reach further.
        var result = AgentProposalBuilder.WithReadScopes(context, output);
        if (bounded) result.EditMeals.Should().Equal(dinners);
        else result.Should().BeSameAs(output);
    }
}
