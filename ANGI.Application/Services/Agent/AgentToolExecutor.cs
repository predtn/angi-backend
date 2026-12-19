using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using ANGI.Application.Common.Exceptions;
using ANGI.Application.Common.Interfaces.Repositories.Discovery;
using ANGI.Application.Common.Interfaces.Repositories.Agent;
using ANGI.Application.Common.Interfaces.Services.Agent;
using ANGI.Application.Common.Interfaces.Services.Recommendation;
using ANGI.Application.Common.Models.Agent;
using ANGI.Application.Common.Models.Discovery;
using ANGI.Application.Common.Models.Recommendation;
using ANGI.Application.Common.Models.Roadmap;
using ANGI.Application.Services.Agent.Constraints;
using ANGI.Application.Services.Agent.Conversation;
using ANGI.Application.Services.Agent.Intake;
using ANGI.Application.Services.Agent.Catalog;
using ANGI.Application.Services.Agent.Places;
using ANGI.Application.Services.Agent.Proposals;
using ANGI.Application.UseCases.Validators.Agent;

namespace ANGI.Application.Services.Agent;

/// <summary>Executes allowlisted read-only tools using backend-owned identity, catalog and scoped provenance.</summary>
public sealed class AgentToolExecutor(IDishRepository dishes, ITagRepository tags, IRecommendationService recommendation,
    AgentConstraintGuard statePolicy, AgentRouteEstimator routes, AgentLimits limits, IAgentTelemetry telemetry,
    AgentPreferenceService? preferences = null, IAgentCatalogRepository? catalogSearch = null, AgentPlaceResolver? places = null, TimeProvider? clock = null,
    IAgentDishPicker? picker = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The weekday (0 = Sunday) and time of day in Vietnam, where ANGI's restaurants are.</summary>
    private (short Day, TimeOnly Time) VietnamNow()
    {
        var now = _clock.GetUtcNow().ToOffset(TimeSpan.FromHours(7));
        return ((short)now.DayOfWeek, TimeOnly.FromDateTime(now.DateTime));
    }

    /// <summary>
    /// Records the hard SQL filter of one search as a trace step: every condition it applied and how many dishes it found. When business hours were
    /// applied, the same search runs once more without them to count the dishes they removed, so the trace shows the hours filter at work.
    /// </summary>
    private async Task RecordSqlStepAsync(AgentContext context, string source, short? day, string? meal, DishCandidateFilter filter, int found,
        IReadOnlyCollection<ANGI.Domain.Entities.Tag> catalogTags, CancellationToken ct)
    {
        var window = filter.OpenAtTime is { } moment ? MealHours.At(moment) : MealHours.For(filter.OpenForMeal);
        // Both counts are whole totals; found is what the search kept, at most CandidatePool by restaurant rating.
        int? beforeHours = window is null ? null
            : await dishes.CountCandidatesAsync(filter with { OpenForMeal = null, OpenAtTime = null, OpenOnDays = [] }, ct);
        int? afterHours = window is null ? null : await dishes.CountCandidatesAsync(filter, ct);
        object? hours = window is null ? null : new
        {
            rule = filter.OpenAtTime is not null ? "now" : "meal",
            meal = filter.OpenForMeal,
            from = window.Start.ToString("HH:mm"),
            to = filter.OpenAtTime is not null ? null : window.End.ToString("HH:mm"),
            staysOpenMinutes = filter.OpenAtTime is not null ? MealHours.MinOpenMinutes : (int?)null,
            weekdays = filter.OpenOnDays
        };
        telemetry.Record("candidates_sql", context.ConversationId, context.TurnId, context.AttemptId, new
        {
            source, day, meal, province = filter.Province,
            tags = catalogTags.Where(tag => filter.TagIds.Concat(filter.TagAnyGroups.SelectMany(group => group)).Contains(tag.Id)).Select(tag => tag.Name).ToArray(),
            excludedTags = filter.ExcludeTagIds.Count, mealTag = filter.CompatibleMealTimeCode, minPrice = filter.MinPrice, maxPrice = filter.MaxPrice,
            radiusKm = filter.Area?.RadiusKm, restaurantId = filter.RestaurantId, onlyDishes = filter.DishIds.Count, excludedDishes = filter.ExcludeDishIds.Count,
            hours, beforeHours, afterHours, found
        });
    }

    /// <summary>How many exact names a model may choose from nearNames for one suggestion.</summary>
    private const int MaxChosenNames = 3;

    /// <summary>The dish name a suggestion searches on, or null when none was given or it only says "any dish".</summary>
    private static string? SuggestedName(AgentSuggestionInput input) =>
        string.IsNullOrWhiteSpace(input.NameQuery) || AgentDishSuggestionPolicy.IsGenericName(input.NameQuery) ? null : DishWords(input.NameQuery);

    /// <summary>
    /// A dish name without a leading "món", which only says "a dish": "món bò" is the kind "bò", and no catalog dish is named "món bò".
    /// Only "món" is dropped: "đồ uống" without "đồ" would mean something else.
    /// </summary>
    public static string DishWords(string name) => AgentDishSuggestionPolicy.IsGenericName(AgentScopedPlanning.DishWords(name)) ? name.Trim() : AgentScopedPlanning.DishWords(name);

    /// <summary>The available dishes holding exactly the chosen names in the province; null when a name matches no dish, so a made-up name is refused.</summary>
    private async Task<int[]?> ChosenDishIdsAsync(string[] names, string? province, CancellationToken ct)
    {
        if (catalogSearch is null) return null;
        var ids = new List<int>();
        foreach (var name in names.Select(name => name.Trim()).Distinct(StringComparer.Ordinal))
        {
            var exact = (await catalogSearch.SearchAsync("dish", name, province, 21, ct)).Where(x => x.Available && AgentNearDishes.SameName(x.Name, name))
                .Select(x => checked((int)x.Id)).ToArray();
            if (exact.Length == 0) return null;
            ids.AddRange(exact);
        }
        return ids.Distinct().ToArray();
    }

    /// <summary>
    /// The meal a "right now" suggestion keeps dishes to: the one the user named, or the one the time falls in when they named no dish;
    /// null for a named dish (or chosen near names) without a meal, and between meals.
    /// </summary>
    private static string? NowMeal(AgentSuggestionInput input, TimeOnly time) =>
        AgentStateValidator.Meals.Contains(input.MealSlot) ? input.MealSlot
        : SuggestedName(input) is not null || input.DishNames is { Length: > 0 } ? null : MealHours.MealAt(time);

    /// <summary>The time a "right now" suggestion searched at, the meal it kept dishes to and that only open restaurants were kept, for the reply to state.</summary>
    private object NowFacts(AgentSuggestionInput input)
    {
        var (_, time) = VietnamNow();
        return new { time = time.ToString("HH:mm"), meal = NowMeal(input, time), openRestaurantsOnly = true };
    }

    // Thang điểm reco là 0..1. Đo trên yêu cầu thật của các tài khoản có vector khẩu vị: món hạng 2 kém món đầu 0,0003-0,06, hạng 5 kém 0,02-0,12.
    // Mức 0,05 gom khoảng 1-13 món đầu vào cùng một nhóm, còn chênh lệch lớn hơn vẫn do khẩu vị quyết định.
    public const double NearlyEqualScore = 0.05;
    private const int MaxPlaceName = 100;
    /// <summary>How many dishes of one kind ("gà") a family lookup reads, so the ranking chooses among all of them rather than the first few by id.</summary>
    private const int MaxFamilyDishes = 500;
    // Chuyến dài bị tách theo ngày có nhiều ngày cùng điều kiện: mỗi bữa của mỗi điều kiện chỉ lọc và xếp hạng một lần trong một lượt gọi tool.
    private readonly Dictionary<string, RankedMeal> _rankedMeals = [];

    /// <summary>Rejects unrecognized tools and validates arguments before executing any external operation.</summary>
    public async Task<JsonElement> ExecuteAsync(AgentContext context, AgentToolCall call, CancellationToken ct)
    {
        // Chỉ thực thi sau khi use case/ContextBuilder đã kiểm tra conversation và roadmap thuộc user.
        // Model chỉ đề nghị tên tool + arguments; backend quyết định có cho chạy hay không.
        var started = Stopwatch.GetTimestamp();
        try
        {
            // Kiểm tra allowlist/schema cả khi provider đã trả HTTP thành công:
            // thiếu/thừa/trùng trường, sai kiểu hoặc tên tool lạ đều bị chặn trước thao tác bên ngoài.
            if (!AgentLlmSchema.Tools.TryGetValue(call.Name, out var schema) || !AgentLlmSchema.IsValid(call.Arguments, schema))
                throw Invalid("Cấu trúc tham số công cụ không hợp lệ.");
            // Tools cung cấp dữ liệu để LLM lên lịch, không tool nào được ghi roadmap.
            // Recommendation có thể có log riêng theo hợp đồng dịch vụ hiện có.
            // Planning, a place or a catalog lookup means the chat moved on from the last dish suggestion: a budget said later belongs to the trip again.
            if (call.Name is "get_recommendation" or "locate_places" or "search_catalog" or "edit_plan" && context.State.LastSuggestion is not null)
                context.State = context.State with { LastSuggestion = null };
            // A turn that may not plan (a place not found, a past start date, a province without data) ranks and edits nothing, so the model cannot fall back
            // to dishes from the whole province or another day.
            var refusal = call.Name is "get_recommendation" or "edit_plan" ? PlanRefused(context) : null;
            if (refusal is not null) telemetry.Record("plan_refused_tool", context.ConversationId, context.TurnId, context.AttemptId, new { call.Name });
            object result = refusal is not null ? new { status = "plan_refused", instruction = refusal } : call.Name switch
            {
                "search_catalog" => await SearchAsync(context, AgentJson.Read<AgentCatalogInput>(call.Arguments.GetRawText()), ct),
                "get_recommendation" => await RecommendAsync(context, AgentJson.Read<AgentRecommendationInput>(call.Arguments.GetRawText()), ct),
                "estimate_day_route" => await RouteAsync(context, AgentJson.Read<AgentRouteInput>(call.Arguments.GetRawText()), ct),
                "get_roadmap" => GetRoadmap(context, AgentJson.Read<AgentRoadmapInput>(call.Arguments.GetRawText())),
                "suggest_dish" => await SuggestResultAsync(context, AgentJson.Read<AgentSuggestionInput>(call.Arguments.GetRawText()), ct),
                "locate_places" => await LocatePlacesAsync(context, AgentJson.Read<AgentLocateInput>(call.Arguments.GetRawText()), ct),
                "edit_plan" => await EditPlanAsync(context, AgentJson.Read<AgentEditInput>(call.Arguments.GetRawText()), ct),
                _ => throw Invalid("Agent yêu cầu công cụ không được phép.")
            };
            // Kết quả có cấu trúc được Orchestrator đưa lại cho LLM trong tool exchange kế tiếp.
            var element = JsonSerializer.SerializeToElement(result, AgentJson.Options);
            // Chỉ vào trace Development: tham số và kết quả tool đúng như model sẽ đọc.
            telemetry.Trace("tool_result", context.ConversationId, context.TurnId, context.AttemptId, new { call.Name, call.Arguments, result = element });
            return element;
        }
        catch (JsonException) { throw Invalid("Tham số công cụ không hợp lệ."); }
        // Chỉ ghi lại, không bắt: bộ lọc trả false nên exception vẫn đi tiếp như cũ.
        catch (Exception error) when (ToolFailed(context, call, error)) { throw; }
        finally
        {
            telemetry.Record("tool", context.ConversationId, context.TurnId, context.AttemptId, new { call.Name, elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds });
        }
    }

    /// <summary>The starter buttons above an empty chat. Each one already says what the user wants, so the backend runs its tool itself.</summary>
    public static readonly string[] StarterCommands = ["plan_trip", "suggest_lunch", "suggest_specialty"];
    /// <summary>How many dishes a starter suggestion shows.</summary>
    public const int StarterSuggestionCount = 10;

    /// <summary>
    /// Builds the one tool call a starter button means, with every argument fixed by the backend, so the model never guesses the intent:
    /// plan_trip = the whole trip with breakfast, lunch and dinner; suggest_lunch = lunch dishes within the per-meal budget, uncapped when none is known;
    /// suggest_specialty has no fixed call (null): it runs as chat, on the same specialties path as typed text. Null too when the trip lacks what the call
    /// needs; the turn then runs as chat.
    /// </summary>
    public async Task<AgentToolCall?> StarterCallAsync(AgentContext context, CancellationToken ct)
    {
        var state = context.State;
        if (string.IsNullOrWhiteSpace(state.Province)) return null;
        switch (context.Request.Command)
        {
            case "plan_trip":
                if (state.NumDays is null) return null;
                // Lịch mặc định có đủ ba bữa để mỗi bữa được xếp hạng riêng. Ghi thẳng vào state của lượt (bữa là giá trị backend đặt cho nút này),
                // không gửi state trong tham số: state đầy đủ có các trường backend tự quản mà schema của tool không nhận (hội thoại 556).
                if (state.MealSlots.Length == 0) context.State = state with { MealSlots = ["breakfast", "lunch", "dinner"] };
                return StarterCall("get_recommendation", new AgentRecommendationInput(null, state.Province, "full", null, null, [], [], [], TopK: 30));
            case "suggest_lunch":
                // Lunch dishes within the budget per meal when one is known; with no budget the button reads "Gợi ý bữa trưa ngon" and suggests with no price
                // cap, because asking for a price first would cost the user a turn.
                return StarterCall("suggest_dish", new AgentSuggestionInput(state.Province, "lunch", [], [], StarterMealBudget(state), StarterSuggestionCount, [], null, BudgetShare: true));
            case "suggest_specialty":
                // Runs as chat, as if the user typed the label: the model names the place's specialties and the backend finds them, with the same path and the
                // same labelled groups as a typed "món đặc trưng Hà Nội".
                return null;
            default:
                return null;
        }
    }

    /// <summary>The price cap a "meal within budget" means: the stated cap per meal, or the trip budget shared over every meal of the trip.</summary>
    private static decimal? StarterMealBudget(AgentState state)
    {
        if (state.MaxPricePerMeal is { } cap) return cap;
        if (state.BudgetUnrestricted || state.BudgetAmount is not { } budget || state.NumDays is not { } days || days <= 0) return null;
        var meals = Math.Max(1, state.MealSlots.Length == 0 ? 3 : state.MealSlots.Length);
        return decimal.Floor(budget / (days * meals) / 1000m) * 1000m;
    }

    private static AgentToolCall StarterCall(string name, object input) =>
        new($"starter-{name}", name, JsonSerializer.SerializeToElement(input, AgentJson.Options));

    /// <summary>Records a tool that ended in an exception (type and message), then lets the exception continue unchanged.</summary>
    private bool ToolFailed(AgentContext context, AgentToolCall call, Exception error)
    {
        telemetry.Record("tool_failed", context.ConversationId, context.TurnId, context.AttemptId, new { call.Name, errorType = error.GetType().Name });
        telemetry.Trace("tool_failed_detail", context.ConversationId, context.TurnId, context.AttemptId, new { call.Name, call.Arguments, error.Message });
        return false;
    }

    private static readonly HashSet<string> Fillers =
    [
        "cai", "mon", "do", "nay", "kia", "ay", "no", "di", "nhe", "nha", "giup", "dum", "toi", "minh", "em", "cho", "lai",
        "khac", "hay", "vay", "thoi", "luon", "a", "ha", "nhi", "duoc", "khong", "voi", "ban", "the"
    ];

    /// <summary>True when a name is only pointing words ("cái này", "món đó"), so it cannot be a catalog lookup.</summary>
    public static bool IsPointingOnly(string name)
    {
        var words = Regex.Split(NormalizePointing(name), @"[^a-z0-9]+").Where(word => word.Length > 0).ToArray();
        return words.Length > 0 && words.All(Fillers.Contains);
    }

    private static string NormalizePointing(string text) => new string(text.Normalize(NormalizationForm.FormD)
        .Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark).ToArray())
        .Normalize(NormalizationForm.FormC).ToLowerInvariant().Replace('đ', 'd');

    /// <summary>Filters before ranking, validates the entire reco response and issues scoped backend grants.</summary>
    private async Task<object> RecommendAsync(AgentContext context, AgentRecommendationInput input, CancellationToken ct)
    {
        // The trip as it was before this call, kept when the call asks for a province ANGI has no data in.
        var callStart = context.State;
        // A per-day budget copied without multiplying by the days is the trip's budget.
        input = input with { State = AgentConstraintGuard.WithDailyBudget(input.State, context.State) };
        // A shown list copied into mealRequests is a plan from that list, not dishes to pin.
        if (OfferedListAsPool(input, context.State) is { } pooled)
        {
            telemetry.Record("offered_copy_as_pool", context.ConversationId, context.TurnId, context.AttemptId, new { copied = input.State!.MealRequests.Length });
            input = pooled;
        }
        // A plan from the dishes just shown only when the user asked for them ("các món ăn ngon ở Hà Nội" is not "the dishes above"): the model quotes the
        // user's own words asking for them, checked like budgetQuote. Without such words it plans by taste.
        else if (input.FromOffered && context.FirstRecommendation is null && !OfferedQuoted(context, input.OfferedQuote))
        {
            telemetry.Record("offered_unquoted", context.ConversationId, context.TurnId, context.AttemptId, new { quoted = !string.IsNullOrWhiteSpace(input.OfferedQuote) });
            return ArgumentError(context, "fromOffered=true cần offeredQuote là đúng chữ người dùng đã viết để xin dùng các món vừa gợi ý ('dựa vào các món trên', " +
                "'theo gợi ý của bạn'), trong tin nhắn này hoặc câu xin lập lịch đang chờ. Chữ chỉ nói món ngon hay nơi chốn chung chung không phải là xin dùng danh sách. " +
                "Nếu người dùng không nói vậy thì gọi lại với fromOffered=false và offeredQuote=null: lịch theo khẩu vị từ toàn bộ ANGI. Không hỏi lại người dùng.");
        }
        // Within one turn the first accepted ranking call decides whether earlier suggestions and a wish shape the plan; a later call of the same turn
        // keeps that choice. After reading "vậy lập lịch cho tôi, tôi muốn ăn cay" right after a list of specialties, the model called again with
        // fromOffered and the list's wish and planned the specialties.
        string? keptChoice = null;
        if (context.FirstRecommendation is { } first)
        {
            // Told nothing, the model asked the user whether to use the earlier suggestions; the result says why.
            if (input.FromOffered != first.FromOffered || input.Wish != first.Wish)
                keptChoice = "fromOffered và wish giữ như lần gọi đầu của lượt này: người dùng không yêu cầu dùng các món đã gợi ý. Dùng kết quả này, không hỏi lại.";
            input = input with { FromOffered = first.FromOffered, OfferedListIds = first.OfferedListIds, OfferedMeals = first.OfferedMeals, Wish = first.Wish };
        }
        // The plan wish: a whole-trip ranking states it every time, so none means none ("không cần theo đặc trưng Hà Nội" sent none and the old wish
        // stayed); a ranking of one day or meal keeps the trip's wish when it sends none; an empty one clears it.
        var planWish = input.Wish is null ? (input.Scope == "full" ? null : context.State.PlanWish) : string.IsNullOrWhiteSpace(input.Wish) ? null : input.Wish.Trim();
        if (planWish?.Length > MaxPlaceName * 2) return ArgumentError(context, "wish là một câu ngắn nói người dùng muốn gì ở các món.");
        // STEP-01: Return the result of ArgumentError early when AgentConstraintGuard.UnbackedTastes() has items, otherwise when context.ReplanAfterConfirmation is false, set context.State.
        // Khẩu vị người dùng không hề viết thì không được xếp hạng. Khẩu vị họ viết mà không nêu mức thì dùng mức nhiều (0.75), không hỏi lại.
        if (AgentConstraintGuard.UnbackedTastes(context, input.State) is { Length: > 0 } unbacked)
            return ArgumentError(context, $"Khẩu vị {string.Join(", ", unbacked)} chưa có nguyên văn người dùng trong levelQuote. Chép đúng chữ người dùng đã viết cho vị đó vào levelQuote; " +
                "nếu họ không nêu mức thì dùng target=0.75 (nhiều) rồi gọi lại, không hỏi người dùng. Nếu họ chưa hề nói vị đó thì bỏ nó khỏi state.");
        // Ngân sách mới chưa có nguyên văn người dùng thì chưa được dùng để chọn món.
        if (AgentConstraintGuard.HasUnbackedBudget(context, input.State))
            // No "keep the old value" way out here: the model could take it, drop the budget the user just gave and still say the plan follows it.
            return ArgumentError(context, "budgetQuote phải là đúng chữ người dùng đã viết về số tiền này, ở tin nhắn này hoặc một tin trước (ví dụ '800k', '8 lít', '1 củ'). " +
                "Chép đoạn chữ đó vào budgetQuote rồi gọi lại tool với cùng budgetAmount.");
        // Model có thể bổ sung state để lấy món nhưng không được tự đổi/nới yêu cầu đã chốt.
        // userId luôn lấy từ context đã xác thực, không phải tham số do model cung cấp.
        // Khẩu vị "bữa 2 ngày 1" được giữ đúng bữa trước khi tính vector, kể cả khi model ghi thành cả ngày 1.
        var budgetBefore = context.State.BudgetAmount;
        if (!context.ReplanAfterConfirmation)
        {
            var proposedState = AgentConstraintGuard.RetainPlacements(
                // Which meals a taste covers is the model's reading (tasteOverrides); the regex that rewrote a whole-day taste into the meals it found in the
                // user's words was removed (no regex reads the user's wording).
                AgentConstraintGuard.WithoutErased(AgentIntakePolicy.WithCatalogProvince(AgentIntakePolicy.WithoutUnstatedProvince(AgentContextBuilder.KeepKnown(input.State, context.State), context), context), context.State), context.PlacedRequests);
            // A dish request from an earlier turn is already in the plan it was made for: ranking its meal again starts without it ("lập lịch 2 ngày, thích
            // cay" kept "bún chả trưa ngày 1" from an old edit as the only candidate), and a request stated now replaces it.
            var requestScope = new AgentScope(input.Scope == "full" ? null : input.DayNumber, input.Scope == "meal" ? input.MealSlot : null);
            bool InScope(AgentMealRequest request) => requestScope.DayNumber is null || request.DayNumber == requestScope.DayNumber &&
                (requestScope.MealSlot is null || request.MealSlot is null || request.MealSlot == requestScope.MealSlot);
            var requestsBefore = (proposedState ?? context.State).MealRequests;
            var fresh = AgentScopedPlanning.FreshMealRequests(requestsBefore, context.TurnStartMealRequests, InScope);
            if (fresh.Length != requestsBefore.Length)
            {
                context.DroppedMealRequests.AddRange(requestsBefore.Where(request => !fresh.Contains(request)));
                if (proposedState is not null) proposedState = proposedState with { MealRequests = fresh };
                else context.State = context.State with { MealRequests = fresh };
                telemetry.Record("meal_requests_dropped", context.ConversationId, context.TurnId, context.AttemptId, new { dropped = requestsBefore.Length - fresh.Length });
            }
            // A new plan whose only change is the budget ("lập lịch với ngân sách 2 củ" after a spicy plan) is the same plan under a new budget: it keeps
            // the tastes and the other conditions. Dropping them made the plan follow the profile alone, so a larger budget gave a cheaper plan.
            if (input.NewPlan && input.Scope == "full" && proposedState is not null && OnlyBudgetChanged(context.State, proposedState))
            {
                input = input with { NewPlan = false };
                telemetry.Record("new_plan_budget_only", context.ConversationId, context.TurnId, context.AttemptId, new { budget = proposedState.BudgetAmount });
            }
            context.NewWholePlan |= input.NewPlan && input.Scope == "full";
            try { context.State = statePolicy.Accept(context.State, proposedState, context.ConstraintBaseline, context.Roadmap?.NumDays); }
            catch (AgentStateChangeRequiredException change)
            {
                // Nới điều kiện (tăng ngân sách, bỏ yêu cầu món...) do model đọc được áp luôn như ở AcceptRaw của orchestrator:
                // backend không còn giữ chờ xác nhận và không trả câu cố định "Bạn nhắn “ok” để đổi…" (hội thoại 223).
                telemetry.Record("state_change_unstaged", context.ConversationId, context.TurnId, context.AttemptId);
                context.State = change.Proposed with { PendingStateChange = context.State.PendingStateChange, SourceRoadmapUpdatedAt = context.State.SourceRoadmapUpdatedAt,
                    HistoryStartSequence = context.State.HistoryStartSequence, TranscriptStartSequence = context.State.TranscriptStartSequence };
            }
            catch (AgentPastStartDateException past)
            {
                // The past day is refused and the trip is left without a start date, so a later call without one does not bring the old day back.
                // No plan is made in this turn: offered a call without the date, the model planned at once and only mentioned the date afterwards.
                context.State = context.State with { StartDate = null };
                context.PlanRefusal = string.Format(System.Globalization.CultureInfo.InvariantCulture, PastStartRefusal, past.Errors.First().ErrorMessage);
                telemetry.Record("past_start_date_cleared", context.ConversationId, context.TurnId, context.AttemptId);
                return new { status = "past_start_date", instruction = context.PlanRefusal };
            }
            catch (FluentValidation.ValidationException error)
            {
                // State model gửi sai luật là tham số sai của tool: trả về để model tự sửa hoặc hỏi lại người dùng trong cùng lượt.
                // Trước đây exception thoát ra ngoài, lượt kết thúc bằng câu của lần gọi trước, thường là câu rỗng (hội thoại 548).
                // State đầu lượt giữ nguyên vì phép gán ở trên chưa chạy.
                telemetry.Trace("state_rejected_detail", context.ConversationId, context.TurnId, context.AttemptId,
                    new { rejected = error.Errors.Select(item => new { property = item.PropertyName, value = item.AttemptedValue }) });
                return ArgumentError(context, $"State gửi kèm bị từ chối: {string.Join(" ", error.Errors.Select(item => $"{item.PropertyName}: {item.ErrorMessage}").Distinct())} " +
                    "Lưu ý: mealSlot chỉ hợp lệ khi có dayNumber, và dayNumber phải nằm trong số ngày của chuyến. " +
                    "Sửa state rồi gọi lại; nếu người dùng chưa nêu thông tin còn thiếu (ví dụ bữa đó thuộc ngày nào), hãy hỏi lại họ thay vì tự chọn.");
            }
        }
        // STEP-02: Give a new whole plan the three main meals unless this request names its meals (mealsQuote).
        // A meal limit belongs to the plan it was asked for: a new whole plan keeps fewer than the three main meals only when the user's own words in this
        // request name them (mealsQuote), so a limit read from an earlier plan's state is not carried into the new one.
        if (input.NewPlan && input.Scope == "full" && !MainMeals.All(context.State.MealSlots.Contains) && !RequestQuoted(context, input.MealsQuote))
        {
            telemetry.Record("new_plan_meals_reset", context.ConversationId, context.TurnId, context.AttemptId, new { meals = context.State.MealSlots, quoted = input.MealsQuote });
            context.State = context.State with { MealSlots = [.. MainMeals.Concat(context.State.MealSlots.Except(MainMeals))] };
        }
        // STEP-03: Carry the plan's price wish and order, and for a new whole plan drop the places and replaced dishes of the earlier plan.
        // The price wish stands until it is dropped: a ranking that sends none keeps the plan's, unless it is a new plan or the budget changed in this call
        // (a budget stated after a price wish replaces it); "none" drops it.
        var priceTier = input.PriceTier == "none" ? null
            : input.PriceTier ?? (!input.NewPlan && context.State.BudgetAmount == budgetBefore ? context.State.PlanPriceTier : null);
        // The plan's order (likes or rating) stands the same way: a ranking that sends no sortBy keeps the plan's, and a new plan starts from what it says.
        // "taste" takes the plan back to the user's taste: the likes order stands until the model reads that change, a ranking with no sortBy keeps it.
        var sortBy = input.SortBy == "taste" ? null : input.SortBy ?? (!input.NewPlan ? context.State.PlanSortBy : null);
        input = input with { PriceTier = priceTier, SortBy = sortBy };
        context.State = context.State with { PlanWish = planWish, PlanPriceTier = priceTier, PlanSortBy = sortBy };
        // A new plan on its own basis ("lập lịch các món mọi người thích", "bỏ các ràng buộc và lập lịch các món ngọt"): the places of the earlier plan are
        // the backend's state, which the model cannot clear, so they are dropped here unless the user named places in this turn; otherwise every later plan
        // would keep the days of an itinerary the user has moved on from. A trip area the backend located (with its pin) goes too;
        // a point the user pinned on the map stays. Tastes, notes and dish requests are the model's state.
        // A message that names the trip's own place again ("lập lịch 3 ngày ở Đống Đa" over a Đống Đa trip) keeps it even when no locate_places ran this turn:
        // the read step heard that place, so the new plan is still about it.
        var heardOwnPlace = context.ReadPlace is { } heard && (AgentScopedPlanning.SamePlace(heard, context.State.NamedAreaLabel) ||
            (context.State.DayAreas ?? []).Any(day => AgentScopedPlanning.SamePlace(heard, day.Label)));
        if (input.NewPlan && input.Scope == "full" && !context.LocatedThisTurn && !context.ReplanAfterConfirmation && !heardOwnPlace &&
            (context.State.DayAreas is { Length: > 0 } || context.State.NamedAreaLabel is not null))
        {
            var namedOrigin = context.State is { OriginMode: "pinned", NamedAreaLabel: { } label } && label == context.State.OriginLabel;
            telemetry.Record("new_plan_places_dropped", context.ConversationId, context.TurnId, context.AttemptId,
                new { days = context.State.DayAreas?.Length ?? 0, area = context.State.NamedAreaLabel });
            context.State = context.State with
            {
                DayAreas = null, WidenedMeals = null, PendingDayArea = null, NamedAreaLabel = null, OriginZone = null, OriginWards = null,
                OriginMode = namedOrigin ? "none" : context.State.OriginMode, OriginLatitude = namedOrigin ? null : context.State.OriginLatitude,
                OriginLongitude = namedOrigin ? null : context.State.OriginLongitude, OriginLabel = namedOrigin ? null : context.State.OriginLabel,
                RadiusKm = namedOrigin ? null : context.State.RadiusKm
            };
            context.PlacesDropped = true;
        }
        // The dishes swapped out of earlier plans belong to those plans: a whole new plan starts without them, so it is not ranked over a shrinking catalog.
        if (input.NewPlan && input.Scope == "full" && context.State.ReplacedDishNames is not null) context.State = context.State with { ReplacedDishNames = null };
        context.FirstRecommendation ??=new AgentPlanChoice(input.FromOffered, input.OfferedListIds, input.OfferedMeals, input.Wish);
        // STEP-04: When AgentScopedPlanning.IsLongTrip(context.State) holds, context.State.MealSlots.Length is 0 and context.Source is not { Items.Length: > 0 }, set context.State.
        // Backend tự ghép chuyến dài theo bữa, nên phải biết các bữa ngay cả khi model không ghi mealSlots.
        if (AgentScopedPlanning.IsLongTrip(context.State) && context.State.MealSlots.Length == 0 && context.Source is not { Items.Length: > 0 })
            context.State = context.State with { MealSlots = ["breakfast", "lunch", "dinner"] };
        // STEP-05: Prepare state, then call rankedMeals.Clear.
        var state = context.State;
        _rankedMeals.Clear();
        context.PriceTiers.Clear();
        context.PlanWishApplied = null;
        context.WishShortMeals.Clear();
        // A plan in a province ANGI has no restaurant in, whether the model sent it as the call's province or put it in the trip state ("lập lịch ăn ở
        // Sài Gòn 3 ngày"): nothing is ranked, the trip stays as it was, and a web search gives places for reference in the same turn. Ranking it found
        // no dish, and the model asked "thử tìm thêm không?", which cost the user turns for the same empty result.
        var askedProvince = input.Province is not null && !ProvinceSearch.Same(input.Province, state.Province) ? input.Province : state.Province;
        if (askedProvince is not null && catalogSearch is not null && await catalogSearch.GetProvincesAsync(ct) is { Length: > 0 } catalogProvinceList &&
            !AgentPlaceResolver.IsProvince(askedProvince, catalogProvinceList))
        {
            var place = askedProvince.Trim();
            context.State = callStart;
            if (!context.NoDataPlaces.Contains(place)) context.NoDataPlaces.Add(place);
            // The days asked for this plan: those the read heard, else those of the call's state, whether or not the model also set the province there.
            // The query states them all, so for more days than the web gives the result says it covers only the first ones.
            var days = context.ReadState?.NumDays ?? context.ReadTrip.NumDays ?? state.NumDays;
            var web = StartNoDataWeb(context, place, $"Lịch ăn uống {days ?? AgentWebRequest.MaxDays} ngày ở {place}: mỗi ngày bữa sáng, trưa, tối, món nên ăn và quán nên thử.", days);
            return new
            {
                status = "province_without_data", rankingMode = "none", requestId = (Guid?)null, items = Array.Empty<object>(), provincesWithoutData = new[] { place }, webSearch = web,
                instruction = web
                    ? "ANGI chưa có quán ở nơi này; backend đang tìm tham khảo trên web và tự viết kết quả. Không lập lịch, không đổi tỉnh của lịch. Trả action=answer với một câu ngắn."
                    : $"ANGI chưa có quán ở nơi này và hôm nay lượt tìm trên web đã hết. Không lập lịch, không đổi tỉnh của lịch. Trả action=answer: một câu nói ANGI hiện chưa có dữ liệu món ăn ở đó" +
                      (AgentIntakePolicy.HasPlan(context) ? ", lịch hiện có giữ nguyên" : "") + " và hôm nay đã hết lượt tìm trên web; rồi kể 3–5 món đặc trưng nổi tiếng của nơi đó theo hiểu biết chung, chỉ tên món và một ý ngắn, không nêu tên quán."
            };
        }
        // STEP-06: Return the missing_trip_details result early when AgentReplyBuilder.TripDetailsQuestion() exists.
        // Chỉ ranking khi đã rõ tỉnh và số ngày (ngân sách không bắt buộc). Thiếu chúng là câu hỏi cho người dùng, không phải lỗi hợp đồng:
        // không throw để lượt chat không thành 503 và mất câu trả lời vừa gửi. Model đọc status này và tự hỏi.
        if (AgentReplyBuilder.TripDetailsQuestion(state) is not null)
        {
            context.TripDetailsMissing = true;
            return new { status = "missing_trip_details", rankingMode = "none", requestId = (Guid?)null, items = Array.Empty<object>() };
        }
        // STEP-07: Update context: State.
        // "Phải có món X" chỉ cần X ở một bữa; nếu để cả chuyến, bữa nào cũng bị lọc còn X và bữa sáng không có ứng viên.
        context.State = state = await PlaceNamedRequestsAsync(context, state, ct);
        // STEP-08: Prepare scope as AgentScope.
        var scope = new AgentScope(input.DayNumber, input.MealSlot);
        if (input.MaxPricePerMeal is < AgentStateValidator.MinPlausiblePrice) return PriceUnitError(context, input.MaxPricePerMeal.Value);
        // Tham số sai do model gửi (phạm vi, tag, topK, giá, bán kính...) được trả lại cho model để nó tự sửa trong cùng lượt,
        // thay vì làm hỏng cả lượt chat thành 503/409 như trước. Số vòng tool vẫn bị giới hạn ở orchestrator.
        // STEP-09: Run AgentProposalBuilder.ValidateScope.
        try { AgentProposalBuilder.ValidateScope(context, scope); }
        catch (ConflictException error) when (error.ErrorCode == "PROPOSAL_NOT_COMMITTABLE")
        {
            // STEP-10: On ConflictException when error.ErrorCode is "PROPOSAL_NOT_COMMITTABLE", return the result of ArgumentError.
            return ArgumentError(context, error.Message);
        }
        // STEP-11: Return the result of ArgumentError early when input.Scope is not ("full" or "day" or "slot"), (input.Scope is "full" and more.
        // full = cả chuyến; day = một ngày; slot = một bữa của một ngày.
        // Kiểm tra thêm giá VND, bán kính, số ID và topK để không vượt hợp đồng Recommendation.
        // "Thành phố Hà Nội" và "Hà Nội" là một tỉnh: so khớp chính xác từng chữ từng khiến lần gọi đầu bị từ chối và tốn thêm một lần gọi LLM (hội thoại 552).
        if (input.Province is not null && !ProvinceSearch.Same(input.Province, state.Province))
            return ArgumentError(context, $"province “{AgentReplyBuilder.Safe(input.Province)}” khác tỉnh của chuyến (“{AgentReplyBuilder.Safe(state.Province)}”). Dùng đúng tỉnh trong state, hoặc để province=null.");
        if (input.Scope is not ("full" or "day" or "slot") || input.Scope == "full" && (input.DayNumber.HasValue || input.MealSlot is not null) ||
            input.Scope is "day" or "slot" && !input.DayNumber.HasValue || input.Scope == "day" && input.MealSlot is not null || input.Scope == "slot" && input.MealSlot is null ||
            input.TopK < 1 || input.TopK > limits.MaxRanked || input.ExcludeDishIds is null || input.ExcludeDishIds.Length > 2000 || input.ExcludeDishIds.Any(x => x <= 0) ||
            input.TagIds is null || input.ExcludeTagIds is null || input.TagIds.Length > 100 || input.ExcludeTagIds.Length > 100 ||
            input.TagIds.Any(x => x <= 0) || input.ExcludeTagIds.Any(x => x <= 0) ||
            input.MaxPricePerMeal.HasValue && (input.MaxPricePerMeal < 0 || decimal.Truncate(input.MaxPricePerMeal.Value) != input.MaxPricePerMeal || input.MaxPricePerMeal > AgentStateValidator.MaxMoney) ||
            input.RadiusKm.HasValue && (input.RadiusKm < 1 || input.RadiusKm > 50) ||
            input.MaxLegKm.HasValue && (input.MaxLegKm < (decimal)AgentDayClustering.MinLegKm || input.MaxLegKm > (decimal)AgentDayClustering.MaxLegKm) ||
            input.PriceTier is not (null or "high" or "low") ||
            (input.OfferedListIds ?? []).Any(id => (state.OfferedLists ?? []).All(list => list.Id != id)) ||
            (input.OfferedMeals ?? []).Any(meal => meal is null || meal.DayNumber is not { } offeredDay || offeredDay < 1 || offeredDay > state.NumDays || !AgentStateValidator.Meals.Contains(meal.MealSlot)))
            return ArgumentError(context, "Phạm vi, topK, giá tối đa, bán kính, maxLegKm (0,5-30), priceTier, offeredListIds (chỉ id có trong offeredLists), offeredMeals (mỗi mục có dayNumber trong chuyến và mealSlot) hoặc danh sách ID không đúng hợp đồng get_recommendation.");
        // STEP-12: Load catalogTags through tags.GetTagsAsync.
        var catalogTags = await tags.GetTagsAsync(null, ct);
        // STEP-13: Prepare unknownTags through Concat().Distinct().Except().ToArray.
        var unknownTags = state.TagIds.Concat(state.ExcludeTagIds).Concat(input.TagIds).Concat(input.ExcludeTagIds)
            .Concat(state.MealRequests.SelectMany(request => request.TagIds)).Distinct().Except(catalogTags.Select(tag => tag.Id)).ToArray();
        // STEP-14: Return the result of ArgumentError early when unknownTags.Length > 0.
        if (unknownTags.Length > 0)
            return ArgumentError(context, $"Tag {string.Join(", ", unknownTags)} không có trong catalog. Chỉ dùng ID có trong catalogTags.");
        // A side kind (drinks, desserts, snacks) on a whole-trip ranking makes every meal of the trip that kind. Said once per turn, so the model either adds
        // it to one meal with edit_plan or, when the user does want the whole trip that way, sends the same call again and it runs.
        var sideKinds = catalogTags.Where(AgentScopedPlanning.ReplacesMain).Select(tag => tag.Id).ToHashSet();
        var newSideKinds = input.TagIds.Concat(state.TagIds).Except(callStart.TagIds).Where(sideKinds.Contains).Distinct().ToArray();
        if (input.Scope == "full" && newSideKinds.Length > 0 && !context.SideKindPlanChecked)
        {
            context.SideKindPlanChecked = true;
            context.State = callStart;
            return ArgumentError(context, string.Format(System.Globalization.CultureInfo.InvariantCulture, SideKindWholePlan, string.Join(", ", newSideKinds)));
        }
        // STEP-15: Prepare alternative.
        var alternative = context.Request.Command == "alternative" || input.Alternative;
        // STEP-16: When alternative is true and context.AlternativeScopes does not contain scope, call context.AlternativeScopes.Add.
        if (alternative && !context.AlternativeScopes.Contains(scope)) context.AlternativeScopes.Add(scope);
        // STEP-17: Prepare parts through HomogeneousScopes.
        // Ngày/bữa có khẩu vị hoặc yêu cầu món khác nhau được backend tự tách thành các phạm vi đồng nhất ngay trong lượt gọi này.
        // Model chỉ cần một lần gọi cho cả phạm vi; mỗi phần có vector, bộ lọc và grant riêng nên không lẫn ứng viên giữa các bữa.
        var parts = HomogeneousScopes(state, scope);
        // "Bữa trưa ngày 1 có món trong danh sách gợi ý, còn lại theo bạn": only the meals in offeredMeals take the suggested dishes, so each part
        // holding one of them is ranked meal by meal and the other meals stay with the whole catalog. Without offeredMeals the whole call takes them, as before.
        var offeredMeals = input.FromOffered ? (input.OfferedMeals ?? []).ToHashSet() : [];
        if (offeredMeals.Count > 0)
            parts = parts.SelectMany(part => AgentScopedPlanning.Slots(state, part).Any(slot => offeredMeals.Contains(new AgentScope(slot.Day, slot.Meal)))
                ? AgentScopedPlanning.Slots(state, part).Where(slot => state.MealSlots.Length == 0 || state.MealSlots.Contains(slot.Meal) || part.MealSlot == slot.Meal)
                    .Select(slot => new AgentScope(slot.Day, slot.Meal))
                : [part]).ToArray();
        // STEP-18: When parts.Length > 1, call telemetry.Record.
        // A day added past the next one ("lập thêm ngày 4" on a 2-day plan) leaves the days between with no meals: they are ranked in the same call, so the
        // trip never shows an empty day 3.
        short[] gapDays = [];
        if (scope is { DayNumber: { } askedDay, MealSlot: null } && context.Source is { Items.Length: > 0 } gapSource && state.NumDays is { } tripDays)
        {
            var lastPlanned = gapSource.Items.Max(item => item.DayNumber);
            gapDays = [.. Enumerable.Range(lastPlanned + 1, Math.Max(0, Math.Min(tripDays, askedDay - 1) - lastPlanned)).Select(day => (short)day)];
            if (gapDays.Length > 0)
            {
                parts = [.. gapDays.SelectMany(day => HomogeneousScopes(state, new AgentScope(day, null))), .. parts];
                telemetry.Record("gap_days_added", context.ConversationId, context.TurnId, context.AttemptId, new { days = gapDays });
            }
        }
        if (parts.Length > 1)
            telemetry.Record("scope_split", context.ConversationId, context.TurnId, context.AttemptId, new { parts = parts.Length });
        // STEP-19: Prepare usedNames as HashSet<string> and rankings as List<ScopedRanking>.
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        var rankings = new List<ScopedRanking>();
        // STEP-20: For each part in parts, prepare ranking through RankScopeAsync, return notice early when ranking.Notice exists and 1 more action(s).
        foreach (var part in parts)
        {
            var ranking = await RankScopeAsync(context, input, scope, part, catalogTags, alternative, usedNames, ct);
            if (ranking.Notice is { } notice) return notice;
            rankings.Add(ranking);
        }
        // STEP-21: Return the result of Notice early when rankings.All matches the filter.
        // Không có món phù hợp ở mọi bữa: trả danh sách rỗng/cảnh báo để model hỏi lại, không tự nới điều kiện.
        // A named place with no dish for any meal is refused as a place too thin for the plan, as one with some empty meals is below.
        // Only a place short by itself is refused: a meal emptied by a side kind or an offered list goes on as an empty meal the model words.
        var placeOnly = !NarrowedBeyondPlace(state, input, catalogTags);
        if (scope.MealSlot is null && placeOnly && rankings.All(x => x.RequestIds.Count == 0) && ShortPlace(context, state, scope) is { } emptyPlace)
            return await RefuseShortPlaceAsync(context, callStart, emptyPlace.Label, emptyPlace.Area, ct);
        if (rankings.All(x => x.RequestIds.Count == 0))
            return NoCandidates(context, state, input, rankings.Any(x => x.Coverage.Length > 0) ? AgentReplyBuilder.Coverage(context)
                : "Chưa tìm thấy món khả dụng đáp ứng các điều kiện hiện tại. Bạn có muốn điều chỉnh điều kiện hoặc chọn bữa khác không?");
        // STEP-22: Keep each day's meals close together, picking deeper in the same reco lists when needed.
        var (suggestedDays, legWarnings, suggestedTotal) = ArrangeDays(context, state, scope, input, rankings);
        // A plan inside a place the user named fills every meal of its days with a different dish from that place alone. A meal left empty or a dish used
        // twice means ANGI holds too few restaurants there: the whole plan is refused, the trip stays as it was and a web search gives places for reference.
        // An edit of one meal keeps reporting its empty meal instead.
        if (scope.MealSlot is null && placeOnly && ShortPlace(context, state, scope) is { } shortPlace)
            return await RefuseShortPlaceAsync(context, callStart, shortPlace.Label, shortPlace.Area, ct);
        // STEP-23: Prepare coverage through rankings.SelectMany(filtered).ToArray and returned through DistinctBy(filtered).Count.
        var coverage = rankings.SelectMany(x => x.Coverage).ToArray();
        var returned = rankings.SelectMany(x => x.Picked).DistinctBy(x => x.Id).Count();
        // STEP-24: Update context: ToolNotice.
        // A meal emptied for distance is told through the far-meal warning below, not as "no result".
        context.ToolNotice = returned == 0 && context.FarMeals.Count == 0
            ? (coverage.Length > 0 ? AgentReplyBuilder.Coverage(context)
                : "Chưa có kết quả gợi ý khả dụng cho phạm vi này. Bạn có muốn điều chỉnh điều kiện không?")
            : null;
        // STEP-25: Prepare personalized through rankings.SelectMany(filtered).All, coverageWarning from rankings.Any, warnings from Array.Empty and more.
        var personalized = rankings.SelectMany(x => x.RequestIds).All(id => id.HasValue);
        // STEP-26: A meal emptied for distance earlier that this ranking arranged a close dish for is open again; meals left empty now because nothing was
        // close enough are allowed empty in the draft (SkippedMeals, and DistanceSkippedMeals so a later ranking can open them) and told to the model as facts.
        if (state.DistanceSkippedMeals is { Length: > 0 } distanceSkipped && distanceSkipped.Where(meal => meal.DayNumber is { } day && context.ArrangedPicks.ContainsKey((day, meal.MealSlot ?? ""))).ToArray() is { Length: > 0 } reopened)
        {
            telemetry.Record("distance_skips_reopened", context.ConversationId, context.TurnId, context.AttemptId, new { meals = reopened.Length });
            context.State = state = state with { SkippedMeals = Nonempty(state.SkippedMeals?.Except(reopened)), DistanceSkippedMeals = Nonempty(distanceSkipped.Except(reopened)) };
        }
        string[] farWarnings = [];
        if (context.FarMeals.Count > 0)
        {
            var far = context.FarMeals.Select(x => new AgentScope(x.DayNumber, x.MealSlot)).ToArray();
            context.State = state = state with { SkippedMeals = (state.SkippedMeals ?? []).Concat(far).Distinct().ToArray(),
                DistanceSkippedMeals = (state.DistanceSkippedMeals ?? []).Concat(far).Distinct().ToArray() };
            farWarnings = [.. context.FarMeals.Select(x => $"Ngày {x.DayNumber}, {AgentReplyBuilder.Meal(x.MealSlot)}: " + (x.Reason == AgentFarMeal.FromPlace
                ? $"ANGI chưa có quán hợp bữa này ở {x.Place ?? "nơi người dùng chọn"}" + (x.NearestKm is { } km ? $", gần nhất cách {km:0.#} km" : "")
                : x.Reason == AgentFarMeal.FromTrip
                ? $"không có quán nào trong {AgentDayClustering.HardLegKm:0} km quanh khu vực các ngày khác của chuyến đi" + (x.NearestKm is { } trip ? $", gần nhất cách {trip:0.#} km" : "")
                : $"không có quán nào trong {AgentDayClustering.HardLegKm:0} km quanh các bữa khác của ngày" + (x.NearestKm is { } leg ? $", gần nhất cách {leg:0.#} km" : "")) +
                ". Bữa này để trống: không đặt món nào vào đó, nói rõ điều này với người dùng và hỏi họ có muốn thêm bữa này ở chỗ khác không.")];
        }
        var coverageWarning = coverage.Any(meal => meal.AvailableCount == 0 && !context.FarMeals.Any(far => far.DayNumber == meal.DayNumber && far.MealSlot == meal.MealSlot))
            ? "Có bữa chưa có ứng viên phù hợp trong kết quả này. Kiểm tra mealCoverage và lấy gợi ý riêng cho bữa đó trước khi kết luận thiếu món."
            : rankings.Any(x => !x.PerMeal && x.ExpectedMeals > x.Picked.Count) ? "Có thể chưa đủ lựa chọn cho các bữa; cần lấy thêm gợi ý hoặc hỏi người dùng, không tự nới điều kiện." : null;
        string[] warnings = [.. personalized ? Array.Empty<string>() : ["Đang dùng thứ tự đánh giá thay cho cá nhân hóa."], .. legWarnings, .. farWarnings,
            .. gapDays.Length > 0
                ? [$"Lịch hiện chỉ có đến ngày {gapDays[0] - 1}, nên {string.Join(", ", gapDays.Select(day => $"ngày {day}"))} cũng đã được xếp: đưa các ngày đó vào bản nháp " +
                   "và editMeals cùng ngày được yêu cầu, và nói ngắn gọn với người dùng rằng các ngày ở giữa cũng đã được lên lịch."]
                : Array.Empty<string>(),
            .. input.FromOffered && context.OfferedShortfall.Count > 0
                ? [$"Các món vừa gợi ý không đủ cho {string.Join(", ", context.OfferedShortfall.Distinct().Select(meal => AgentReplyBuilder.Meal(meal)))} nên các bữa đó lấy món khác trên ANGI; nói ngắn gọn điều này với người dùng."]
                : Array.Empty<string>(),
            .. context.OfferedTooFew is { } few
                ? [$"Danh sách vừa gợi ý chỉ có {few.Listed} món cho {few.Meals} bữa: các món trong danh sách được ưu tiên xếp trước, các bữa còn lại lấy món khác trên ANGI hợp khẩu vị. Nói ngắn gọn điều này với người dùng."]
                : Array.Empty<string>()];
        var candidateCount = rankings.Sum(x => x.CandidateCount);
        var ignoredCount = rankings.Sum(x => x.IgnoredCount);
        var mealCoverage = coverage.Select(x => new { x.DayNumber, x.MealSlot, x.AvailableCount, x.RequiredTags });
        // Ngân sách chia đều cho các bữa: mốc giá để model chọn món vừa túi tiền, không phải bộ lọc (một bữa có thể đắt hơn nếu bữa khác rẻ hơn).
        var budgetPerMeal = AgentScopedPlanning.BudgetPerMeal(state);
        // suggestedDays already prefers dishes within budgetPerMeal; budgetFits=false means even those picks cost more than the budget, so the model asks about it.
        bool? budgetFits = state.BudgetAmount is { } budget && suggestedTotal is { } suggestedSum ? suggestedSum <= budget : null;
        // A priceTier ranking says, per meal, what it kept and where ANGI's prices end; atTop means no dearer (or cheaper) dish of that meal exists.
        var priceTiers = context.PriceTiers.Count == 0 ? null : context.PriceTiers.Select(pair => new { mealSlot = pair.Key == "all" ? null : pair.Key, keptFrom = pair.Value.From,
            keptTo = pair.Value.To, kept = pair.Value.Kept, cheapestOnAngi = pair.Value.Lowest, dearestOnAngi = pair.Value.Highest,
            atTop = input.PriceTier == "low" ? pair.Value.From == pair.Value.Lowest : pair.Value.To == pair.Value.Highest }).ToArray();
        // STEP-27: Return the anonymous result early when rankings.Count is 1.
        // Payload gọn cho LLM: tọa độ do backend tự tra khi tính tuyến, bữa ăn nằm ở allowedMealSlots nên tags chỉ giữ mã loại món.
        // Giữ thông báo fallback để model không mô tả thứ tự theo đánh giá là ranking cá nhân hóa.
        if (rankings.Count == 1)
            return new
            {
                rankingMode = personalized ? "personalized" : "rating_fallback",
                selectionScope = new { scope.DayNumber, scope.MealSlot },
                candidateCount, ignoredCount, returnedCount = returned, mealCoverage, coverageWarning, warnings, budgetPerMeal, suggestedTotal, budgetFits, priceTiers, keptChoice, placesDropped = context.PlacesDropped ? true : (bool?)null,
                wish = state.PlanWish, wishApplied = context.PlanWishApplied, wishShortMeals = context.WishShortMeals.Count > 0 ? context.WishShortMeals.Distinct().ToArray() : null,
                suggestedDays, items = Items(rankings[0], state)
            };
        // STEP-28: Return the anonymous result.
        // Phạm vi đã tách: mỗi scopedResults có selectionScope riêng, món chỉ được dùng đúng ngày/bữa của phần đó.
        return new
        {
            rankingMode = personalized ? "personalized" : "rating_fallback",
            selectionScope = new { scope.DayNumber, scope.MealSlot },
            candidateCount, ignoredCount, returnedCount = returned, mealCoverage, coverageWarning, warnings, budgetPerMeal, suggestedTotal, budgetFits, priceTiers, keptChoice, placesDropped = context.PlacesDropped ? true : (bool?)null,
            wish = state.PlanWish, wishApplied = context.PlanWishApplied, wishShortMeals = context.WishShortMeals.Count > 0 ? context.WishShortMeals.Distinct().ToArray() : null,
            suggestedDays, scopedResults = rankings.Select(x => new { selectionScope = new { x.Scope.DayNumber, x.Scope.MealSlot }, items = Items(x, state) })
        };
    }

    /// <summary>
    /// The first place named for a day of this scope that the arrangement could not fill: a meal of that day left empty, or one dish (by name) in two meals of
    /// the named days. Dishes the user named are theirs to repeat. Null when every named day is full with different dishes, or no day of the scope is named.
    /// </summary>
    private static (string Label, NearbyArea Area)? ShortPlace(AgentContext context, AgentState state, AgentScope scope)
    {
        // STEP-01: Keep the days of the scope bound to a place the user named.
        var named = AgentScopedPlanning.Slots(state, scope).Select(slot => slot.Day).Distinct()
            .Select(day => (Day: day, Area: AgentScopedPlanning.NamedArea(state, day))).Where(x => x.Area is not null).ToDictionary(x => x.Day, x => x.Area!);
        if (named.Count == 0) return null;
        string Label(short day) => state.DayAreas?.FirstOrDefault(x => x.DayNumber == day)?.Label ?? state.NamedAreaLabel ?? "nơi bạn chọn";
        // STEP-02: A named day with a meal left empty is short.
        if (context.FarMeals.FirstOrDefault(meal => named.ContainsKey(meal.DayNumber)) is { } empty) return (Label(empty.DayNumber), named[empty.DayNumber]);
        // STEP-03: A dish name used twice over the named days, counting the meals kept outside this scope, is short as well.
        var picks = context.ArrangedNames.Where(pair => named.ContainsKey(pair.Key.DayNumber) && !Named(state, pair.Key.DayNumber, pair.Key.MealSlot))
            .Select(pair => (pair.Key.DayNumber, Name: pair.Value))
            .Concat((context.Source?.Items ?? []).Where(item => !scope.Contains(item) && named.ContainsKey(item.DayNumber) && item.DishName is not null &&
                !Named(state, item.DayNumber, item.MealSlot)).Select(item => (item.DayNumber, Name: AgentScopedPlanning.Normalize(item.DishName) ?? "")))
            .ToArray();
        return picks.GroupBy(pick => pick.Name).FirstOrDefault(group => group.Count() > 1) is { } repeated
            ? (Label(repeated.First().DayNumber), named[repeated.First().DayNumber]) : null;
    }

    /// <summary>
    /// Refuses a plan the named place has too few restaurants for: the trip goes back to how this call found it, no draft may be made this turn, and a web
    /// search gives places for reference when the user has one left today.
    /// </summary>
    private async Task<object> RefuseShortPlaceAsync(AgentContext context, AgentState callStart, string label, NearbyArea area, CancellationToken ct)
    {
        // STEP-01: Count the restaurants of the place, as the reply states them.
        var places = catalogSearch is null ? [] : await catalogSearch.GetPublicPlacesAsync(ct);
        var count = places.Count(place => area.Contains(place.Latitude, place.Longitude, place.Ward));
        // The days of the plan asked in this call, not those of the trip it is refused against.
        // The days the read step heard in this message first: a call state can still carry the trip's earlier duration (a 3-day trip asked as 1 day).
        var days = context.ReadState?.NumDays ?? context.ReadTrip.NumDays ?? context.State.NumDays ?? callStart.NumDays;
        // STEP-02: Keep the trip as it was and refuse any plan of this turn.
        context.State = callStart;
        context.ArrangedPicks.Clear();
        context.ArrangedNames.Clear();
        var reason = string.Format(System.Globalization.CultureInfo.InvariantCulture, ShortPlaceReason, count, AgentReplyBuilder.Safe(label), days is { } d ? $"{d} ngày" : "chuyến này");
        context.PlanRefusal = string.Format(System.Globalization.CultureInfo.InvariantCulture, ShortPlaceRefusal, reason,
            AgentIntakePolicy.HasPlan(context) ? " Lịch hiện có giữ nguyên." : "");
        telemetry.Record("place_too_few_restaurants", context.ConversationId, context.TurnId, context.AttemptId, new { place = label, restaurants = count, days });
        // STEP-03: Start a web search for the place, answered with the web places under the reason as its opening.
        var place = string.IsNullOrWhiteSpace(callStart.Province) ? label : $"{label}, {callStart.Province}";
        var web = StartNoDataWeb(context, label, $"Lịch ăn uống {days ?? AgentWebRequest.MaxDays} ngày ở {place}: mỗi ngày bữa sáng, trưa, tối, món nên ăn và quán nên thử.", days);
        if (web) context.NoDataWebOpening = $"{reason}, mình tìm tham khảo trên web cho bạn nè:";
        return new
        {
            status = "place_too_few_restaurants", rankingMode = "none", requestId = (Guid?)null, items = Array.Empty<object>(), place = label, restaurants = count, webSearch = web,
            instruction = web
                ? "Backend đang tìm tham khảo trên web và tự viết kết quả. Không lập lịch, không đổi lịch. Trả action=answer với một câu ngắn."
                : context.PlanRefusal + " Lượt này không tìm được trên web: kể thêm 3–5 món nên ăn ở nơi đó theo hiểu biết chung, chỉ tên món và một ý ngắn, không nêu tên quán."
        };
    }

    /// <summary>The once-per-turn reminder that a side kind on a whole-trip ranking makes every meal that kind: {0} is the tag ids.</summary>
    public const string SideKindWholePlan = "tagIds {0} là loại món phụ (đồ uống, tráng miệng, ăn vặt): với scope=full, mọi bữa của cả lịch sẽ chỉ còn loại đó và lịch hiện có bị thay. " +
        "Nếu người dùng chỉ muốn thêm loại này vào một bữa, dùng edit_plan op add với kindTagIds cho đúng ngày và bữa đó. " +
        "Chỉ gọi lại y nguyên lệnh này khi người dùng thật sự muốn cả lịch chỉ gồm loại món đó.";

    /// <summary>
    /// True when this ranking narrows the pool beyond the named place: a side kind replacing the main dish, or only the dishes of an offered list.
    /// A meal left empty then comes from those conditions, not from a place with too few restaurants, so the place refusal does not apply.
    /// </summary>
    private static bool NarrowedBeyondPlace(AgentState state, AgentRecommendationInput input, IReadOnlyCollection<Domain.Entities.Tag> catalogTags)
    {
        var sideKinds = catalogTags.Where(AgentScopedPlanning.ReplacesMain).Select(tag => tag.Id).ToHashSet();
        return input.FromOffered || (input.TagIds ?? []).Concat(state.TagIds).Concat(state.MealRequests.SelectMany(request => request.TagIds)).Any(sideKinds.Contains);
    }

    /// <summary>Why a named place cannot hold the plan: {0} is its restaurant count, {1} the place, {2} the days.</summary>
    public const string ShortPlaceReason = "ANGI mới có {0} quán ở {1}, chưa đủ để lập lịch {2} mà không bỏ trống bữa hay lặp món";

    /// <summary>The instruction of a turn whose named place has too few restaurants for the plan: {0} is the reason, {1} says the saved plan stays, or is empty.</summary>
    public const string ShortPlaceRefusal = "{0}: không lập lịch và không đổi lịch trong lượt này, không gọi get_recommendation hay edit_plan, không lấy quán ở khu khác thay cho nơi đó.{1} " +
        "Trả action=answer: nói đúng lý do trên, không liệt kê món của ANGI.";

    /// <summary>The meals as an array, or null when none are left, so state stays free of empty backend fields.</summary>
    private static AgentScope[]? Nonempty(IEnumerable<AgentScope>? meals) => meals?.ToArray() is { Length: > 0 } left ? left : null;

    /// <summary>
    /// Keeps the meals of each day in scope close together (<see cref="AgentDayClustering"/>). A day or trip scope returns one dish per
    /// meal per day for the model to take; an edit of one meal puts the dishes near the day's other meals first. Dishes picked from deeper
    /// in a reco list get the grant of that same list, so nothing outside the ranked, filtered candidates is ever offered.
    /// </summary>
    private static (object[] Days, string[] Warnings, decimal? Total) ArrangeDays(AgentContext context, AgentState state, AgentScope scope,
        AgentRecommendationInput input, List<ScopedRanking> rankings)
    {
        var legKm = input.MaxLegKm is { } stated ? Math.Clamp((double)stated, AgentDayClustering.MinLegKm, AgentDayClustering.MaxLegKm) : AgentDayClustering.DefaultLegKm;
        static (double Latitude, double Longitude)? Position(ANGI.Domain.Entities.Dish dish) =>
            dish.Restaurant is { } restaurant ? ((double)restaurant.Latitude, (double)restaurant.Longitude) : null;
        // Một bữa: đưa món gần các bữa còn lại của ngày lên đầu, rồi chỉ gửi model đúng số món nó xin.
        if (scope.DayNumber is { } slotDay && scope.MealSlot is { } slotMeal)
        {
            var neighbours = Neighbours(context, scope);
            // A dish the user named for this meal is theirs to take wherever it is; otherwise nothing beyond the hard leg from the meals next to it is offered,
            // also when one meal is fetched on its own.
            var adjacent = Named(state, slotDay, slotMeal) ? [] : AgentDayClustering.Adjacent(slotMeal, DayPoints(context, slotDay, slotMeal, false));
            foreach (var ranking in rankings)
            {
                if (neighbours.Length == 0 || ranking.Pools?.GetValueOrDefault(slotMeal) is not { Length: > 0 } pool) continue;
                var close = AgentDayClustering.WithinHardLeg(pool, Position, adjacent, out var nearestKm);
                if (close.Length == 0 && !context.FarMeals.Any(x => x.DayNumber == slotDay && x.MealSlot == slotMeal))
                    context.FarMeals.Add(new(slotDay, slotMeal, nearestKm, state.DayAreas?.FirstOrDefault(x => x.DayNumber == slotDay)?.Label ?? state.NamedAreaLabel, AgentFarMeal.FromMeals));
                var keep = AgentDayClustering.NearNeighbours(close, Position, neighbours, legKm).Take(Math.Max(1, input.TopK)).ToArray();
                foreach (var dish in keep) Promote(context, ranking.Scope.DayNumber, slotMeal, dish.Id);
                ranking.Picked.Clear();
                ranking.Picked.AddRange(keep);
                ranking.ChosenByMeal[slotMeal] = keep;
            }
            return ([], [], null);
        }
        var meals = AgentStateValidator.Meals.Where(state.MealSlots.Contains).ToArray();
        if (meals.Length < 2) return ([], [], null);
        // The days ranked in this call: the scope's own and the empty days between the plan and a day added past it.
        var days = AgentScopedPlanning.Slots(state, scope).Select(slot => slot.Day).Concat(rankings.Select(ranking => ranking.Scope.DayNumber).OfType<short>())
            .Distinct().Order().ToArray();
        var dishes = new Dictionary<int, ANGI.Domain.Entities.Dish>();
        var options = new Dictionary<(short, string), IReadOnlyList<AgentDayClustering.Option>>();
        var budgetPerMeal = AgentScopedPlanning.BudgetPerMeal(state);
        ScopedRanking? Owner(short day, string meal) => rankings.FirstOrDefault(ranking => ranking.Scope.Covers(new AgentScope(day, meal)) && ranking.Pools?.ContainsKey(meal) == true);
        // Without an itinerary (no place named per day, no zone of several places) every day stays around one area: the days kept outside this fetch, else the
        // first day arranged now. A day of an itinerary follows its own place instead.
        var oneArea = state.DayAreas is not { Length: > 0 } && !AgentScopedPlanning.HasZoneOrigin(state);
        var keptDays = (context.Source?.Items ?? []).Where(item => !scope.Contains(item)).Select(item => item.DayNumber).ToHashSet();
        var center = !oneArea ? null : AgentDayClustering.Centroid((context.Source?.Items ?? [])
            .Where(item => !scope.Contains(item) && item.Latitude.HasValue && item.Longitude.HasValue).Select(item => ((double)item.Latitude!.Value, (double)item.Longitude!.Value))
            .Concat(context.ArrangedPoints.Where(pair => !days.Contains(pair.Key) && !keptDays.Contains(pair.Key)).SelectMany(pair => pair.Value.Select(point => (point.Latitude, point.Longitude))))
            .ToArray());
        short? centerDay = null;
        // A day of an itinerary with no place of its own ("ngày 2 đi tự do") stays around the place of the nearest day that has one, the day before
        // first, so the trip does not jump across the province between days. A day searching the trip's own origin (GPS, a pinned point) keeps it.
        (double Latitude, double Longitude, string? Label)? DayAnchor(short day)
        {
            if (oneArea) return center is { } middle && day != centerDay ? (middle.Latitude, middle.Longitude, state.NamedAreaLabel) : null;
            if (state.DayAreas is not { Length: > 0 } areas || areas.Any(area => area.DayNumber == day) || AgentScopedPlanning.Area(state, day) is not null) return null;
            var nearest = areas.OrderBy(area => Math.Abs(area.DayNumber - day)).ThenBy(area => area.DayNumber > day).First();
            return ((double)nearest.Latitude, (double)nearest.Longitude, nearest.Label);
        }
        // Món giữ nguyên ở các ngày ngoài phạm vi không được lặp lại ở ngày đang xếp.
        // Dishes arranged earlier in this turn for the days outside this fetch count too: they replace the old draft's dishes on those days.
        // A meal the read step left out of this message ("ngày 1 Cầu Giấy, ngày 2 Long Biên" over a 3-day plan) keeps its dish even when the tool fetched the
        // whole trip, because the draft is bounded to the read scopes afterwards (AgentProposalBuilder.WithReadScopes); its name counts as used as well.
        var readScopes = context.ReadScopes is { Length: > 0 } read && !read.Contains(new AgentScope()) ? read : null;
        bool Kept(AgentItem item) => !scope.Contains(item) || readScopes is not null && !readScopes.Any(edit => edit.Contains(item));
        var used = (context.Source?.Items ?? []).Where(Kept).Select(item => AgentScopedPlanning.Normalize(item.DishName))
            .OfType<string>().Concat(context.ArrangedNames.Where(pair => !days.Contains(pair.Key.DayNumber)).Select(pair => pair.Value))
            .ToHashSet(StringComparer.Ordinal);
        var widenedMeals = new HashSet<(short Day, string Meal)>();
        // A day with its own place (not a zone of several places) keeps its meals near that place: reco's radius alone grows until it holds enough
        // restaurants, and inside it the taste ranking took dishes 6-8 km across the city while nearer ones existed ("ngày 2 đi Tây Hồ" gave Đống Đa).
        (double Latitude, double Longitude, string Label)? OwnPlace(short day) => state.DayAreas?.FirstOrDefault(area => area.DayNumber == day) is { } own &&
            own.Zone is not { Length: > 1 } ? ((double)own.Latitude, (double)own.Longitude, own.Label) : null;
        var placeWidened = new Dictionary<(short Day, string Meal), string>();
        // The nearest dish of any meal to each day's own place, straight line: none within EmptyPlaceKm means ANGI has no restaurant there.
        var placeNearestKm = new Dictionary<short, double>();
        // How many meals of this arrangement each restaurant fills, so one restaurant does not take a whole day or many days.
        var restaurantUses = new Dictionary<long, int>();
        IReadOnlyList<AgentDayClustering.Option> Candidates(short day, string meal)
        {
            if (options.TryGetValue((day, meal), out var known)) return known;
            var list = Affordable((Owner(day, meal)?.Pools![meal] ?? []).Where(dish => Position(dish) is not null), budgetPerMeal).Select(dish =>
            {
                dishes[dish.Id] = dish;
                var (latitude, longitude) = Position(dish)!.Value;
                return new AgentDayClustering.Option(dish.Id, AgentScopedPlanning.Normalize(dish.Name)!, latitude, longitude, dish.RestaurantId);
            }).ToArray();
            if (OwnPlace(day) is { } place && list.Length > 0)
            {
                var nearest = list.Min(option => AgentDayClustering.Km(place.Latitude, place.Longitude, option.Latitude, option.Longitude));
                placeNearestKm[day] = Math.Min(nearest, placeNearestKm.GetValueOrDefault(day, double.MaxValue));
                list = AgentDayClustering.AroundPlace(list, (place.Latitude, place.Longitude), out var widened, out _, used);
                if (widened) placeWidened[(day, meal)] = place.Label;
            }
            else if (DayAnchor(day) is { } anchor && list.Length > 0)
            {
                list = AgentDayClustering.AroundCenter(list, (anchor.Latitude, anchor.Longitude), out var widened, out var nearestKm, used);
                if (list.Length == 0 && !context.FarMeals.Any(x => x.DayNumber == day && x.MealSlot == meal))
                    context.FarMeals.Add(new(day, meal, nearestKm, anchor.Label, AgentFarMeal.FromTrip));
                else if (widened) widenedMeals.Add((day, meal));
            }
            return options[(day, meal)] = list;
        }
        // Day by day (Arrange walks the days in order with the same used names), so the first day arranged can set the trip's center for the rest.
        var arranged = new List<AgentDayClustering.DayPlan>();
        foreach (var day in days)
        {
            var dayPlans = AgentDayClustering.Arrange([day], meals, Candidates, legKm, used, at => StartPoint(state, at), restaurantUses);
            arranged.AddRange(dayPlans);
            if (oneArea && center is null && dayPlans is [{ Meals.Length: > 0 } first, ..])
            {
                center = AgentDayClustering.Centroid([.. first.Meals.Select(pick => (pick.Dish.Latitude, pick.Dish.Longitude))]);
                centerDay = day;
            }
        }
        var plans = arranged.ToArray();
        // The even per-meal share alone can leave the total a little over a budget the trip can meet; cheaper dishes of the same meal close the gap.
        var keptOutside = (context.Source?.Items ?? []).Where(item => !scope.Contains(item)).Sum(item => item.Price);
        if (state.BudgetAmount is { } tripBudget)
            plans = AgentDayClustering.FitBudget(plans, Candidates, id => dishes[id].Price, tripBudget - keptOutside, legKm);
        // A meal the 10 km leg left empty takes the cheapest dish within 10 km of the day's other meals from every dish the meal could take, not only the
        // price share reco ranked, so a budget plan does not leave meals empty while the budget has room. It is taken only while the whole trip stays within
        // the user's budget: the budget is never raised.
        var stretched = new List<(short DayNumber, string MealSlot, decimal Price)>();
        if (plans.Any(plan => plan.Skipped is { Length: > 0 }))
        {
            var running = keptOutside + plans.SelectMany(plan => plan.Meals).Sum(pick => dishes[pick.Dish.DishId].Price);
            var takenNames = plans.SelectMany(plan => plan.Meals).Select(pick => pick.Dish.Name).Concat(used).ToHashSet(StringComparer.Ordinal);
            plans = plans.Select(plan =>
            {
                if (plan.Skipped is not { Length: > 0 } skipped || plan.Meals.Length == 0) return plan;
                var picks = plan.Meals.ToList();
                var left = new List<AgentDayClustering.SkippedMeal>();
                foreach (var skip in skipped)
                {
                    var owner = Owner(plan.DayNumber, skip.MealSlot);
                    var template = context.Grants.Concat(context.ReserveGrants).LastOrDefault(grant => grant.MealSlot == skip.MealSlot && grant.DayNumber == owner?.Scope.DayNumber);
                    var wider = (owner?.Wider?.GetValueOrDefault(skip.MealSlot) ?? []).Where(dish => Position(dish) is { } at &&
                        !takenNames.Contains(AgentScopedPlanning.Normalize(dish.Name)!) && (DayAnchor(plan.DayNumber) is not { } anchor ||
                            AgentDayClustering.RoadKm(anchor.Latitude, anchor.Longitude, at.Latitude, at.Longitude) <= AgentDayClustering.HardLegKm)).OrderBy(dish => dish.Price).ToArray();
                    var adjacent = AgentDayClustering.Adjacent(skip.MealSlot, picks.Select(pick => (pick.MealSlot, pick.Dish.Latitude, pick.Dish.Longitude)).ToList());
                    var close = AgentDayClustering.WithinHardLeg(wider, Position, adjacent, out _);
                    var dish = close.FirstOrDefault(candidate => state.BudgetAmount is not { } budget || running + candidate.Price <= budget);
                    if (owner is null || template is null || dish is null) { left.Add(skip); continue; }
                    var (latitude, longitude) = Position(dish)!.Value;
                    var option = new AgentDayClustering.Option(dish.Id, AgentScopedPlanning.Normalize(dish.Name)!, latitude, longitude);
                    dishes[dish.Id] = dish;
                    picks.Add(new(skip.MealSlot, option));
                    takenNames.Add(option.Name);
                    running += dish.Price;
                    context.Grants.Add(template with { DishIds = [dish.Id], RequestId = null });
                    stretched.Add((plan.DayNumber, skip.MealSlot, dish.Price));
                }
                var ordered = picks.OrderBy(pick => Array.IndexOf(meals, pick.MealSlot)).ToArray();
                var legs = ordered.Zip(ordered.Skip(1), (a, b) => Math.Round(AgentDayClustering.RoadKm(a.Dish.Latitude, a.Dish.Longitude, b.Dish.Latitude, b.Dish.Longitude), 1)).ToArray();
                return plan with { Meals = ordered, LegsKm = legs, Skipped = left.Count > 0 ? [.. left] : null };
            }).ToArray();
        }
        foreach (var plan in plans)
            foreach (var pick in plan.Meals)
            {
                var owner = Owner(plan.DayNumber, pick.MealSlot)!;
                var dish = dishes[pick.Dish.DishId];
                var chosen = owner.ChosenByMeal.GetValueOrDefault(pick.MealSlot) ?? [];
                if (chosen.All(other => other.Id != dish.Id)) owner.ChosenByMeal[pick.MealSlot] = [dish, .. chosen];
                if (owner.Picked.All(other => other.Id != dish.Id)) owner.Picked.Add(dish);
                Promote(context, owner.Scope.DayNumber, pick.MealSlot, dish.Id);
            }
        // Distances beyond the usual limit are told to the user: a leg between meals past legKm, and a meal taken farther than DefaultLegKm from the trip's area.
        string[] warnings = [.. plans.Where(plan => plan.LegsKm.Any(leg => leg > legKm)).Select(plan => $"Ngày {plan.DayNumber}: có chặng {plan.LegsKm.Max():0.#} km giữa hai bữa vì " +
                $"không có món phù hợp trong {legKm:0.#} km, nên đã lấy món trong {AgentDayClustering.HardLegKm:0} km. Nói rõ điều này với người dùng."),
            .. plans.SelectMany(plan => plan.Meals.Where(pick => widenedMeals.Contains((plan.DayNumber, pick.MealSlot))).Select(pick =>
                $"Ngày {plan.DayNumber}, {AgentReplyBuilder.Meal(pick.MealSlot)}: không có món phù hợp trong {AgentDayClustering.DefaultLegKm:0} km quanh khu vực các ngày khác của chuyến đi, " +
                $"nên đã lấy món trong {AgentDayClustering.HardLegKm:0} km. Nói rõ điều này với người dùng.")),
            .. plans.SelectMany(plan => plan.Meals.Where(pick => placeWidened.ContainsKey((plan.DayNumber, pick.MealSlot))).Select(pick =>
                $"Ngày {plan.DayNumber}, {AgentReplyBuilder.Meal(pick.MealSlot)}: ANGI không có món phù hợp trong {AgentDayClustering.DefaultLegKm:0} km quanh " +
                $"{placeWidened[(plan.DayNumber, pick.MealSlot)]}, nên đã lấy món gần nhất có được. Nói rõ điều này với người dùng.")),
            .. EmptyPlaceWarnings(context, plans, placeNearestKm, OwnPlace)];
        // Facts about distance for the model to tell the user, so a day far from its place is never shown without saying so: how far each picked dish and the
        // nearest dish of its meal are from the place named for the day, and whether the day is far from that place or has a long leg. Only coordinates are
        // read; the model writes the words.
        foreach (var plan in plans)
        {
            // The latest arrangement of a day replaces that day's earlier picks of this turn; the draft keeps them (AgentProposalBuilder.AlignToArranged).
            foreach (var key in context.ArrangedPicks.Keys.Where(key => key.DayNumber == plan.DayNumber).ToArray()) { context.ArrangedPicks.Remove(key); context.ArrangedNames.Remove(key); }
            foreach (var pick in plan.Meals) { context.ArrangedPicks[(plan.DayNumber, pick.MealSlot)] = pick.Dish.DishId; context.ArrangedNames[(plan.DayNumber, pick.MealSlot)] = pick.Dish.Name; }
            context.ClusteredMaxLegKm[plan.DayNumber] = plan.LegsKm.DefaultIfEmpty(0).Max();
            context.ArrangedPoints[plan.DayNumber] = [.. plan.Meals.Select(pick => (pick.MealSlot, pick.Dish.Latitude, pick.Dish.Longitude))];
            if (plan.StartKm is { } startKm) context.ClusteredStartKm[plan.DayNumber] = startKm;
            // A meal with no dish within HardLegKm of the day's other meals stays empty and is reported, never filled from far away.
            foreach (var skipped in plan.Skipped ?? [])
                if (!context.FarMeals.Any(x => x.DayNumber == plan.DayNumber && x.MealSlot == skipped.MealSlot))
                    context.FarMeals.Add(new(plan.DayNumber, skipped.MealSlot, skipped.NearestKm, state.DayAreas?.FirstOrDefault(x => x.DayNumber == plan.DayNumber)?.Label ?? state.NamedAreaLabel,
                        AgentFarMeal.FromMeals));
        }
        object[] suggested = plans.Select(plan =>
        {
            var from = StartPoint(state, plan.DayNumber);
            double? KmFrom(AgentDayClustering.Option dish) => from is { } point ? Math.Round(AgentDayClustering.Km(point.Latitude, point.Longitude, dish.Latitude, dish.Longitude), 1) : null;
            return (object)new
            {
                plan.DayNumber,
                meals = plan.Meals.Select(pick => new
                {
                    pick.MealSlot, pick.Dish.DishId, dishes[pick.Dish.DishId].Name, kmFromPlace = KmFrom(pick.Dish),
                    nearestKmFromPlace = from is null ? null : Candidates(plan.DayNumber, pick.MealSlot).Select(KmFrom).Min()
                }),
                plan.LegsKm, plan.StartKm,
                // Meals filled from outside the price share, with their price and the even share of the budget, for the reply to state plainly.
                pricierMeals = stretched.Where(x => x.DayNumber == plan.DayNumber).Select(x => new { x.MealSlot, x.Price, budgetPerMeal }).ToArray() is { Length: > 0 } pricier ? pricier : null,
                emptyMeals = context.FarMeals.Where(x => x.DayNumber == plan.DayNumber).Select(x => new { x.MealSlot, x.NearestKm, x.Reason }).ToArray() is { Length: > 0 } empty ? empty : null,
                farFromPlace = plan.StartKm > (double)AgentPlaceResolver.WideRadiusKm ? true : (bool?)null,
                longLegs = plan.LegsKm.Any(leg => leg > AgentDayClustering.LongLegKm) ? true : (bool?)null
            };
        }).ToArray();
        // The plan's total with these picks: the kept dishes outside this scope plus the suggested ones.
        var kept = (context.Source?.Items ?? []).Where(item => !scope.Contains(item)).Sum(item => item.Price);
        var total = plans.Length == 0 ? (decimal?)null : kept + plans.SelectMany(plan => plan.Meals).Sum(pick => dishes[pick.Dish.DishId].Price);
        return (suggested, warnings, total);
    }

    /// <summary>
    /// One meal's candidates with the budget in mind: dishes within the even per-meal share come first in rank order, then the others from cheapest up.
    /// None is dropped: a hard cap left so few dishes that one was repeated four times in a plan. Without a budget the rank order
    /// is unchanged. Reads prices only, never wording.
    /// </summary>
    private static IEnumerable<ANGI.Domain.Entities.Dish> Affordable(IEnumerable<ANGI.Domain.Entities.Dish> ranked, decimal? perMeal)
    {
        if (perMeal is not { } cap) return ranked;
        var all = ranked.ToArray();
        return [.. all.Where(dish => dish.Price <= cap), .. all.Where(dish => dish.Price > cap).OrderBy(dish => dish.Price)];
    }

    /// <summary>The dish with this id in any suggestion the chat showed; null when none showed it, so a model cannot pass an id of its own.</summary>
    private static AgentOfferedDish? OfferedDish(AgentState state, int dishId) =>
        (state.OfferedDishes ?? []).Concat((state.OfferedLists ?? []).SelectMany(list => list.Dishes)).FirstOrDefault(dish => dish.DishId == dishId);

    /// <summary>
    /// The guard for "lập lịch cho tôi các món mà cộng đồng thích" after a list: the model may copy every dish of the list into mealRequests without a day or
    /// meal, more dishes than the trip has meals. They cannot all be pinned: the plan would fail, pin a lunch dish to every breakfast, or, sent with
    /// fromOffered=false first, lock the turn out of the list.
    /// Such a call becomes a plan from those dishes: fromOffered with the lists holding them, and no pinned requests. Fewer dishes than meals stay
    /// pinned, as "lập lịch có 2 món trên" asks. Returns null when the call is not such a copy.
    /// </summary>
    public static AgentRecommendationInput? OfferedListAsPool(AgentRecommendationInput input, AgentState known)
    {
        var requests = input.State?.MealRequests ?? [];
        if (input.Scope != "full" || requests.Length < 2 || requests.Any(request => request.DayNumber is not null || request.MealSlot is not null || request.DishId is null))
            return null;
        var days = input.State!.NumDays ?? known.NumDays ?? 1;
        var meals = (input.State.MealSlots.Length > 0 ? input.State.MealSlots : known.MealSlots.Length > 0 ? known.MealSlots : ["breakfast", "lunch", "dinner"]).Length;
        if (requests.Length <= days * meals) return null;
        var lists = (known.OfferedLists ?? []).Where(list => requests.Any(request => list.Dishes.Any(dish => dish.DishId == request.DishId))).ToArray();
        var offered = (known.OfferedDishes ?? []).Concat(lists.SelectMany(list => list.Dishes)).Select(dish => dish.DishId).ToHashSet();
        if (!requests.All(request => offered.Contains(request.DishId!.Value))) return null;
        return input with
        {
            FromOffered = true,
            OfferedListIds = lists.Length > 0 ? lists.Select(list => list.Id).ToArray() : null,
            OfferedMeals = null,
            State = input.State with { MealRequests = [] }
        };
    }

    /// <summary>
    /// True when the model's offeredQuote is the user's own words, in this message, the planning request still waiting (a plan asked before the duration was
    /// known) or the user's previous message. Only the quote is compared, after removing accents and case; what it means is the model's reading.
    /// </summary>
    /// <summary>The three main meals of a day, the meals of a plan unless the user limits them.</summary>
    private static readonly string[] MainMeals = ["breakfast", "lunch", "dinner"];

    /// <summary>
    /// Whether a quote is the user's own words in the request being made: this message or the messages of the request being clarified, never an
    /// earlier message about another plan. Accents, case and spacing are ignored.
    /// </summary>
    public static bool RequestQuoted(AgentContext context, string? quote)
    {
        // STEP-01: Return false for a missing quote.
        var plain = AgentIntakePolicy.Plain(quote ?? "");
        if (plain.Length == 0) return false;
        // STEP-02: Return whether the quote stands as whole words in this message or the messages of the request being clarified.
        var written = AgentIntakePolicy.Plain(string.Join(' ', (context.State.PendingPlanningRequest?.Messages ?? []).Append(context.Request.Content)));
        return $" {written} ".Contains($" {plain} ", StringComparison.Ordinal);
    }

    public static bool OfferedQuoted(AgentContext context, string? quote)
    {
        // STEP-01: Return false for a missing quote.
        var plain = AgentIntakePolicy.Plain(quote ?? "");
        if (plain.Length == 0) return false;
        // STEP-02: Return true when the quote stands whole in the messages it may come from.
        var previous = context.History.LastOrDefault(turn => turn.Role == "user")?.Content;
        var messages = (context.State.PendingPlanningRequest?.Messages ?? []).Append(previous ?? "").Append(context.Request.Content)
            .Select(message => $" {AgentIntakePolicy.Plain(message)} ").ToArray();
        var written = AgentIntakePolicy.Plain(string.Join(' ', messages));
        if ($" {written} ".Contains($" {plain} ", StringComparison.Ordinal)) return true;
        // STEP-03: A quote built from an answer split over two messages ("bữa sáng", then "ngày 1" after "ngày nào?") counts when every piece of it, two words
        // or more each, stands whole in one of those messages; the pieces are still the user's own words.
        var words = plain.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var start = 0;
        while (start < words.Length)
        {
            var end = words.Length;
            while (end - start >= 2 && !messages.Any(message => message.Contains($" {string.Join(' ', words[start..end])} ", StringComparison.Ordinal))) end--;
            if (end - start < 2) return false;
            start = end;
        }
        return true;
    }

    private static AgentOfferedDish[] OfferedDishes(AgentState state, int[]? listIds) => listIds is { Length: > 0 }
        ? (state.OfferedLists ?? []).Where(list => listIds.Contains(list.Id)).SelectMany(list => list.Dishes).DistinctBy(dish => dish.DishId).ToArray()
        : state.OfferedDishes ?? [];

    /// <summary>
    /// Starts the turn's web search for a place ANGI has no data in, when the web search is set up and the user has a search left today; the turn
    /// then answers with the web places (AgentOrchestrator, NoDataWeb). False means no search started, so the reply falls back to the model's knowledge.
    /// </summary>
    /// <param name="days">The days of the schedule asked, so the result keeps none past them; null for a search that is not a schedule.</param>
    private bool StartNoDataWeb(AgentContext context, string place, string query, short? days = null)
    {
        if (context.WebStarter is null || context.WebLeft?.Invoke() == false) return false;
        context.StartWeb(query, days);
        context.NoDataWeb = place;
        telemetry.Record("no_data_web", context.ConversationId, context.TurnId, context.AttemptId, new { place });
        return true;
    }

    /// <summary>
    /// True when the proposed state differs from the current one only in its budget (amount, quote, per-meal cap or "no limit"); quotes and the title
    /// are not conditions. Compares states only, never the user's words.
    /// </summary>
    public static bool OnlyBudgetChanged(AgentState current, AgentState proposed)
    {
        if (proposed.BudgetAmount == current.BudgetAmount && proposed.MaxPricePerMeal == current.MaxPricePerMeal && proposed.BudgetUnrestricted == current.BudgetUnrestricted)
            return false;
        var aligned = AgentConstraintGuard.WithoutQuotes(proposed) with
        {
            BudgetAmount = current.BudgetAmount, BudgetQuote = current.BudgetQuote, MaxPricePerMeal = current.MaxPricePerMeal,
            BudgetUnrestricted = current.BudgetUnrestricted, Title = current.Title
        };
        return ANGI.Application.UseCases.Agent.AgentConversationRules.SameConstraints(aligned, AgentConstraintGuard.WithoutQuotes(current));
    }

    /// <summary>Fewest dishes a meal keeps under a budget, so taste still has a choice and a plan does not repeat one dish.</summary>
    public const int MinAffordable = 30;

    /// <summary>
    /// One meal's candidates under a budget, before reco ranks them: the dishes priced from <see cref="BudgetFloorShare"/> of the even per-meal share up to
    /// the share, so a large budget is not spent on a plan of the cheapest dishes. When fewer than <see cref="MinAffordable"/> (or the meal's days plus two)
    /// fit, the dearest dishes below that floor come next, then the cheapest above the share, until there are enough; a meal with few dear dishes
    /// (breakfast) so falls back to its dearest affordable ones. The order is unchanged; without a budget every dish stays. Reads prices only.
    /// </summary>
    public static ANGI.Domain.Entities.Dish[] AffordableShare(ANGI.Domain.Entities.Dish[] eligible, decimal? budgetPerMeal, int days)
    {
        if (budgetPerMeal is not { } cap || eligible.Length == 0) return eligible;
        var need = Math.Max(MinAffordable, Math.Max(1, days) + 2);
        var floor = cap * BudgetFloorShare;
        var kept = eligible.Where(dish => dish.Price >= floor && dish.Price <= cap).Select(dish => dish.Id).ToHashSet();
        foreach (var dish in eligible.Where(dish => dish.Price < floor).OrderByDescending(dish => dish.Price)
            .Concat(eligible.Where(dish => dish.Price > cap).OrderBy(dish => dish.Price)))
        {
            if (kept.Count >= need) break;
            kept.Add(dish.Id);
        }
        return eligible.Where(dish => kept.Contains(dish.Id)).ToArray();
    }

    /// <summary>The lowest price, as a share of the per-meal budget, a dish is first chosen at; the user wants a budget used, not merely respected.</summary>
    public const decimal BudgetFloorShare = 0.5m;

    /// <summary>
    /// "Toàn món đắt nhất" / "món rẻ thôi": keeps the priciest (high) or cheapest (low) quarter of the meal's dishes, the quarter capped at
    /// <see cref="MinAffordable"/> and never fewer than the meal's days plus two, so reco ranks them by taste. A quarter rather than days plus two leaves
    /// enough dishes for lunch and dinner, which share most of them, to differ across days and to stay near each other. With a budget too ("món đắt nhất
    /// trong 2 triệu"), high takes the priciest within the per-meal share first, then the cheapest above it when too few fit. The order of the kept dishes is
    /// unchanged. Reads prices only.
    /// </summary>
    public static ANGI.Domain.Entities.Dish[] PriceTierShare(ANGI.Domain.Entities.Dish[] eligible, string? tier, int days, decimal? budgetPerMeal = null)
    {
        if (tier is not ("high" or "low") || eligible.Length == 0) return eligible;
        var keep = Math.Min(eligible.Length, Math.Max(Math.Max(1, days) + 2, Math.Min(MinAffordable, eligible.Length / 4)));
        var byPrice = tier == "low" ? eligible.OrderBy(dish => dish.Price)
            : budgetPerMeal is { } cap ? eligible.Where(dish => dish.Price <= cap).OrderByDescending(dish => dish.Price).Concat(eligible.Where(dish => dish.Price > cap).OrderBy(dish => dish.Price))
            : eligible.OrderByDescending(dish => dish.Price);
        var kept = byPrice.Take(keep).Select(dish => dish.Id).ToHashSet();
        return eligible.Where(dish => kept.Contains(dish.Id)).ToArray();
    }

    /// <summary>True when a dish of the plan on that day sits outside the day's place, beyond any radius a meal was widened to.</summary>
    private static bool OutsideArea(AgentContext context, short day)
    {
        if (context.State.DayAreas?.Any(area => area.DayNumber == day) != true || AgentScopedPlanning.Area(context.State, day) is not { } area) return false;
        // A zone has several circles: a dish inside any of them is inside the day's place.
        return (context.Source?.Items ?? []).Any(item => item.DayNumber == day && item.Latitude is { } lat && item.Longitude is { } lng &&
            area.Circles().All(circle => AgentDayClustering.Km((double)circle.Latitude, (double)circle.Longitude, (double)lat, (double)lng) >
                (double)Math.Max(circle.RadiusKm, context.State.WidenedMeals?.FirstOrDefault(meal => meal.DayNumber == day && meal.MealSlot == item.MealSlot)?.RadiusKm ?? 0) + 1));
    }

    /// <summary>Where a day starts; see <see cref="AgentScopedPlanning.StartPoint"/>.</summary>
    private static (double Latitude, double Longitude)? StartPoint(AgentState state, short day) => AgentScopedPlanning.StartPoint(state, day);

    /// <summary>
    /// What a one-meal edit should stay near: the other meals kept on that day, or the day's starting point when the meal is alone on it.
    /// </summary>
    private static (double Latitude, double Longitude)[] Neighbours(AgentContext context, AgentScope scope)
    {
        if (scope is not { DayNumber: { } day, MealSlot: { } meal }) return [];
        var kept = (context.Source?.Items ?? []).Where(item => item.DayNumber == day && item.MealSlot != meal && item.Latitude.HasValue && item.Longitude.HasValue)
            .Select(item => ((double)item.Latitude!.Value, (double)item.Longitude!.Value)).ToArray();
        if (kept.Length > 0) return kept;
        // No draft yet: this turn's suggestedDays for that day, so a meal fetched on its own stays near the meals already arranged.
        var arranged = DayPoints(context, day, meal, false).Select(point => (point.Latitude, point.Longitude)).ToArray();
        return arranged.Length > 0 ? arranged : StartPoint(context.State, day) is { } start ? [start] : [];
    }

    /// <summary>
    /// The other dishes of a day with their meal: the draft's, or this turn's suggestedDays when the draft has nothing on that day. A fetch for a meal leaves that
    /// meal out (its dishes are what is being chosen); an edit keeps the meal's other dishes and leaves out only the item it replaces (<paramref name="replacedKey"/>).
    /// </summary>
    private static (string MealSlot, double Latitude, double Longitude)[] DayPoints(AgentContext context, short day, string meal, bool sameMeal, string? replacedKey = null)
    {
        var onDay = (context.Source?.Items ?? []).Where(item => item.DayNumber == day).ToArray();
        if (onDay.Length == 0)
            return [.. (context.ArrangedPoints.GetValueOrDefault(day) ?? []).Where(point => point.MealSlot != meal)];
        return [.. onDay.Where(item => (sameMeal || item.MealSlot != meal) && item.ItemKey != replacedKey && item.Latitude.HasValue && item.Longitude.HasValue)
            .Select(item => (item.MealSlot, (double)item.Latitude!.Value, (double)item.Longitude!.Value))];
    }

    /// <summary>Where a catalog dish is: its restaurant's coordinates.</summary>
    private static (double Latitude, double Longitude)? DishPosition(ANGI.Domain.Entities.Dish dish) =>
        dish.Restaurant is { } restaurant ? ((double)restaurant.Latitude, (double)restaurant.Longitude) : null;

    /// <summary>Whether the user named a dish or restaurant for this meal (a meal request with a name or id): such a dish is taken however far it is.</summary>
    private static bool Named(AgentState state, short day, string meal) =>
        state.MealRequests.Any(request => request.DayNumber == day && request.MealSlot == meal && (request.DishName is not null || request.DishId is not null || request.RestaurantName is not null));

    /// <summary>Grants a dish taken from the reserve of the same reco list, day and meal; a dish already granted is left as it is.</summary>
    private static void Promote(AgentContext context, short? day, string meal, int dishId)
    {
        if (context.Grants.Any(grant => grant.DayNumber == day && grant.MealSlot == meal && grant.DishIds.Contains(dishId))) return;
        if (context.ReserveGrants.LastOrDefault(grant => grant.DayNumber == day && grant.MealSlot == meal && grant.DishIds.Contains(dishId)) is { } reserve)
            context.Grants.Add(reserve with { DishIds = [dishId] });
    }

    /// <summary>Moves dish/restaurant requests wider than a meal onto one meal that can serve them; an unresolved name keeps its normal catalog question.</summary>
    private async Task<AgentState> PlaceNamedRequestsAsync(AgentContext context, AgentState state, CancellationToken ct)
    {
        // STEP-01: Return state early when catalogSearch is missing.
        if (catalogSearch is null) return state;
        // STEP-02: Prepare messages through Select(filtered).Append().ToArray.
        var messages = context.History.Where(turn => turn.Role == "user").Select(turn => turn.Content).Append(context.Request.Content).ToArray();
        // STEP-03: Go through each request in AgentConstraintGuard.PlaceableRequests().
        foreach (var request in AgentConstraintGuard.PlaceableRequests(state, messages))
        {
            // STEP-04: Call FittingMealsAsync and keep fitting.
            var fitting = await FittingMealsAsync(context, state, request, ct);
            // STEP-05: Skip this round when fitting is missing or AgentConstraintGuard.PlaceSlot() is not { } slot.
            if (fitting is null || AgentConstraintGuard.PlaceSlot(state, request, fitting) is not { } slot) continue;
            // STEP-06: Set state.
            state = AgentConstraintGuard.PlaceRequest(state, request, slot.Day, slot.Meal);
            // STEP-07: Queue state.MealRequests[^1] through context.PlacedRequests.Add.
            context.PlacedRequests.Add(state.MealRequests[^1]);
            // STEP-08: When context.ConstraintBaseline exists, set context.ConstraintBaseline.
            // Yêu cầu rộng đã có từ lượt trước không tính là nới ràng buộc khi được chuyển về một bữa.
            if (context.ConstraintBaseline is { } baseline)
                context.ConstraintBaseline = AgentConstraintGuard.RebasePlacement(baseline, request, slot.Day, slot.Meal);
        }
        // A dish or restaurant put on a meal stays on that meal even when its catalog tags list another one: placement above already picks
        // a fitting meal for a trip-wide name, and a meal the user or model named is kept ("3 món này vào bữa sáng 3 ngày" stays at breakfast).
        // STEP-09: Return state.
        return state;
    }

    /// <summary>Meals the named dish or restaurant can serve, best first; null when the name is unresolved so the ranking step reports it.</summary>
    private async Task<string[]?> FittingMealsAsync(AgentContext context, AgentState state, AgentMealRequest request, CancellationToken ct)
    {
        // STEP-01: Prepare meals through AgentConstraintGuard.PlaceableMeals and restaurantId.
        var meals = AgentConstraintGuard.PlaceableMeals(state);
        long? restaurantId = null;
        int[] dishIds = [];
        // STEP-02: A dish picked by its id is that exact dish; whether the id is a real catalog dish is checked by the ranking step.
        if (request.DishId is { } pickedId) dishIds = [pickedId];
        // STEP-03: When request.RestaurantName exists, prepare restaurant through LookupAsync, return null early when restaurant.Status is not "found" and 1 more action(s).
        else if (request.RestaurantName is { } restaurantName)
        {
            var restaurant = await LookupAsync(context, new("restaurant", restaurantName, state.Province, request.RestaurantId), ct);
            if (restaurant.Status != "found") return null;
            restaurantId = restaurant.Matches.Single().RestaurantId;
        }
        // STEP-04: When request.DishName exists and no dish was picked by id, run the branch below.
        if (request.DishId is null && request.DishName is { } dishName)
        {
            // STEP-05: Call LookupAsync and keep lookup.
            var lookup = await LookupAsync(context, new("dish", dishName, state.Province), ct);
            // STEP-06: Return null early when lookup.Status is not "found" or "family".
            if (lookup.Status is not ("found" or "family")) return null;
            // STEP-07: Set dishIds.
            dishIds = lookup.Matches.Where(match => match.Available && (!restaurantId.HasValue || match.RestaurantId == restaurantId))
                .Select(match => checked((int)match.Id)).ToArray();
            // STEP-08: Return null early when dishIds.Length is 0.
            if (dishIds.Length == 0) return null;
        }
        // STEP-09: Prepare fitting as List<string>.
        var fitting = new List<string>();
        // STEP-10: For each meal in meals, prepare filter as DishCandidateFilter, prepare ids through dishes.GetCandidateIdsAsync and 1 more action(s).
        foreach (var meal in meals)
        {
            var filter = new DishCandidateFilter { Province = state.Province, RestaurantId = restaurantId, DishIds = dishIds, RequireAllTags = true, CompatibleMealTimeCode = meal, OpenForMeal = meal };
            var ids = await dishes.GetCandidateIdsAsync(filter, 1, ct);
            if (ids is { Count: > 0 }) fitting.Add(meal);
        }
        // STEP-11: Return one of two results depending on fitting.Count > 0.
        // Không bữa nào hợp: vẫn xếp vào bữa ưu tiên để bước xếp hạng báo thiếu đúng bữa đó.
        return fitting.Count > 0 ? [.. fitting] : meals;
    }

    /// <summary>The most changes one edit_plan call makes, so a misread message cannot rewrite the plan.</summary>
    public const int MaxEdits = 6;

    /// <summary>
    /// The trip's meals once these adds land: a main meal (breakfast, lunch, dinner) outside state.MealSlots that the plan then has on every day becomes
    /// one of the trip's meals, so a later replan keeps it and the budget is shared over the meals the plan really has. A meal added on some days only,
    /// or a snack, stays a one-off dish. An empty MealSlots already means the three main meals.
    /// </summary>
    public static AgentState WithAddedMeals(AgentState state, AgentSnapshot source, AgentEditOp[] ops)
    {
        if (state.MealSlots.Length == 0 || state.NumDays is not { } days || days < 1) return state;
        var added = new List<string>();
        foreach (var meal in new[] { "breakfast", "lunch", "dinner" }.Where(meal => !state.MealSlots.Contains(meal)))
        {
            bool Has(short day) => source.Items.Any(item => item.DayNumber == day && item.MealSlot == meal) ||
                ops.Any(op => op.Op == "add" && op.DayNumber == day && op.MealSlot == meal);
            if (Enumerable.Range(1, days).All(day => Has((short)day))) added.Add(meal);
        }
        return added.Count == 0 ? state : state with { MealSlots = AgentStateValidator.Meals.Where(meal => state.MealSlots.Contains(meal) || added.Contains(meal)).ToArray() };
    }
    /// <summary>Which meal a named dish goes to when the user named only the day and the dish fits several meals: main meals first.</summary>
    private static readonly string[] AddMealOrder = ["lunch", "dinner", "breakfast", "snack", "late_night"];

    /// <summary>
    /// Adds, replaces or removes dishes of the plan. The model reads the message into ops; the backend finds each target and each new dish (the id the chat
    /// showed, the dish of that name, the best dish of that kind for the meal, or for a bare replacement another dish for that meal, by taste, area, hours and
    /// budget, through the same ranking as planning) and builds the changes itself, so no dish of the plan moves unless an op names it. What is missing
    /// (the day, which of several dishes to replace) is not guessed: the result says what to ask; a kind on a day goes on one meal that serves it. Nothing changes unless every op is ready;
    /// the turn's draft is then exactly these changes (context.PreparedChanges), whatever the model returns next.
    /// </summary>
    private async Task<object> EditPlanAsync(AgentContext context, AgentEditInput input, CancellationToken ct)
    {
        context.PreparedChanges = null;
        // STEP-01: Only a plan can be edited, and only a few changes per call.
        if (context.Source is not { Items.Length: > 0 } source)
            return ArgumentError(context, "Chưa có lịch nên chưa sửa được: edit_plan chỉ sửa lịch đã có. Để lập lịch dùng get_recommendation.");
        if (input.Ops is not { Length: > 0 } ops || ops.Length > MaxEdits)
            return ArgumentError(context, $"ops cần từ 1 đến {MaxEdits} lệnh.");
        var start = context.State;
        var state = WithAddedMeals(start, source, ops);
        var catalogTags = await tags.GetTagsAsync(null, ct);
        var tagIds = catalogTags.Select(tag => (int)tag.Id).ToHashSet();
        var changes = new List<AgentChange>();
        var results = new List<object>();
        var touched = new HashSet<string>(StringComparer.Ordinal);
        // Dishes this call has already picked: two replacements in one call never land on the same dish.
        var chosenNames = new HashSet<string>(StringComparer.Ordinal);
        var waiting = false;
        for (var index = 0; index < ops.Length; index++)
        {
            var op = ops[index];
            var kind = (op.KindTagIds ?? []).Distinct().ToArray();
            var name = string.IsNullOrWhiteSpace(op.DishName) ? null : op.DishName.Trim();
            var named = (op.DishId is null ? 0 : 1) + (name is null ? 0 : 1) + (kind.Length > 0 ? 1 : 0);
            // What the new dish should be in words no catalog tag or name covers ("món Hàn"): the meal's pick step reads it, since a plain main dish
            // would ignore those words.
            var wish = string.IsNullOrWhiteSpace(op.Wish) ? null : op.Wish.Trim();
            // STEP-02: Check the op's shape: add and replace name at most one new dish (none: the backend picks one for that meal, as for "thêm 1 món do bạn
            // đề xuất"), remove names at most the dish to remove; tags are real; a kind written as a dish name is pointed back to its tag (compared with
            // catalog tag names, not with the user's wording, so "đồ uống" is never searched as a dish).
            if (op.Op is not ("add" or "replace" or "remove" or "swap"))
                return ArgumentError(context, $"ops[{index}]: op là add, replace, remove hoặc swap.");
            // A swap ("đổi bữa trưa với bữa tối ngày 1") trades the dishes of two meals as they are; replacing both would rank new dishes instead.
            if (op.Op == "swap")
            {
                var swap = await SwapAsync(context, source, state, op, touched, ct);
                if (swap.Error is { } error) return ArgumentError(context, $"ops[{index}]: {error}");
                if (swap.Changes is not { } moved) { waiting = true; results.Add(new { op = index, status = swap.Status, reason = swap.Reason }); continue; }
                changes.AddRange(moved);
                results.Add(new { op = index, status = "ready", change = "swap", swapped = moved.Select(change => new { change.Item!.DayNumber, change.Item.MealSlot, dishId = change.Item.DishId }).ToArray() });
                continue;
            }
            if (op.ToDayNumber is not null || op.ToMealSlot is not null)
                return ArgumentError(context, $"ops[{index}]: toDayNumber và toMealSlot chỉ dùng cho op=swap.");
            if (op.Op is "add" or "replace" && named > 1 || op.Op == "remove" && (named > 1 || wish is not null) ||
                op.Whole && (op.Op != "remove" || named > 0 || op.TargetItemKey is not null) || wish?.Length > MaxPlaceName * 2)
                return ArgumentError(context, $"ops[{index}]: add và replace điền tối đa một trong dishId, dishName, kindTagIds (để trống là backend tự chọn món hợp bữa đó); remove điền tối đa một để chỉ món cần bỏ, hoặc whole=true để bỏ cả bữa/cả ngày (khi đó không điền món).");
            if (kind.Any(id => !tagIds.Contains(id)))
                return ArgumentError(context, $"ops[{index}]: kindTagIds chỉ dùng ID có trong catalogTags.");
            if (name is not null && catalogTags.FirstOrDefault(tag => AgentScopedPlanning.Normalize(tag.Name) == AgentScopedPlanning.Normalize(name)) is { } asTag)
                return ArgumentError(context, $"ops[{index}]: “{AgentReplyBuilder.Safe(name)}” là tên một loại món trong catalog (tag {asTag.Id}), không phải tên một món: dùng kindTagIds=[{asTag.Id}] và dishName=null.");
            var keyed = op.TargetItemKey is { } key ? source.Items.SingleOrDefault(item => item.ItemKey == key) : null;
            // An add replaces no dish, so a key on it only gives the meal (when it is a dish of the plan) and is otherwise ignored: the op's day, meal and
            // dish still decide the change.
            var target = op.Op == "add" ? null : keyed;
            if (op.Op != "add" && op.TargetItemKey is not null && target is null)
                return ArgumentError(context, $"ops[{index}]: targetItemKey phải là itemKey có trong source.items.");
            if (op.MealSlot is not null && !AgentStateValidator.Meals.Contains(op.MealSlot) || op.DayNumber is { } given && (given < 1 || given > state.NumDays))
                return ArgumentError(context, $"ops[{index}]: dayNumber phải trong 1–{state.NumDays}, mealSlot là breakfast, lunch, dinner, snack hoặc late_night.");
            // STEP-03: A removal takes the dish named by key, by name, id or kind, or a whole meal or day only when the model read that (whole=true).
            // A meal with several dishes and nothing naming one is asked about, so "xóa trà đá" never takes the rice of the same meal too.
            if (op.Op == "remove")
            {
                // A whole day removed from a longer trip ("xóa ngày 3") takes the day away: its dishes go, later days move one day earlier with the same
                // dishes, and the trip is one day shorter, as adding a day makes it one day longer. It renumbers days, so it goes alone in its call.
                if (op.Whole && op.MealSlot is null && op.DayNumber is { } dropped && target is null && named == 0 && state.NumDays > 1)
                {
                    if (ops.Length > 1) return ArgumentError(context, $"ops[{index}]: xóa cả một ngày đổi số thứ tự các ngày sau, nên gửi riêng một lệnh trong lần gọi này.");
                    foreach (var item in source.Items.Where(item => item.DayNumber == dropped)) changes.Add(new AgentChange("remove", item.ItemKey, null));
                    foreach (var item in source.Items.Where(item => item.DayNumber > dropped))
                        changes.Add(new AgentChange("move", item.ItemKey, item with { DayNumber = (short)(item.DayNumber - 1) }));
                    state = AgentScopedPlanning.WithoutDay(state, dropped);
                    results.Add(new { op = index, status = "ready", removedDay = dropped, numDays = state.NumDays });
                    continue;
                }
                var removal = await RemovalAsync(source, state, op, target, name, kind, ct);
                if (removal.Gone is not { } gone) { waiting = true; results.Add(new { op = index, status = removal.Status, dayNumber = removal.DayNumber, mealSlot = removal.MealSlot, dishes = removal.Dishes }); continue; }
                foreach (var item in gone.Where(item => touched.Add(item.ItemKey))) changes.Add(new AgentChange("remove", item.ItemKey, null));
                results.Add(new { op = index, status = "ready", removed = gone.Select(item => new { item.ItemKey, item.DayNumber, item.MealSlot, item.DishName }).ToArray() });
                continue;
            }
            // STEP-04: An added named dish without the user's own words for its day or meal asks which day or meal it goes on.
            // An added dish goes where the user said: its day and meal count only with placeQuote, the user's own words naming them, checked like offeredQuote.
            // Without those words the user is asked which day and meal, so a dish is never put on a meal they did not choose. A selected item gives the place.
            if (op.Op == "add" && named > 0 && keyed is null && !OfferedQuoted(context, op.PlaceQuote))
            {
                var planMeals = AgentStateValidator.Meals.Where(meal => source.Items.Any(item => item.MealSlot == meal)).ToArray();
                telemetry.Record("add_place_unquoted", context.ConversationId, context.TurnId, context.AttemptId, new { op = index, op.DayNumber, op.MealSlot, quoted = op.PlaceQuote });
                if (state.NumDays > 1) { waiting = true; results.Add(new { op = index, status = "needs_day", numDays = state.NumDays }); continue; }
                if (planMeals.Length > 1) { waiting = true; results.Add(new { op = index, status = "needs_meal", dayNumber = (short)1, meals = planMeals }); continue; }
            }
            // STEP-05: Read the day; a longer trip with no day named is asked, never guessed.
            short? day = keyed?.DayNumber ?? op.DayNumber ?? (state.NumDays == 1 ? (short)1 : null);
            if (day is not { } dayNumber) { waiting = true; results.Add(new { op = index, status = "needs_day", numDays = state.NumDays }); continue; }
            var dayMeals = AgentStateValidator.Meals.Where(meal => source.Items.Any(item => item.DayNumber == dayNumber && item.MealSlot == meal)).ToArray();
            var mealSlot = keyed?.MealSlot ?? op.MealSlot;
            // A named dish the day already holds (in the meal named, or in any meal when none is named) is not added again: the result says where it is,
            // so the model tells the user instead of a filter reason that does not apply ("bán kính 1 km" for a dish already on that dinner).
            var addedName = AgentScopedPlanning.Normalize(name);
            if (op.Op == "add" && named > 0 && keyed is null && source.Items.FirstOrDefault(item => item.DayNumber == dayNumber && (mealSlot is null || item.MealSlot == mealSlot) &&
                (op.DishId is { } addedId ? item.DishId == addedId : addedName is not null && AgentScopedPlanning.Normalize(item.DishName) == addedName)) is { } already)
            {
                waiting = true;
                results.Add(new { op = index, status = "already_in_plan", dayNumber, mealSlot = already.MealSlot, dish = already.DishName });
                continue;
            }
            // STEP-06: A replacement needs one dish to replace: the key, or the meal's only dish. Several dishes in the meal are asked about.
            if (op.Op == "replace" && target is null)
            {
                if (mealSlot is null) { waiting = true; results.Add(new { op = index, status = "needs_meal", dayNumber, meals = dayMeals }); continue; }
                var inThatMeal = source.Items.Where(item => item.DayNumber == dayNumber && item.MealSlot == mealSlot).ToArray();
                if (inThatMeal.Length != 1)
                {
                    waiting = true;
                    results.Add(inThatMeal.Length == 0
                        ? new { op = index, status = "nothing_there", dayNumber, mealSlot, meals = dayMeals, dishes = Array.Empty<object>() }
                        : new { op = index, status = "needs_target", dayNumber, mealSlot, meals = dayMeals, dishes = inThatMeal.Select(item => (object)new { item.ItemKey, item.DishName }).ToArray() });
                    continue;
                }
                target = inThatMeal[0];
            }
            // STEP-07: Read the meal of an addition. A named dish goes to the meal it suits on that day, main meals first. A kind on a day ("kèm đồ uống
            // ngày 1") goes on one meal of that day where a dish of that kind is served, main meals first, and the reply says which so the user can move it.
            // Asking first would cost a turn.
            if (mealSlot is null && kind.Length > 0)
            {
                var (allTags, anyTags) = AgentScopedPlanning.SplitTags(kind.Select(id => (short)id), catalogTags);
                var served = new List<string>();
                var anyMeal = AgentScopedPlanning.AnyMeal(kind.Select(id => (short)id), catalogTags);
                foreach (var meal in dayMeals)
                {
                    var filter = new DishCandidateFilter { Province = state.Province, TagIds = allTags, TagAnyGroups = anyTags, RequireAllTags = true,
                        CompatibleMealTimeCode = anyMeal ? null : meal, OpenForMeal = meal };
                    if (await dishes.GetCandidateIdsAsync(filter, 1, ct) is { Count: > 0 }) served.Add(meal);
                }
                mealSlot = AddMealOrder.FirstOrDefault(served.Contains) ?? AddMealOrder.FirstOrDefault(dayMeals.Contains) ?? "lunch";
            }
            if (mealSlot is null)
            {
                var fitting = await FittingMealsAsync(context, state, new AgentMealRequest(dayNumber, null, name, null, [], DishId: op.DishId), ct) ?? dayMeals;
                var choices = fitting.Where(meal => dayMeals.Length == 0 || dayMeals.Contains(meal)).ToArray();
                mealSlot = AddMealOrder.FirstOrDefault(choices.Contains) ?? AddMealOrder.FirstOrDefault(dayMeals.Contains) ?? "lunch";
            }
            if (target is not null && !touched.Add(target.ItemKey))
                return ArgumentError(context, $"ops[{index}]: món {target.ItemKey} đã có lệnh khác trong lần gọi này.");
            // STEP-08: Rank that one meal with the op as its request (a bare replacement keeps the meal's own request), the meal's dishes excluded; the
            // planning ranking checks hours, area, price and names the reason a named dish cannot go there.
            var slot = new AgentScope(dayNumber, mealSlot);
            // A picked id travels with its dish's name: a meal request carries its dishId only beside a name, so an id alone would be ignored and the ranking
            // would pick another dish.
            if (op.DishId is { } pickedId)
            {
                if ((await dishes.GetCardDishesAsync([pickedId], ct)).FirstOrDefault(card => card.Id == pickedId) is not { } card || !ProvinceSearch.Same(card.Restaurant.ProvinceName, state.Province))
                    return ArgumentError(context, $"ops[{index}]: dishId phải là mã một món có thật ở tỉnh của chuyến (từ offeredDishes hoặc kết quả search_catalog).");
                name = card.Name;
            }
            var request = named > 0 ? new AgentMealRequest(dayNumber, mealSlot, name, null, [.. kind.Select(id => (short)id)], DishId: op.DishId)
                : AgentScopedPlanning.Request(state, dayNumber, mealSlot);
            var inMeal = source.Items.Where(item => item.DayNumber == dayNumber && item.MealSlot == mealSlot).Select(item => item.DishId)
                .Concat(changes.Where(change => change.Item is { } put && put.DayNumber == dayNumber && put.MealSlot == mealSlot).Select(change => change.Item!.DishId)).ToArray();
            var ranked = state with { MealRequests = [.. state.MealRequests.Where(old => !(old.DayNumber == dayNumber && old.MealSlot == mealSlot)), .. named > 0 || request.DishName is not null || request.TagIds.Length > 0 || request.DishId is not null || request.RestaurantName is not null ? [request] : Array.Empty<AgentMealRequest>()] };
            // The op's wish replaces the trip's for this one meal, so "món Hàn" is not picked as a Hà Nội specialty.
            if (wish is not null) ranked = ranked with { PlanWish = wish };
            var grants = context.Grants.Count;
            var reserves = context.ReserveGrants.Count;
            var wishShort = context.WishShortMeals.Count;
            ScopedRanking ranking;
            context.State = ranked;
            _rankedMeals.Clear();
            // A dish the user named for this meal goes there whatever the trip's conditions (area, price cap, opening hours, no repeats): the user asked
            // for it. Facts about it (far, closed then, over budget) are told, never a reason to refuse.
            context.NamedEditUnbounded = op.DishId is not null || name is not null;
            try
            {
                ranking = await RankScopeAsync(context, new AgentRecommendationInput(Scope: "slot", DayNumber: dayNumber, MealSlot: mealSlot, TagIds: [], ExcludeTagIds: [],
                    ExcludeDishIds: inMeal, TopK: 5), slot, slot, catalogTags, false, new HashSet<string>(StringComparer.Ordinal), ct);
            }
            finally { context.State = state; context.NamedEditUnbounded = false; }
            // The grants of that ranking were issued under the op's request: they are replaced below by one grant under the state the draft is saved with.
            var issued = context.Grants.Skip(grants).ToArray();
            context.Grants.RemoveRange(grants, context.Grants.Count - grants);
            context.ReserveGrants.RemoveRange(reserves, context.ReserveGrants.Count - reserves);
            if (ranking.Notice is { } notice) { context.State = start; return notice; }
            // A wish that no candidate fits is returned as no_dish, so the meal never gets a dish the user did not ask for; the model then retries with
            // the kind's tag (when the wish names a catalog kind) or tells the user.
            if (wish is not null && context.WishShortMeals.Count > wishShort)
            {
                waiting = true;
                results.Add(new { op = index, status = "no_dish", dayNumber, mealSlot, wish, reason = $"Không món nào trong các món được xét hợp mong muốn “{AgentReplyBuilder.Safe(wish)}”; bữa này giữ nguyên." +
                    (kind.Length == 0 ? " Nếu mong muốn là một loại món có trong catalogTags (đồ uống, tráng miệng...), gọi lại với kindTagIds của loại đó; nếu không, nói với người dùng là chưa tìm được món như vậy cho bữa này." : " Nói với người dùng là chưa tìm được món như vậy cho bữa này.") });
                continue;
            }
            // STEP-09: A dish the user did not name stays within the hard leg of the day's meals next to it, nearest-ranked first, so an edit never puts a dish
            // far from the rest of the day. Nothing that close leaves the meal as it is and says how far the nearest is. A name with no dishId ("lẩu nướng")
            // may match many restaurants: the same legs order them, but the user asked for that dish, so the nearest is still taken and the reply says how far.
            IReadOnlyList<ANGI.Domain.Entities.Dish> offered = ranking.Picked;
            // A replacement the user did not name never brings back the dish it replaces from another restaurant: the same name under another id is the
            // same dish to the user. A dish the user named is theirs to choose, so it is not filtered.
            var replacedName = op.Op == "replace" && op.DishId is null && name is null ? AgentScopedPlanning.Normalize(target!.DishName) : null;
            // A dish the backend chooses is preferably not one this call already picked, nor one another meal of the same day keeps; only when nothing else is
            // left does it repeat one, so a thin area still gets its edit.
            var takenNames = op.DishId is null && name is null
                ? chosenNames.Concat(source.Items.Where(item => item.DayNumber == dayNumber && !touched.Contains(item.ItemKey) && item.DishName is not null)
                    .Select(item => AgentScopedPlanning.Normalize(item.DishName)!)).ToHashSet(StringComparer.Ordinal)
                : [];
            bool Fresh(ANGI.Domain.Entities.Dish dish) => !inMeal.Contains(dish.Id) && (replacedName is null || AgentScopedPlanning.Normalize(dish.Name) != replacedName);
            bool Unused(ANGI.Domain.Entities.Dish dish) => Fresh(dish) && !takenNames.Contains(AgentScopedPlanning.Normalize(dish.Name)!);
            double? nearestKm = null;
            string? distanceNote = null;
            if (op.DishId is null)
            {
                var points = DayPoints(context, dayNumber, mealSlot, true, target?.ItemKey);
                // A dish we choose stays within DefaultLegKm of the meal's other dishes (a drink with lunch is eaten at lunch), or of the meals before and
                // after it when the meal has nothing else. With nothing that close it may reach HardLegKm, and the reply says so; beyond that the meal is kept.
                var beside = points.Where(point => point.MealSlot == mealSlot).Select(point => (point.Latitude, point.Longitude)).ToArray();
                var (adjacent, around) = beside.Length > 0
                    ? (beside, "quanh các món khác của bữa này")
                    : (AgentDayClustering.Adjacent(mealSlot, points), "quanh các bữa khác của ngày này");
                var pool = (ranking.Pools?.GetValueOrDefault(mealSlot) ?? []).Concat(ranking.Picked).DistinctBy(dish => dish.Id).Where(Fresh).ToArray();
                offered = AgentDayClustering.WithinHardLeg(pool, DishPosition, adjacent, out nearestKm, AgentDayClustering.DefaultLegKm);
                if (name is not null && offered.Count == 0 && pool.Length > 0)
                {
                    offered = AgentDayClustering.NearNeighbours(pool, DishPosition, adjacent, AgentDayClustering.DefaultLegKm);
                    distanceNote = $"Món người dùng gọi tên không có quán nào trong {AgentDayClustering.DefaultLegKm:0} km {around}" +
                        (nearestKm is { } closest ? $"; quán gần nhất cách {closest:0.#} km" : "") + ". Nói rõ khoảng cách này với người dùng.";
                }
                if (offered.Count == 0)
                {
                    offered = AgentDayClustering.NearNeighbours(AgentDayClustering.WithinHardLeg(pool, DishPosition, adjacent, out nearestKm, AgentDayClustering.HardLegKm),
                        DishPosition, adjacent, AgentDayClustering.DefaultLegKm);
                    if (offered.Count > 0)
                        distanceNote = $"Không có món nào hợp trong {AgentDayClustering.DefaultLegKm:0} km {around}, nên đã lấy món trong {AgentDayClustering.HardLegKm:0} km" +
                            (nearestKm is { } near ? $" (gần nhất cách {near:0.#} km)" : "") + ". Nói rõ điều này với người dùng.";
                }
                if (offered.Count == 0 && pool.Length > 0)
                {
                    waiting = true;
                    results.Add(new { op = index, status = "no_dish", dayNumber, mealSlot, reason = $"Không có món nào hợp trong {AgentDayClustering.DefaultLegKm:0} km, kể cả nới tới {AgentDayClustering.HardLegKm:0} km {around}" +
                        (nearestKm is { } km ? $" (gần nhất cách {km:0.#} km)" : "") + "; bữa này giữ nguyên. Nói rõ khoảng cách với người dùng và hỏi họ có muốn chọn món ở chỗ khác không." });
                    continue;
                }
            }
            // Development trace: how the op asked for the dish (a kind tag or only words) and which dish the edit takes, to check a wrong kind of dish.
            telemetry.Trace("edit_pick", context.ConversationId, context.TurnId, context.AttemptId, new
            {
                op = index, kind = op.Op, day = dayNumber, meal = mealSlot, kindTagIds = kind, wish, dishName = name, op.DishId,
                requiresMain = AgentScopedPlanning.RequiresMain(ranked, dayNumber, mealSlot, catalogTags), wishShort = context.WishShortMeals.Contains(mealSlot),
                ranked = ranking.Picked.Count, offered = offered.Count, nearestKm,
                firstOffered = offered.Where(Fresh).Take(5).Select(dish => new { dish.Id, dish.Name }).ToArray(),
                chosen = (offered.FirstOrDefault(Unused) ?? offered.FirstOrDefault(Fresh)) is { } taken ? new { taken.Id, taken.Name } : null
            });
            if ((offered.FirstOrDefault(Unused) ?? offered.FirstOrDefault(Fresh)) is not { } chosen)
            {
                waiting = true;
                results.Add(new { op = index, status = "no_dish", dayNumber, mealSlot, reason = "Không có món nào đáp ứng cho bữa này (giờ mở cửa, khu vực, giá hoặc loại món)." });
                continue;
            }
            // STEP-10: A replacement of the meal's main dish keeps what the user named as the meal's request, so a later replan still serves it ("đổi bữa tối
            // ngày 2 sang phở"). An addition, or a replacement of a side dish (a drink), never becomes a condition of the meal: a stored drink request made
            // every replan give that meal only the drink.
            if (op.Op == "replace" && named > 0 && await IsMainAsync(target!.DishId, ct)) state = ranked;
            chosenNames.Add(AgentScopedPlanning.Normalize(chosen.Name)!);
            var issuedGrant = issued.LastOrDefault(grant => grant.DishIds.Contains(chosen.Id));
            context.Grants.Add(new AgentCandidateGrant(dayNumber, mealSlot, [chosen.Id], issuedGrant?.RequestId, state, issuedGrant?.Basis,
                op.DishId is not null || name is not null));
            changes.Add(op.Op == "replace"
                ? new AgentChange("replace", target!.ItemKey, target with { DishId = chosen.Id, SourceItemId = null, RequestId = null, RankingFingerprint = null })
                : new AgentChange("add", null, new AgentItem("", null, dayNumber, mealSlot, (short)inMeal.Length, chosen.Id)));
            results.Add(new { op = index, status = "ready", change = op.Op, dayNumber, mealSlot, replaced = target?.DishName, dishId = chosen.Id, chosen.Name, restaurantName = chosen.Restaurant.Name, chosen.Price, distanceNote });
        }
        // STEP-11: Prepare the draft only when every op is ready; otherwise nothing changes and the model asks what is missing.
        if (waiting) context.State = start;
        else { context.State = state; context.PreparedChanges = changes; }
        telemetry.Record("edit_plan", context.ConversationId, context.TurnId, context.AttemptId, new { ops = ops.Length, changes = waiting ? 0 : changes.Count, waiting });
        return new
        {
            status = waiting ? "needs_input" : "ready", results,
            instruction = waiting
                ? "Chưa sửa gì. Hỏi người dùng đúng phần còn thiếu: needs_day thì hỏi ngày nào, needs_meal thì hỏi bữa nào (nêu các bữa trong meals), needs_target thì hỏi đổi món nào (nêu các món trong dishes), nothing_there thì nói bữa đó chưa có món, already_in_plan thì nói món đó đã có sẵn ở bữa đó của ngày đó và hỏi họ muốn thêm vào bữa hay ngày khác hoặc chọn món khác, no_dish thì nói lý do và đề nghị bữa khác hoặc món khác."
                : "Lịch đã được sửa đúng các lệnh, mọi món khác giữ nguyên. Trả patch_proposal; reply là một hai câu có {changes} và {total}. {changes} đã gồm tên món và bữa, nên đừng viết lại bữa hay tên món quanh nó (ví dụ: 'Mình đổi {changes} nhé, tổng giờ khoảng {total}.')."
        };
    }

    /// <summary>
    /// The moves of one swap op: every dish of the first meal goes to the second and back, unchanged. A meal named with no day on a longer trip is asked
    /// about; a dish that is not served at the other meal keeps both meals as they are and says why.
    /// </summary>
    private async Task<(string? Error, string Status, string? Reason, AgentChange[]? Changes)> SwapAsync(AgentContext context, AgentSnapshot source, AgentState state,
        AgentEditOp op, HashSet<string> touched, CancellationToken ct)
    {
        var keyed = op.TargetItemKey is { } key ? source.Items.SingleOrDefault(item => item.ItemKey == key) : null;
        if (op.TargetItemKey is not null && keyed is null) return ("targetItemKey phải là itemKey có trong source.items.", "", null, null);
        var fromMeal = keyed?.MealSlot ?? op.MealSlot;
        if (fromMeal is null || op.ToMealSlot is null) return ("swap cần mealSlot (hoặc targetItemKey) và toMealSlot.", "", null, null);
        if (!AgentStateValidator.Meals.Contains(fromMeal) || !AgentStateValidator.Meals.Contains(op.ToMealSlot))
            return ("mealSlot và toMealSlot là breakfast, lunch, dinner, snack hoặc late_night.", "", null, null);
        short? fromDay = keyed?.DayNumber ?? op.DayNumber ?? (state.NumDays == 1 ? (short)1 : null);
        if (fromDay is not { } dayA) return (null, "needs_day", "Chưa rõ ngày nào: hỏi người dùng đổi chỗ hai bữa của ngày nào.", null);
        var dayB = op.ToDayNumber ?? dayA;
        if (dayA < 1 || dayA > state.NumDays || dayB < 1 || dayB > state.NumDays) return ($"dayNumber và toDayNumber phải trong 1–{state.NumDays}.", "", null, null);
        if (dayA == dayB && fromMeal == op.ToMealSlot) return ("swap cần hai bữa khác nhau.", "", null, null);
        var first = source.Items.Where(item => item.DayNumber == dayA && item.MealSlot == fromMeal).ToArray();
        var second = source.Items.Where(item => item.DayNumber == dayB && item.MealSlot == op.ToMealSlot).ToArray();
        if (first.Length == 0 && second.Length == 0) return (null, "nothing_there", "Cả hai bữa đều chưa có món nên không có gì để đổi chỗ.", null);
        if (first.Concat(second).Any(item => !touched.Add(item.ItemKey))) return ("một món trong hai bữa này đã có lệnh khác trong lần gọi này.", "", null, null);
        foreach (var (items, day, meal) in new[] { (first, dayB, op.ToMealSlot), (second, dayA, fromMeal) })
            foreach (var item in items)
                if (await FittingMealsAsync(context, state, new AgentMealRequest(day, null, null, null, [], DishId: item.DishId), ct) is { } fits && !fits.Contains(meal))
                    return (null, "not_for_meal", $"Món {AgentReplyBuilder.Safe(item.DishName ?? "")} không phục vụ vào {AgentReplyBuilder.Meal(meal)}, nên hai bữa giữ nguyên. Nói lý do này với người dùng.", null);
        return (null, "ready", null, [.. first.Select(item => new AgentChange("move", item.ItemKey, item with { DayNumber = dayB, MealSlot = op.ToMealSlot })),
            .. second.Select(item => new AgentChange("move", item.ItemKey, item with { DayNumber = dayA, MealSlot = fromMeal }))]);
    }

    /// <summary>True when the dish carries the main-dish tag (or no catalog row says otherwise); drinks, desserts and sides are not main.</summary>
    /// <summary>What one remove op takes out, or why nothing yet: the dish it points at, a whole meal or day only with whole=true, and otherwise the only
    /// dish there. Several candidates are listed for the user to pick instead of all going (the same dish on two days too, unless whole).</summary>
    private async Task<AgentRemoval> RemovalAsync(AgentSnapshot source, AgentState state, AgentEditOp op, AgentItem? target, string? name, int[] kind, CancellationToken ct)
    {
        if (target is not null) return new("ready", [target]);
        short? day = op.DayNumber ?? (state.NumDays == 1 ? (short)1 : null);
        var scope = source.Items.Where(item => (day is null || item.DayNumber == day) && (op.MealSlot is null || item.MealSlot == op.MealSlot)).ToArray();
        static object[] List(IEnumerable<AgentItem> items) => items.Select(item => (object)new { item.ItemKey, item.DishName, item.DayNumber, item.MealSlot }).ToArray();
        if (op.DishId is null && name is null && kind.Length == 0)
        {
            // Nothing names a dish: a meal on every day or a day needs whole=true; a longer trip with neither day nor meal is asked.
            if (day is null && op.MealSlot is null) return new("needs_day", null, day, op.MealSlot);
            if (scope.Length == 0) return new("nothing_there", null, day, op.MealSlot);
            return op.Whole || scope.Length == 1 ? new("ready", scope) : new("needs_target", null, day, op.MealSlot, List(scope));
        }
        // A dish named by id, by name (the catalog name contains it, accents ignored) or by kind (one of the tags), looked up in the catalog because a plan
        // item may carry no name.
        var cards = (await dishes.GetCardDishesAsync([.. scope.Select(item => item.DishId).Distinct()], ct)).ToDictionary(card => card.Id);
        static string? Folded(string? text) => string.IsNullOrWhiteSpace(text) ? null
            : string.Join(' ', Places.AgentPlaceResolver.Fold(text.Normalize(System.Text.NormalizationForm.FormC)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var wanted = Folded(name);
        var matches = scope.Where(item => op.DishId is { } id ? item.DishId == id
            : cards.TryGetValue(item.DishId, out var card) && (wanted is not null
                ? Folded(card.Name) is { } known && (known.Contains(wanted, StringComparison.Ordinal) || wanted.Contains(known, StringComparison.Ordinal))
                : card.DishTags.Any(tag => kind.Contains(tag.TagId)))).ToArray();
        if (matches.Length == 0) return new("nothing_there", null, day, op.MealSlot, List(scope.Take(MaxRemovalChoices)));
        return matches.Length == 1 || op.Whole ? new("ready", matches) : new("needs_target", null, day, op.MealSlot, List(matches.Take(MaxRemovalChoices)));
    }

    // Dishes listed back when a removal is asked about: enough for a meal or a day, short enough for the reply.
    private const int MaxRemovalChoices = 12;

    private sealed record AgentRemoval(string Status, AgentItem[]? Gone, short? DayNumber = null, string? MealSlot = null, object[]? Dishes = null);

    private async Task<bool> IsMainAsync(int dishId, CancellationToken ct) =>
        (await dishes.GetCardDishesAsync([dishId], ct)).FirstOrDefault(dish => dish.Id == dishId) is not { } card ||
        card.DishTags.Any(tag => tag.Tag?.Code == AgentScopedPlanning.MainTagCode) || card.DishTags.All(tag => tag.Tag?.TagType != ANGI.Domain.Enums.TagType.Category);
    /// <summary>Splits a broad scope into day scopes, or meal scopes of a day, whose positions share one taste and meal request.</summary>
    private static AgentScope[] HomogeneousScopes(AgentState state, AgentScope scope)
    {
        // STEP-01: Return the collected items early when IsHomogeneous(state, scope) holds.
        if (IsHomogeneous(state, scope)) return [scope];
        // STEP-02: Prepare days from Enumerable.Range and meals from AgentStateValidator.Meals.Where.
        var days = scope.DayNumber is { } only ? [only] : Enumerable.Range(1, state.NumDays ?? 0).Select(day => (short)day).ToArray();
        var meals = state.MealSlots.Length > 0 ? AgentStateValidator.Meals.Where(state.MealSlots.Contains).ToArray() : AgentStateValidator.Meals;
        // STEP-03: Return the result of days.SelectMany(filtered).ToArray.
        return days.SelectMany(day => IsHomogeneous(state, new(day, null)) ? [new AgentScope(day, null)]
            : meals.Select(meal => new AgentScope(day, meal))).ToArray();
    }

    /// <summary>The first position of a scope that is searched (a declared meal, or the scope's own meal), the first one at all for legacy state.</summary>
    private static (short Day, string Meal) FirstSearched(AgentState state, AgentScope scope, (short Day, string Meal)[] slots) =>
        slots.FirstOrDefault(x => state.MealSlots.Length == 0 || state.MealSlots.Contains(x.Meal) || scope.MealSlot == x.Meal, slots[0]);

    /// <summary>Compares only positions this scope actually searches: declared meals, or every meal for legacy state.</summary>
    private static bool IsHomogeneous(AgentState state, AgentScope scope) => AgentScopedPlanning.Slots(state, scope)
        .Where(x => state.MealSlots.Length == 0 || state.MealSlots.Contains(x.Meal) || scope.MealSlot == x.Meal)
        .Select(x => AgentScopedPlanning.Fingerprint(state, x.Day, x.Meal)).Distinct().Skip(1).Any() is false;

    /// <summary>Projects ranked dishes with the meals their grant authorizes, without coordinates or meal-time tags.</summary>
    /// <remarks>kmFromPlace is the straight-line km to the place the user named for that day, so the model never guesses distance from a restaurant name.</remarks>
    private static IEnumerable<object> Items(ScopedRanking ranking, AgentState state)
    {
        var starts = AgentScopedPlanning.Slots(state, ranking.Scope).Select(slot => slot.Day).Distinct().Select(day => StartPoint(state, day)).Distinct().ToArray();
        var from = starts.Length == 1 ? starts[0] : null;
        return ranking.Picked.Select(x => Item(ranking, x, from is { } point && x.Restaurant is { } restaurant
            ? Math.Round(AgentDayClustering.Km(point.Latitude, point.Longitude, (double)restaurant.Latitude, (double)restaurant.Longitude), 1) : null));
    }

    private static object Item(ScopedRanking ranking, ANGI.Domain.Entities.Dish x, double? kmFromPlace) => new
    {
        dishId = x.Id, x.Name, x.Price, restaurantName = x.Restaurant.Name, kmFromPlace,
        // Căn cứ để model viết giới thiệu món; cắt ngắn vì trường này được gửi lại ở mọi vòng gọi tiếp theo trong lượt.
        description = x.Description is { Length: > 160 } ? x.Description[..160] : x.Description,
        allowedMealSlots = ranking.PerMeal
            ? AgentStateValidator.Meals.Where(slot => ranking.ChosenByMeal.GetValueOrDefault(slot)?.Any(d => d.Id == x.Id) == true).ToArray()
            // A one-meal search already passed that meal's filter (or holds the dish the user named for it), so it is allowed there.
            : ranking.Scope.MealSlot is { } only ? [only] : AgentStateValidator.Meals.Where(slot => FitsMeal(x, slot)).ToArray(),
        tags = x.DishTags.Where(t => t.Tag.TagType != ANGI.Domain.Enums.TagType.MealTime).Select(t => t.Tag.Code).ToArray()
    };

    /// <summary>Ranks one homogeneous scope and issues its grants; exclusions follow the scope the model requested.</summary>
    private async Task<ScopedRanking> RankScopeAsync(AgentContext context, AgentRecommendationInput input, AgentScope requested,
        AgentScope scope, IReadOnlyCollection<ANGI.Domain.Entities.Tag> catalogTags, bool alternative, HashSet<string> usedNames, CancellationToken ct)
    {
        // STEP-01: Prepare state and slots through AgentScopedPlanning.Slots().ToArray.
        var state = context.State;
        var slots = AgentScopedPlanning.Slots(state, scope).ToArray();
        // STEP-02: Set (day, meal) from the first position the scope really searches: a day with only lunch declared read breakfast's request, so a dish named for lunch was ignored.
        var (day, meal) = FirstSearched(state, scope, slots);
        // STEP-03: Prepare mealRequest through AgentScopedPlanning.Request, tagIds through Concat().Concat().Distinct().ToArray and more.
        var mealRequest = AgentScopedPlanning.Request(state, day, meal);
        // Tag phải có thật trong catalog. Gộp các bộ lọc theo hướng giữ/siết ràng buộc state.
        var tagIds = state.TagIds.Concat(input.TagIds!).Concat(mealRequest.TagIds).Distinct().ToArray();
        var excludeTags = state.ExcludeTagIds.Concat(input.ExcludeTagIds!).Distinct().ToArray();
        // STEP-04: Throw the error from Invalid when tagIds.Concat().Except() has items.
        if (tagIds.Concat(excludeTags).Except(catalogTags.Select(x => x.Id)).Any()) throw Invalid("Bộ lọc chứa tag không có trong catalog.");
        // STEP-05: Prepare excludedItems through Items ?? [].Where(filtered).ToArray, excluded through Concat().Distinct().ToArray and more.
        // Khi thay món, tránh chọn lại món đang giữ ở ngoài scope model yêu cầu.
        // Với command alternative, loại cả món cũ trong scope để phương án mới khác bản trước.
        var excludedItems = (context.Source?.Items ?? []).Where(item => !requested.Contains(item) || alternative || mealRequest.DifferentFromPlan).ToArray();
        var excluded = excludedItems.Select(x => x.DishId).Concat(input.ExcludeDishIds!).Distinct().ToArray();
        // Cùng món ở quán khác vẫn là món cũ: loại theo tên để "món khác" không trả lại đúng món vừa đổi đi.
        var excludedNames = excludedItems.Select(x => AgentScopedPlanning.Normalize(x.DishName)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        long? restaurantId = null;
        int[] namedDishIds = [];
        // STEP-06: A dish the user picked by its id (from a suggestion or a catalog search the chat showed) is that exact dish at that restaurant, not any dish
        // of the same name. The id must be a real catalog dish of the trip's province, so a model cannot make one up; it is not limited to suggestion lists,
        // so a dish picked from a catalog search is accepted.
        if (mealRequest.DishId is { } pickedId)
        {
            var pickedRestaurant = OfferedDish(state, pickedId)?.RestaurantId;
            if (pickedRestaurant is null && (await dishes.GetCardDishesAsync([pickedId], ct)).FirstOrDefault(card => card.Id == pickedId) is { } card &&
                ProvinceSearch.Same(card.Restaurant.ProvinceName, state.Province))
                pickedRestaurant = card.RestaurantId;
            if (pickedRestaurant is null)
                return ScopedRanking.Stopped(scope, ArgumentError(context, "dishId phải là mã một món có thật trong danh mục ở tỉnh của chuyến (từ offeredDishes hoặc kết quả search_catalog); món chưa có mã thì để dishId=null."));
            namedDishIds = [pickedId];
            restaurantId = pickedRestaurant;
            if (!mealRequest.DifferentFromPlan && !alternative) excluded = excluded.Except(namedDishIds.Except(input.ExcludeDishIds!)).ToArray();
        }
        // STEP-07: When mealRequest.RestaurantName exists, prepare lookup through LookupAsync and more.
        else if (mealRequest.RestaurantName is { } restaurantName)
        {
            var lookup = await LookupAsync(context, new("restaurant", restaurantName, state.Province, mealRequest.RestaurantId), ct);
            if (lookup.Status != "found") return ScopedRanking.Stopped(scope, CatalogNotice(context, Describe(lookup), lookup.Status));
            restaurantId = lookup.Matches.Single().RestaurantId;
        }
        // STEP-08: When mealRequest.DishName exists, prepare lookup through LookupAsync and more.
        if (mealRequest.DishId is null && mealRequest.DishName is { } dishName)
        {
            var lookup = await LookupAsync(context, new("dish", dishName, state.Province), ct);
            if (lookup.Status == "near_names") return ScopedRanking.Stopped(scope, NearNotice(context, lookup));
            if (lookup.Status is not ("found" or "family")) return ScopedRanking.Stopped(scope, CatalogNotice(context, Describe(lookup), lookup.Status));
            namedDishIds = lookup.Matches.Where(x => x.Available && (!restaurantId.HasValue || x.RestaurantId == restaurantId))
                .Select(x => checked((int)x.Id)).ToArray();
            if (namedDishIds.Length == 0)
                return ScopedRanking.Stopped(scope, CatalogNotice(context, "Chưa tìm thấy món được yêu cầu trong menu khả dụng của nhà hàng đã chọn. Bạn có muốn chọn món hoặc nhà hàng khác không?", "menu_mismatch"));
            // Món người dùng gọi đích danh vẫn được đặt vào bữa họ nêu dù món đó đã có ở bữa khác của lịch: luật chống lặp món chỉ dành cho món backend tự chọn.
            // Trước đây món đang ở bữa trưa ngày 3 bị loại khỏi bữa tối người dùng muốn thêm, nên lượt trả no_candidates (hội thoại 552).
            // "Món khác" (differentFromPlan) vẫn loại món cũ, và excludeDishIds do model gửi vẫn được giữ.
            if (!mealRequest.DifferentFromPlan && !alternative)
                excluded = excluded.Except(namedDishIds.Except(input.ExcludeDishIds!)).ToArray();
        }
        // STEP-09: Prepare maxPrice through Min, place from FirstOrDefault, radius through Min, area and 12 more.
        // Hai giới hạn cùng tồn tại thì lấy giá trị nhỏ hơn: tool không được tăng trần giá/bán kính của state.
        var maxPrice = Min(state.MaxPricePerMeal, input.MaxPricePerMeal);
        // A dish the user named in an edit is placed as asked: no area, price cap, opening hours, repeat rule or trip tag filters it out.
        var unbounded = context.NamedEditUnbounded && namedDishIds.Length > 0;
        if (unbounded) { maxPrice = null; excluded = excluded.Except(namedDishIds).ToArray(); tagIds = []; excludeTags = []; }
        // Ngày có nơi đến trong hành trình thì tìm quanh nơi đó, thay cho điểm xuất phát chung của chuyến.
        var place = state.DayAreas?.FirstOrDefault(x => x.DayNumber == day);
        // radiusKm của model chỉ siết thêm khi có tâm để đo (nơi đến của ngày hoặc điểm xuất phát); không có tâm thì bỏ qua thay vì làm hỏng lượt gọi.
        var radius = Min(place?.RadiusKm ?? state.RadiusKm, place is not null || state.OriginLatitude is not null ? input.RadiusKm : null);
        // A zone keeps all its circles, each no wider than the radius in force.
        var area = radius is { } km && (place?.Latitude ?? state.OriginLatitude) is { } lat && (place?.Longitude ?? state.OriginLongitude) is { } lng
            ? AgentScopedPlanning.Area(state, day)?.Tightened(km) ?? new NearbyArea(lat, lng, km) : null;
        if (unbounded) area = null;
        // Người dùng nêu tên nơi đến: giữa các món hợp khẩu vị gần bằng nhau thì ưu tiên quán gần hơn. Toàn tỉnh, GPS và điểm chấm trên bản đồ không đi nhánh này.
        var namedCenter = AgentScopedPlanning.NamedArea(state, day);
        var requiredTags = catalogTags.Where(tag => tagIds.Contains(tag.Id)).Select(tag => tag.Name).ToArray();
        // Tìm cả chuyến/cả ngày với các bữa đã khai báo: xếp hạng RIÊNG từng bữa để bữa sáng không bị món trưa/tối
        // có điểm cao chiếm hết topK. Mỗi bữa có suất (số ngày trong phạm vi + 2) món khác tên, đủ cho một lượt
        // lập lịch mà model không cần thêm vòng tool cho từng bữa. Phạm vi slot hoặc lịch cũ không khai báo bữa giữ một lần xếp hạng.
        var perMealSearch = scope.MealSlot is null && state.MealSlots.Length > 0;
        string?[] meals = perMealSearch
            ? AgentStateValidator.Meals.Where(slot => state.MealSlots.Contains(slot) && slots.Any(x => x.Meal == slot)).ToArray<string?>()
            : [scope.MealSlot];
        var mealQuota = perMealSearch ? Math.Min(input.TopK, slots.Select(x => x.Day).Distinct().Count() + 2) : input.TopK;
        // Phạm vi đã bị tách thành nhiều phần (ví dụ ngày 2 và ngày 4 cùng khẩu vị) thì mỗi phần có cùng vector và ứng viên,
        // nên ranking giống hệt nhau. Các phần sau ưu tiên tên chưa dùng ở phần trước để các ngày không lặp lại cùng món.
        var diversify = perMealSearch || requested != scope;
        // Món được yêu cầu theo tên có thể có ở nhiều chi nhánh: giữ tất cả để model hỏi chọn chi nhánh khi cần.
        var distinctNames = namedDishIds.Length == 0;
        var mainTag = catalogTags.FirstOrDefault(tag => tag.TagType == ANGI.Domain.Enums.TagType.Category && tag.Code == AgentScopedPlanning.MainTagCode);
        var chosenByMeal = new Dictionary<string, ANGI.Domain.Entities.Dish[]>();
        // Toàn bộ danh sách reco đã lọc của từng bữa (cả phần dự phòng): bước giữ các bữa gần nhau chọn sâu hơn suất gửi model.
        var pools = new Dictionary<string, ANGI.Domain.Entities.Dish[]>();
        // Every dish each meal could take before the price share (priceTier or budget) narrowed it: a meal the 10 km leg leaves empty is filled from here.
        var wider = new Dictionary<string, ANGI.Domain.Entities.Dish[]>();
        var picked = new List<ANGI.Domain.Entities.Dish>();
        var requestIds = new List<Guid?>();
        int candidateTotal = 0, ignoredTotal = 0;
        // "Dựa vào các món trên hãy lập lịch": fromOffered limits the candidates to the dishes the last suggestion showed, and ranking picks among them by taste
        // and by each day's area. Nothing is pinned to a meal, so a dish that fits no meal is simply not chosen instead of being asked about again and again.
        // A dish or restaurant the user named for a meal keeps its own filter.
        var offeredHere = input.OfferedMeals is not { Length: > 0 } offeredOnly || offeredOnly.Contains(scope);
        var offeredPool = input.FromOffered && offeredHere && namedDishIds.Length == 0 && restaurantId is null
            ? OfferedDishes(state, input.OfferedListIds).Select(dish => dish.DishId).Except(excluded).ToArray() : [];
        // A list with fewer different dishes than the meals it should fill (5 specialties for 9 meals) would repeat its dishes every day. Every meal is
        // then ranked over the catalog with the listed dishes placed first, so each listed dish is used and the other meals take dishes by taste.
        HashSet<string>? offeredFirst = null;
        if (offeredPool.Length > 0)
        {
            var listedNames = OfferedDishes(state, input.OfferedListIds).Where(dish => offeredPool.Contains(dish.DishId))
                .Select(dish => AgentScopedPlanning.Normalize(dish.Name)!).ToHashSet();
            var mealsToFill = slots.Count(x => state.MealSlots.Length == 0 || state.MealSlots.Contains(x.Meal));
            if (listedNames.Count < mealsToFill)
            {
                offeredFirst = listedNames;
                offeredPool = [];
                context.OfferedTooFew = (listedNames.Count, mealsToFill);
            }
        }
        // STEP-10: Go through each mealSlot in meals.
        foreach (var mealSlot in meals)
        {
            var poolIds = offeredPool;
            // STEP-11: Prepare mealTags from tagIds.Append.
            // Bữa sáng/trưa/tối mặc định chỉ xếp hạng món chính, trừ khi người dùng đã chọn loại món/món/quán cho bữa đó
            // (ví dụ "bữa sáng chỉ đồ uống") hoặc model đang tìm món phụ bằng tagIds loại món.
            var mealTags = !unbounded && mainTag is not null && mealSlot is not null && !tagIds.Contains(mainTag.Id) &&
                AgentScopedPlanning.RequiresMain(state, slots.First(x => x.Meal == mealSlot).Day, mealSlot, catalogTags, input.TagIds)
                ? tagIds.Append(mainTag.Id).ToArray() : tagIds;
            // A side kind goes on any meal its restaurant is open for (AgentScopedPlanning.AnyMeal); the in-memory checks follow the SQL filter on this,
            // so drinks without a lunch or dinner tag stay candidates for those meals.
            var mealRule = namedDishIds.Length > 0 || AgentScopedPlanning.AnyMeal(mealTags, catalogTags) ? null : mealSlot;
            async Task<ANGI.Domain.Entities.Dish[]> EligibleAsync(NearbyArea? searchArea)
            {
                var (allTags, anyTags) = AgentScopedPlanning.SplitTags(mealTags, catalogTags);
                var filter = new DishCandidateFilter { Province = state.Province, TagIds = allTags, TagAnyGroups = anyTags, ExcludeTagIds = excludeTags,
                    ExcludeDishIds = excluded, MaxPrice = maxPrice, Area = searchArea, RestaurantId = restaurantId, DishIds = namedDishIds.Length > 0 ? namedDishIds : poolIds,
                    // A dish the user named goes on the meal they named, whatever meal its catalog tags list; picks of our own keep the tags.
                    // A side kind (drinks, desserts, snacks) keeps only the business hours, see AgentScopedPlanning.AnyMeal.
                    RequireAllTags = true, CompatibleMealTimeCode = mealRule,
                    // The restaurant must serve this meal on every weekday the meal falls on in this scope, so one grant fits each of its days;
                    // with no start date it must serve the meal on some day of the week. A restaurant without business hours stays.
                    OpenForMeal = unbounded ? null : mealSlot, OpenOnDays = unbounded ? [] : MealHours.Weekdays(state.StartDate, slots.Where(x => x.Meal == mealSlot).Select(x => x.Day)) };
                // Backend lọc catalog TRƯỚC, chỉ gửi tối đa MaxCandidates IDs hợp lệ sang Recommendation.
                // Recommendation xếp hạng tập được gửi; không tự tìm món từ schema core hoặc gọi ngược backend.
                // Catalog có rất nhiều bản cùng tên ở nhiều quán: lấy rộng rồi gom theo tên, giữ quán đứng đầu thứ tự rating,
                // để reco xếp hạng các món khác nhau thay vì hàng trăm bản sao của vài món.
                var pool = await dishes.GetCandidateIdsAsync(filter, Math.Max(limits.MaxCandidates, CandidatePool), ct);
                // Step 1 in the trace: the hard SQL filter, with how many dishes the business hours removed.
                await RecordSqlStepAsync(context, "plan", day, mealSlot, filter, pool.Count, catalogTags, ct);
                var cards = pool.Count == 0 ? new Dictionary<int, ANGI.Domain.Entities.Dish>()
                    : (await dishes.GetCardDishesAsync(pool.ToArray(), ct)).ToDictionary(dish => dish.Id);
                // Discovery gộp tag cùng loại bằng OR; ràng buộc Agent cần món thỏa TẤT CẢ tag được yêu cầu.
                var checkedDishes = pool.Where(cards.ContainsKey).Select(id => cards[id])
                    .Where(dish => AgentScopedPlanning.FitsTags(dish.DishTags.Select(tag => tag.TagId), mealTags, catalogTags) && FitsMeal(dish, mealRule) &&
                        (namedDishIds.Length > 0 || !excludedNames.Contains(AgentScopedPlanning.Normalize(dish.Name)!))).ToArray();
                var qualified = !distinctNames ? checkedDishes : namedCenter is not null
                    ? NearestBranches(checkedDishes, dish => AgentScopedPlanning.Normalize(dish.Name), namedCenter).ToArray()
                    : checkedDishes.DistinctBy(dish => AgentScopedPlanning.Normalize(dish.Name)).ToArray();
                // Món người dùng đã đổi đi trong chuyến này không quay lại khi họ đổi tiếp ("món khác" nhiều lần), trừ khi không còn món nào khác.
                var replaced = (state.ReplacedDishNames ?? []).Select(AgentScopedPlanning.Normalize).ToHashSet();
                var found = namedDishIds.Length > 0 ? qualified : qualified.Where(dish => !replaced.Contains(AgentScopedPlanning.Normalize(dish.Name))).ToArray();
                var eligibleDishes = found.Length > 0 ? found : qualified;
                var budgetPerMeal = AgentScopedPlanning.BudgetPerMeal(state);
                ANGI.Domain.Entities.Dish[] kept;
                string priceRule;
                // A dish or restaurant the user named stays as asked; otherwise a price wish keeps the meal's priciest or cheapest share for reco to rank by taste.
                if (namedDishIds.Length > 0 || restaurantId is not null || eligibleDishes.Length == 0)
                    (kept, priceRule) = (eligibleDishes, namedDishIds.Length > 0 || restaurantId is not null ? "named" : "none");
                else
                {
                    var mealDays = slots.Where(x => x.Meal == mealSlot || mealSlot is null).Select(x => x.Day).Distinct().Count();
                    if (mealSlot is not null) wider[mealSlot] = eligibleDishes;
                    // With a budget and no price wish, reco ranks the dishes the budget affords rather than reordering a pool of dearer top picks (see AffordableShare).
                    if (input.PriceTier is not ("high" or "low")) (kept, priceRule) = (AffordableShare(eligibleDishes, budgetPerMeal, mealDays), budgetPerMeal is null ? "none" : "budget");
                    else
                    {
                        kept = PriceTierShare(eligibleDishes, input.PriceTier, mealDays, budgetPerMeal);
                        priceRule = input.PriceTier!;
                        // The kept price range next to the meal's dearest and cheapest dish on ANGI, so the reply can say for certain whether this is the top.
                        context.PriceTiers[mealSlot ?? "all"] = new AgentPriceTierRange(kept.Min(dish => dish.Price), kept.Max(dish => dish.Price),
                            eligibleDishes.Min(dish => dish.Price), eligibleDishes.Max(dish => dish.Price), kept.Length);
                    }
                }
                // Step 2 in the trace: what the in-memory checks, the name merge, replaced names and the budget kept for reco.
                telemetry.Record("candidates_kept", context.ConversationId, context.TurnId, context.AttemptId, new { source = "plan", day, meal = mealSlot,
                    fromSql = pool.Count, @checked = checkedDishes.Length, distinct = qualified.Length, notReplaced = found.Length, priceRule, budgetPerMeal,
                    kept = kept.Length });
                return kept;
            }
            // STEP-12: Prepare vectorSlot through slots.First, mealKey from AgentScopedPlanning.Fingerprint, known from rankedMeals.GetValueOrDefault and eligible from EligibleAsync.
            var vectorSlot = slots.First(x => mealSlot is null || x.Meal == mealSlot);
            var mealKey = AgentScopedPlanning.IsLongTrip(state) && perMealSearch ? $"{mealSlot}|{input.PriceTier}|{AgentScopedPlanning.Fingerprint(state, vectorSlot.Day, vectorSlot.Meal)}" : null;
            var known = mealKey is not null ? _rankedMeals.GetValueOrDefault(mealKey) : null;
            var eligible = known?.Eligible ?? await EligibleAsync(area);
            // The suggested dishes that fit this meal and its area are too few for its days: the meal is ranked over the whole catalog instead, and the model is told.
            if (poolIds.Length > 0 && known is null &&
                eligible.Length < (mealSlot is null ? 1 : slots.Where(x => x.Meal == mealSlot).Select(x => x.Day).Distinct().Count()))
            {
                poolIds = [];
                eligible = await EligibleAsync(area);
                context.OfferedShortfall.Add(mealSlot ?? "all");
            }
            // STEP-13: A meal with no dish inside the place the user named stays empty and is reported; the search never reaches into the areas around it.
            // Món hoặc quán được yêu cầu đích danh giữ cách báo thiếu cũ, vì tìm xa hơn không tạo ra đúng món/quán đó.
            if (namedCenter is not null && mealSlot is not null && distinctNames && restaurantId is null)
            {
                if (eligible.Length == 0)
                {
                    var label = state.DayAreas?.FirstOrDefault(x => x.DayNumber == day)?.Label ?? state.NamedAreaLabel ?? "nơi bạn chọn";
                    foreach (var mealDay in slots.Where(x => x.Meal == mealSlot).Select(x => x.Day).Distinct())
                        if (!context.FarMeals.Any(x => x.DayNumber == mealDay && x.MealSlot == mealSlot))
                            context.FarMeals.Add(new(mealDay, mealSlot, null, label, AgentFarMeal.FromPlace));
                }
                context.State = state = AgentScopedPlanning.WithWidenedMeal(state, slots.Where(x => x.Meal == mealSlot).Select(x => x.Day), mealSlot, null);
            }
            // STEP-14: The plan wish ("món đặc trưng Hà Nội"): the model picks this meal's dishes that fit it, from the dishes the filters kept, and only
            // ids of that list count. With enough of them for the meal's days the meal is ranked among them alone; with too few the meal keeps every
            // dish, the fitting ones first, and the reply is told which meals fell short. A plan never leaves a meal empty for a wish.
            // A meal reused from an earlier ranking already holds its pick.
            HashSet<int>? wishBest = null, wishGood = null;
            if (state.PlanWish is not null && picker is null) context.PlanWishApplied = false;
            if (state.PlanWish is { } wish && picker is not null && known is null && namedDishIds.Length == 0 && restaurantId is null && poolIds.Length == 0 && eligible.Length > 0)
            {
                var mealDays = mealSlot is null ? 1 : slots.Where(x => x.Meal == mealSlot).Select(x => x.Day).Distinct().Count();
                var offered = eligible.Take(MaxPickCandidates).ToArray();
                var offeredIds = offered.Select(dish => dish.Id).ToHashSet();
                var pick = await picker.PickAsync(new(wish, offered.Select(dish => new AgentPickCandidate(dish.Id, dish.Name, dish.Restaurant?.Name ?? "", dish.Price)).ToArray(),
                    Math.Clamp(mealDays * 2, 6, AgentDishSuggestionPolicy.MaxCount)), ct);
                context.PlanWishApplied = (context.PlanWishApplied ?? true) && pick is not null;
                if (pick is not null)
                {
                    wishBest = pick.Best.Where(offeredIds.Contains).ToHashSet();
                    var best = wishBest;
                    wishGood = pick.Good.Where(id => offeredIds.Contains(id) && !best.Contains(id)).ToHashSet();
                    var good = wishGood;
                    var fitting = eligible.Where(dish => best.Contains(dish.Id) || good.Contains(dish.Id)).ToArray();
                    if (fitting.Length >= mealDays) eligible = fitting;
                    else context.WishShortMeals.Add(mealSlot ?? "all");
                }
                telemetry.Record("dish_pick", context.ConversationId, context.TurnId, context.AttemptId, new { source = "plan", day, meal = mealSlot, offered = offered.Length,
                    applied = pick is not null, best = wishBest?.Count, good = wishGood?.Count, mealDays, tokens = pick?.Tokens });
                // Development trace: which dishes the pick step judged to fit the wish, to check a wrong kind or a dish from another region by name.
                telemetry.Trace("wish_pick", context.ConversationId, context.TurnId, context.AttemptId, new
                {
                    source = "plan", day, meal = mealSlot, wish, offered = offered.Length, kept = eligible.Length, applied = pick is not null,
                    best = offered.Where(dish => wishBest?.Contains(dish.Id) == true).Select(dish => new { dish.Id, dish.Name, restaurant = dish.Restaurant?.Name }).ToArray(),
                    good = offered.Where(dish => wishGood?.Contains(dish.Id) == true).Select(dish => new { dish.Id, dish.Name, restaurant = dish.Restaurant?.Name }).ToArray(),
                    firstOffered = offered.Take(10).Select(dish => dish.Name).ToArray()
                });
            }
            // STEP-15: Prepare candidates through eligible.Select(filtered).Take().ToArray.
            IReadOnlyList<int> candidates = eligible.Select(dish => dish.Id).Take(limits.MaxCandidates).ToArray();
            // STEP-16: Set candidateTotal.
            candidateTotal += candidates.Count;
            // STEP-17: Skip this round when candidates.Count is 0.
            // Bữa không có món phù hợp được ghi nhận qua mealCoverage = 0; không tự nới điều kiện.
            if (candidates.Count == 0)
            {
                // Món người dùng gọi đích danh có trong catalog nhưng bị bộ lọc của bữa loại hết: nói rõ bộ lọc nào để model giải thích hoặc hỏi lại,
                // thay vì câu chung "chưa có lựa chọn phù hợp" mà người dùng không hiểu vì sao.
                if (namedDishIds.Length > 0 && mealRequest.DishName is { } named)
                {
                    var weekdays = MealHours.Weekdays(state.StartDate, slots.Where(x => x.Meal == mealSlot).Select(x => x.Day));
                    var namedCards = await dishes.GetCardDishesAsync(namedDishIds, ct);
                    var closed = mealSlot is not null && namedCards.All(dish => !MealHours.IsOpen([.. dish.Restaurant.BusinessHours], mealSlot, weekdays));
                    // The meals of that day the restaurant does serve, so "xếp vào bữa khác" moves the dish there instead of retrying the same meal.
                    var openMeals = closed ? AgentConstraintGuard.PlaceableMeals(state).Where(meal => meal != mealSlot &&
                        namedCards.Any(dish => MealHours.IsOpen([.. dish.Restaurant.BusinessHours], meal, weekdays))).ToArray() : null;
                    return ScopedRanking.Stopped(scope, CatalogNotice(context, NamedDishBlocked(named, day, mealSlot, maxPrice, area, requiredTags,
                        namedDishIds.Any(excluded.Contains), closed, openMeals), "named_dish_filtered"));
                }
                if (mealSlot is not null) chosenByMeal[mealSlot] = [];
                continue;
            }
            // STEP-18: When requestIds.Count is 0, set context.State.
            if (requestIds.Count == 0)
                context.State = state = await (preferences ?? new AgentPreferenceService(recommendation)).EnsureAsync(context.State, context.UserId, ct);
            // STEP-19: Prepare topK from Math.Max.
            // Xin dư để còn đủ món sau khi bỏ trùng tên; reco chỉ tính lượt hiển thị qua /impressions khi lịch được lưu.
            // Khi đa dạng hóa, xin thêm đúng số tên đã dùng: sau khi đẩy các tên đó xuống cuối vẫn còn đủ món mới cho suất của bữa.
            // Phần vượt suất không gửi cho model (grant dự phòng), chỉ để backend có món rẻ hơn hoặc khác tên khi cần thay, nên không tốn thêm token LLM.
            var topK = perMealSearch ? Math.Min(limits.MaxRanked, Math.Max(mealQuota * 3, ReserveDepth)) : input.TopK;
            // Đổi riêng một bữa khi ngày đó còn bữa khác: xếp hạng sâu hơn để còn món gần các bữa đó; model vẫn chỉ nhận topK món.
            if (!perMealSearch && mealSlot is not null && requested == scope && Neighbours(context, scope).Length > 0) topK = Math.Min(limits.MaxRanked, Math.Max(input.TopK, NeighbourDepth));
            // STEP-20: When diversify is true, set topK.
            if (diversify) topK = Math.Min(limits.MaxRanked, topK + usedNames.Count);
            // STEP-21: When namedCenter exists and perMealSearch is true, set topK.
            // Xét độ gần cần thấy đủ các món gần bằng điểm nhau, kể cả món ngoài suất. Phần này không gửi cho model nên không tăng token LLM.
            if (namedCenter is not null && perMealSearch) topK = limits.MaxRanked;
            // STEP-22: When mealKey exists, set topK.
            // Chuyến dài cần nhiều món khác tên nhất có thể để ít phải lặp; phần ngoài suất cũng không gửi cho model.
            if (mealKey is not null) topK = limits.MaxRanked;
            // A light or medium taste (nhẹ, vừa) for this meal: the dishes of exactly that level are brought forward from deeper in the ranking.
            // STEP-23: With a light or medium taste stated for this meal, rank the whole pool so dishes of that level can be put first.
            var middle = AgentTasteOntology.MiddleTargets(AgentScopedPlanning.Targets(state, vectorSlot.Day, vectorSlot.Meal));
            if (middle.Length > 0) topK = limits.MaxRanked;
            // STEP-24: Prepare ranked from candidates.Take.
            // ĐÂY LÀ LỜI GỌI RECOMMENDATION (RECO-05), khác với lời gọi LLM ở AgentOrchestrator.
            // IRecommendationService dùng cấu hình/kết nối riêng; API key LLM không truyền qua tool này.
            var ranked = known?.Ranked ?? (state.Preferences?.Initialized == true
                ? await recommendation.RecommendConversationAsync(context.UserId, candidates, topK,
                    new RecommendationVector("conversation", AgentScopedPlanning.Vector(state, vectorSlot.Day, vectorSlot.Meal)), ct)
                : new RecommendationResult(null, candidates.Take(topK).ToArray(), []));
            // STEP-25: When ranked.RequestId has a value and ranked.VectorSource is not "conversation", set ranked.
            if (ranked.RequestId.HasValue && ranked.VectorSource != "conversation")
                ranked = new RecommendationResult(null, candidates.Take(topK).ToArray(), []);
            // STEP-26: Prepare allowed through candidates.ToHashSet.
            var allowed = candidates.ToHashSet();
            // STEP-27: Throw the error from Invalid when ranked.DishIds.Count > topK, ranked.DishIds.Any matches the filter, ranked.IgnoredDishIds.Any matches the filter or 3 more condition(s).
            // Không tin ID/score chỉ vì request thành công: IDs phải thuộc input, số lượng không vượt topK,
            // score phải hữu hạn và khớp số món. Personalized có requestId; rating fallback không có score/requestId.
            if (ranked.DishIds.Count > topK || ranked.DishIds.Any(id => !allowed.Contains(id)) ||
                ranked.IgnoredDishIds.Any(id => !allowed.Contains(id)) || ranked.RequestId == Guid.Empty ||
                ranked.RequestId.HasValue && (ranked.Scores is null || ranked.Scores.Count != ranked.DishIds.Count || ranked.Scores.Any(x => !double.IsFinite(x))) ||
                !ranked.RequestId.HasValue && ranked.Scores is not null)
                throw Invalid("Dịch vụ gợi ý trả kết quả không hợp lệ.");
            // STEP-28: A plan with no taste to follow takes what the ANGI community likes most, as one that asks for it does.
            // Personalized only when there is a taste to follow (a profile or tastes said in the chat for the whole trip or for this day or meal): reco also ranks a new user's
            // empty vector and answers with a request id, which must not tag a new user's plan "personalized". The candidates are ordered by
            // likes before the top is taken, every branch kept so a closer one can still be picked. Dishes reco left out stay out.
            var tasted = state.Preferences?.BaselineVector?.Any(value => value != 0) == true || AgentScopedPlanning.Targets(state, vectorSlot.Day, vectorSlot.Meal).Length > 0;
            var personal = ranked.RequestId.HasValue && tasted;
            var byLikes = input.SortBy == "likes" || !personal;
            // A plan of what the community likes ("cộng đồng thích") ranks every filtered candidate by likes, as a plan with no taste does. Re-sorting reco's
            // top dishes by likes kept the user's taste picks and only changed their order (conversation 232, turn 42).
            if (byLikes)
                ranked = new RecommendationResult(null,eligible.Where(dish => allowed.Contains(dish.Id) && !ranked.IgnoredDishIds.Contains(dish.Id))
                    .OrderByDescending(dish => dish.LikeCount - dish.DislikeCount).ThenByDescending(dish => dish.LikeCount).Select(dish => dish.Id).Take(topK).ToArray(), ranked.IgnoredDishIds);
            else if (middle.Length > 0 && known is null && ranked.DishIds.Count > 0)
                ranked = await LevelFirstAsync(context, ranked, middle, $"day{vectorSlot.Day}-{vectorSlot.Meal}", ct);
            // STEP-29: Add ranked.RequestId to requestIds.
            requestIds.Add(ranked.RequestId);
            // STEP-30: Set ignoredTotal.
            ignoredTotal += ranked.IgnoredDishIds.Count;
            // STEP-31: Prepare rankedIds through ranked.DishIds.Distinct().ToArray and catalog from dishes.GetCardDishesAsync.
            // Loại ID trùng nhưng giữ thứ tự ranking; lấy metadata từ catalog backend thay vì để LLM tự bịa.
            var rankedIds = ranked.DishIds.Distinct().ToArray();
            var catalog = known?.Catalog ?? (await dishes.GetCardDishesAsync(rankedIds, ct)).ToDictionary(x => x.Id);
            // STEP-32: When mealKey exists, set _rankedMeals[mealKey].
            if (mealKey is not null) _rankedMeals[mealKey] = new(eligible, ranked, catalog);
            // STEP-33: Prepare actual through Select(filtered).Where(filtered).ToArray and distinct from actual.DistinctBy.
            var actual = rankedIds.Where(catalog.ContainsKey).Select(id => catalog[id])
                .Where(d => ProvinceSearch.Same(d.Restaurant.ProvinceName, state.Province) &&
                    FitsMeal(d, mealRule) && (!restaurantId.HasValue || d.RestaurantId == restaurantId) &&
                    (namedDishIds.Length == 0 || namedDishIds.Contains(d.Id)) && AgentScopedPlanning.FitsTags(d.DishTags.Select(t => t.TagId), mealTags, catalogTags)).ToArray();
            // Catalog có cùng một món ở nhiều quán với cùng vector nên điểm gần như bằng nhau: chỉ giữ bản xếp hạng cao nhất
            // của mỗi tên. Khi chia theo bữa, ưu tiên tên chưa dùng ở bữa trước (OrderBy ổn định nên vẫn giữ thứ tự ranking).
            var distinct = distinctNames ? actual.DistinctBy(d => AgentScopedPlanning.Normalize(d.Name)).ToArray() : actual;
            // STEP-34: When namedCenter exists, distinctNames is true and ranked.Scores exists, prepare scoreById as Dictionary<int, double>, repeat the inner loop and 1 more action(s).
            // Danh sách theo điểm đánh giá (không có score) không có căn cứ về khẩu vị để so "gần bằng nhau" nên giữ nguyên thứ tự.
            if (namedCenter is not null && distinctNames && ranked.Scores is { } rankedScores)
            {
                var scoreById = new Dictionary<int, double>();
                for (var index = 0; index < ranked.DishIds.Count; index++) scoreById.TryAdd(ranked.DishIds[index], rankedScores[index]);
                distinct = OrderNearby(distinct, scoreById, namedCenter);
            }
            // A list too short for the trip: its dishes that pass this meal's filters come first, ranked ones in rank order and the rest after them,
            // whether or not reco ranked them high enough to return.
            if (offeredFirst is not null && distinctNames)
            {
                var listed = distinct.Where(dish => offeredFirst.Contains(AgentScopedPlanning.Normalize(dish.Name)!))
                    .Concat(eligible.Where(dish => offeredFirst.Contains(AgentScopedPlanning.Normalize(dish.Name)!)))
                    .DistinctBy(dish => AgentScopedPlanning.Normalize(dish.Name)).ToArray();
                distinct = [.. listed, .. distinct.Where(dish => !offeredFirst.Contains(AgentScopedPlanning.Normalize(dish.Name)!))];
            }
            // Dishes that clearly fit the plan wish come first, then those that fit less, then the rest; the taste ranking orders each group.
            if (wishBest is not null && wishGood is not null)
            {
                var (best, good) = (wishBest, wishGood);
                distinct = distinct.OrderBy(dish => best.Contains(dish.Id) ? 0 : good.Contains(dish.Id) ? 1 : 2).ToArray();
            }
            // A plan of what the ANGI community likes most ("cộng đồng đánh giá cao", "mọi người đánh giá cao"): ranked already holds every filtered candidate by
            // likes (see byLikes above); this keeps the likes order after the wish grouping, as a mixed suggestion's community group is ordered.
            if (input.SortBy == "likes") distinct = SortedTop(distinct, "likes").ToArray();
            // STEP-35: Prepare chosen.
            var chosen = distinct;
            // STEP-36: When diversify is true, set chosen.
            if (diversify)
                chosen = chosen.OrderBy(d => usedNames.Contains(AgentScopedPlanning.Normalize(d.Name)!) ? 1 : 0)
                    .Take(perMealSearch ? mealQuota : SplitPartQuota(requested, scope, input.TopK)).ToArray();
            // STEP-37: Prepare likelyPicks, then call usedNames.UnionWith.
            // Chỉ ghi nhận các món đầu, mỗi vị trí (ngày) của bữa một món, vì đó là món gần như chắc được chọn;
            // ghi cả danh sách thì phần sau bị đẩy xuống món xếp hạng thấp hoặc hết món mới.
            var likelyPicks = mealSlot is null ? chosen : chosen.Take(slots.Count(x => x.Meal == mealSlot));
            usedNames.UnionWith(likelyPicks.Select(d => AgentScopedPlanning.Normalize(d.Name)!));
            // STEP-38: When mealSlot exists, set chosenByMeal[mealSlot].
            if (mealSlot is not null) chosenByMeal[mealSlot] = chosen;
            if (mealSlot is not null) pools[mealSlot] = distinct;
            // STEP-39: Add the built entries to picked.
            picked.AddRange(chosen.Where(d => picked.All(x => x.Id != d.Id)));
            // STEP-40: Prepare constraints.
            // Grant là bằng chứng backend đã cấp các món này cho đúng ngày/bữa và điều kiện lọc.
            // Validator dựa vào grant để chặn model thêm/thay bằng ID chưa được cấp hoặc sai scope.
            var constraints = state with { TagIds = mealTags, ExcludeTagIds = excludeTags, MaxPricePerMeal = maxPrice, RadiusKm = place is null ? radius : state.RadiusKm };
            // STEP-41: Queue the built entry through context.Grants.Add.
            // The basis tells the preview how its dishes were chosen: by the user's taste or by the community.
            var basis = byLikes ? AgentPlanBasis.Community : personal ? AgentPlanBasis.Personalized : AgentPlanBasis.Rating;
            context.Grants.Add(new(scope.DayNumber, mealSlot, chosen.Select(x => x.Id).ToArray(), ranked.RequestId, constraints, basis));
            // STEP-42: Prepare reserve through Where(filtered).Select(filtered).ToArray.
            // Phần còn lại của cùng danh sách reco (cùng request, cùng vector) không gửi cho model. Khi một ngày chỉ được cấp vài món
            // và model chọn trùng món đã dùng, backend lấy món chưa dùng xếp hạng cao nhất ở đây để thay, không tốn thêm lần gọi LLM.
            var reserve = distinct.Where(d => !chosen.Contains(d)).Select(x => x.Id).ToArray();
            // STEP-43: When reserve.Length > 0, call context.ReserveGrants.Add.
            if (reserve.Length > 0) context.ReserveGrants.Add(new(scope.DayNumber, mealSlot, reserve, ranked.RequestId, constraints, basis));
            // STEP-44: Call telemetry.Record.
            telemetry.Record("ranking", context.ConversationId, context.TurnId, context.AttemptId, new { mode = ranked.RequestId.HasValue ? "personalized" : input.SortBy == "likes" ? "community_likes" : "rating_fallback",
                candidateCount = candidates.Count, ranked.RequestId, mealSlot, returnedCount = chosen.Length });
        }
        // STEP-45: Prepare coverage through RecordCoverage.
        // Bữa không có món vẫn được ghi mealCoverage = 0 để model/reply dựa trên bằng chứng thay vì đoán thiếu món.
        var coverage = RecordCoverage(context, state, scope, slot => perMealSearch
            ? chosenByMeal.GetValueOrDefault(slot)?.Length ?? 0
            : picked.Count(dish => namedDishIds.Length > 0 || AgentScopedPlanning.AnyMeal(tagIds, catalogTags) || FitsMeal(dish, slot)), requiredTags);
        // STEP-46: Return the new result.
        return new(scope, perMealSearch, chosenByMeal, picked, requestIds, candidateTotal, ignoredTotal, coverage,
            slots.Count(x => state.MealSlots.Contains(x.Meal)), Pools: pools, Wider: wider);
    }

    // RECO-05 nhận tối đa 2000 ứng viên; lấy rộng tới mức này trước khi gom theo tên rồi cắt theo Agent:MaxCandidates.
    private const int CandidatePool = 2000;
    private const int ReserveDepth = 30;
    private const int NeighbourDepth = 60;
    /// <summary>How deep a suggestion around a named place is ranked, so nearer dishes of nearly the same score can come first.</summary>
    private const int NearbyDepth = 40;
    /// <summary>How a suggestion around the user's GPS position names that place, in the reply and in the result the model reads ("quanh vị trí hiện tại của bạn").</summary>
    public const string CurrentPositionLabel = "vị trí hiện tại của bạn";
    // Một bữa của một ngày bị tách khỏi phạm vi rộng hơn (khẩu vị riêng cho bữa sáng mọi ngày tách cả chuyến thành 9 phần): chỉ gửi model vài món.
    // Gửi đủ topK cho mỗi phần làm kết quả tool gần 80 nghìn ký tự và lượt sau vượt MaxContextCharacters (hội thoại 217). Phần còn lại vẫn ở
    // danh sách dự phòng, nên bước giữ các bữa gần nhau vẫn chọn sâu được và món nó chọn luôn có trong kết quả.
    private const int SplitSlotItems = 5;

    private static int SplitPartQuota(AgentScope requested, AgentScope part, int topK) =>
        requested != part && part.MealSlot is not null ? Math.Min(topK, SplitSlotItems) : topK;

    /// <summary>Ranking outcome of one homogeneous scope, or the trusted notice that stops the whole tool call.</summary>
    private sealed record ScopedRanking(AgentScope Scope, bool PerMeal, Dictionary<string, ANGI.Domain.Entities.Dish[]> ChosenByMeal,
        List<ANGI.Domain.Entities.Dish> Picked, List<Guid?> RequestIds, int CandidateCount, int IgnoredCount,
        AgentMealCoverage[] Coverage, int ExpectedMeals, object? Notice = null, Dictionary<string, ANGI.Domain.Entities.Dish[]>? Pools = null,
        Dictionary<string, ANGI.Domain.Entities.Dish[]>? Wider = null)
    {
        /// <summary>Wraps a catalog clarification so no partial candidates are returned with it.</summary>
        public static ScopedRanking Stopped(AgentScope scope, object notice) => new(scope, false, [], [], [], 0, 0, [], 0, notice);
    }

    /// <summary>Counts candidates compatible with each requested meal and replaces earlier observations for that slot.</summary>
    private static AgentMealCoverage[] RecordCoverage(AgentContext context, AgentState state, AgentScope scope,
        Func<string, int> available, string[] requiredTags)
    {
        // STEP-01: Prepare coverage through Where(filtered).Select(filtered).ToArray.
        var coverage = AgentScopedPlanning.Slots(state, scope)
            .Where(slot => state.MealSlots.Contains(slot.Meal) || scope.MealSlot == slot.Meal)
            .Select(slot => new AgentMealCoverage(slot.Day, slot.Meal, available(slot.Meal),
                AgentScopedPlanning.Fingerprint(state, slot.Day, slot.Meal), requiredTags)).ToArray();
        // STEP-02: For each meal in coverage, call context.MealCoverage.RemoveAll and call context.MealCoverage.Add.
        foreach (var meal in coverage)
        {
            context.MealCoverage.RemoveAll(previous => previous.DayNumber == meal.DayNumber && previous.MealSlot == meal.MealSlot);
            context.MealCoverage.Add(meal);
        }
        // STEP-03: Return coverage.
        return coverage;
    }

    /// <summary>One meal's filtered and ranked dishes, reused by the days of a long trip that share its conditions.</summary>
    private sealed record RankedMeal(ANGI.Domain.Entities.Dish[] Eligible, RecommendationResult Ranked, Dictionary<int, ANGI.Domain.Entities.Dish> Catalog);

    private async Task<object> SuggestResultAsync(AgentContext context, AgentSuggestionInput input, CancellationToken ct)
    {
        // STEP-01: Return the result of ArgumentError early when the price ceiling is a unit slip.
        if (input.MaxPrice is < AgentStateValidator.MinPlausiblePrice) return PriceUnitError(context, input.MaxPrice.Value);
        if (input.MinPrice is < AgentStateValidator.MinPlausiblePrice) return PriceUnitError(context, input.MinPrice.Value);
        if (input.MinPrice > input.MaxPrice || input.MinPrice > AgentStateValidator.MaxMoney || input.NameQuery?.Length > MaxPlaceName || input.DishForm is not (null or "dry" or "soup") ||
            input.SortBy is not (null or "likes" or "rating"))
            return ArgumentError(context, "minPrice phải nhỏ hơn hoặc bằng maxPrice, nameQuery là một tên món ngắn, dishForm là dry, soup hoặc null, sortBy là likes, rating hoặc null.");
        if (input.DishNames is { Length: > 0 } names && (names.Length > MaxChosenNames || names.Any(name => string.IsNullOrWhiteSpace(name) || name.Length > MaxPlaceName)))
            return ArgumentError(context, $"dishNames là tối đa {MaxChosenNames} tên món chính xác lấy từ nearNames.");
        if (!string.IsNullOrWhiteSpace(input.Area) && input.AreaKind == "zone" && !AgentPlaceResolver.IsZone("zone", input.AreaParts)) return ArgumentError(context, ZonePartsMissing);
        // The specialty button with no place known asks the place instead of listing dishes from nowhere in particular. The button, the call and the state
        // decide this, not the wording.
        if (context.Request.Command == "suggest_specialty" && string.IsNullOrWhiteSpace(input.Province ?? context.State.Province) && string.IsNullOrWhiteSpace(input.Area))
            return ArgumentError(context, SpecialtyNeedsPlace);
        // STEP-02: A place kind with no place says nothing: beside a province it is dropped; alone it goes back, so the call does not go on silently with
        // the trip's earlier province ("Gợi ý món ngon Hà Nam" sent as areaKind=province with no area).
        if (!string.IsNullOrWhiteSpace(input.AreaKind) && string.IsNullOrWhiteSpace(input.Area))
        {
            if (string.IsNullOrWhiteSpace(input.Province)) return ArgumentError(context, NoPlaceForKind);
            // areaKind=province beside a province is the model's reading that the whole province is wanted ("toàn Hà Nội"): it becomes the area, so the
            // trip's own area does not narrow it.
            input = input.AreaKind == "province" ? input with { Area = input.Province.Trim(), AreaParts = null } : input with { AreaKind = null, AreaParts = null };
        }
        // STEP-03: Keep the search on the place the message names: a call with no place, or only the trip's earlier province or area, while the read step
        // heard a place, goes back once naming it. A call that names another place runs as sent, since that is the model's reading of the message in its
        // own spelling (a city name sent as its official province name).
        var callPlace = !string.IsNullOrWhiteSpace(input.Area) ? input.Area : input.Province;
        var earlierPlace = string.IsNullOrWhiteSpace(callPlace) || AgentScopedPlanning.SamePlace(callPlace, context.State.Province) ||
            AgentScopedPlanning.SamePlace(callPlace, context.Suggested?.Area);
        if (context.ReadPlace is { } place && !context.ReadPlaceChecked && earlierPlace && !AgentScopedPlanning.SamePlace(input.Area, place) &&
            !AgentScopedPlanning.SamePlace(input.Province, place) && input.AreaParts?.Any(part => AgentScopedPlanning.SamePlace(part, place)) != true)
        {
            context.ReadPlaceChecked = true;
            return ArgumentError(context, string.Format(System.Globalization.CultureInfo.InvariantCulture, PlaceLeftOut, place));
        }
        // A price the trip budget gives is worked out by the backend from the current budget, so the model never divides it.
        if (input.BudgetShare) input = input with { MaxPrice = StarterMealBudget(context.State), MinPrice = null };
        // A province ANGI has no restaurant in, sent as the province rather than the area ("Hưng Yên" on its own), is the same fact as an area read as such a
        // province: no search, status province_without_data. Sent as a filter it only gave "nothing found".
        if (!string.IsNullOrWhiteSpace(input.Province) && catalogSearch is not null && string.IsNullOrWhiteSpace(input.Area) &&
            !(await catalogSearch.GetProvincesAsync(ct)).Any(known => ProvinceSearch.Same(known, input.Province)))
            input = input with { Area = input.Province.Trim(), AreaKind = "province", Province = null };
        // A province that is not a catalog entry is not refused here: the search answers province_without_data with catalogProvinces, and the model
        // tells the user or resends another name for a catalog province itself.
        var province = !string.IsNullOrWhiteSpace(input.Province) && !ProvinceSearch.Same(input.Province, context.State.Province) ? input.Province.Trim() : context.State.Province;
        // Names the model chose from nearNames must be dishes the catalog really holds under exactly that name, so it can never make one up.
        int[]? chosen = null;
        if (input.DishNames is { Length: > 0 } picked)
        {
            chosen = await ChosenDishIdsAsync(picked, province, ct);
            if (chosen is null) return ArgumentError(context, "dishNames phải là tên món chính xác lấy từ nearNames của lượt trước, không tự đặt tên.");
            // A name sharing only a word with the asked one ("bánh mỳ" for "bánh cuốn") is not that dish: the pick step keeps the names it judges to be the
            // same dish, and with none left the user is told ANGI does not have it.
            if (context.NearAsked is { } nearAsked && await SameNamesAsync(nearAsked, picked, context, ct) is { } same)
            {
                if (same.Length == 0)
                    return new { status = "not_same_dish", asked = nearAsked, instruction = NotSameDishInstruction };
                chosen = same.Length == picked.Length ? chosen : await ChosenDishIdsAsync(same, province, ct);
            }
        }
        // Another name the model tries for a dish ANGI lacks must be that same dish to the pick step; otherwise the user is told ANGI does not have it,
        // and the asked dish stays missing so the turn adds what the web knows about it.
        if (chosen is null && context.MissingDish is { } missingDish && SuggestedName(input) is { } otherName &&
            AgentScopedPlanning.Normalize(otherName) != AgentScopedPlanning.Normalize(missingDish.Dish) &&
            await SameNamesAsync(missingDish.Dish, [otherName], context, ct) is { Length: 0 })
            return new { status = "not_same_dish", asked = missingDish.Dish, instruction = NotSameDishInstruction };
        // A dish ANGI lacks is answered by saying so and by what the web knows, never by a list of other dishes in its place.
        if (chosen is null && context.MissingDish is { } stillMissing && SuggestedName(input) is null)
            return new { status = "not_on_angi", asked = stillMissing.Dish, instruction = NotOnAngiInstruction };
        // "Gợi ý bữa sáng, trưa, tối": several meals with no days are one day of ideas, searched meal by meal; one meal is an ordinary suggestion.
        var meals = AgentStateValidator.Meals.Where(meal => input.MealSlots?.Contains(meal) == true).ToArray();
        if (meals.Length > 1 && input.Now) return ArgumentError(context, "mealSlots không dùng cùng now=true: bây giờ chỉ là một bữa.");
        if (meals.Length == 1) input = input with { MealSlot = meals[0] };
        input = meals.Length > 1 ? input with { MealSlot = null, MealSlots = meals, Count = Math.Clamp(input.Count, 1, AgentDishSuggestionPolicy.MaxCount) } : input with { MealSlots = null };
        // The backend decides the taste/community groups from the arguments, not the model's mixed flag: "gợi ý bữa trưa 100k" came with
        // mixed=false and lost the community group, and "follow-up keeps mixed" carried that to every later suggestion. One meal, a price, a taste, a kind or
        // an area or a wish still leave the idea broad; a dish name, chosen dishes, several meals or a price order narrow it.
        input = input with { Mixed = IsBroadSuggestion(input) };
        context.Suggested = new AgentLastSuggestion(input.MealSlot, input.TagIds, input.ExcludeTagIds, input.MinPrice, input.BudgetShare ? null : input.MaxPrice,
            input.Count, input.NameQuery, input.DishForm, input.Area, input.BudgetShare, input.SortBy, input.Now, input.DishNames is { Length: > 0 } ? input.DishNames : null, input.MealSlots,
            input.AreaKind, input.AreaParts is { Length: > 0 } ? input.AreaParts : null, string.IsNullOrWhiteSpace(input.Wish) ? null : input.Wish.Trim(), input.Mixed) { Province = province };
        context.SuggestionZone = null; context.SuggestionSearchedKm = null; context.SuggestionWidenedKm = null; context.SuggestionNoDataProvince = false; context.SuggestionProvince = null; context.SuggestionMealCaps = null;
        context.SuggestionWholeProvince = false; context.SuggestionTripArea = null; context.SuggestionProvinceCount = null;
        // STEP-04: Prepare suggestion, record what was searched and return the result.
        var suggestion = context.DishSuggestion = meals.Length > 1 ? await SuggestByMealAsync(context, input, meals, chosen, ct) : await SuggestAsync(context, input, ct, chosen);
        // A place not found by its name, sent with no areaParts beyond its own name, goes back once for its ward, as on locate_places. Provinces and zones
        // have their own checks, and a province without data is a fact, not a missing address.
        if (suggestion.AreaNotFound is { } missing && !context.SuggestionNoDataProvince && input.AreaKind is not ("province" or "zone") &&
            NoAddress(missing, input.AreaParts) && !context.PartsAsked)
        {
            context.PartsAsked = true;
            // The empty search is not this turn's suggestion: left set, it closed the tools and the model could not call again with the ward, so it answered
            // "chưa có danh sách" for "quanh bảo tàng lịch sử quốc gia" (long5-dev7894ffa-x2, 2/2).
            context.DishSuggestion = null;
            return ArgumentError(context, string.Format(System.Globalization.CultureInfo.InvariantCulture, PlaceNeedsParts, missing));
        }
        // None of the specialties the model named is on ANGI in a province that has dishes: the ordinary suggestion is shown, with those specialties as names
        // for reference, so the reply never says the province has no specialty on ANGI.
        if (suggestion.Specialty && suggestion.Dishes.Length == 0 && suggestion.AreaNotFound is null && meals.Length <= 1)
        {
            var broad = await SuggestAsync(context, input with { Specialties = null, Mixed = true }, ct, chosen);
            if (broad.Dishes.Length > 0)
            {
                var aiNames = broad.AiOnly.Select(dish => AgentScopedPlanning.Normalize(dish.Name)).ToHashSet();
                broad = broad with { Mixed = true, AiOnly = [.. broad.AiOnly, .. suggestion.AiOnly.Where(dish => !aiNames.Contains(AgentScopedPlanning.Normalize(dish.Name)))] };
                suggestion = context.DishSuggestion = broad with { FixedReply = AgentDishSuggestionPolicy.MixedReply(broad) };
            }
        }
        if (input.BudgetShare && input.MaxPrice is { } share) suggestion = context.DishSuggestion = suggestion with { PerMealCap = share };
        // A place that was not found (or has no data) is not one of this suggestion's conditions, so it is not kept in lastSuggestion and carried into the
        // next requests.
        if (suggestion.AreaNotFound is not null) context.Suggested = context.Suggested with { Area = null, AreaKind = null, AreaParts = null };
        telemetry.Record("suggest_search", context.ConversationId, context.TurnId, context.AttemptId, new { input.MinPrice, input.MaxPrice, named = input.NameQuery is not null, tags = input.TagIds?.Length ?? 0, input.Count, found = suggestion.Dishes.Length, chosen = chosen?.Length });
        if (suggestion.Dishes.Length > 0) context.MissingDish = null;
        // No dish holds the asked name at all (not just none within price, area or hours): the dishes sharing its words go to the model, which picks the same dish
        // and calls again with dishNames, or tries another name it is sure of once (checked by the pick step), or says ANGI does not have it.
        // The suggestion is not final yet, so tools stay open. A name found nowhere is marked missing: unless a later call this turn finds it, the turn adds
        // what the web knows about where to eat it (SendAgentMessageUseCase).
        if (suggestion.Dishes.Length == 0 && suggestion.AreaNotFound is null && chosen is null && SuggestedName(input) is { } asked &&
            await NearDishesAsync(province, asked, ct) is var near && !near.Any(x => HasPhrase(x.Name, asked)))
        {
            var firstMiss = context.MissingDish is null;
            // With no province said, the web looks where the user is or in the one province ANGI has data for (WebProvinceAsync).
            context.MissingDish ??= (asked, await WebProvinceAsync(province, context, ct));
            context.DishSuggestion = null;
            if (near.Length == 0)
            {
                if (!firstMiss) return new { status = "not_on_angi", asked, instruction = NotOnAngiInstruction };
                telemetry.Record("not_on_angi", context.ConversationId, context.TurnId, context.AttemptId, new { asked });
                return new { status = "not_on_angi", asked, instruction = OtherNameInstruction };
            }
            context.NearAsked = asked;
            telemetry.Record("near_names", context.ConversationId, context.TurnId, context.AttemptId, new { asked, count = near.Length });
            return new { status = "near_names", asked, nearNames = NearNames(near), instruction = firstMiss ? NearSuggestInstruction : NearSuggestLastInstruction };
        }
        // Nothing at the asked price: the nearest prices below and above are facts the reply may state, so "không có món đúng 32k" is said for certain.
        var cheapest = AgentDishSuggestionPolicy.Cheapest(suggestion);
        // A province without data comes with the provinces ANGI does have, so the model can say where it can help, or resend another name for one of them.
        var catalogProvinces = suggestion.AreaNotFound is not null && context.SuggestionNoDataProvince && catalogSearch is not null ? await catalogSearch.GetProvincesAsync(ct) : null;
        // A province without data is searched on the web in the same turn, as a plan there is; with no search left today the reply keeps the dishes known
        // from the model's knowledge and says the web searches are used up.
        var noDataWeb = suggestion.AreaNotFound is { } noData && context.SuggestionNoDataProvince &&
            StartNoDataWeb(context, noData, $"{(input.Specialties is { Length: > 0 } ? "Đặc sản" : "Món ngon")} nên ăn ở {noData} và quán nên thử.");
        return new { status = suggestion.AreaNotFound is not null ? context.SuggestionNoDataProvince ? "province_without_data" : "area_not_found" : suggestion.Dishes.Length == 0 ? "nothing_found" : "suggested", suggestion.Personalized, suggestion.AroundPin, suggestion.HasPlan, suggestion.Area, suggestion.AreaNotFound,
            catalogProvinces,
            webSearch = noDataWeb || context.NoDataWeb is not null ? true : (bool?)null,
            webSearchesUsedUp = suggestion.AreaNotFound is not null && context.SuggestionNoDataProvince && !noDataWeb && context.WebStarter is not null ? true : (bool?)null,
            nearestPriceBelow = suggestion.PriceBelow, nearestPriceAbove = suggestion.PriceAbove,
            // The per-meal share of the trip budget this search used, so the reply can say "150k cho 3 ngày thì mỗi bữa khoảng 16k".
            perMealCap = input.BudgetShare ? input.MaxPrice : null, fromTripBudget = input.BudgetShare ? true : (bool?)null,
            // The order the list follows when it is not the taste ranking: dish likes, or the restaurant's review score.
            sortedBy = input.SortBy,
            // The wish the dishes were picked for; wishApplied=false means the pick step failed and the list is not filtered by it.
            wish = suggestion.WishApplied is null ? null : input.Wish, suggestion.WishApplied,
            // "Right now": the Vietnam time the backend searched at and the meal it chose, so the reply can say "giờ là 23h nên mình gợi ý món khuya".
            now = input.Now ? NowFacts(input) : null,
            // A zone read as several places: which of them the search covered and which were not found, for the reply to state.
            zone = context.SuggestionZone,
            // Around a named place: how far the search reached, and the distance it had to reach when the place itself had nothing.
            // Only when they matter: how far it looked when nothing fitted, and how far it had to reach. Sent on every success, the model repeated "trong phạm vi 3 km" each time.
            searchedKm = suggestion.Dishes.Length == 0 ? context.SuggestionSearchedKm : null, widenedKm = context.SuggestionWidenedKm,
            // Nothing inside the trip's own area: the area searched, and the matching dishes the whole province has, so the reply says "quanh Đống Đa chưa có,
            // cả Hà Nội có N món" and can offer to widen, never "the province has none".
            searchedTripArea = context.SuggestionTripArea, matchesInProvince = context.SuggestionProvinceCount,
            // Chữ về bữa ăn do backend điền vào ô {meals1}: đưa chữ này cho model thì nó viết lại lần nữa và câu trả lời bị lặp.
            // Why these dishes: personalized (taste ranking), community (likes, ratings) or mixed (groups the backend labels itself). aiDishesWanted asks the
            // model for up to five dishes from common knowledge that fit the request (its meal, taste or kind) among what the province is known for, which the
            // backend looks up and shows as their own group.
            basis = suggestion.Mixed ? "mixed" : suggestion.Personalized ? AgentSuggestionBasis.Personalized : AgentSuggestionBasis.Community,
            aiDishesWanted = suggestion.AiWanted ? true : (bool?)null,
            // Specialties: which of the names the model gave ANGI does not hold; the backend lists them in their own group.
            specialty = suggestion.Specialty ? true : (bool?)null, specialtiesNotOnAngi = suggestion.Specialty ? suggestion.AiOnly.Select(dish => dish.Name).ToArray() : null,
            communityByTaste = suggestion.CommunityByTaste ? true : (bool?)null,
            // A suggestion by meal: each dish's meal, and the cheapest dish of every meal with their sum, so the reply can say for certain whether an amount
            // covers those meals together; the backend lists the dishes under each meal in {dishes}.
            byMeal = suggestion.MealGroups is { } groups ? groups.Select(group => new { meal = group.Meal, dishes = group.Count }).ToArray() : null,
            cheapestByMeal = cheapest?.Meals.Select(meal => new { meal = meal.Meal, price = meal.Price }).ToArray(), cheapestTotal = cheapest?.Total,
            // One amount for the meals together: whether their cheapest dishes fit in it, and the price cap each meal's list was searched under.
            mealsBudget = suggestion.MealGroups is not null ? input.MealsBudget : null,
            mealsBudgetFits = suggestion.MealGroups is not null && input.MealsBudget is { } together && cheapest is { } lowest ? lowest.Total <= together : (bool?)null,
            capByMeal = suggestion.MealGroups is { } capped && context.SuggestionMealCaps is { } caps
                ? capped.Select((group, index) => new { meal = group.Meal, maxPrice = index < caps.Length ? caps[index] : null }).ToArray() : null,
            dishes = suggestion.Dishes.Select(dish => new { dish.Name, dish.Restaurant, dish.Price, dish.Address, hasMeals = dish.Meals is not null, dish.Basis, dish.Hours }) };
    }

    /// <summary>
    /// Locates the places the model read from the user's words and stores them on the state; coordinates, radius and district are always the backend's.
    /// Over a plan only its existing days, or the days this message's duration names, can move: adding days the user did not state changes a saved duration.
    /// </summary>
    private async Task<object> LocatePlacesAsync(AgentContext context, AgentLocateInput input, CancellationToken ct)
    {
        // STEP-01: Return the result of ArgumentError early when places cannot be read here or the arguments break the contract.
        if (places is null || catalogSearch is null) return ArgumentError(context, "Hiện chưa định vị được địa điểm.");
        var hasPlan = AgentIntakePolicy.HasPlan(context);
        var tripArea = string.IsNullOrWhiteSpace(input.TripArea) ? null : input.TripArea.Trim();
        var stops = input.Stops ?? [];
        var maxDays = AgentStateValidator.AllowedDays(context.Roadmap?.NumDays);
        // Nothing named at all: this comes from a request for something to eat or drink near a place ("quán nước ở Hoàn Kiếm"), which is a
        // suggestion. The model is told so instead of drifting to a catalog search.
        if (tripArea is null && stops.Length == 0)
            return ArgumentError(context, "locate_places không có nơi nào: tool này chỉ ghi nơi đến của chuyến đi. Nếu người dùng đang tìm món, đồ uống hay một loại quán quanh một nơi " +
                "thì gọi suggest_dish với area là nơi đó và loại món họ muốn; nếu họ nêu nơi đến của chuyến thì gọi lại locate_places với tripArea hoặc stops.");
        // The duration the read step heard in this message wins over the plan's, shorter ("lập lịch 1 ngày" over a 3-day plan) or longer; a read that
        // stated none keeps the plan's. Places, missed days and the reported numDays all follow it, so the next call plans the days the user asked for.
        var heardDays = context.ReadState?.NumDays ?? context.ReadTrip.NumDays ?? context.State.NumDays;
        // Over a plan the days hold the places, so a trip area is read through them, never refused: beside stops it only repeats the trip ("Hà Nội" with
        // three named days), and a refusal would make the model ask which days the user meant; alone it is the place of every day of the duration asked.
        if (hasPlan && tripArea is not null)
        {
            if (stops.Length == 0 && heardDays is { } days and > 0)
                stops = [new AgentLocateStop(Enumerable.Range(1, days).Select(day => (short)day).ToArray(), tripArea, input.TripAreaKind, input.TripAreaParts, input.TripAreaProvince)];
            tripArea = null;
        }
        if (tripArea is null && stops.Length == 0 || tripArea?.Length > MaxPlaceName || stops.Length > maxDays || !ValidParts(input.TripAreaParts) ||
            stops.Any(stop => stop.Days is not { Length: > 0 } || stop.Place?.Length > MaxPlaceName || stop.Days.Any(day => day < 1 || day > maxDays) || !ValidParts(stop.Parts)))
            return ArgumentError(context, $"locate_places cần tripArea hoặc stops; mỗi stop có days từ 1 đến số ngày tối đa, tên nơi không quá dài và parts tối đa {AgentPlaceResolver.MaxZoneParts} tên.");
        // A zone with no places is no search at all: the model read it as a zone, so it must say which places, in the same turn.
        if (tripArea is not null && input.TripAreaKind == "zone" && !AgentPlaceResolver.IsZone("zone", input.TripAreaParts) || stops.Any(stop => stop.Kind == "zone" && !AgentPlaceResolver.IsZone("zone", stop.Parts)))
            return ArgumentError(context, ZonePartsMissing);
        // STEP-02: Over a plan, keep only the days it has, and name the others so the model can ask about extending the trip.
        // The duration this message states counts too, so "ngày 1 Yên Sở, ngày 2 Hồ Gươm, ngày 3 Phú Thọ" over a one-day plan moves every day it names.
        var locateState = heardDays is { } heard && heard != context.State.NumDays ? context.State with { NumDays = heard } : context.State;
        var planDays = heardDays ?? 0;
        var outsideTrip = hasPlan ? stops.SelectMany(stop => stop.Days!).Where(day => day > planDays).Distinct().ToArray() : [];
        if (hasPlan) stops = stops.Select(stop => stop with { Days = stop.Days!.Where(day => day <= planDays).ToArray() }).Where(stop => stop.Days!.Length > 0).ToArray();
        if (hasPlan && stops.Length == 0) return new { status = "outside_trip", itineraryChangedDays = Array.Empty<short>(), outsideTrip };
        // STEP-03: Load the provinces ANGI has data for.
        var provinces = await catalogSearch.GetProvincesAsync(ct);
        // STEP-04: Refuse the whole message when one of its places lies in a province without data.
        // Places in a province or city ANGI has no restaurant in ("Ninh Bình", "Quận 1" of Thành phố Hồ Chí Minh), by the province the model said each belongs
        // to: one of them is enough to refuse the whole itinerary, so no day is planned in the trip's province instead and the plan stays as it was.
        string[] noDataPlaces = [.. NoDataPlace(tripArea, input.TripAreaKind, input.TripAreaProvince, provinces)
            .Concat(stops.SelectMany(stop => NoDataPlace(stop.Place, stop.Kind, stop.Province, provinces))).Distinct(StringComparer.OrdinalIgnoreCase)];
        if (noDataPlaces.Length > 0)
        {
            context.NoDataPlaces.AddRange(noDataPlaces.Where(name => !context.NoDataPlaces.Contains(name)));
            telemetry.Record("locate_places", context.ConversationId, context.TurnId, context.AttemptId, new { days = 0, noData = noDataPlaces.Length });
            return new
            {
                status = "province_without_data", provincesWithoutData = noDataPlaces, catalogProvinces = provinces,
                instruction = "ANGI chưa có quán ở nơi này: không lập lịch, không đổi lịch và không chọn quán ở tỉnh khác thay cho nơi đó, kể cả cho các ngày khác trong tin nhắn. " +
                    "Trả action=answer, nói ngắn trong một câu rằng ANGI chưa có dữ liệu ở đó" + (hasPlan ? " và lịch hiện có giữ nguyên" : "") +
                    ", rồi mời họ chọn nơi trong các tỉnh ANGI có dữ liệu; không liệt kê món."
            };
        }
        // STEP-05: Locate the places.
        var trip = await places.LocateAsync(tripArea is null ? null : new AgentLocateStop(null, tripArea, input.TripAreaKind, input.TripAreaParts, input.TripAreaProvince), stops, locateState, provinces, ct);
        TracePlaceLookups(context, "locate_places");
        // STEP-06: Send a place not found by its bare name back once for its ward.
        // A place not found by its name that came with no parts goes back once for the ward the model knows it is in, so the day is not left on the whole
        // province. Parts that only repeat the place's own name count as none. Sent again as it is, the place stays unresolved.
        var bare = trip.Unresolved.Where(name => tripArea is not null && string.Equals(tripArea.Trim(), name, StringComparison.OrdinalIgnoreCase) && NoAddress(name, input.TripAreaParts) && input.TripAreaKind is not ("province" or "zone") ||
            stops.Any(stop => string.Equals(stop.Place?.Trim(), name, StringComparison.OrdinalIgnoreCase) && NoAddress(name, stop.Parts) && stop.Kind is not ("province" or "zone"))).ToArray();
        if (bare.Length > 0 && !context.PartsAsked)
        {
            context.PartsAsked = true;
            return ArgumentError(context, string.Format(System.Globalization.CultureInfo.InvariantCulture, PlaceNeedsParts, string.Join("\", \"", bare)));
        }
        // STEP-07: Refuse the whole message when a place it names could not be found, even after its ward was asked.
        // A day planned over the whole province instead is not what the user asked for: nothing is stored, the plan stays as it was, and the model asks for
        // the place another way. A zone with some of its places found still counts as found.
        string[] notFound = [.. trip.Unresolved.Concat((trip.Zones ?? []).Where(zone => zone.SearchScope == "province").Select(zone => zone.Label))
            .Distinct(StringComparer.OrdinalIgnoreCase)];
        if (notFound.Length > 0 || trip.TripAreaMissed || trip.MissedDays is { Length: > 0 })
        {
            context.PlanRefusal = string.Format(System.Globalization.CultureInfo.InvariantCulture, PlaceNotFoundRefusal, string.Join("\", \"", notFound),
                hasPlan ? " Lịch hiện có giữ nguyên." : "");
            telemetry.Record("locate_places", context.ConversationId, context.TurnId, context.AttemptId, new { days = 0, notFound = notFound.Length, zones = trip.Zones?.Length ?? 0 });
            return new { status = "place_not_found", notFound, zones = trip.Zones, locatedByArea = trip.ViaParts, instruction = context.PlanRefusal };
        }
        // STEP-08: Store what was found and, over a plan, record the days that really moved. The backend writes no sentence: the result below is what the model tells the user.
        var before = AgentJson.Write(context.State.DayAreas);
        var earlierArea = context.State is { OriginMode: "pinned", NamedAreaLabel: { } named } && named == context.State.OriginLabel ? named : null;
        context.State = AgentPlaceResolver.Apply(context.State, trip);
        context.LocatedThisTurn = true;
        if (hasPlan && AgentJson.Write(context.State.DayAreas) != before)
            context.MovedDays = trip.DayAreas.Select(area => area.DayNumber).Concat(trip.WholeProvinceDays).Concat(trip.MissedDays ?? []).Distinct().ToArray();
        // Nơi đến đã lưu từ lượt trước nhưng lịch chưa được xếp lại theo nó (lượt đó lỗi giữa chừng): so với món đang có trong lịch,
        // không chỉ với state cũ, để người dùng không phải nói lại hành trình.
        if (hasPlan)
            context.MovedDays = context.MovedDays.Concat(trip.DayAreas.Select(area => area.DayNumber).Where(day => OutsideArea(context, day))).Distinct().Order().ToArray();
        telemetry.Record("locate_places", context.ConversationId, context.TurnId, context.AttemptId, new { days = trip.DayAreas.Length, tripArea = trip.TripArea is not null,
            unresolved = trip.Unresolved.Length, zones = trip.Zones?.Length ?? 0, zonesUnresolved = trip.Zones?.Count(zone => zone.SearchScope == "province") ?? 0, moved = context.MovedDays.Length });
        // STEP-09: Return what the backend understood.
        // Facts only, for the model to tell in its own words: each located place with its radius (over WideRadiusKm means few restaurants near), zones, the days
        // with no fixed place that use the whole province, and an earlier trip area no longer used.
        return new
        {
            status = "located",
            // The duration the read step heard in this message ("1 ngày ở Sơn Tây") is not in state yet; reported as null, the model asked "mấy ngày?".
            context.State.Province, NumDays = heardDays, trip.WholeProvinceDays, trip.DayAreas,
            tripArea = trip.TripArea is { } located ? new { located.Label, located.RadiusKm, located.District } : null, zones = trip.Zones,
            droppedArea = earlierArea is not null && context.State.NamedAreaLabel is null ? earlierArea : null,
            catalogProvinces = provinces, itineraryChangedDays = context.MovedDays, outsideTrip,
            // Places the map could not confirm, placed by the ward or district the model gave ("Bảo tàng Lịch sử Quốc gia → Tràng Tiền").
            locatedByArea = trip.ViaParts
        };
    }

    /// <summary>
    /// The place, labelled with its province when that differs, when it lies in a province or city ANGI has no restaurant in: the province the model said it
    /// belongs to, or the place itself when the model read it as a province. Empty for a place in a catalog province, or when the model named no province.
    /// </summary>
    private static IEnumerable<string> NoDataPlace(string? place, string? kind, string? province, IReadOnlyCollection<string> provinces)
    {
        if (string.IsNullOrWhiteSpace(place)) yield break;
        var name = place.Trim();
        // A town the model read as a province but placed in a catalog province ("Sơn Tây" in Hà Nội) is a place of that province, located as usual.
        var owner = !string.IsNullOrWhiteSpace(province) ? province.Trim() : kind == "province" ? name : null;
        if (owner is null || AgentPlaceResolver.IsProvince(owner, provinces) || AgentPlaceResolver.IsProvince(name, provinces)) yield break;
        yield return string.Equals(owner, name, StringComparison.OrdinalIgnoreCase) ? name : $"{name} ({owner})";
    }

    /// <summary>
    /// The instruction of a turn whose places could not be found: {0} is the places, several joined; {1} says the saved plan stays, or is empty.
    /// </summary>
    public const string PlaceNotFoundRefusal = "Không tìm thấy \"{0}\": không lập lịch và không đổi lịch trong lượt này, không gọi get_recommendation hay edit_plan, không chọn quán " +
        "trong cả tỉnh thay cho nơi đó.{1} Trả action=answer: nói ngắn rằng chưa tìm được nơi đó và hỏi tên phường, quận, con đường hoặc một địa điểm nổi tiếng gần đó; không liệt kê món.";

    /// <summary>The instruction of a turn whose start date is already past; {0} is the backend's reason.</summary>
    public const string PastStartRefusal = "{0} Không lập lịch và không đổi lịch trong lượt này, không gọi get_recommendation hay edit_plan. Trả action=answer: nói ngày đó đã qua " +
        "và hỏi họ muốn bắt đầu từ ngày nào, hoặc lập lịch chưa ghi ngày bắt đầu; không liệt kê món.";

    /// <summary>
    /// Why this turn may not make or change a plan: a refusal already set (a place not found, a past start date) or provinces without data named this turn;
    /// null when planning is allowed.
    /// </summary>
    public static string? PlanRefused(AgentContext context) => context.PlanRefusal ?? (context.NoDataPlaces.Count > 0
        ? $"ANGI chưa có quán ở {string.Join(", ", context.NoDataPlaces)}: không tạo hay sửa lịch ở tỉnh khác trong lượt này. Trả action=answer, state=null, items=[], changes=[]: " +
          "một câu nói ANGI chưa có dữ liệu ở đó" + (AgentIntakePolicy.HasPlan(context) ? " và lịch hiện có giữ nguyên" : "") + "."
        : null);

    private const string ZonePartsMissing = "kind=zone cần danh sách parts: ghi các phường hoặc quận mà bạn hiểu là thuộc vùng đó (tên thường gọi), rồi gọi lại tool với cùng các điều kiện khác. " +
        "Nếu đó thật ra là một nơi cụ thể thì dùng kind street, ward hoặc landmark.";
    /// <summary>suggest_dish sent areaKind with neither area nor province.</summary>
    internal const string NoPlaceForKind = "areaKind cần area: ghi đúng nơi người dùng vừa nêu vào area (areaKind=province cho cả một tỉnh), hoặc để cả hai là null khi tin nhắn không nêu nơi nào; rồi gọi lại với cùng các điều kiện khác.";
    /// <summary>A place not found by its name came with no parts beyond its own name (locate_places or suggest_dish); {0} is that place, or several joined.</summary>
    internal const string PlaceNeedsParts ="Không tìm thấy \"{0}\" theo đúng tên. Gọi lại y như cũ, thêm parts (areaParts với suggest_dish) cho nơi đó: tên chính thức đầy đủ nếu đó là địa danh hay công trình được gọi theo tên quen miệng, rồi phường hoặc xã nơi đó nằm theo địa chỉ hai cấp từ 2025, rồi tên đường hoặc quận cũ ('Lăng Bác' → ['Lăng Chủ tịch Hồ Chí Minh', 'Ba Đình']; 'Bảo tàng Lịch sử Quốc gia' → ['Hoàn Kiếm', 'Tràng Tiền']); nếu không biết nơi đó ở đâu, gọi lại y như cũ.";
    /// <summary>The specialty button was pressed and the call names no province or area, with none in the trip state.</summary>
    internal const string SpecialtyNeedsPlace ="Nút món đặc trưng cần biết tỉnh hoặc thành phố mà chưa có. Không gọi tool nữa: trả action=clarify với clarification=trip_details, hỏi một câu ngắn họ muốn thử đặc sản ở tỉnh hoặc thành phố nào, không liệt kê món.";
    /// <summary>suggest_dish left out the place the read step heard; {0} is that place.</summary>
    internal const string PlaceLeftOut = "Tin nhắn này nêu nơi \"{0}\" nhưng lần gọi không có nơi đó. Gọi lại với area=\"{0}\" và areaKind hợp với nơi đó (province cho cả một tỉnh), hoặc province là tỉnh đó, cùng các điều kiện khác; không dùng tỉnh hay khu của lượt trước.";

    /// <summary>True when parts give no address beyond the place itself: none, blank, or only its own name again.</summary>
    private static bool NoAddress(string place, string[]? parts) =>
        (parts ?? []).All(part => string.IsNullOrWhiteSpace(part) || AgentScopedPlanning.Normalize(part) == AgentScopedPlanning.Normalize(place));

    /// <summary>Zone parts are short place names, at most a few more than the backend locates.</summary>
    private static bool ValidParts(string[]? parts) => parts is null || parts.Length <= AgentPlaceResolver.MaxZoneParts * 2 && parts.All(part => part is not null && part.Length <= MaxPlaceName);

    /// <summary>
    /// Picks dishes for "gợi ý một món": ranked by the user's taste around their area when one is known, across the catalog otherwise, because a place is not
    /// needed to name a dish. Nothing is granted and no state changes, and a dish already suggested in this conversation is left out so "món khác" moves on.
    /// </summary>
    public async Task<AgentDishSuggestion> SuggestAsync(AgentContext context, AgentSuggestionInput input, CancellationToken ct, IReadOnlyList<int>? chosenIds = null,
        IReadOnlySet<string>? usedNames = null)
    {
        // Dishes the model chose by exact name from nearNames replace the name search; like a named dish, they keep no default main-dish tag.
        var chosen = chosenIds is { Count: > 0 };
        // STEP-01: Prepare state, locate the place the user named, then load catalogTags through tags.GetTagsAsync.
        var state = context.State;
        var (named, areaNotFound) = await SuggestionAreaAsync(context, input, ct);
        TracePlaceLookups(context, "suggest_dish");
        var mealAsked = AgentStateValidator.Meals.Contains(input.MealSlot);
        // STEP-02: A place the user named that cannot be located is not replaced by the trip's earlier area or the whole province, so asking for another
        // area never returns the previous one's dishes. Nothing is searched; the model says so and asks for the place another way.
        // A broad idea (mixed) in a province ANGI has no restaurant in still gets the dishes it is known for from the model's common knowledge, for reference
        // only: it is not a dead end. A narrow request (a dish name, a price) there gets none. A place that could not be located gets none, since nobody knows where it is.
        if (areaNotFound is not null)
        {
            var empty = AgentDishSuggestionPolicy.Suggestion([], false, false, AgentIntakePolicy.HasPlan(context), null, areaNotFound, mealAsked);
            // Specialties named for a place ANGI cannot search ("đặc sản Huế", "Bắc Ninh có món gì đặc trưng") are that place's known dishes: shown for
            // reference as the specialty AI group, whether the model read the place as a province or a zone.
            if (input.Specialties is { Length: > 0 } stated && AiSpecialties(stated) is { Length: > 0 } reference)
            {
                context.SuggestionNoDataProvince = true;
                var specialty = empty with { Mixed = true, Specialty = true, AiOnly = reference, Province = areaNotFound };
                return specialty with { FixedReply = AgentDishSuggestionPolicy.MixedReply(specialty) };
            }
            return input.Mixed && context.SuggestionNoDataProvince ? empty with { Mixed = true, AiWanted = true, Province = areaNotFound } : empty;
        }
        var catalogTags = await tags.GetTagsAsync(null, ct);
        // STEP-03: Prepare known, wanted, categories, main and 4 more, then load pool through dishes.GetCandidateIdsAsync.
        var known = catalogTags.Select(tag => tag.Id).ToHashSet();
        var wanted = (input.TagIds ?? []).Where(known.Contains).Distinct().ToArray();
        // Không nói loại món thì gợi ý món chính, như các bữa của lịch; nói rõ đồ uống hay ăn vặt thì theo đó.
        var kinds = catalogTags.Where(tag => tag.TagType is ANGI.Domain.Enums.TagType.Category or ANGI.Domain.Enums.TagType.MealRole).Select(tag => tag.Id).ToHashSet();
        var replacing = catalogTags.Where(AgentScopedPlanning.ReplacesMain).Select(tag => tag.Id).ToHashSet();
        var main = catalogTags.FirstOrDefault(tag => tag.TagType == ANGI.Domain.Enums.TagType.Category && tag.Code == AgentScopedPlanning.MainTagCode);
        // A kind of dish the user named ("phở khô") is matched on the dish name, which already says the kind: a category or role tag the model guessed beside it
        // would only drop the right dishes, and the main-dish default would drop a named drink.
        var nameQuery = chosen ? null : SuggestedName(input);
        var required = nameQuery is not null || chosen ? wanted.Where(id => !kinds.Contains(id)).ToArray()
            : main is not null && !wanted.Any(replacing.Contains) ? wanted.Append(main.Id).Distinct().ToArray() : wanted;
        var (allTags, anyTags) = AgentScopedPlanning.SplitTags(required, catalogTags);
        var anyMeal = AgentScopedPlanning.AnyMeal(required, catalogTags);
        var otherProvince = !string.IsNullOrWhiteSpace(input.Province) && !ProvinceSearch.Same(input.Province, state.Province);
        // Nơi người dùng vừa nêu cho lần gợi ý này được ưu tiên hơn khu của chuyến đi. Chỉ tìm trong đúng nơi đó (phường của nó, hoặc bán kính cố định quanh
        // một điểm), để một nơi ít quán không kéo món ở khu khác về rồi gọi là "ở" nơi đó.
        var area = named is not null ? AgentScopedPlanning.Circles(named.Zone, named.Latitude, named.Longitude, named.RadiusKm, named.Wards)
            : otherProvince || context.SuggestionWholeProvince ? null : AgentScopedPlanning.Area(state, 0);
        // The trip's own area narrowed this search when no place was named for it; an empty result then says which area and what the province has.
        var tripArea = named is null && !otherProvince && !context.SuggestionWholeProvince && area is not null && state.OriginMode != "gps" ? area : null;
        // Inside a zone a distance from "nội đô" means nothing to the user, so addresses stay without one. The distance shown is by road, as a plan measures it.
        // Around the user's current position (GPS) the result says so and each address gives its distance, as around a place the user named.
        var aroundGps = named is null && !otherProvince && area is not null && state.OriginMode == "gps";
        // Around GPS the search covers HardLegKm, so a restaurant a little past the stored radius is still found and trimmed by road below.
        if (aroundGps) area = area!.WithRadius(Math.Max(area.RadiusKm, (decimal)AgentDayClustering.HardLegKm));
        var placeLabel = named?.Label ?? (aroundGps ? CurrentPositionLabel : null);
        Func<ANGI.Domain.Entities.Dish, double>? distance = (named is { Zone: null } || aroundGps) && area is not null ? dish => Distance(dish, area) * AgentDayClustering.RoadFactor : null;
        var filter = new DishCandidateFilter { Province = named?.Province ?? (otherProvince ? input.Province!.Trim() : state.Province), TagIds = allTags, TagAnyGroups = anyTags,
            DishIds = chosen ? chosenIds! : [],
            ExcludeTagIds = state.ExcludeTagIds.Concat((input.ExcludeTagIds ?? []).Where(known.Contains)).Distinct().ToArray(),
            MinPrice = input.MinPrice, MaxPrice = Min(state.MaxPricePerMeal, input.MaxPrice), Area = area, RequireAllTags = true,
            // "Phở khô" = nameQuery "phở" + dishForm dry: the catalog's own dish form decides soup or not, so phở trộn, cuốn and xào count as dry.
            DishForm = input.DishForm switch { "dry" => ANGI.Domain.Enums.DishForm.Dry, "soup" => ANGI.Domain.Enums.DishForm.Soup, _ => null },
            // A side kind (drinks, desserts, snacks) keeps only the business hours, see AgentScopedPlanning.AnyMeal.
            CompatibleMealTimeCode = AgentStateValidator.Meals.Contains(input.MealSlot) && !anyMeal ? input.MealSlot : null,
            OpenForMeal = AgentStateValidator.Meals.Contains(input.MealSlot) ? input.MealSlot : null };
        // "Right now": the backend reads the Vietnam time and keeps only restaurants open at this moment today; a restaurant
        // without business hours stays. The meal the time falls in limits the dishes only when the user named none: a dish they named (cà phê late at night)
        // is what they want now, whatever meals its catalog tags list.
        if (input.Now)
        {
            var (today, time) = VietnamNow();
            filter = filter with { CompatibleMealTimeCode = anyMeal ? null : NowMeal(input, time), OpenForMeal = null, OpenAtTime = time, OpenOnDays = [today] };
        }
        bool Fits(ANGI.Domain.Entities.Dish dish) => AgentScopedPlanning.FitsTags(dish.DishTags.Select(tag => tag.TagId), required, catalogTags) && FitsMeal(dish, filter.CompatibleMealTimeCode) &&
            (nameQuery is null || HasEveryWord(dish.Name, nameQuery));
        // STEP-04: Search once: a place the user named is searched only inside itself, never in the areas around it, and says so when nothing fits there.
        decimal[] reach = named is not null && area is not null ? [area.RadiusKm] : [0m];
        // A dish the user asked for by name ("bún chả ở đâu ngon") is a question of where to eat it: each restaurant selling it stays, and only branches
        // of one restaurant (same restaurant name before " - ") count as one. Other searches keep one entry per dish name, so a list is not one dish many times.
        // The search, the taste group and the most-liked group all use this one entry.
        string? Entry(ANGI.Domain.Entities.Dish dish) => nameQuery is null ? AgentScopedPlanning.Normalize(dish.Name)
            : $"{AgentScopedPlanning.Normalize(dish.Name)}|{RestaurantBrand(dish.Restaurant.Name)}";
        IReadOnlyList<int> pool = [];
        var cards = new Dictionary<int, ANGI.Domain.Entities.Dish>();
        ANGI.Domain.Entities.Dish[] matching = [], qualified = [];
        foreach (var km in reach)
        {
            if (named is not null && area is not null && km != reach[0]) area = area.WithRadius(km);
            filter = filter with { Area = area };
            pool = await dishes.GetCandidateIdsAsync(filter, Math.Max(limits.MaxCandidates, CandidatePool), ct);
            // Step 1 in the trace: the hard SQL filter, with how many dishes the business hours removed.
            await RecordSqlStepAsync(context, "suggest", null, filter.CompatibleMealTimeCode, filter, pool.Count, catalogTags, ct);
            cards = pool.Count == 0 ? new Dictionary<int, ANGI.Domain.Entities.Dish>() : (await dishes.GetCardDishesAsync(pool.ToArray(), ct)).ToDictionary(dish => dish.Id);
            matching = pool.Where(cards.ContainsKey).Select(id => cards[id]).Where(Fits).ToArray();
            // A name whose words only appear apart ("bánh cuốn" in "Bánh tráng phơi sương cuốn cá kèo") is not that dish: with no dish holding the name as
            // written, the matches are left to the near-name step below, where the model tells the same dish from a different one.
            // When some dishes do hold the name as written, the ones matching only by scattered words are kept only if the model says they are the same dish
            // under another name or a variant ("Phở Trộn Khô Bò" for "phở khô"), never by word overlap alone.
            if (nameQuery is not null)
            {
                var exact = matching.Where(dish => HasPhrase(dish.Name, nameQuery)).ToArray();
                var apart = matching.Where(dish => !exact.Contains(dish)).Take(MaxPickCandidates).ToArray();
                if (exact.Length == 0) matching = [];
                else if (apart.Length > 0)
                    matching = [.. exact, .. await SameDishAsync(nameQuery, apart, context, ct)];
            }
            // Around a place the user named, the nearest branch of each entry stands for it.
            qualified = (named is not null && area is not null ? NearestBranches(matching, Entry, area) : matching.DistinctBy(Entry)).ToArray();
            if (qualified.Length > 0) break;
        }
        // STEP-05: Keep the dishes a plan day would reach around a named place or the GPS position.
        // Around a named place or the user's GPS position a suggestion reaches as far as a plan day there (AgentDayClustering.AroundPlace): the dishes within
        // DefaultLegKm by road, and with none that close only the nearest ones, so both answer "quanh Tây Hồ" or "gần đây" with the same restaurants.
        // A zone has no single centre and keeps its circles.
        if ((named is { Zone: null } || aroundGps) && area is not null && qualified.Length > 0)
        {
            var options = qualified.Where(dish => dish.Restaurant is not null).Select(dish => new AgentDayClustering.Option(dish.Id, dish.Name,
                (double)dish.Restaurant.Latitude, (double)dish.Restaurant.Longitude, dish.RestaurantId)).ToArray();
            var reached = AgentDayClustering.AroundPlace(options, ((double)area.Latitude, (double)area.Longitude), out _, out _).Select(option => option.DishId).ToHashSet();
            qualified = qualified.Where(dish => dish.Restaurant is null || reached.Contains(dish.Id)).ToArray();
        }
        // STEP-06: With no ANGI restaurant within HardLegKm of the GPS position, show none and search the web around it.
        // Around the user's GPS position with no ANGI restaurant within HardLegKm by road, nothing from the catalog is "gần đây": the list stays empty and the
        // turn answers with what the web finds around that position instead (as for a province without data).
        if (aroundGps && area is not null && !qualified.Any(dish => dish.Restaurant is not null && Distance(dish, area) * AgentDayClustering.RoadFactor <= AgentDayClustering.HardLegKm))
        {
            qualified = [];
            var near = await WebProvinceAsync(null, context, ct);
            StartNoDataWeb(context, CurrentPositionLabel, $"{nameQuery ?? "Món ngon"} nên ăn và quán nên thử trong vòng {AgentDayClustering.HardLegKm:0} km quanh tọa độ " +
                $"{area.Latitude.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture)}, {area.Longitude.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture)}" +
                (near is null ? "." : $" ({near})."));
        }
        // STEP-07: With no ANGI restaurant at all inside a place the user named, search the web there, as a plan there does.
        // Only a place with no restaurant counts: one whose restaurants just miss the asked price, dish or meal keeps the ordinary empty answer.
        if (named is { Zone: null } place && area is not null && qualified.Length == 0 && catalogSearch is not null &&
            !(await catalogSearch.GetPublicPlacesAsync(ct)).Any(restaurant => area.Contains(restaurant.Latitude, restaurant.Longitude, restaurant.Ward)) &&
            StartNoDataWeb(context, place.Label, $"{nameQuery ?? "Món ngon"} nên ăn ở {place.Label}, {place.Province} và quán nên thử."))
            // A ward is searched within its boundary; a point (a landmark, or a name only the map knows) only within its radius, so the reply says how far.
            context.NoDataWebOpening = place.Wards is { Length: > 0 }
                ? $"ANGI chưa có quán nào ở {AgentReplyBuilder.Safe(place.Label)}, mình tìm tham khảo trên web cho bạn nè:"
                : $"ANGI chưa có quán nào trong vòng {area.RadiusKm:0.#} km quanh {AgentReplyBuilder.Safe(place.Label)}, mình tìm tham khảo trên web cho bạn nè:";
        // STEP-08: Record how far the search reached, the cheapest match and the candidates kept for ranking.
        // How far the search around the named place reached, and whether that is further than the place's own radius; the reply states both.
        context.SuggestionSearchedKm = named is { Zone: null } ? area?.RadiusKm : null;
        context.SuggestionWidenedKm = named is not null && area is not null && area.RadiusKm > reach[0] && qualified.Length > 0 ? area.RadiusKm : null;
        // The cheapest of every match, shown or not, so a suggestion by meal can say whether one amount covers the meals.
        context.SuggestionCheapest = qualified.Length > 0 ? qualified.Min(dish => dish.Price) : null;
        // Món đã có trong lịch cũng không gợi ý lại; hết món khác thì mới dùng tới chúng.
        var shown = AgentScopedPlanning.Normalize(string.Join(' ', context.History.Where(turn => turn.Role == "assistant").Select(turn => turn.Content)
            .Concat((context.Source?.Items ?? []).Select(item => item.DishName))))!;
        bool UsedInThisDay(ANGI.Domain.Entities.Dish dish) => usedNames?.Contains(AgentScopedPlanning.Normalize(dish.Name)!) == true;
        var fresh = qualified.Where(dish => !UsedInThisDay(dish) && !shown.Contains(AgentScopedPlanning.Normalize(dish.Name)!, StringComparison.Ordinal)).ToArray();
        // Dishes already shown may come back when nothing else is left, but a dish of another meal of this day comes back only as a last resort.
        if (fresh.Length == 0 && usedNames is not null) fresh = qualified.Where(dish => !UsedInThisDay(dish)).ToArray();
        var candidates = (fresh.Length > 0 ? fresh : qualified).Take(limits.MaxCandidates).ToArray();
        // Step 2 in the trace: the name and tag check, the branch merge and the dishes already shown that are left out.
        telemetry.Record("candidates_kept", context.ConversationId, context.TurnId, context.AttemptId, new { source = "suggest", meal = filter.CompatibleMealTimeCode,
            fromSql = pool.Count, nameQuery, chosen = chosenIds?.Count, @checked = matching.Count(), distinct = qualified.Length, notShown = fresh.Length,
            priceRule = input.MinPrice is not null || filter.MaxPrice is not null ? "price" : "none", kept = candidates.Length });
        // STEP-09: Return AgentDishSuggestionPolicy.Suggestion early when candidates.Length is 0.
        var aroundPin = named is null && area is not null && state.OriginMode == "pinned";
        var hasPlan = AgentIntakePolicy.HasPlan(context);
        // "Món được like nhiều nhất" / "rate cao nhất" is a ranking question: the true top of the whole match, dishes already shown included,
        // ordered by the catalog's own counts instead of the taste ranking.
        if (input.SortBy is "likes" or "rating" && qualified.Length > 0 && !(input.Mixed && input.Count >= 2))
        {
            var top = SortedTop(matching.Where(dish => !UsedInThisDay(dish)), input.SortBy, Entry).Take(Math.Clamp(input.Count, 1, AgentDishSuggestionPolicy.MaxCount)).ToArray();
            var sorted = AgentDishSuggestionPolicy.Suggestion(top, aroundPin, false, hasPlan, placeLabel, areaNotFound, mealAsked, distance);
            return sorted with { Dishes = sorted.Dishes.Select(dish => dish with { Basis = AgentSuggestionBasis.Community }).ToArray(), Province = filter.Province };
        }
        if (candidates.Length == 0)
        {
            var nothing = AgentDishSuggestionPolicy.Suggestion([], aroundPin, false, hasPlan, placeLabel, areaNotFound, mealAsked);
            // Nothing inside the trip's own area: the same search over the whole province says whether widening would help, and the area searched is named.
            if (tripArea is not null)
            {
                context.SuggestionTripArea = TripAreaLabel(state, tripArea);
                context.SuggestionProvinceCount = (await dishes.GetCandidateIdsAsync(filter with { Area = null }, Math.Max(limits.MaxCandidates, CandidatePool), ct)).Count;
            }
            if (input.MinPrice is null && input.MaxPrice is null) return nothing;
            // The same search without the asked price bounds gives the nearest prices that do exist.
            var unbounded = await dishes.GetCandidateIdsAsync(filter with { MinPrice = null, MaxPrice = state.MaxPricePerMeal }, Math.Max(limits.MaxCandidates, CandidatePool), ct);
            var prices = unbounded.Count == 0 ? [] : (await dishes.GetCardDishesAsync(unbounded.ToArray(), ct)).Where(Fits).Select(dish => dish.Price).ToArray();
            var low = input.MinPrice ?? input.MaxPrice!.Value;
            var high = input.MaxPrice ?? input.MinPrice!.Value;
            var below = prices.Where(price => price < low).ToArray();
            var above = prices.Where(price => price > high).ToArray();
            return nothing with { PriceBelow = below.Length > 0 ? below.Max() : null, PriceAbove = above.Length > 0 ? above.Min() : null };
        }
        var count = Math.Clamp(input.Count, 1, AgentDishSuggestionPolicy.MaxCount);
        // STEP-10: Specialties ("món đặc trưng Hà Nội", "đặc sản Hà Thành"): the model names them from common knowledge and the backend finds them on ANGI.
        // Picked from names alone, the wish step called bún bò Huế and hến xúc bánh đa Hà Nội specialties.
        if (input.Specialties is { Length: > 0 } specialties && nameQuery is null && !chosen && usedNames is null)
            return await SpecialtyAsync(context, state, [.. specialties.Select(item => new AgentAiDish(item.Name ?? "", item.Reason ?? "", Aliases: item.Aliases))], qualified, count, filter.Province, aroundPin, hasPlan, placeLabel, areaNotFound, mealAsked, distance, ct);
        // STEP-11: A wish no filter can express ("độc lạ", "ăn cho no", "mời sếp"): the model picks from the filtered dishes and only ids of that list are
        // kept, because a taste ranking alone cannot tell what fits such a wish ("món đặc trưng Hà Nội" is not abalone or ramen). Dishes that fit are never
        // padded with ones that do not; when the pick step fails, the list is ranked as before and the reply is told the wish was not applied.
        // Only a wish picks: picking for every request from the raw message was less accurate and costs a model call each time.
        int[]? best = null, good = null;
        bool? wishApplied = null;
        // Without a pick step the wish cannot be applied: the list is ranked as usual and the reply is told so.
        if (!string.IsNullOrWhiteSpace(input.Wish) && picker is null) wishApplied = false;
        if (!string.IsNullOrWhiteSpace(input.Wish) && picker is not null)
        {
            var offered = candidates.Take(MaxPickCandidates).ToArray();
            var pick = await picker.PickAsync(new(input.Wish.Trim(),
                offered.Select(dish => new AgentPickCandidate(dish.Id, dish.Name, dish.Restaurant?.Name ?? "", dish.Price)).ToArray(), count), ct);
            var offeredIds = offered.Select(dish => dish.Id).ToHashSet();
            wishApplied = pick is not null;
            if (pick is not null)
            {
                best = pick.Best.Where(offeredIds.Contains).Distinct().ToArray();
                good = pick.Good.Where(id => offeredIds.Contains(id) && !best.Contains(id)).Distinct().ToArray();
                candidates = offered.Where(dish => best.Contains(dish.Id) || good.Contains(dish.Id)).ToArray();
            }
            telemetry.Record("dish_pick", context.ConversationId, context.TurnId, context.AttemptId, new { offered = offered.Length, applied = pick is not null,
                best = best?.Length, good = good?.Length, invalid = pick is null ? 0 : pick.Best.Concat(pick.Good).Count(id => !offeredIds.Contains(id)), tokens = pick?.Tokens });
            var bestIds = best;
            var goodIds = good;
            telemetry.Trace("wish_pick", context.ConversationId, context.TurnId, context.AttemptId, new
            {
                source = "suggest", wish = input.Wish.Trim(), offered = offered.Length, applied = pick is not null,
                best = offered.Where(dish => bestIds?.Contains(dish.Id) == true).Select(dish => new { dish.Id, dish.Name, restaurant = dish.Restaurant?.Name }).ToArray(),
                good = offered.Where(dish => goodIds?.Contains(dish.Id) == true).Select(dish => new { dish.Id, dish.Name, restaurant = dish.Restaurant?.Name }).ToArray(),
                firstOffered = offered.Take(10).Select(dish => dish.Name).ToArray()
            });
            if (pick is not null && candidates.Length == 0)
                return AgentDishSuggestionPolicy.Suggestion([], aroundPin, false, hasPlan, placeLabel, areaNotFound, mealAsked) with { WishApplied = true };
        }
        // STEP-12: Check the rule in the computed value.EnsureAsync.
        var taste = await (preferences ?? new AgentPreferenceService(recommendation)).EnsureAsync(state, context.UserId, ct);
        // STEP-13: Prepare ids through candidates.Select(filtered).ToArray, targets, vector from AgentTasteOntology.Apply, result, ranked and order.
        var ids = candidates.Select(dish => dish.Id).ToArray();
        // A suggestion ranks by the taste profile and the taste stated for it only, for this ranking alone: the trip's taste belongs to the plan, so "món chua"
        // after a spicy plan is not ranked as sour and spicy.
        var targets = (input.TasteTargets ?? []).Where(target => AgentTasteOntology.Scale.Contains(target.Target))
            .GroupBy(target => target.Dimension).Select(group => group.Last()).ToArray();
        var vector = taste.Preferences?.Initialized == true ? AgentTasteOntology.Apply(taste.Preferences, targets).EffectiveVector : null;
        // Reco is asked for more than will be shown, so dishes of the same restaurant can be skipped and the list still fills. With a light or medium taste
        // stated (nhẹ, vừa) it ranks every candidate, and the dishes of exactly that level are brought forward.
        var middle = AgentTasteOntology.MiddleTargets(targets);
        var result = taste.Preferences?.Initialized == true
            ? await recommendation.RecommendConversationAsync(context.UserId, ids,
                middle.Length > 0 ? ids.Length : Math.Min(ids.Length, named is not null ? Math.Max(count * 3, NearbyDepth) : count * 3),
                new RecommendationVector("conversation", vector), ct) : null;
        if (result is { VectorSource: "conversation", DishIds.Count: > 0 } && middle.Length > 0)
            result = await LevelFirstAsync(context, result, middle, "suggest", ct);
        var ranked = result?.DishIds.Where(ids.Contains).ToArray() ?? [];
        var order = ranked.Length > 0 ? ranked : ids;
        // Around a place the user named, dishes of nearly the same taste score go nearest first, as get_recommendation does for a named place.
        if (named is not null && area is not null && result?.Scores is { } scores && ranked.Length > 0)
        {
            var scoreById = new Dictionary<int, double>();
            for (var index = 0; index < result.DishIds.Count && index < scores.Count; index++) scoreById.TryAdd(result.DishIds[index], scores[index]);
            order = OrderNearby(ranked.Select(id => candidates.First(dish => dish.Id == id)).ToArray(), scoreById, area).Select(dish => dish.Id).ToArray();
        }
        // Picked for a wish: dishes that clearly match come before those that fit less; the taste ranking orders dishes within each group, and with no
        // taste ranking the model's own order stands.
        if (best is not null && good is not null)
        {
            var rank = new Dictionary<int, int>();
            if (ranked.Length > 0) for (var index = 0; index < order.Length; index++) rank.TryAdd(order[index], index);
            int[] Within(int[] group) => group.OrderBy(id => rank.GetValueOrDefault(id, int.MaxValue)).ThenBy(id => Array.IndexOf(group, id)).ToArray();
            order = [.. Within(best), .. Within(good)];
        }
        // STEP-14: Prepare personalized, then return the result of AgentDishSuggestionPolicy.Suggestion.
        // Chỉ tính là theo khẩu vị khi người dùng có hồ sơ khẩu vị và reco xác nhận đã xếp bằng vector: reco bỏ qua vector của người chưa có tương tác nào, nên khẩu vị vừa nói một mình chưa đủ.
        var personalized = taste.Preferences?.BaselineVector?.Any(value => value != 0) == true && vector is not null && ranked.Length > 0 && result?.VectorSource == "conversation";
        // Development trace: what the taste ranking was asked for and what came first, to check a taste ("món ngọt") that a kind tag would have filtered.
        var scoreOf = new Dictionary<int, double>();
        if (result?.Scores is { } traceScores)
            for (var index = 0; index < result.DishIds.Count && index < traceScores.Count; index++) scoreOf.TryAdd(result.DishIds[index], traceScores[index]);
        telemetry.Trace("suggest_taste", context.ConversationId, context.TurnId, context.AttemptId, new
        {
            tagIds = input.TagIds, candidates = ids.Length, targets = targets.Select(target => new { target.Dimension, target.Target }).ToArray(),
            dimensions = AgentTasteOntology.Dimensions, baseline = taste.Preferences?.BaselineVector, effective = vector,
            vectorSource = result?.VectorSource, personalized,
            top = order.Take(10).Select(id => new { id, name = candidates.First(dish => dish.Id == id).Name, score = scoreOf.TryGetValue(id, out var score) ? Math.Round(score, 4) : (double?)null }).ToArray()
        });
        // Rank order, at most MaxPerRestaurant dishes of one restaurant; only when that leaves the list short are the skipped dishes used, still in rank order.
        var ordered = order.Select(id => candidates.First(dish => dish.Id == id)).ToArray();
        var perRestaurant = new Dictionary<long, int>();
        var varied = ordered.Where(dish => (perRestaurant[dish.RestaurantId] = perRestaurant.GetValueOrDefault(dish.RestaurantId) + 1) <= AgentDishSuggestionPolicy.MaxPerRestaurant).Take(count).ToList();
        varied.AddRange(ordered.Where(dish => !varied.Contains(dish)).Take(count - varied.Count));
        var province = filter.Province;
        // STEP-15: Every suggestion of two or more dishes shows them by basis: the taste ranking's top half when the user has a taste profile, then the most
        // liked (or best rated, when asked) of the rest, then the AI group; a dish name or a price order too, and each meal of a suggestion by meal. Only a
        // request for one dish, or a wish the pick step could not apply, keeps one list.
        if (input.Mixed && count >= 2 && wishApplied != false)
        {
            var personal = personalized ? varied.Take((count + 1) / 2).ToArray() : [];
            var taken = personal.Select(Entry).ToHashSet();
            // A taste stated in this message ("list món chua") limits the community group too: the dishes the ranking found for that taste, most liked first,
            // never the most liked dishes of the whole pool whatever their taste.
            var byTaste = ranked.Length > 0 && (input.TasteTargets ?? []).Any(target => target.Target > 0);
            // A wish the pick step applied ("món sang chảnh") limits the community group the same way: the most liked of the dishes picked for it, clear
            // matches first among equal likes.
            var byWish = wishApplied == true;
            // Only the taste ranking's first `count` dishes: likes are few (most dishes have 0 or 1), so ordering a deeper pool by likes would favour dishes
            // that barely have the stated taste. Within the first `count` every dish still has it.
            var rest = (byTaste ? ranked.Take(count).Select(id => candidates.First(dish => dish.Id == id)) : byWish ? ordered : fresh.Length > 0 && input.SortBy is not ("likes" or "rating") ? fresh : qualified)
                .Where(dish => !taken.Contains(Entry(dish)));
            var byRestaurant = new Dictionary<long, int>();
            var communityOrder = input.SortBy is "rating" ? "rating" : "likes";
            // Only dishes the community backs go under its label; a dish with no likes and no good reviews filled the group only because the taste group was full.
            var backed = rest.Where(CommunityBacked);
            var community = SortedTop(backed, communityOrder, Entry)
                .Where(dish => input.SortBy is "likes" or "rating" || (byRestaurant[dish.RestaurantId] = byRestaurant.GetValueOrDefault(dish.RestaurantId) + 1) <= AgentDishSuggestionPolicy.MaxPerRestaurant)
                .Take(count - personal.Length).ToList();
            // The picked dishes are few, so one restaurant over the cap still fills the group rather than leave picked dishes out.
            if (byWish) community.AddRange(SortedTop(backed, communityOrder, Entry).Where(dish => !community.Contains(dish)).Take(count - personal.Length - community.Count));
            // A list still short of the dishes asked for is filled from the same dishes: further down the taste ranking when the user has a profile, else as
            // dishes on ANGI shown under their own label, never under the community's.
            var listed = personal.Concat(community).Select(Entry).ToHashSet();
            var filler = (personalized ? ordered.Where(dish => !byTaste || ranked.Take(count).Contains(dish.Id)) : SortedTop(rest, communityOrder, Entry))
                .Where(dish => listed.Add(Entry(dish))).Take(count - personal.Length - community.Count).ToArray();
            var communityIds = community.Select(dish => dish.Id).ToHashSet();
            var mixed = AgentDishSuggestionPolicy.Suggestion([.. personal, .. filler, .. community], aroundPin, personalized, hasPlan, placeLabel, areaNotFound, mealAsked, distance);
            mixed = mixed with
            {
                Dishes = mixed.Dishes.Select(dish => dish with { Basis = communityIds.Contains(dish.DishId) ? AgentSuggestionBasis.Community
                    : personalized ? AgentSuggestionBasis.Personalized : AgentSuggestionBasis.Catalog }).ToArray(),
                // Around a named place too: the model names that area's own specialties, and a catalog match counts only inside the area.
                // With a price limit ("dưới 50k") the AI group keeps only catalog dishes within it, and its names not on ANGI say their price is not checked.
                Mixed = true, NoTasteProfile = taste.Preferences?.BaselineVector?.Any(value => value != 0) != true, AiWanted = true,
                AiMinPrice = input.MinPrice, AiMaxPrice = input.MaxPrice, AiArea = named is not null ? area : null, Province = province,
                CommunityByTaste = byTaste, WishApplied = wishApplied
            };
            telemetry.Record("suggest_mixed", context.ConversationId, context.TurnId, context.AttemptId, new { personal = personal.Length, community = community.Count, filler = filler.Length, ai = mixed.AiWanted });
            return mixed with { FixedReply = AgentDishSuggestionPolicy.MixedReply(mixed) };
        }
        var single = AgentDishSuggestionPolicy.Suggestion(varied, aroundPin, personalized, hasPlan, placeLabel, areaNotFound, mealAsked, distance);
        var basis = personalized ? AgentSuggestionBasis.Personalized : AgentSuggestionBasis.Community;
        return single with { Dishes = single.Dishes.Select(dish => dish with { Basis = basis }).ToArray(), WishApplied = wishApplied, Province = province };
    }

    /// <summary>
    /// Where the web looks for a dish ANGI lacks: the province the user said; else the ANGI province nearest the user's shared location; else the only
    /// province ANGI has data for. With several provinces and nothing to choose by, null: the web looks across Việt Nam rather than guess one.
    /// </summary>
    private async Task<string?> WebProvinceAsync(string? province, AgentContext context, CancellationToken ct)
    {
        if (province is not null || catalogSearch is null) return province;
        if (context.State is { OriginLatitude: { } latitude, OriginLongitude: { } longitude } &&
            await catalogSearch.NearestProvinceAsync(latitude, longitude, Intake.AgentIntakePolicy.MaxNearbyKm, ct) is { } nearby)
            return nearby;
        IReadOnlyCollection<string> provinces = context.CatalogProvinces ?? await catalogSearch.GetProvincesAsync(ct);
        return provinces.Count == 1 ? provinces.First() : null;
    }

    /// <summary>
    /// Days whose own place has no ANGI restaurant within <see cref="AgentDayClustering.EmptyPlaceKm"/>: their meals come from the nearest restaurants, the
    /// model is told to say so with the distance, and the turn adds what the web knows about that place.
    /// </summary>
    private static string[] EmptyPlaceWarnings(AgentContext context, AgentDayClustering.DayPlan[] plans, Dictionary<short, double> nearestKm,
        Func<short, (double Latitude, double Longitude, string Label)?> ownPlace)
    {
        var warnings = new List<string>();
        foreach (var plan in plans)
        {
            if (plan.Meals.Length == 0 || nearestKm.GetValueOrDefault(plan.DayNumber) <= AgentDayClustering.EmptyPlaceKm || ownPlace(plan.DayNumber) is not { } place) continue;
            var farthest = Math.Round(plan.Meals.Max(pick => AgentDayClustering.RoadKm(place.Latitude, place.Longitude, pick.Dish.Latitude, pick.Dish.Longitude)), 1);
            context.EmptyPlaces[plan.DayNumber] = (place.Label, farthest);
            warnings.Add($"Ngày {plan.DayNumber}: ANGI chưa có quán nào ở {place.Label}, nên các bữa ngày này lấy quán ANGI gần nhất, xa nhất khoảng {farthest:0.#} km " +
                $"đường đi từ {place.Label}. Nói rõ điều này với người dùng; quán ở {place.Label} tìm được trên web được thêm bên dưới câu trả lời, đừng tự hứa tìm.");
        }
        return [.. warnings];
    }

    /// <summary>
    /// A suggestion shown in taste, community and AI groups: every one but a suggestion by several meals, which groups each meal on its own, and a ranking
    /// question (sortBy likes or rating), which is one list in that order: a taste group on top would answer another question.
    /// </summary>
    public static bool IsBroadSuggestion(AgentSuggestionInput input) => input.MealSlots is not { Length: > 1 } && input.SortBy is not ("likes" or "rating");

    /// <summary>The trip's own area in words ("1 km quanh Đống Đa"), for a reply that says where a search found nothing.</summary>
    private static string TripAreaLabel(AgentState state, NearbyArea area) =>
        string.Format(CultureInfo.InvariantCulture, "{0:0.#} km quanh {1}", area.RadiusKm,
            state.DayAreas?.FirstOrDefault(day => day.DayNumber == 0)?.Label ?? state.NamedAreaLabel ?? state.OriginLabel ?? "điểm đã chọn");

    /// <summary>Most specialties the model may name for one suggestion.</summary>
    public const int MaxSpecialties = 8;

    /// <summary>Most catalog dishes weighed for one specialty, so "Phở bò" does not fill the list with its branches and variants.</summary>
    private const int MaxDishesPerSpecialty = 6;

    /// <summary>Most restaurants shown for one specialty.</summary>
    private const int ShownPerSpecialty = 2;

    /// <summary>
    /// Shows the specialties the model named as one list, specialty by specialty: for each, the one or two best restaurants among the filtered dishes, by
    /// likes, then the restaurant's rating, then the user's taste, each line marked with what backs it; then the names ANGI does not hold, for reference only.
    /// </summary>
    private async Task<AgentDishSuggestion> SpecialtyAsync(AgentContext context, AgentState state, AgentAiDish[] specialties, ANGI.Domain.Entities.Dish[] pool, int count,
        string? province, bool aroundPin, bool hasPlan, string? area, string? areaNotFound, bool mealAsked, Func<ANGI.Domain.Entities.Dish, double>? distance, CancellationToken ct)
    {
        // STEP-01: Find each named specialty among the filtered dishes, by its name or the other spellings the model gave, also without the province's name
        // ("Phở bò Hà Nội" is written "Phở bò" on menus). A dish belongs to the first specialty that finds it.
        var shortProvince = ShortProvince(province);
        var owner = new Dictionary<int, int>();
        var missing = new List<AgentAiDish>();
        var named = specialties.Where(ai => !string.IsNullOrWhiteSpace(ai.Name) && ai.Name.Trim().Length <= MaxPlaceName)
            .DistinctBy(ai => AgentScopedPlanning.Normalize(ai.Name.Trim())).Take(MaxSpecialties).ToArray();
        for (var index = 0; index < named.Length; index++)
        {
            // The spellings are tried in order and the first that finds a dish wins, so "Chả cá Lã Vọng" found as itself never falls back to the bare
            // "Chả cá" of another spelling. A dish holds the spelling as one phrase: "Bánh cuốn" is not "Bánh tráng phơi sương cuốn", nor "Phở bò" "Phở xào bò".
            ANGI.Domain.Entities.Dish[] found = [];
            foreach (var spelling in SpecialtySpellings(named[index], shortProvince))
            {
                found = pool.Where(dish => !owner.ContainsKey(dish.Id) && HoldsSpecialty(dish.Name, spelling))
                    .OrderByDescending(dish => dish.LikeCount - dish.DislikeCount).ThenByDescending(dish => Rated(dish) ? dish.Restaurant.RatingAvg : 0m)
                    .Take(MaxDishesPerSpecialty).ToArray();
                if (found.Length > 0) break;
            }
            foreach (var dish in found) owner[dish.Id] = index;
            if (found.Length == 0)
                missing.Add(new(AgentReplyBuilder.Safe(named[index].Name.Trim()), AgentReplyBuilder.Safe((named[index].Reason ?? "").Trim()).TrimEnd('.', '!', ';', ',', ' ')));
        }
        var matched = pool.Where(dish => owner.ContainsKey(dish.Id)).ToArray();
        // STEP-02: Rank the found dishes by the user's taste, as other suggestions are.
        var taste = await (preferences ?? new AgentPreferenceService(recommendation)).EnsureAsync(state, context.UserId, ct);
        var vector = taste.Preferences?.Initialized == true ? AgentTasteOntology.Apply(taste.Preferences, []).EffectiveVector : null;
        var result = matched.Length > 0 && taste.Preferences?.Initialized == true
            ? await recommendation.RecommendConversationAsync(context.UserId, matched.Select(dish => dish.Id).ToArray(), matched.Length, new RecommendationVector("conversation", vector), ct) : null;
        var ranked = result?.DishIds.Where(owner.ContainsKey).ToArray() ?? [];
        var noProfile = taste.Preferences?.BaselineVector?.Any(value => value != 0) != true;
        var personalized = !noProfile && vector is not null && ranked.Length > 0 && result?.VectorSource == "conversation";
        // STEP-03: Order each specialty's dishes by what backs them: net likes first, then the restaurant's rating, then the user's taste when there is one.
        var tasteRank = ranked.Select((id, rank) => (id, rank)).ToDictionary(x => x.id, x => x.rank);
        var fitting = personalized ? ranked.Take((matched.Length + 1) / 2).ToHashSet() : [];
        var bySpecialty = Enumerable.Range(0, named.Length).Select(index => matched.Where(dish => owner[dish.Id] == index)
            .OrderByDescending(dish => dish.LikeCount - dish.DislikeCount).ThenByDescending(dish => Rated(dish) ? dish.Restaurant.RatingAvg : 0m)
            .ThenByDescending(dish => dish.Restaurant?.RatingCount ?? 0).ThenBy(dish => tasteRank.GetValueOrDefault(dish.Id, int.MaxValue)).ThenBy(dish => dish.Id).ToArray()).ToArray();
        // STEP-04: Take each specialty's best dish in the order the model named them, then one more restaurant for each while the list has room. A restaurant
        // shows at most MaxPerRestaurant dishes, and one specialty never shows the same restaurant twice.
        var chosen = new List<ANGI.Domain.Entities.Dish>();
        var perRestaurant = new Dictionary<long, int>();
        for (var round = 0; round < ShownPerSpecialty; round++)
            for (var index = 0; index < named.Length && chosen.Count < count; index++)
            {
                var specialty = index;
                var pick = bySpecialty[specialty].FirstOrDefault(dish => !chosen.Contains(dish) && perRestaurant.GetValueOrDefault(dish.RestaurantId) < AgentDishSuggestionPolicy.MaxPerRestaurant &&
                    !chosen.Any(other => owner[other.Id] == specialty && other.RestaurantId == dish.RestaurantId));
                if (pick is null) continue;
                chosen.Add(pick);
                perRestaurant[pick.RestaurantId] = perRestaurant.GetValueOrDefault(pick.RestaurantId) + 1;
            }
        var shown = chosen.OrderBy(dish => owner[dish.Id]).ToArray();
        // STEP-05: Show them as one list, specialty by specialty, each dish with what backs it; a dish's basis still records it for a plan made from the list.
        string? Marks(ANGI.Domain.Entities.Dish dish)
        {
            var marks = new List<string>();
            if (dish.LikeCount - dish.DislikeCount is var net && net > 0) marks.Add($"👍 {net} lượt thích");
            else if (Rated(dish)) marks.Add($"⭐ quán {dish.Restaurant.RatingAvg.ToString("0.#", System.Globalization.CultureInfo.GetCultureInfo("vi-VN"))}/5, {dish.Restaurant.RatingCount} đánh giá");
            if (fitting.Contains(dish.Id)) marks.Add("🎯 hợp khẩu vị của bạn");
            return marks.Count > 0 ? string.Join(" · ", marks) : null;
        }
        var byDishId = shown.ToDictionary(dish => dish.Id);
        var suggestion = AgentDishSuggestionPolicy.Suggestion(shown, aroundPin, personalized, hasPlan, area, areaNotFound, mealAsked, distance);
        suggestion = suggestion with
        {
            Dishes = suggestion.Dishes.Select(dish => dish with
            {
                Basis = CommunityBacked(byDishId[dish.DishId]) ? AgentSuggestionBasis.Community
                    : fitting.Contains(dish.DishId) ? AgentSuggestionBasis.Personalized : AgentSuggestionBasis.Catalog,
                Specialty = AgentReplyBuilder.Safe(named[owner[dish.DishId]].Name.Trim()), Marks = Marks(byDishId[dish.DishId])
            }).ToArray(),
            Mixed = true, Specialty = true, NoTasteProfile = noProfile, AiOnly = [.. missing], Province = province
        };
        telemetry.Record("specialty_found", context.ConversationId, context.TurnId, context.AttemptId,
            new { named = named.Length, found = named.Length - missing.Count, dishes = matched.Length, shown = shown.Length, liked = shown.Count(CommunityBacked),
                fitting = shown.Count(dish => fitting.Contains(dish.Id)) });
        return suggestion with { FixedReply = AgentDishSuggestionPolicy.MixedReply(suggestion) };
    }

    /// <summary>The specialties the model named, as reference names with their reasons, under the same limits as <see cref="SpecialtyAsync"/>.</summary>
    private static AgentAiDish[] AiSpecialties(AgentSpecialty[] specialties) =>
        [.. specialties.Where(item => !string.IsNullOrWhiteSpace(item.Name) && item.Name.Trim().Length <= MaxPlaceName)
            .DistinctBy(item => AgentScopedPlanning.Normalize(item.Name!.Trim())).Take(MaxSpecialties)
            .Select(item => new AgentAiDish(AgentReplyBuilder.Safe(item.Name!.Trim()), AgentReplyBuilder.Safe((item.Reason ?? "").Trim()).TrimEnd('.', '!', ';', ',', ' ')))];

    /// <summary>The province without "Thành phố" or "Tỉnh", as people write it after a dish name ("Hà Nội").</summary>
    private static string? ShortProvince(string? province)
    {
        if (string.IsNullOrWhiteSpace(province)) return null;
        var name = province.Trim();
        foreach (var prefix in new[] { "Thành phố ", "Tỉnh ", "TP. ", "TP " })
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return name[prefix.Length..].Trim();
        return name;
    }

    /// <summary>
    /// A specialty's name and other spellings as the model wrote them, then each without the province's name ("Phở bò Hà Nội" → "Phở bò", "Phở Hà Nội" →
    /// "Phở"): the shorter forms come last, tried only when the full ones find nothing. A single word left only matches a dish name it begins (HoldsSpecialty).
    /// </summary>
    private static string[] SpecialtySpellings(AgentAiDish ai, string? shortProvince)
    {
        var whole = (ai.Aliases ?? []).Where(alias => !string.IsNullOrWhiteSpace(alias) && alias.Length <= MaxPlaceName).Take(MaxAiAliases).Prepend(ai.Name)
            .Select(text => text.Trim()).ToArray();
        string? Bare(string text)
        {
            var at = shortProvince is null ? -1 : text.IndexOf(shortProvince, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return null;
            var rest = System.Text.RegularExpressions.Regex.Replace(text.Remove(at, shortProvince!.Length), @"\s+", " ").Trim();
            return rest.Length > 0 ? rest : null;
        }
        var bare = whole.Select(Bare).OfType<string>();
        // A spelling that is a shorter part of the dish's own name means another dish: "Chả cá Hà Nội" for "Chả cá Lã Vọng" became "Chả cá" and matched
        // "chả cá hàn quốc" as a Hà Nội specialty (all75-1203i). Only the name itself without the province ("Phở bò Hà Nội" → "Phở bò") may be shorter.
        var keep = new[] { whole[0], Bare(whole[0]) }.OfType<string>().Select(AgentScopedPlanning.Normalize).ToHashSet();
        // The most specific spelling is tried first (most words): the model named "Chả cá" with the alias "chả cá Lã Vọng", and the bare name found
        // "chả cá hàn quốc" before the alias was tried (target-1203j). A shorter spelling is used only when every longer one finds nothing.
        return [.. whole.Concat(bare).Where(text => keep.Contains(AgentScopedPlanning.Normalize(text)) || !HasPhrase(whole[0], text)).DistinctBy(AgentScopedPlanning.Normalize)
            .Select((text, order) => (text, order)).OrderByDescending(item => item.text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length).ThenBy(item => item.order).Select(item => item.text)];
    }

    /// <summary>Most dishes the model may name from common knowledge for one suggestion.</summary>
    public const int MaxAiDishes = 5;

    /// <summary>Other spellings of one AI dish tried in the catalog.</summary>
    private const int MaxAiAliases = 3;

    /// <summary>
    /// Looks up the dishes the model named from common knowledge in the suggestion's province. A name the catalog holds becomes an ai_knowledge dish with
    /// the catalog's own restaurant and price (so it can be planned); one the list already shows, or the catalog lacks, stays a name with its reason.
    /// The model's words never reach the plan: only catalog ids do.
    /// </summary>
    public async Task<AgentDishSuggestion> WithAiDishesAsync(AgentContext context, AgentDishSuggestion suggestion, AgentAiDish[]? named, CancellationToken ct)
    {
        if (!suggestion.AiWanted || named is not { Length: > 0 }) return suggestion;
        var shown = suggestion.Dishes.Select(dish => AgentScopedPlanning.Normalize(dish.Name)).ToHashSet();
        var used = suggestion.Dishes.Select(dish => dish.DishId).ToHashSet();
        var found = new List<AgentSuggestedDish>();
        var only = new List<AgentAiDish>();
        // The length limit is checked on the trimmed name, so a name with spaces around it is not dropped.
        foreach (var ai in named.Where(ai => !string.IsNullOrWhiteSpace(ai.Name) && ai.Name.Trim().Length <= MaxPlaceName)
            .DistinctBy(ai => AgentScopedPlanning.Normalize(ai.Name.Trim())).Take(MaxAiDishes))
        {
            var name = AgentReplyBuilder.Safe(ai.Name.Trim());
            var reason = AgentReplyBuilder.Safe((ai.Reason ?? "").Trim()).TrimEnd('.', '!', ';', ',', ' ');
            if (reason.Length > MaxPlaceName * 2) reason = reason[..(MaxPlaceName * 2)].TrimEnd() + "…";
            // The name first, then the other spellings the model gave, until one finds a dish that holds it: the catalog writes "Cafe trứng" where the model says
            // "Cà phê trứng". No synonym list in code; the model knows how a dish is usually spelled.
            // "Phở bò Hà Nội" is written "Phở bò" on menus, so each spelling is also tried without the province's name.
            // A spelling stops the search only once a dish survives the checks below, so loose hits of the first spelling that are all filtered out do not
            // keep a later spelling that matches exactly from being tried.
            ANGI.Domain.Entities.Dish[] cards = [];
            foreach (var spelling in SpecialtySpellings(ai, ShortProvince(suggestion.Province)))
            {
                if (catalogSearch is null) break;
                var available = (await catalogSearch.SearchAsync("dish", spelling, suggestion.Province, suggestion.AiArea is null ? 10 : 30, ct)).Where(match => match.Available).ToArray();
                if (available.Length == 0) continue;
                // Around a named place only restaurants inside it count: the same dish across the province is not "here". A dish must hold the spelling that
                // found it as one phrase, so a loose search hit ("Bánh Tôm Chiên Phomai" for "Bánh tôm") is not shown as that dish.
                cards = (await dishes.GetCardDishesAsync([.. available.Select(match => (int)match.Id)], ct))
                    .Where(dish => HoldsSpecialty(dish.Name, spelling))
                    .Where(dish => suggestion.AiArea is not { } area || dish.Restaurant is { } restaurant && area.Contains(restaurant.Latitude, restaurant.Longitude, restaurant.Ward))
                    .Where(dish => (suggestion.AiMinPrice is not { } low || dish.Price >= low) && (suggestion.AiMaxPrice is not { } high || dish.Price <= high)).ToArray();
                if (cards.Length > 0) break;
            }
            if (cards.Any(dish => shown.Contains(AgentScopedPlanning.Normalize(dish.Name)))) { only.Add(new(name, reason, OnAngi: true)); continue; }
            var card = cards.Where(dish => !used.Contains(dish.Id)).MinBy(dish => dish.Price);
            if (card is null) { only.Add(new(name, reason)); continue; }
            used.Add(card.Id);
            // A dish found for one AI name counts as shown for the next ones, so two names that find the same dish do not list it twice.
            shown.Add(AgentScopedPlanning.Normalize(card.Name));
            found.Add(new(AgentReplyBuilder.Safe(card.Name), AgentReplyBuilder.Safe(card.Restaurant.Name), card.Price,
                string.IsNullOrWhiteSpace(card.Restaurant.AddressLine) ? null : AgentReplyBuilder.Safe(card.Restaurant.AddressLine), null, card.Id, card.RestaurantId,
                AgentSuggestionBasis.AiKnowledge, reason, MealHours.Describe(card.Restaurant.BusinessHours)));
        }
        telemetry.Record("ai_dishes", context.ConversationId, context.TurnId, context.AttemptId, new { named = named.Length, onAngi = found.Count, notOnAngi = only.Count(ai => !ai.OnAngi), alreadyShown = only.Count(ai => ai.OnAngi) });
        return suggestion with { Dishes = [.. suggestion.Dishes, .. found], AiOnly = [.. only] };
    }

    /// <summary>
    /// The most dishes one pick step reads. The whole production catalog of main dishes in Hà Nội (about 600) costs about 10,700 prompt tokens.
    /// </summary>
    private const int MaxPickCandidates = 800;

    /// <summary>
    /// The names, of those the model chose from nearNames, that the pick step judges to be the asked dish; null when there is no pick step or it failed,
    /// and the model's choice then stands.
    /// </summary>
    private async Task<string[]?> SameNamesAsync(string asked, string[] names, AgentContext context, CancellationToken ct)
    {
        // STEP-01: Without a pick step the model's choice stands.
        if (picker is null) return null;
        // STEP-02: Ask which names are that dish, by their position in the list.
        var pick = await picker.PickAsync(new(SameDishWish(asked), names.Select((name, index) => new AgentPickCandidate(index, name, "", 0)).ToArray(), names.Length), ct);
        if (pick is null) return null;
        var same = names.Where((_, index) => pick.Best.Contains(index)).ToArray();
        // STEP-03: Record what was kept for the trace.
        telemetry.Trace("same_dish_pick", context.ConversationId, context.TurnId, context.AttemptId, new { name = asked, offered = names.Length, applied = true, kept = same,
            dropped = names.Except(same).ToArray(), tokens = pick.Tokens });
        return same;
    }

    /// <summary>The wish that asks the pick step for the dishes that are the named dish itself, never ones that only share a word with it.</summary>
    private static string SameDishWish(string name) => $"Chỉ chọn món chính là \"{name}\" (tên gọi khác hoặc biến thể của đúng món đó); món khác chỉ trùng vài chữ thì không chọn.";

    /// <summary>
    /// Keeps the dishes the model judges to be the dish the user named, under another name or as a variant. Without a pick step, or when it fails,
    /// none is kept, so a word overlap alone never counts as that dish.
    /// </summary>
    private async Task<ANGI.Domain.Entities.Dish[]> SameDishAsync(string name, ANGI.Domain.Entities.Dish[] apart, AgentContext context, CancellationToken ct)
    {
        // STEP-01: Without a pick step nothing beyond the exact names is kept.
        if (picker is null) return [];
        // STEP-02: Ask the model which listed dishes are that dish, and keep only listed ids it marks as clearly matching.
        var pick = await picker.PickAsync(new(SameDishWish(name),
            apart.Select(dish => new AgentPickCandidate(dish.Id, dish.Name, dish.Restaurant?.Name ?? "", dish.Price)).ToArray(), apart.Length), ct);
        var same = pick?.Best.ToHashSet() ?? [];
        var kept = apart.Where(dish => same.Contains(dish.Id)).ToArray();
        // STEP-03: Record what was asked and kept for the trace.
        telemetry.Trace("same_dish_pick", context.ConversationId, context.TurnId, context.AttemptId, new
        {
            name, offered = apart.Length, applied = pick is not null, kept = kept.Select(dish => dish.Name).Distinct().ToArray(),
            dropped = apart.Where(dish => !same.Contains(dish.Id)).Select(dish => dish.Name).Distinct().Take(10).ToArray(), tokens = pick?.Tokens
        });
        return kept;
    }

    /// <summary>
    /// Suggests for each meal in turn under the same conditions, keeping a dish of one meal out of the next ones. Each meal is shown in the taste and
    /// community groups, as a broad one-meal suggestion is. With mealsBudget (one amount for these meals together, "100k cho cả trưa và tối"), each meal is
    /// limited to that amount minus the cheapest dishes of the other meals when those cheapest fit in it, so any dish shown fits with the other meals' cheapest.
    /// </summary>
    private async Task<AgentDishSuggestion> SuggestByMealAsync(AgentContext context, AgentSuggestionInput input, string[] meals, IReadOnlyList<int>? chosen, CancellationToken ct)
    {
        // STEP-01: With an amount for the meals together, find each meal's cheapest match first (no dish above the whole amount), with no wish or
        // specialty step so no model call is spent. The amount covers the meals when the cheapest add up to at most it; then each meal's cap is the amount
        // minus the other meals' cheapest. When they do not, each meal stays under the whole amount and the result says the meals do not fit.
        decimal?[]? caps = null;
        decimal?[]? lowest = null;
        if (input.MealsBudget is { } budget && budget > 0)
        {
            lowest = new decimal?[meals.Length];
            for (var index = 0; index < meals.Length; index++)
            {
                await SuggestAsync(context, input with { MealSlot = meals[index], MealSlots = null, MaxPrice = Min(input.MaxPrice, budget), Mixed = false, Count = 1, Wish = null, Specialties = null }, ct, chosen);
                lowest[index] = context.SuggestionCheapest;
            }
            var known = lowest.All(price => price is not null);
            caps = known && lowest.Sum(price => price!.Value) <= budget
                ? lowest.Select((_, index) => (decimal?)(budget - lowest.Where((_, other) => other != index).Sum(price => price!.Value))).ToArray()
                : meals.Select(_ => (decimal?)budget).ToArray();
        }
        // STEP-02: Suggest each meal under its cap, in the taste and community groups, keeping the cheapest match of each meal for the reply.
        var used = new HashSet<string>(StringComparer.Ordinal);
        var found = new List<(string Meal, AgentDishSuggestion Found)>();
        var cheapest = new decimal?[meals.Length];
        for (var index = 0; index < meals.Length; index++)
        {
            var suggestion = await SuggestAsync(context, input with { MealSlot = meals[index], MealSlots = null, Mixed = true, MaxPrice = caps is null ? input.MaxPrice : Min(input.MaxPrice, caps[index]) },
                ct, chosen, used);
            cheapest[index] = lowest?[index] ?? context.SuggestionCheapest;
            found.Add((meals[index], suggestion));
            used.UnionWith(suggestion.Dishes.Select(dish => AgentScopedPlanning.Normalize(dish.Name)!));
        }
        // STEP-03: Join the meals. A wish counts as applied only when every meal's pick step ran.
        var wishes = found.Select(meal => meal.Found.WishApplied).Where(applied => applied is not null).ToArray();
        context.SuggestionMealCaps = caps;
        return AgentDishSuggestionPolicy.ByMeal(found, cheapest) with { WishApplied = wishes.Length == 0 ? null : wishes.All(applied => applied == true) };
    }

    /// <summary>Restaurants with fewer reviews than this are ranked after the rest, so one five-star review does not top "đánh giá tốt nhất".</summary>
    private const int MinRatingReviews = 3;
    /// <summary>The lowest average a restaurant reviewed by at least <see cref="MinRatingReviews"/> people may have for its dishes to count as liked by the community.</summary>
    private const decimal MinCommunityRating = 4m;

    /// <summary>
    /// True when the community stands behind the dish: more likes than dislikes, or a restaurant reviewed well by enough people. Only such dishes are shown
    /// under "được cộng đồng ANGI yêu thích".
    /// </summary>
    public static bool CommunityBacked(ANGI.Domain.Entities.Dish dish) => dish.LikeCount - dish.DislikeCount > 0 || Rated(dish);

    /// <summary>True when the dish's restaurant is reviewed well by enough people.</summary>
    private static bool Rated(ANGI.Domain.Entities.Dish dish) => dish.Restaurant is { RatingCount: >= MinRatingReviews, RatingAvg: >= MinCommunityRating };

    /// <summary>
    /// Whether a dish is the specialty one spelling names: a name of several words is held as one phrase ("Bún chả" in "Bún chả chấm"); a single word must
    /// begin the dish's name ("Phở" is "Phở bò tái lăn", not "Bánh phở chiên").
    /// </summary>
    public static bool HoldsSpecialty(string dishName, string spelling)
    {
        var accented = Folded(spelling, false) != Folded(spelling, true);
        var words = NameWords(spelling, !accented);
        if (words.Length != 1) return HasPhrase(dishName, spelling);
        var name = NameWords(dishName, !accented);
        return name.Length > 0 && name[0] == words[0];
    }

    /// <summary>
    /// The top of a ranking question, one branch per dish name: by likes minus dislikes of the dish (then likes), or by the restaurant's review score
    /// among restaurants with enough reviews first (then the review count). Reads catalog counts only.
    /// </summary>
    /// <param name="entry">What counts as one entry; one per dish name when null.</param>
    public static IEnumerable<ANGI.Domain.Entities.Dish> SortedTop(IEnumerable<ANGI.Domain.Entities.Dish> dishes, string sortBy, Func<ANGI.Domain.Entities.Dish, string?>? entry = null) => sortBy == "likes"
        ? dishes.GroupBy(entry ?? (dish => AgentScopedPlanning.Normalize(dish.Name))).Select(branches => branches.MaxBy(dish => dish.LikeCount - dish.DislikeCount)!)
            .OrderByDescending(dish => dish.LikeCount - dish.DislikeCount).ThenByDescending(dish => dish.LikeCount)
            // Few dishes have likes yet, and those have only a few, so equal counts fall back to the restaurant's reviews instead of catalog order.
            .ThenByDescending(dish => dish.Restaurant.RatingCount >= MinRatingReviews).ThenByDescending(dish => dish.Restaurant.RatingAvg).ThenByDescending(dish => dish.Restaurant.RatingCount)
        : dishes.OrderByDescending(dish => dish.Restaurant.RatingCount >= MinRatingReviews).ThenByDescending(dish => dish.Restaurant.RatingAvg)
            .ThenByDescending(dish => dish.Restaurant.RatingCount).DistinctBy(entry ?? (dish => AgentScopedPlanning.Normalize(dish.Name)));

    /// <summary>
    /// True when the dish name holds every word of the kind the user named, in any order: "phở khô" fits "Phở Khô Gia Lai" and "Phở Trộn Bò Khô", not "Mì Quảng Ếch".
    /// Marks count when the user typed them, so "phở khô" is not "Phở Kho", while an unaccented "pho kho" finds both.
    /// </summary>
    private static bool HasEveryWord(string dishName, string query)
    {
        var accented = Folded(query, false) != Folded(query, true);
        var name = NameWords(dishName, !accented).ToHashSet(StringComparer.Ordinal);
        return NameWords(query, !accented).All(name.Contains);
    }

    /// <summary>
    /// True when the dish name holds the query's words next to each other and in order ("Bánh cuốn nóng" for "bánh cuốn"), ignoring case and punctuation;
    /// a query written with accents is compared with them, one without accents is compared with the name's accents removed.
    /// </summary>
    public static bool HasPhrase(string dishName, string query)
    {
        var accented = Folded(query, false) != Folded(query, true);
        var name = NameWords(dishName, !accented);
        var words = NameWords(query, !accented);
        if (words.Length == 0) return false;
        for (var start = 0; start + words.Length <= name.Length; start++)
            if (words.Select((word, offset) => name[start + offset] == word).All(same => same)) return true;
        return false;
    }

    /// <summary>The words of a name in order, lower case, with accents removed when <paramref name="fold"/> is set.</summary>
    private static string[] NameWords(string text, bool fold) =>
        System.Text.RegularExpressions.Regex.Split(Folded(text, fold), @"[^\p{L}\p{N}]+").Where(word => word.Length > 0).ToArray();

    /// <summary>Lower case, with accents and đ removed when <paramref name="fold"/> is set.</summary>
    private static string Folded(string text, bool fold) => !fold ? text.ToLowerInvariant() : new string(text.ToLowerInvariant().Replace('đ', 'd').Normalize(System.Text.NormalizationForm.FormD)
        .Where(character => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(character) != System.Globalization.UnicodeCategory.NonSpacingMark).ToArray());

    /// <summary>Locates the place a suggestion was asked around; a place that cannot be located is reported rather than silently ignored, and a province is a filter of its own.</summary>
    private async Task<(AgentPlaceMatch? Named, string? NotFound)> SuggestionAreaAsync(AgentContext context, AgentSuggestionInput input, CancellationToken ct)
    {
        // STEP-01: Return no area early when none was named or places cannot be read here.
        if (places is null || catalogSearch is null || string.IsNullOrWhiteSpace(input.Area)) return (null, null);
        // STEP-02: Prepare name and provinces, then return no area early when the name is a province.
        var name = input.Area.Trim();
        var provinces = await catalogSearch.GetProvincesAsync(ct);
        if (AgentPlaceResolver.IsProvince(name, provinces))
        {
            context.SuggestionProvince = AgentIntakePolicy.FindProvince(AgentIntakePolicy.Plain(name), provinces);
            context.SuggestionWholeProvince = true;
            return (null, null);
        }
        var province = input.Province ?? context.State.Province;
        // The ward the model read the place as ("thị xã Sơn Tây" → "Phường Sơn Tây", in areaParts) places it when the name itself does not, as on
        // locate_places; the label stays the user's. A town read as a province is placed this way too, before it becomes a province without data.
        async Task<AgentPlaceMatch?> ByParts() => name.Length > MaxPlaceName || !ValidParts(input.AreaParts) ? null
            : (await places.LocateByPartsAsync(name, input.AreaParts, province, provinces, ct))?.Match;
        if (input.AreaKind == "province" && await ByParts() is { } town) { context.SuggestionProvince = town.Province; return (town, null); }
        // A province or city the model read as one that is not a catalog province has no restaurant on ANGI: a fact of its own, not "place not found".
        if (input.AreaKind == "province") { context.SuggestionNoDataProvince = true; return (null, name[..Math.Min(name.Length, MaxPlaceName)]); }
        // STEP-03: A zone the model read as several places is located place by place, and the report goes back to the model to word.
        if (name.Length <= MaxPlaceName && AgentPlaceResolver.IsZone(input.AreaKind, input.AreaParts) && ValidParts(input.AreaParts))
        {
            var (zone, report) = await places.LocateZoneAsync(name, input.AreaParts!, province, provinces, ct);
            // Nothing of the zone found: like any place not found, nothing is searched and the model asks for a ward or district.
            context.SuggestionZone = zone is not null ? report : report with { SearchScope = "none" };
            context.SuggestionProvince = zone?.Province;
            return zone is null ? (null, name) : (zone, null);
        }
        // STEP-04: Return what the place search found.
        var match = name.Length > MaxPlaceName ? null : await places.LocateAsync(name, province, true, provinces, ct, input.AreaKind) ?? await ByParts();
        context.SuggestionProvince = match?.Province;
        return match is null ? (null, name[..Math.Min(name.Length, MaxPlaceName)]) : (match, null);
    }

    private async Task<object> SearchAsync(AgentContext context, AgentCatalogInput input, CancellationToken ct)
    {
        // STEP-01: Return the result of ArgumentError early when input.Kind is not ("dish" or "restaurant"), input.Name is blank, input.Name.Length > 200 or 2 more condition(s).
        if (input.Kind is not ("dish" or "restaurant") || string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 200 ||
            input.Province is not null && (string.IsNullOrWhiteSpace(input.Province) || input.Province.Length > 100) || input.SelectedId is <= 0)
            return ArgumentError(context, "Tên món/quán cần tra cứu không hợp lệ.");
        // STEP-02: Return the result of ArgumentError early when IsPointingOnly(input.Name) holds.
        // "cái này", "món đó" chỉ là từ chỉ trỏ, không phải tên: tra cứu sẽ báo "không tìm thấy" một món người dùng chưa từng nêu.
        if (IsPointingOnly(input.Name))
            return ArgumentError(context, "Đây là từ chỉ trỏ, không phải tên món/quán. Hãy hỏi người dùng muốn nói món/bữa nào (clarification=edit_scope).");
        // STEP-03: Return the result of ArgumentError early when AgentDishSuggestionPolicy.IsGenericName(input.Name) holds.
        // "món ăn bất kì" không phải tên món: tra nó sẽ báo "không tìm thấy" thay vì gợi ý món người dùng đang xin.
        if (AgentDishSuggestionPolicy.IsGenericName(input.Name))
            return ArgumentError(context, "Đây không phải tên món/quán. Người dùng đang xin gợi ý: hãy gọi suggest_dish.");
        // STEP-04: Return the result of ArgumentError early when AgentPlaceResolver.IsKnownPlace(context.State, input.Name) holds.
        // Nơi đến đã đọc được từ hành trình không phải tên quán: tra nó sẽ báo "không tìm thấy" cho một địa điểm backend đã biết.
        if (AgentPlaceResolver.IsKnownPlace(context.State, input.Name))
            return ArgumentError(context, "Đây là nơi đến trong hành trình của người dùng, không phải tên món/quán; backend đã tìm quanh nơi này. Hãy gọi get_recommendation.");
        // STEP-05: Call LookupAsync and keep result.
        var result = await LookupAsync(context, input, ct);
        // STEP-06: When result.Status is "found", set context.CatalogAnswer; otherwise set context.ToolNotice.
        // Tìm thấy đúng tên chỉ là dữ kiện để trả lời câu hỏi về catalog, không phải câu hỏi cho người dùng: nếu gán ToolNotice,
        // mọi câu clarify của lượt sẽ thành "Mình tìm thấy đúng món/quán bạn hỏi trên ANGI."
        if (result.Status == "found") context.CatalogAnswer = Describe(result);
        // Giữ riêng kết quả tra cứu không khớp (kèm các lựa chọn gần đúng): lần lấy gợi ý sau xóa ToolNotice, làm câu hỏi
        // "chọn trong kết quả đã tìm thấy" mất danh sách và "không tìm thấy" mất tên món/quán.
        // Nhóm món là dữ kiện cho model, không phải câu hỏi chọn món cho người dùng.
        else if (result.Status != "family") context.ToolNotice = context.CatalogNotice = Describe(result);
        // STEP-07: Return the anonymous result.
        if (result.Status == "near_names") return new { result.Status, result.Message, result.Matches, nearNames = NearNames(result.Near),
            instruction = AgentIntakePolicy.HasPlan(context) ? NearEditInstruction : NearPlanInstruction };
        return new { result.Status, result.Message, Matches = result.Matches.Take(20) };
    }

    // The model reads the near names and decides which mean the dish the user asked for; the backend only searched words.
    private const string NearPlanInstruction = "ANGI has no dish with this name; nearNames are dishes whose names share words with it. When some of them are the same dish the user means " +
        "(\"cà phê sữa đá\" is \"Cà Phê Nâu Đá\"; another regional or everyday name for the same drink or food counts as the same dish), put one exact name from nearNames in that meal's mealRequests.dishName and call the tool again, and say in the reply what ANGI calls it. " +
        "When none is the same dish, never plan around it silently: tell the user ANGI does not have it and ask whether they want one of the close dishes or another choice.";
    private const string NearEditInstruction = "ANGI has no dish with this name; nearNames are dishes whose names share words with it. When one of them is the same dish the user means " +
        "(\"cà phê sữa đá\" is \"Cà Phê Nâu Đá\"), call edit_plan with that exact name as dishName and say in the reply what ANGI calls it. " +
        "When none is the same dish, change nothing: tell the user ANGI does not have it and offer the close dishes.";
    private const string NearSuggestInstruction = "ANGI has no dish with this name; nearNames are dishes whose names share words with it. Pick at most 3 that are the same dish the user means " +
        "(\"cà phê sữa đá\" is \"Cà Phê Nâu Đá\"; another regional or everyday name for the same drink or food counts as the same dish; sharing only a general word such as bánh, bún or cơm does not) and call suggest_dish again with dishNames set to those exact names and the same other conditions; the reply says what ANGI calls it. " +
        "When none is the same dish but the dish has another common name in another region or in everyday speech that you are sure of, call suggest_dish once more with nameQuery set to that name and the same other conditions. " +
        NotOnAngiInstruction + " Never present another dish as the one they asked for.";
    private const string NearSuggestLastInstruction = "ANGI has no dish with this name either; nearNames are dishes whose names share words with it. Pick at most 3 that are the same dish the user means " +
        "and call suggest_dish again with dishNames set to those exact names and the same other conditions. " + NotOnAngiInstruction + " Never present another dish as the one they asked for.";
    private const string OtherNameInstruction = "ANGI has no dish with this name. If the dish has another common name in another region or in everyday speech that you are sure of, " +
        "call suggest_dish once more with nameQuery set to that name and the same other conditions. " + NotOnAngiInstruction;
    private const string NotOnAngiInstruction = "Otherwise call no more tools: tell the user in one sentence that ANGI does not have it yet and list no other dish; the backend adds what it finds " +
        "on the web below your reply, so do not promise a web search yourself.";
    private const string NotSameDishInstruction = "None of the chosen names is the dish the user asked for. Call no more tools: tell the user in one sentence that ANGI does not have it yet and list no other dish; " +
        "the backend adds what it finds on the web below your reply.";

    /// <summary>The near names a model reads: name, a short description and the lowest price.</summary>
    private static object[] NearNames(AgentNearDish[]? near) => (near ?? []).Select(x => (object)new { x.Name, x.Description, x.Price }).ToArray();

    /// <summary>Dish names sharing words with a dish name the catalog does not hold, in the given province.</summary>
    private async Task<AgentNearDish[]> NearDishesAsync(string? province, string name, CancellationToken ct) =>
        catalogSearch is null ? [] : AgentNearDishes.Find(name, await catalogSearch.GetDishTextsAsync(province, ct) ?? []);

    /// <summary>Stops a ranking on a dish name the catalog does not hold, handing the model the near names; the notice shown to the user states only facts.</summary>
    private static object NearNotice(AgentContext context, CatalogLookup lookup)
    {
        var message = Describe(lookup);
        context.ToolNotice = context.CatalogNotice = message;
        return new { status = lookup.Status, rankingMode = "none", requestId = (Guid?)null, items = Array.Empty<object>(), warnings = new[] { message },
            nearNames = NearNames(lookup.Near), instruction = NearPlanInstruction };
    }

    /// <summary>Remembers that this name needs a choice from the user, then returns the lookup unchanged.</summary>
    private static CatalogLookup Ambiguous(AgentContext context, string name, CatalogLookup lookup)
    {
        context.AmbiguousNames.Add(name);
        return lookup;
    }

    private async Task<CatalogLookup> LookupAsync(AgentContext context, AgentCatalogInput input, CancellationToken ct)
    {
        // STEP-01: Throw the error from Invalid when input.Kind is not ("dish" or "restaurant"), input.Name is blank, input.Name.Length > 200 or 2 more condition(s).
        if (input.Kind is not ("dish" or "restaurant") || string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 200 ||
            input.Province is not null && (string.IsNullOrWhiteSpace(input.Province) || input.Province.Length > 100) || input.SelectedId is <= 0)
            throw Invalid("Tên món/quán cần tra cứu không hợp lệ.");
        // STEP-02: Throw the error from Invalid when catalogSearch is missing.
        if (catalogSearch is null) throw Invalid("Tra cứu catalog chưa được cấu hình.");
        // STEP-03: Load matches through catalogSearch.SearchAsync; a dish name is looked up without a leading "món".
        if (input.Kind == "dish") input = input with { Name = DishWords(input.Name) };
        var matches = await catalogSearch.SearchAsync(input.Kind, input.Name, input.Province, 21, ct);
        // STEP-04: Prepare exact through matches.Where(filtered).ToArray.
        var exact = matches.Where(x => AgentScopedPlanning.Normalize(x.Name) == AgentScopedPlanning.Normalize(input.Name)).ToArray();
        // STEP-05: When input.SelectedId has a value, keep only that result of this search.
        // A branch is usually named longer than the name the user gave ("Cháo Súp Linh Hoa - Trần Khát Chân" for "Cháo Súp Linh Hoa").
        // Such a longer-named result counts only once the user was asked to choose for this name (state.CatalogChoices), so the model
        // can never pick a branch on its own; an exact-name result always counts.
        var name = AgentScopedPlanning.Normalize(input.Name)!;
        if (input.SelectedId.HasValue)
        {
            var exactPick = exact.Where(x => x.Id == input.SelectedId).ToArray();
            var asked = context.State.CatalogChoices?.Contains(name) == true;
            exact = exactPick.Length > 0 ? exactPick : asked ? matches.Where(x => x.Id == input.SelectedId).ToArray() : [];
        }
        // STEP-06: Return the new result early when input.SelectedId has a value and exact.Length is 0.
        if (input.SelectedId.HasValue && exact.Length == 0)
            return Ambiguous(context, name, new("ambiguous", "Lựa chọn chưa khớp kết quả tra cứu đúng tên. Bạn muốn chọn kết quả nào trong danh sách?", matches.Take(20).ToArray()));
        // STEP-07: When exact.Length is 0, prepare elsewhere from catalogSearch.SearchAsync, prepare outside through elsewhere.Any and 1 more action(s).
        if (exact.Length == 0)
        {
            // Tên món chung ("cà ri", "bún") khớp nhiều món khác tên: đó là một nhóm món, không phải câu hỏi chọn món.
            // Bước xếp hạng chọn món hợp khẩu vị và gần các bữa khác nhất; người dùng muốn món khác thì đổi sau.
            // A kind of dish ("gà") can match more dishes than one lookup returns: the family is read from a wider search so the ranking sees all of them.
            var familySource = input.Kind == "dish" && matches.Length >= 21 ? await catalogSearch.SearchAsync(input.Kind, input.Name, input.Province, MaxFamilyDishes, ct) : matches;
            if (input.Kind == "dish" && !input.SelectedId.HasValue && Family(familySource, input.Name) is { Length: > 0 } family)
                return family.Any(x => x.Available)
                    // Over a plan the dish goes in through edit_plan, which changes only that meal; keeping the name in mealRequests would make the model
                    // replan the meal or hand-write a patch.
                    ? new("family", AgentIntakePolicy.HasPlan(context)
                        ? $"Có {family.Length} món thuộc nhóm “{AgentReplyBuilder.Safe(input.Name)}”. Lịch đã có: thêm hay đổi món thì gọi edit_plan với dishName “{AgentReplyBuilder.Safe(input.Name)}” (tên nhóm); backend chọn món hợp nhất cho bữa đó, không cần hỏi chọn và không dùng get_recommendation."
                        : $"Có {family.Length} món thuộc nhóm “{AgentReplyBuilder.Safe(input.Name)}”. Người dùng chưa nêu món cụ thể thì giữ nguyên tên nhóm trong mealRequests.dishName: backend chọn món hợp khẩu vị và gần các bữa khác nhất, không cần hỏi chọn.", family)
                    : new("unavailable", "Món/quán có trong hệ thống nhưng hiện chưa khả dụng. Bạn có muốn xem lựa chọn khác không?", family);
            var elsewhere = input.Province is null ? [] : await catalogSearch.SearchAsync(input.Kind, input.Name, null, 21, ct);
            var outside = elsewhere.Any(x => AgentScopedPlanning.Normalize(x.Name) == AgentScopedPlanning.Normalize(input.Name));
            // No dish holds the name at all: dishes sharing its words go to the model, which picks the one meaning the same ("cà phê sữa đá" = "Cà Phê Nâu Đá").
            if (input.Kind == "dish" && !outside && matches.Length == 0 && await NearDishesAsync(input.Province, input.Name, ct) is { Length: > 0 } near)
                return new("near_names", $"Chưa có món tên “{AgentReplyBuilder.Safe(input.Name)}” trên ANGI. Các món có tên gần giống: " +
                    string.Join(", ", near.Take(6).Select(x => AgentReplyBuilder.Safe(x.Name))) + ".", [], near);
            if (!outside && matches.Length > 0) context.AmbiguousNames.Add(name);
            return new(outside ? "outside_province" : matches.Length > 0 ? "ambiguous" : "not_found",
                outside ? "Có kết quả cùng tên trong hệ thống nhưng ngoài tỉnh đã chọn. Bạn muốn giữ địa điểm hay thay đổi?"
                : matches.Length > 0 ? "Chưa xác định được đúng món/quán theo tên đã yêu cầu. Bạn muốn chọn kết quả nào trong danh sách?"
                : $"Chưa tìm thấy món/quán theo tên yêu cầu (“{AgentReplyBuilder.Safe(input.Name)}”) trong danh mục ANGI. Bạn có muốn xem lựa chọn khác không?", matches.Take(20).ToArray());
        }
        // STEP-08: Return the new result early when (input.Kind is "restaurant" and exact.Length is not 1) or exact.Length > 20.
        if (input.Kind == "restaurant" && exact.Length != 1 || exact.Length > 20)
            return Ambiguous(context, name, new("ambiguous", "Có nhiều kết quả cùng tên. Bạn muốn chọn nhà hàng/chi nhánh nào trong danh sách?", exact.Take(20).ToArray()));
        // STEP-09: Return the new result early when exact.Any does not match the filter.
        if (!exact.Any(x => x.Available))
            return new("unavailable", "Món/quán có trong hệ thống nhưng hiện chưa khả dụng. Bạn có muốn xem lựa chọn khác không?", exact);
        // STEP-10: Return the new result.
        return new("found", "Mình tìm thấy đúng món/quán bạn hỏi trên ANGI.", exact);
    }

    /// <summary>Sends a price written in thousands back to the model; run as given it would only report that nothing fits.</summary>
    private object PriceUnitError(AgentContext context, decimal price) =>
        ArgumentError(context, $"Giá tối đa {price} quá thấp. Tiền tính bằng đồng: 50k là 50000. Hãy gọi lại với đúng số đồng.");

    /// <summary>Returns a model-argument error to the model as a tool result so it can correct the call; never a user-visible notice.</summary>
    /// <summary>
    /// Development trace of the place name lookups the tool just made: where each name was found (landmark list, restaurant addresses, map), or what the
    /// map answered and that none of it was trusted, so "không tìm thấy địa điểm" can be read from the log. The list is cleared once traced.
    /// </summary>
    private void TracePlaceLookups(AgentContext context, string tool)
    {
        if (places is null || places.Lookups.Count == 0) return;
        foreach (var lookup in places.Lookups)
            telemetry.Trace("place_lookup", context.ConversationId, context.TurnId, context.AttemptId, new
            {
                tool, place = lookup.Place, term = lookup.Term, outcome = lookup.Outcome, query = lookup.Query,
                candidates = lookup.Candidates?.Select(candidate => new { candidate.Name, candidate.Address, candidate.Type, candidate.Latitude, candidate.Longitude }).ToArray()
            });
        places.Lookups.Clear();
    }

    private object ArgumentError(AgentContext context, string message)
    {
        telemetry.Record("tool_argument_error", context.ConversationId, context.TurnId, context.AttemptId, new { message });
        return new { status = "invalid_arguments", rankingMode = "none", requestId = (Guid?)null, items = Array.Empty<object>(), warnings = new[] { message } };
    }

    /// <summary>
    /// No meal found a dish: the result names what emptied each meal, so the reply does not guess. The trip budget never removes a dish (it only puts cheaper
    /// ones first, see AffordableShare), yet the model offered "nới ngân sách hay bỏ đồ uống" for a meal asked to be a drink and a main dish at once.
    /// </summary>
    private static object NoCandidates(AgentContext context, AgentState state, AgentRecommendationInput input, string message)
    {
        context.ToolNotice = message;
        var maxPrice = Min(state.MaxPricePerMeal, input.MaxPricePerMeal);
        var emptyMeals = context.MealCoverage.Where(meal => meal.AvailableCount == 0).Select(meal => new { meal.DayNumber, meal.MealSlot, meal.RequiredTags }).ToArray();
        var cause = (emptyMeals.Any(meal => meal.RequiredTags.Length > 1) ? "Bữa trống yêu cầu một món mang cùng lúc mọi tag trong requiredTags; không món nào có đủ. " : "") +
            (maxPrice is { } cap ? $"Giá tối đa mỗi bữa {cap:0} đồng có loại món. " : "Ngân sách chuyến không loại món nào (chỉ đưa món rẻ hơn lên trước), nên không phải do ngân sách: đừng đề nghị nới ngân sách. ") +
            "Nói đúng điều kiện này với người dùng.";
        return new { status = "no_candidates", rankingMode = "none", requestId = (Guid?)null, items = Array.Empty<object>(), warnings = new[] { message, cause },
            emptyMeals, budgetRemovesDishes = maxPrice is not null };
    }

    private static object Notice(AgentContext context, string message, string status)
    {
        context.ToolNotice = message;
        return new { status, rankingMode = "none", requestId = (Guid?)null, items = Array.Empty<object>(), warnings = new[] { message } };
    }

    /// <summary>Names the filters that removed a dish the user asked for by name, so the reply can say why instead of "no suitable choice".</summary>
    private static string NamedDishBlocked(string dishName, short? day, string? mealSlot, decimal? maxPrice, NearbyArea? area, string[] requiredTags, bool excluded,
        bool closed = false, string[]? openMeals = null)
    {
        var reasons = new List<string>();
        if (excluded) reasons.Add("món này nằm trong danh sách loại trừ của lượt này (người dùng muốn món khác hoặc đã bỏ món này)");
        if (closed && MealHours.For(mealSlot) is { } hours)
            reasons.Add($"theo giờ mở cửa quán đã khai, quán không mở trong giờ {AgentReplyBuilder.Meal(mealSlot!)} ({hours.Start:HH\\:mm}–{hours.End:HH\\:mm}) của ngày đó" +
                (openMeals is null ? "" : openMeals.Length > 0 ? $"; ngày đó quán mở vào {string.Join(", ", openMeals.Select(AgentReplyBuilder.Meal))}" : "; ngày đó quán không mở vào bữa nào của lịch"));
        if (maxPrice is { } price) reasons.Add($"trần giá mỗi món {price.ToString("#,0", System.Globalization.CultureInfo.GetCultureInfo("vi-VN"))} đồng");
        if (area is not null) reasons.Add($"bán kính {area.RadiusKm.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} km quanh điểm đã chọn");
        if (requiredTags.Length > 0) reasons.Add($"yêu cầu loại món: {string.Join(", ", requiredTags.Select(AgentReplyBuilder.Safe))}");
        var meal = day is null ? "bữa này" : $"ngày {day}{(mealSlot is null ? "" : ", " + AgentReplyBuilder.Meal(mealSlot))}";
        return $"Món “{AgentReplyBuilder.Safe(dishName)}” có trong danh mục nhưng không đặt được vào {meal}" +
            (reasons.Count > 0 ? $" vì điều kiện hiện tại: {string.Join("; ", reasons)}." : " vì món hoặc quán đang tạm ngưng phục vụ.") +
            " Hãy nói rõ lý do này với người dùng và hỏi họ muốn đổi điều kiện hay chọn món khác; không tự đặt món khác vào bữa đó.";
    }

    /// <summary>A catalog lookup notice that later ranking calls cannot erase, so catalog questions keep the name and the near matches.</summary>
    private static object CatalogNotice(AgentContext context, string message, string status)
    {
        context.CatalogNotice = message;
        return Notice(context, message, status);
    }

    private static bool FitsMeal(ANGI.Domain.Entities.Dish dish, string? meal) => meal is null ||
        !dish.DishTags.Any(x => x.Tag.TagType == ANGI.Domain.Enums.TagType.MealTime) ||
        dish.DishTags.Any(x => x.Tag.TagType == ANGI.Domain.Enums.TagType.MealTime && x.Tag.Code == meal);

    private sealed record CatalogLookup(string Status, string Message, AgentCatalogMatch[] Matches, AgentNearDish[]? Near = null);

    /// <summary>
    /// Catalog dishes whose name holds every word of the requested name, in order ("cà ri" → "Cơm Cà Ri Nhật Gà Chiên"); accents are compared
    /// first, and without accents only when nothing matches with them. A name of one short word is too broad to stand for a family.
    /// </summary>
    private static AgentCatalogMatch[] Family(IReadOnlyList<AgentCatalogMatch> matches, string name)
    {
        var accented = matches.Where(x => AgentScopedPlanning.FitsName(name, x.Name, ignoreAccents: false)).ToArray();
        return accented.Length > 0 ? accented : matches.Where(x => AgentScopedPlanning.FitsName(name, x.Name)).ToArray();
    }

    private static string Describe(CatalogLookup lookup) => lookup.Message + (lookup.Matches.Length == 0 ? "" : "\n" +
        string.Join("\n", lookup.Matches.Take(4).Select(x => $"{x.Name} — {x.RestaurantName}, {x.Address}, {x.Province}; " +
            (x.Available ? "khả dụng" : "chưa khả dụng"))));

    /// <summary>Resolves every coordinate from issued candidate IDs or unchanged source items.</summary>
    private async Task<object> RouteAsync(AgentContext context, AgentRouteInput input, CancellationToken ct)
    {
        // STEP-01: Return the result of ArgumentError early when context.State.NumDays has no value, input.DayNumber < 1, input.DayNumber > context.State.NumDays or 5 more condition(s).
        // Preview chưa có roadmap/day ID nên nhận danh sách itemKey + dishId theo thứ tự muốn đi.
        // Tối đa 24 món để còn chỗ cho origin trong giới hạn 25 điểm của route adapter.
        if (!context.State.NumDays.HasValue || input.DayNumber < 1 || input.DayNumber > context.State.NumDays || input.OrderedItems is null || input.OrderedItems.Length > 24 ||
            input.OrderedItems.Any(x => x is null || string.IsNullOrWhiteSpace(x.ItemKey) || x.ItemKey.Length > 100 || x.DishId <= 0) ||
            input.OrderedItems.Select(x => x.ItemKey).Distinct().Count() != input.OrderedItems.Length || input.Profile is not ("driving" or "walking" or "cycling"))
            return ArgumentError(context, "Tham số tuyến không hợp lệ (ngày, danh sách món hoặc phương tiện).");
        // STEP-02: Prepare allowed through SelectMany(filtered).Concat().ToHashSet.
        // Chỉ nhận ID từ candidates đã cấp cho ngày này hoặc từ các món nguồn thuộc ngày đó.
        // Không cho model gửi tọa độ tùy ý; tọa độ luôn tra từ quán của dishId trong catalog.
        var allowed = context.Grants.Where(g => !g.DayNumber.HasValue || g.DayNumber == input.DayNumber).SelectMany(g => g.DishIds)
            .Concat((context.Source?.Items ?? []).Where(x => x.DayNumber == input.DayNumber).Select(x => x.DishId)).ToHashSet();
        // STEP-03: Return the result of ArgumentError early when input.OrderedItems.Any matches the filter.
        if (input.OrderedItems.Any(x => !allowed.Contains(x.DishId))) return ArgumentError(context, "Tuyến chứa món chưa được backend cấp cho ngày này.");
        // STEP-04: Prepare catalog through dishes.GetCardDishesAsync().ToDictionary.
        var catalog = (await dishes.GetCardDishesAsync(input.OrderedItems.Select(x => x.DishId).Distinct().ToArray(), ct)).ToDictionary(x => x.Id);
        // STEP-05: Return the result of ArgumentError early when input.OrderedItems.Any matches the filter.
        if (input.OrderedItems.Any(x => !catalog.ContainsKey(x.DishId))) return ArgumentError(context, "Món trong tuyến không còn khả dụng.");
        // STEP-06: Prepare items through OrderedItems.Select(filtered).ToArray.
        // "lunch" chỉ là giá trị tạm để dựng AgentItem cho route; thứ tự chặng theo OrderedItems.
        // Không dùng giá trị bữa tạm này để thay lịch proposal hoặc ghi roadmap.
        var items = input.OrderedItems.Select((x, i) => new AgentItem(x.ItemKey, null, input.DayNumber, "lunch", (short)i, x.DishId,
            Latitude: catalog[x.DishId].Restaurant.Latitude, Longitude: catalog[x.DishId].Restaurant.Longitude)).ToArray();
        // STEP-07: Return the result of routes.EstimateAsync.
        // Tái sử dụng RM-14 qua AgentRouteEstimator; trả rõ cờ estimate/origin bị bỏ qua nếu có.
        return await routes.EstimateAsync(context.State, input.DayNumber, items, ParseProfile(input.Profile), ct);
    }

    /// <summary>Returns only the roadmap already bound to and owned by the current conversation.</summary>
    // Roadmap đã được ContextBuilder nạp sau kiểm tra ownership. Tool chỉ trả đúng roadmap đó.
    // Viết "sửa roadmap 88" trong chat không tự gắn conversation vào 88; frontend phải mở đúng context.
    // Hiện chưa có tool liệt kê/tìm/chuyển sang roadmap khác chỉ bằng lời chat.
    // ID khác (hoặc hội thoại chưa gắn roadmap) không trả dữ liệu nào; model nhận lỗi tham số để dùng bản xem trước trong ngữ cảnh,
    // thay vì làm hỏng cả lượt chat thành 404 như trước.
    private object GetRoadmap(AgentContext context, AgentRoadmapInput input) =>
        input.RoadmapId > 0 && input.RoadmapId == context.Roadmap?.Id ? AgentJson.FromRoadmap(context.Roadmap, context.State)
            : ArgumentError(context, context.Roadmap is null
                ? "Hội thoại này chưa gắn roadmap đã lưu; lịch hiện tại là bản xem trước có sẵn trong ngữ cảnh."
                : "Chỉ đọc được roadmap đang gắn với hội thoại này.");

    /// <summary>Combines optional upper bounds without relaxing an existing bound.</summary>
    // Một bên chưa đặt giới hạn thì dùng bên còn lại; cả hai có thì giữ mức chặt hơn.
    private static decimal? Min(decimal? left, decimal? right) => left.HasValue && right.HasValue ? Math.Min(left.Value, right.Value) : left ?? right;

    /// <summary>
    /// Brings forward the dishes of each light or medium taste stated (<see cref="AgentTasteOntology.LevelFirst"/>), reading their taste vectors from reco's table.
    /// The scores stay by position, so each dish takes the score of the place it now holds and later steps that band dishes by score (OrderNearby) keep this order.
    /// </summary>
    private async Task<RecommendationResult> LevelFirstAsync(AgentContext context, RecommendationResult ranked, (int Index, double Level)[] middle, string scope,
        CancellationToken ct)
    {
        // STEP-01: Read the taste vectors of the ranked dishes and put the dishes at the stated levels first.
        var vectors = await dishes.GetTasteVectorsAsync([.. ranked.DishIds], ct) ?? new Dictionary<int, double[]>();
        var order = AgentTasteOntology.LevelFirst(ranked.DishIds, middle, vectors);
        // STEP-02: Trace how many dishes were at those levels before the reorder.
        bool AtLevel(int id) => vectors.TryGetValue(id, out var vector) && middle.All(target => Math.Abs(vector[target.Index] - target.Level) < 1e-6);
        telemetry.Trace("taste_level_first", context.ConversationId, context.TurnId, context.AttemptId, new
        {
            scope, levels = middle.Select(target => new { dimension = AgentTasteOntology.Dimensions[target.Index], level = target.Level }).ToArray(),
            ranked = ranked.DishIds.Count, withVector = vectors.Count, atLevel = ranked.DishIds.Count(AtLevel), atLevelInFirstTen = ranked.DishIds.Take(10).Count(AtLevel)
        });
        // STEP-03: Return the ranking in the new order.
        return ranked with { DishIds = order };
    }

    /// <summary>
    /// Orders dishes when the user named a place: taste stays the main criterion, and among dishes that fit about equally the nearer restaurant comes first.
    /// Only that case uses it; a whole-province search, GPS and an origin on the map keep their plain ranking.
    /// Keeps the ranking between score bands measured from the best dish, and sorts by distance inside each band.
    /// Dishes without a score keep their place at the end of the order they arrived in.
    /// </summary>
    public static ANGI.Domain.Entities.Dish[] OrderNearby(IReadOnlyList<ANGI.Domain.Entities.Dish> ranked, IReadOnlyDictionary<int, double> scores, NearbyArea center)
    {
        // STEP-01: Prepare known through ranked.Where(filtered).ToArray.
        var known = ranked.Where(dish => scores.ContainsKey(dish.Id)).ToArray();
        // STEP-02: Return the result of ranked.ToArray early when known.Length is 0.
        if (known.Length == 0) return ranked.ToArray();
        // STEP-03: Prepare best through known.Max.
        var best = known.Max(dish => scores[dish.Id]);
        // STEP-04: Return the result of ThenBy(filtered).Concat().ToArray.
        return known.OrderBy(dish => (int)Math.Floor((best - scores[dish.Id]) / NearlyEqualScore)).ThenBy(dish => Distance(dish, center))
            .Concat(ranked.Where(dish => !scores.ContainsKey(dish.Id))).ToArray();
    }

    /// <summary>Among branches selling the same dish, which fit the same taste, keeps the nearest; the first branch's position in the list is kept.</summary>
    public static IEnumerable<ANGI.Domain.Entities.Dish> NearestBranches(IEnumerable<ANGI.Domain.Entities.Dish> dishes, Func<ANGI.Domain.Entities.Dish, string?> name, NearbyArea center) =>
        dishes.GroupBy(name).Select(branches => branches.MinBy(dish => Distance(dish, center))!);

    /// <summary>
    /// The restaurant a branch belongs to: its name before a " - " that names the branch ("Fungha Dimsum - Cửa Bắc" is Fungha Dimsum), compared without case
    /// or accents, so "Nhà Hàng Phương Nam" and "Nhà hàng Phương Nam" are one restaurant while "Ô BunCha" and "Yến Bún Chả" stay two.
    /// </summary>
    public static string? RestaurantBrand(string? restaurantName) =>
        AgentScopedPlanning.Normalize(restaurantName is null ? null : BranchSuffix.Split(restaurantName, 2)[0]);

    // A branch name follows a spaced dash: "Lẩu ếch Huyền Anh - Cơ sở Minh Khai"; a dash inside a word ("Bia-Hơi") is part of the name.
    private static readonly System.Text.RegularExpressions.Regex BranchSuffix = new(@"\s+[-–—]\s+", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Distance to the nearest centre of the area, so in a zone a dish counts as near the place of the zone it is in.</summary>
    private static double Distance(ANGI.Domain.Entities.Dish dish, NearbyArea center) => center.DistanceTo(dish.Restaurant.Latitude, dish.Restaurant.Longitude);

    /// <summary>Parses a schema-checked route profile.</summary>
    // Input đã được kiểm tra chỉ nhận driving/walking/cycling; nhánh mặc định biểu diễn driving.
    private static RouteProfile ParseProfile(string profile) => profile switch { "walking" => RouteProfile.Walking, "cycling" => RouteProfile.Cycling, _ => RouteProfile.Driving };

    /// <summary>Returns a controlled Agent failure while preserving the current persisted proposal.</summary>
    // Tool không hoàn tất đúng hợp đồng thì dừng lượt; use case giữ proposal cũ để người dùng thử lại.
    private static ServiceUnavailableException Invalid(string message) => new("AGENT_UNAVAILABLE", message);
}

/// <summary>edit_plan arguments: the changes to make to the plan.</summary>
public sealed record AgentEditInput(AgentEditOp[]? Ops = null);

/// <summary>
/// One change: add, replace, remove or swap; the dish of the plan it targets (by key, or by day and meal); for add exactly one, for replace at most one,
/// of a dish id, a dish name or a kind of dish as catalog tags. A swap trades the dishes of the meal it targets with those of
/// <paramref name="ToDayNumber"/>/<paramref name="ToMealSlot"/> (no day: the same day).
/// </summary>
public sealed record AgentEditOp(string Op = "add", short? DayNumber = null, string? MealSlot = null, string? TargetItemKey = null, int? DishId = null,
    string? DishName = null, int[]? KindTagIds = null, string? Wish = null, bool Whole = false, short? ToDayNumber = null, string? ToMealSlot = null, string? PlaceQuote = null);

/// <summary>Allowlisted recommendation arguments; caller identity is deliberately absent.</summary>
public sealed record AgentRecommendationInput(AgentState? State = null, string? Province = null, string Scope = "full",
    short? DayNumber = null, string? MealSlot = null, short[]? TagIds = null, short[]? ExcludeTagIds = null,
    int[]? ExcludeDishIds = null, decimal? MaxPricePerMeal = null, decimal? RadiusKm = null, int TopK = 50, bool Alternative = false,
    decimal? MaxLegKm = null, bool FromOffered = false, string? PriceTier = null, int[]? OfferedListIds = null, AgentScope[]? OfferedMeals = null, string? Wish = null, string? OfferedQuote = null, string? SortBy = null, bool NewPlan = false, string? MealsQuote = null);

/// <summary>What a dish suggestion is limited to; every value comes from the user's own request, except the specialties, which the model names from common knowledge.</summary>
public sealed record AgentSuggestionInput(string? Province = null, string? MealSlot = null, short[]? TagIds = null, short[]? ExcludeTagIds = null, decimal? MaxPrice = null, int Count = 1, AgentTasteTarget[]? TasteTargets = null, string? Area = null,
    decimal? MinPrice = null, string? NameQuery = null, string? DishForm = null, bool BudgetShare = false, string? SortBy = null, bool Now = false, string[]? DishNames = null, string[]? MealSlots = null,
    string? AreaKind = null, string[]? AreaParts = null, string? Wish = null, bool Mixed = false, AgentSpecialty[]? Specialties = null, decimal? MealsBudget = null);

/// <summary>A specialty the model named from common knowledge: the name as menus write it, why the place is known for it, and other spellings.</summary>
public sealed record AgentSpecialty(string Name, string? Reason = null, string[]? Aliases = null);

/// <summary>The places of a new trip as the model read them; a stop with no place is a day with no fixed place.</summary>
/// <param name="TripAreaProvince">The province or city the trip area belongs to, as the model knows it; null when it does not know.</param>
public sealed record AgentLocateInput(string? TripArea = null, AgentLocateStop[]? Stops = null, string? TripAreaKind = null, string[]? TripAreaParts = null,
    string? TripAreaProvince = null);

/// <summary>One or more days of a trip and where the traveler will be.</summary>
/// <param name="Province">The province or city the place belongs to, as the model knows it ("Quận 1" → "Thành phố Hồ Chí Minh"); null when it does not know.</param>
public sealed record AgentLocateStop(short[]? Days = null, string? Place = null, string? Kind = null, string[]? Parts = null, string? Province = null);

/// <summary>Ordered unsaved preview route request.</summary>
public sealed record AgentRouteInput(short DayNumber, AgentRouteItem[] OrderedItems, string Profile = "driving");

/// <summary>References a backend-issued dish using an opaque preview key.</summary>
public sealed record AgentRouteItem(string ItemKey, int DishId);

/// <summary>References the single owned roadmap attached to a conversation.</summary>
public sealed record AgentRoadmapInput(long RoadmapId);
