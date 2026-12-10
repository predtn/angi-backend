using ANGI.Application.Common.Models.Agent;
using ANGI.Application.DTOs.Agent;
using ANGI.Application.Services.Agent.Conversation;
using ANGI.Application.Services.Agent.Proposals;
using FluentAssertions;
using System.Text.Json;

namespace ANGI.UnitTests.Application.Services.Agent.Conversation;

/// <summary>Verifies AgentConfirmationPolicy: the model's reading of a reply counts only when the matching question is open, and the calendar, dates, chat and save answers it decides; no test depends on any wording.</summary>
public sealed class AgentConfirmationPolicyTests
{
    /// <summary>A proposal with the given id, version and status.</summary>
    private static AgentProposalDto Proposal(long id = 7, int version = 2, string status = "ready") =>
        new(id, version, "create", status, new AgentSnapshot(new AgentState(), [], []), new AgentValidation([], [], 0, []), DateTime.UnixEpoch);

    /// <summary>A read-step output carrying the given answer, action, state and dates.</summary>
    private static AgentOutput Output(string? answer, string action = "answer", AgentState? state = null, string? start = null, string? end = null) =>
        new() { Action = action, Reply = "", State = state, PendingAnswer = answer, AnswerStartDate = start, AnswerEndDate = end };

    // TEST-01: A staged change comes first, then a save question about this exact proposal version, then a clarification over a ready plan; covers each and an unrelated state.
    /// <summary>Tells the model which question the message may answer, and none when nothing is open.</summary>
    [Fact]
    public void Awaited_NamesTheOpenQuestion()
    {
        // STEP-01: Prepare the save question about proposal 7 version 2.
        var save = new AgentPendingSave(7, 2, AgentConfirmationPolicy.StageConfirm);
        var date = new AgentPendingSave(7, 2, AgentConfirmationPolicy.StageDate);
        // STEP-02: Assert each open question is named.
        AgentConfirmationPolicy.Awaited(new AgentState { PendingStateChange = new AgentState() }, Proposal(), save).Should().Be(AgentConfirmationPolicy.AwaitingStateChange);
        AgentConfirmationPolicy.Awaited(new AgentState(), Proposal(), save).Should().Be(AgentConfirmationPolicy.AwaitingSave);
        AgentConfirmationPolicy.Awaited(new AgentState(), Proposal(), date).Should().Be(AgentConfirmationPolicy.AwaitingSaveDate);
        AgentConfirmationPolicy.Awaited(new AgentState { PendingQuestion = "Bữa nào?" }, Proposal(), null).Should().Be(AgentConfirmationPolicy.AwaitingQuestion);
        // STEP-03: Assert nothing is awaited with no question, for another proposal version, or without a ready plan.
        AgentConfirmationPolicy.Awaited(new AgentState(), Proposal(), null).Should().BeNull();
        AgentConfirmationPolicy.Awaited(new AgentState(), Proposal(version: 3), save).Should().BeNull();
        AgentConfirmationPolicy.Awaited(new AgentState { PendingQuestion = "Đi đâu?" }, null, null).Should().BeNull();
        AgentConfirmationPolicy.Awaited(new AgentState { PendingQuestion = "Đi đâu?", PendingPlanningRequest = new(["x"]) }, Proposal(), null).Should().BeNull();
    }

    // TEST-02: A reading counts only where it fits; covers every question against every reading.
    /// <summary>The model can never grant itself a save or a change that no question offered.</summary>
    [Theory]
    [InlineData(AgentConfirmationPolicy.AwaitingSave, "accept", "accept")]
    [InlineData(AgentConfirmationPolicy.AwaitingSave, "decline", "decline")]
    [InlineData(AgentConfirmationPolicy.AwaitingSave, "defer", null)]
    [InlineData(AgentConfirmationPolicy.AwaitingSave, "unclear", null)]
    [InlineData(AgentConfirmationPolicy.AwaitingSave, null, null)]
    [InlineData(AgentConfirmationPolicy.AwaitingSaveDate, "accept", "accept")]
    [InlineData(AgentConfirmationPolicy.AwaitingSaveDate, "decline", "decline")]
    [InlineData(AgentConfirmationPolicy.AwaitingSaveDate, "defer", "defer")]
    [InlineData(AgentConfirmationPolicy.AwaitingSaveDate, "unclear", null)]
    [InlineData(AgentConfirmationPolicy.AwaitingStateChange, "accept", "accept")]
    [InlineData(AgentConfirmationPolicy.AwaitingStateChange, "decline", "decline")]
    [InlineData(AgentConfirmationPolicy.AwaitingStateChange, "defer", null)]
    [InlineData(AgentConfirmationPolicy.AwaitingQuestion, "accept", null)]
    [InlineData(AgentConfirmationPolicy.AwaitingQuestion, "decline", "decline")]
    [InlineData(null, "accept", null)]
    [InlineData(null, "decline", null)]
    public void Read_CountsOnlyAReadingThatFitsTheQuestion(string? awaited, string? reading, string? expected)
    {
        // STEP-01: Assert AgentConfirmationPolicy.ReadAnswer()?.Kind is expected.
        AgentConfirmationPolicy.ReadAnswer(awaited, Output(reading))?.Kind.Should().Be(expected);
        if (expected is null) AgentConfirmationPolicy.ReadAnswer(awaited, Output(reading)).Should().BeNull();
    }

    // TEST-03: An output that also carries a change or uses another action is not an answer, so "ok nhưng đổi bữa trưa" can never save.
    /// <summary>Stops a message that asks for something else from being carried out as a plain yes.</summary>
    [Fact]
    public void Read_OutputCarryingAChange_IsNotAnAnswer()
    {
        // STEP-01: Assert each output with another action, a state, an item or a change is not an answer.
        AgentConfirmationPolicy.ReadAnswer(AgentConfirmationPolicy.AwaitingSave, Output("accept", "out_of_scope")).Should().BeNull();
        AgentConfirmationPolicy.ReadAnswer(AgentConfirmationPolicy.AwaitingSave, Output("accept", "patch_proposal")).Should().BeNull();
        AgentConfirmationPolicy.ReadAnswer(AgentConfirmationPolicy.AwaitingSave, Output("accept", state: new AgentState())).Should().BeNull();
        AgentConfirmationPolicy.ReadAnswer(AgentConfirmationPolicy.AwaitingSave, Output("accept") with { Items = [new("k", null, 1, "lunch", 0, 1)] }).Should().BeNull();
        AgentConfirmationPolicy.ReadAnswer(AgentConfirmationPolicy.AwaitingSave, Output("accept") with { Changes = [new("remove", "k", null)] }).Should().BeNull();
    }

    // TEST-04: Dates are kept for the start date question only, and text that is not a real date is dropped; covers a range, a save question and invalid text.
    /// <summary>A date the model read still has to be a real date before the backend checks it against today and the plan.</summary>
    [Fact]
    public void Read_DatesCountOnlyForTheDateQuestion()
    {
        // STEP-01: Prepare the date answer.
        var range = AgentConfirmationPolicy.ReadAnswer(AgentConfirmationPolicy.AwaitingSaveDate, Output("accept", start: "2026-11-14", end: "2026-11-16"))!;
        // STEP-02: Assert range holds both dates, a save question keeps none and invalid text is dropped.
        range.Start.Should().Be(new DateOnly(2026, 11, 14));
        range.End.Should().Be(new DateOnly(2026, 11, 16));
        AgentConfirmationPolicy.ReadAnswer(AgentConfirmationPolicy.AwaitingSave, Output("accept", start: "2026-11-14"))!.Start.Should().BeNull();
        AgentConfirmationPolicy.ReadAnswer(AgentConfirmationPolicy.AwaitingSaveDate, Output("accept", start: "thứ 7"))!.Start.Should().BeNull();
        AgentConfirmationPolicy.ReadAnswer(AgentConfirmationPolicy.AwaitingSaveDate, Output("accept", start: "2026-02-31"))!.Start.Should().BeNull();
    }

    /// <summary>The calendar the model reads for the given day, as date, weekday and week.</summary>
    private static (string Date, string Weekday, string Week)[] Days(DateOnly today) => AgentConfirmationPolicy.Calendar(today)
        .Select(day => JsonSerializer.SerializeToElement(day))
        .Select(day => (day.GetProperty("date").GetString()!, day.GetProperty("weekday").GetString()!, day.GetProperty("week").GetString()!)).ToArray();

    // TEST-05: From a Monday the calendar runs to the Sunday of next week, and next Saturday is the one marked "tuần sau".
    /// <summary>"thứ 7 tuần sau" said on Monday 2026-11-09 is 2026-11-21, not 2026-11-14.</summary>
    [Fact]
    public void Calendar_FromMonday_MarksNextWeek()
    {
        // STEP-01: Get days from Days.
        var days = Days(new DateOnly(2026, 11, 9));
        // STEP-02: Assert the first day is today, the range ends on the Sunday of next week and each Saturday has its week.
        days.First().Should().Be(("2026-11-09", "Thứ Hai", "hôm nay"));
        days.Last().Should().Be(("2026-11-22", "Chủ Nhật", "tuần sau"));
        days.Should().Contain(("2026-11-14", "Thứ Bảy", "tuần này")).And.Contain(("2026-11-21", "Thứ Bảy", "tuần sau"));
    }

    // TEST-06: On a Sunday the next day already starts next week.
    /// <summary>Weeks run Monday to Sunday, so a Sunday ends "tuần này".</summary>
    [Fact]
    public void Calendar_FromSunday_NextDayIsNextWeek()
    {
        // STEP-01: Get days from Days.
        var days = Days(new DateOnly(2026, 11, 15));
        // STEP-02: Assert the range is today plus the seven days of next week.
        days.Should().HaveCount(8);
        days[1].Should().Be(("2026-11-16", "Thứ Hai", "tuần sau"));
    }

    // TEST-07: Each trip day carries its date and weekday, so "thứ 3" or "13/11" is looked up, not counted; no start date means no table and the model asks.
    /// <summary>Checks the trip day table the model reads to resolve weekdays and dates.</summary>
    [Fact]
    public void TripDays_ListsEachDayWithDateAndWeekday()
    {
        // STEP-01: Prepare state.
        var state = new AgentState { Province = "Hà Nội", NumDays = 3, StartDate = new DateOnly(2026, 11, 12) };

        // STEP-02: Prepare days.
        var days = System.Text.Json.JsonSerializer.SerializeToElement(AgentConfirmationPolicy.TripDays(state)).EnumerateArray()
            .Select(day => (day.GetProperty("dayNumber").GetInt32(), day.GetProperty("date").GetString(), day.GetProperty("weekday").GetString())).ToArray();

        // STEP-03: Assert days and the result of AgentConfirmationPolicy.TripDays.
        days.Should().Equal((1, "2026-11-12", "Thứ Năm"), (2, "2026-11-13", "Thứ Sáu"), (3, "2026-11-14", "Thứ Bảy"));
        AgentConfirmationPolicy.TripDays(state with { StartDate = null }).Should().BeNull();
    }

    // TEST-08: A staged change question invites a plain "ok" or "thôi" instead of asking for a formal confirmation.
    /// <summary>The question itself tells people a plain answer is enough.</summary>
    [Fact]
    public void StageChange_InvitesAPlainAnswer()
    {
        // STEP-01: Create current as AgentState.
        var current = new AgentState { NumDays = 3 };
        // STEP-02: Assert AgentConfirmationPolicy.StageChange().Reply contains the expected text.
        AgentConfirmationPolicy.StageChange(current, current with { NumDays = 4 }).Reply
            .Should().Contain("“ok”").And.Contain("“thôi”").And.NotContain("xác nhận thay đổi");
    }

    // TEST-09: Constraint consent stages a detached proposal without changing the current hard limit.
    /// <summary>Ensures an explicit next-turn answer is required even when the model claims consent.</summary>
    [Fact]
    public void StageChange_Relaxation_KeepsCurrentConstraints()
    {
        // STEP-01: Derive current from a copy of AgentTestData.State() and get result from AgentConfirmationPolicy.StageChange.
        var current = AgentTestData.State() with { SourceRoadmapUpdatedAt = DateTime.UnixEpoch.AddSeconds(4), HistoryStartSequence = 8 };
        var result = AgentConfirmationPolicy.StageChange(current, current with { BudgetAmount = 700000 });
        // STEP-02: Assert result.State.BudgetAmount is 500000, result.State.PendingStateChange.BudgetAmount is 700000 and 1 more.
        result.State.BudgetAmount.Should().Be(500000);
        result.State.PendingStateChange!.BudgetAmount.Should().Be(700000);
        result.State.PendingStateChange.PendingStateChange.Should().BeNull();
        // STEP-03: Assert State.PendingStateChange.SourceRoadmapUpdatedAt is DateTime.UnixEpoch.AddSeconds(), result.State.PendingQuestion has a value and 2 more.
        result.State.PendingStateChange.SourceRoadmapUpdatedAt.Should().Be(DateTime.UnixEpoch.AddSeconds(4));
        result.State.PendingQuestion.Should().NotBeNullOrWhiteSpace();
        result.Snapshot.Should().BeNull(); result.Commit.Should().BeNull();
    }

    // TEST-10: The consent question names each removed, added and changed day/meal request and mentions an unchanged plan only when one exists; covers with and without a plan.
    /// <summary>Ensures the user can see exactly which meal request the model wants to change before agreeing.</summary>
    [Theory]
    [InlineData(true)][InlineData(false)]
    public void StageChange_MealRequests_NamesEachScopeAndPlanStatus(bool hasPlan)
    {
        // STEP-01: Derive current from a copy of AgentTestData.State(), derive proposed from a copy of current and derive reply from AgentConfirmationPolicy.StageChange().Reply.
        var current = AgentTestData.State() with { MealRequests = [new(1, "lunch", null, null, [6]), new(1, "dinner", null, null, [6])] };
        var proposed = current with { MealRequests = [new(1, "lunch", null, null, [6, 7]), new(2, null, null, null, [6])] };

        var reply = AgentConfirmationPolicy.StageChange(current, proposed, hasPlan).Reply;

        // STEP-02: Assert reply contains the expected text, depending on hasPlan, reply contains the expected text and reply does not contain the expected text.
        reply.Should().Contain("đổi yêu cầu món/quán cho bữa trưa ngày 1").And.Contain("bỏ yêu cầu món/quán cho bữa tối ngày 1")
            .And.Contain("thêm yêu cầu món/quán cho ngày 2");
        if (hasPlan) reply.Should().Contain("Bản lịch hiện tại chưa thay đổi");
        else reply.Should().NotContain("Bản lịch");
    }

    // TEST-11: A blocked save names the open question and the way out; a pending change or planning request keeps the general message.
    /// <summary>Prevents the user from being told to answer a question the message does not show.</summary>
    [Theory]
    [InlineData("question")][InlineData("change")][InlineData("planning")]
    public void SaveBlocked_ExplainsWhatIsOpen(string area)
    {
        // STEP-01: Create state as AgentState, when area == "change", set state to a copy of state, when area == "planning", set state to a copy of state and 1 more.
        var state = new AgentState { PendingQuestion = "Bạn muốn đổi bữa nào?" };
        if (area == "change") state = state with { PendingStateChange = new AgentState() };
        if (area == "planning") state = state with { PendingPlanningRequest = new(["x"]) };

        var reply = AgentConfirmationPolicy.SaveBlocked(state);

        // STEP-02: Assert depending on area == "question", reply contains the expected text, reply contains the expected text and reply is the expected text.
        if (area == "question") reply.Should().Contain("Bạn muốn đổi bữa nào?").And.Contain("giữ nguyên");
        else reply.Should().Be("Bạn cần trả lời câu hỏi hoặc xác nhận thay đổi điều kiện đang chờ trước khi lưu lịch.");
    }

    // TEST-12: A ready plan matches the trip it was made for, also with only a clarification open or a different start date; a changed budget, a staged change,
    // a planning request, a plan that is not ready or no plan does not.
    /// <summary>Decides when a chat save may write, and what the model is told before it answers a save wish.</summary>
    [Theory]
    [InlineData("same", true)][InlineData("question", true)][InlineData("start", true)][InlineData("budget", false)]
    [InlineData("change", false)][InlineData("planning", false)][InlineData("committed", false)][InlineData("none", false)]
    public void PlanMatchesTrip_HoldsOnlyForTheTripTheReadyPlanWasMadeFor(string area, bool expected)
    {
        // STEP-01: Create snapshot from AgentTestData, then derive state and proposal for area.
        var snapshot = AgentTestData.Snapshot(AgentTestData.Item());
        var state = area switch
        {
            "question" => snapshot.State with { PendingQuestion = "Bạn muốn đổi bữa nào?" },
            "start" => snapshot.State with { StartDate = new DateOnly(2027, 1, 1) },
            "budget" => snapshot.State with { BudgetAmount = 700000 },
            "change" => snapshot.State with { PendingStateChange = snapshot.State with { BudgetAmount = 700000 } },
            "planning" => snapshot.State with { PendingPlanningRequest = new(["x"]) },
            _ => snapshot.State
        };
        var proposal = area == "none" ? null : new AgentProposalDto(9, 2, "create", area == "committed" ? "committed" : "ready", snapshot,
            new AgentValidation([], [], 0, []), DateTime.UtcNow.AddHours(1));

        // STEP-02: Assert AgentConfirmationPolicy.PlanMatchesTrip(state, proposal) equals expected.
        AgentConfirmationPolicy.PlanMatchesTrip(state, proposal).Should().Be(expected);
    }

    // TEST-13: A save wish commits at once with or without a start date (no date question before saving); covers both.
    /// <summary>An undated plan is saved without a date, which can be set later on the roadmap.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SaveWish_CommitsWithOrWithoutStartDate(bool dated)
    {
        // STEP-01: Create a ready proposal and a context whose trip has a start date or none.
        var snapshot = AgentTestData.Snapshot(AgentTestData.Item());
        snapshot = snapshot with { State = snapshot.State with { StartDate = dated ? new DateOnly(2099, 1, 1) : null } };
        var context = new AgentContext
        {
            ConversationId = 7, UserId = 3, State = snapshot.State,
            Request = new SendAgentMessageRequestDto { ClientMessageId = 1, ExpectedConversationVersion = 1, Content = "chốt đi" },
            CurrentProposal = new AgentProposalDto(9, 2, "create", "ready", snapshot, new AgentValidation([], [], 0, []), DateTime.UtcNow.AddHours(1))
        };

        // STEP-02: Run SaveWish and SaveNeedsStartDate.
        var decision = AgentConfirmationPolicy.SaveWish(context, new DateOnly(2098, 1, 1));
        var needsDate = AgentConfirmationPolicy.SaveNeedsStartDate(context);

        // STEP-03: Assert both commit at once and neither waits for a date.
        decision.Commit.Should().BeTrue(); needsDate.Should().BeFalse(); decision.Pending.Should().BeNull();
    }

    private static readonly DateOnly Today = new(2026, 11, 3);

    // TEST-14: Today follows Vietnam time around midnight; covers one tick before, exactly at and after 17:00 UTC.
    /// <summary>A traveler choosing "hôm nay" at 00:30 in Hanoi must get the new date although UTC is still the day before.</summary>
    [Theory]
    [InlineData("2026-11-03T16:59:59Z", 2026, 11, 3)]
    [InlineData("2026-11-03T17:00:00Z", 2026, 11, 4)]
    [InlineData("2026-11-03T17:00:01Z", 2026, 11, 4)]
    public void Today_UsesVietnamTime(string now, int year, int month, int day)
    {
        // STEP-01: Create clock as FixedClock.
        var clock = new FixedClock(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture));

        // STEP-02: Assert AgentConfirmationPolicy.Today() is a new DateOnly.
        AgentConfirmationPolicy.Today(clock).Should().Be(new DateOnly(year, month, day));
    }

    /// <summary>Stops time at a chosen instant.</summary>
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        /// <summary>Returns the chosen instant.</summary>
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly AgentPendingSave AskedDate = new(9, 2, AgentConfirmationPolicy.StageDate);
    private static readonly AgentPendingSave AskedConfirm = new(9, 2, AgentConfirmationPolicy.StageConfirm);

    // TEST-15: At the date question, deferring saves with the date open and declining saves nothing; covers both readings.
    /// <summary>A traveler who has no date yet can still save, and a change of mind writes nothing.</summary>
    [Theory]
    [InlineData(AgentConfirmationPolicy.Defer, true)][InlineData(AgentConfirmationPolicy.Decline, false)]
    public void Answer_DateQuestion_DeferOrDecline(string kind, bool commits)
    {
        // STEP-01: Get decision from AgentConfirmationPolicy.AnswerSave.
        var decision = AgentConfirmationPolicy.AnswerSave(Context("", start: null), AskedDate, new(kind), Today);

        // STEP-02: Assert decision.Commit is commits, decision.StartDate is null, decision.Pending is null and 1 more.
        decision.Commit.Should().Be(commits);
        decision.StartDate.Should().BeNull();
        decision.Pending.Should().BeNull();
        if (!commits) decision.Reply.Should().Be(AgentConfirmationPolicy.NotSaved);
    }

    // TEST-16: Declining the confirm question saves nothing and ends the wait.
    /// <summary>"Không" after "Mình lưu nhé?" must leave the proposal exactly as it was.</summary>
    [Fact]
    public void Answer_DeclineConfirm_DoesNotCommit()
    {
        // STEP-01: Get decision from AgentConfirmationPolicy.AnswerSave.
        var decision = AgentConfirmationPolicy.AnswerSave(Context("", start: new(2026, 12, 1)), AskedConfirm, new(AgentConfirmationPolicy.Decline), Today);

        // STEP-02: Assert decision.Commit is false, decision.Reply is AgentConfirmationPolicy.NotSaved and decision.Pending is null.
        decision.Commit.Should().BeFalse();
        decision.Reply.Should().Be(AgentConfirmationPolicy.NotSaved);
        decision.Pending.Should().BeNull();
    }

    // TEST-17: A date the model read goes through the same checks as one in digits; covers a good date, a past date and a range of the wrong length.
    /// <summary>The model reads "thứ 7 tuần sau"; whether that day can be used stays the backend's decision.</summary>
    [Theory]
    [InlineData("2026-11-07", null, true)][InlineData("2026-11-02", null, false)][InlineData("2026-11-05", "2026-11-09", false)]
    public void Answer_DateTheModelRead_IsCheckedLikeAnyOther(string start, string? end, bool commits)
    {
        // STEP-01: Get decision from AgentConfirmationPolicy.AnswerSave.
        var read = new AgentAnswer(AgentConfirmationPolicy.Accept, DateOnly.Parse(start, System.Globalization.CultureInfo.InvariantCulture), end is null ? null : DateOnly.Parse(end, System.Globalization.CultureInfo.InvariantCulture));
        var decision = AgentConfirmationPolicy.AnswerSave(Context("", start: null), AskedDate, read, Today);

        // STEP-02: Assert decision.Commit is commits, decision.Pending keeps the question when refused and decision.StartDate matches when saved.
        decision.Commit.Should().Be(commits);
        if (commits) decision.StartDate.Should().Be(read.Start);
        else decision.Pending.Should().Be(AskedDate);
    }

    // TEST-18: Agreeing at the date question without naming a day asks again instead of saving with no date.
    /// <summary>"Ok, lưu đi" does not answer which day.</summary>
    [Fact]
    public void Answer_AcceptWithoutDate_AsksDateAgain()
    {
        // STEP-01: Get decision from AgentConfirmationPolicy.AnswerSave.
        var decision = AgentConfirmationPolicy.AnswerSave(Context("", start: null), AskedDate, new(AgentConfirmationPolicy.Accept), Today);

        // STEP-02: Assert decision.Commit is false, decision.Pending is AskedDate and decision.Reply has the expected text.
        decision.Commit.Should().BeFalse();
        decision.Pending.Should().Be(AskedDate);
        decision.Reply.Should().Contain("Bạn muốn bắt đầu từ ngày nào");
    }

    // TEST-19: A save takes the ready plan as shown: trip values that moved after it, an open question or a staged change give back the plan's own values,
    // so the plan matches and nothing waits; with no ready plan the state as it stands is kept.
    /// <summary>Keeps the match the model is told equal to the match the save uses, and lets a save never be blocked by a change that did not reach the plan.</summary>
    [Theory]
    [InlineData("budget", true)][InlineData("question", true)][InlineData("change", true)][InlineData("none", false)]
    public void SaveBasis_ReadyPlanGivesBackItsOwnValues(string drift, bool ready)
    {
        // STEP-01: Create a proposal and a state that drifted from it in the given way.
        var snapshot = AgentTestData.Snapshot(AgentTestData.Item());
        var proposal = new AgentProposalDto(9, 2, "create", ready ? "ready" : "committed", snapshot, new AgentValidation([], [], 0, []), DateTime.UtcNow.AddHours(1));
        var state = drift switch
        {
            "question" => snapshot.State with { PendingQuestion = "Bạn muốn nới khu vực không?" },
            "change" => snapshot.State with { PendingStateChange = snapshot.State with { BudgetAmount = 700000 } },
            _ => snapshot.State with { BudgetAmount = 700000 }
        };

        // STEP-02: Get basis from AgentConfirmationPolicy.SaveBasis.
        var basis = AgentConfirmationPolicy.SaveBasis(state, proposal);

        // STEP-03: Assert a ready plan gives back its own values with nothing waiting, and otherwise the state is kept.
        if (ready)
        {
            AgentConfirmationPolicy.PlanMatchesTrip(basis, proposal).Should().BeTrue();
            basis.PendingQuestion.Should().BeNull(); basis.PendingStateChange.Should().BeNull();
        }
        else basis.Should().BeSameAs(state);
    }

    /// <summary>Builds a turn over proposal 9 version 2 with the given message and start dates.</summary>
    private static AgentContext Context(string content, DateOnly? start, string status = "ready", DateOnly? conversationStart = null)
    {
        var snapshot = AgentTestData.Snapshot(AgentTestData.Item());
        snapshot = snapshot with { State = snapshot.State with { StartDate = start } };
        return new AgentContext
        {
            ConversationId = 7, UserId = 3, State = snapshot.State with { StartDate = conversationStart ?? start }, Source = snapshot,
            Request = new SendAgentMessageRequestDto { ClientMessageId = 1, ExpectedConversationVersion = 1, Content = content },
            CurrentProposal = new AgentProposalDto(9, 2, "create", status, snapshot, new AgentValidation([], [], 0, []), DateTime.UtcNow.AddHours(1))
        };
    }

    /// <summary>Holds a turn with no proposal at all.</summary>
    private sealed class AgentContextBuilderFixture(string content)
    {
        public AgentContext Context { get; } = new()
        {
            ConversationId = 7, UserId = 3, State = new AgentState(),
            Request = new SendAgentMessageRequestDto { ClientMessageId = 1, ExpectedConversationVersion = 1, Content = content }
        };
    }
}
