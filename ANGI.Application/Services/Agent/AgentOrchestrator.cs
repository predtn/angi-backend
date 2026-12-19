using System.Diagnostics;
using ANGI.Application.Common.Exceptions;
using ANGI.Application.Common.Interfaces.Services.Agent;
using ANGI.Application.Common.Models.Agent;
using ANGI.Application.Services.Agent.Constraints;
using ANGI.Application.Services.Agent.Conversation;
using ANGI.Application.Services.Agent.Intake;
using ANGI.Application.Services.Agent.Places;
using ANGI.Application.Services.Agent.Proposals;

namespace ANGI.Application.Services.Agent;

/// <summary>Runs bounded LLM/tool rounds outside a database transaction and prepares validated immutable output.</summary>
public sealed class AgentOrchestrator(IAgentLlmService llm, AgentToolExecutor tools, AgentConstraintGuard statePolicy,
    AgentProposalBuilder builder, AgentProposalValidator validator, AgentLimits limits, IAgentTelemetry telemetry,
    Common.Interfaces.Repositories.Agent.IAgentCatalogRepository? catalog = null, AgentPlaceResolver? places = null)
{
    /// <summary>Bounds schema, empty-reply and proposal repairs within the same call and timeout limits.</summary>
    public async Task<AgentPreparedTurn> RunAsync(AgentContext context, CancellationToken ct)
    {
        // STEP-01: Call ct.ThrowIfCancellationRequested.
        ct.ThrowIfCancellationRequested();
        // STEP-02: Call UsePinnedAreaAsync.
        await UsePinnedAreaAsync(context, ct);
        // STEP-03: Call StartIntakeAsync: a new trip takes its province from shared coordinates or the roadmap title.
        // Lịch mới: model đọc câu trả lời và tự quyết hỏi gì; backend chỉ điền những gì không cần đọc chữ.
        await StartIntakeAsync(context, ct);
        // STEP-04: Prepare turnState.
        // Giữ state đầu lượt: lời chào hoặc câu ngoài phạm vi không được làm mất câu hỏi đang mở hay lọt vào yêu cầu lập lịch.
        var turnState = context.State;
        // STEP-05: When context.State.PendingPlanningRequest exists, set context.State.
        if (context.State.PendingPlanningRequest is { } pendingRequest)
            context.State = context.State with { PendingPlanningRequest = AgentIntakePolicy.CaptureRequest(pendingRequest, context.Request.Content) };
        // STEP-06: Prepare timeout, then call timeout.CancelAfter.
        // Timeout áp dụng cho toàn bộ vòng LLM/tools của lượt chat; ct vẫn giữ quyền hủy từ caller.
        // Use case đã commit bước claim trước khi vào đây nên không giữ transaction DB trong lúc chờ AI.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(limits.TimeoutSeconds));
        // STEP-07: Prepare toolRounds, toolCalls, repaired, schemaRepaired and 11 more.
        var toolRounds = 0;
        var toolCalls = 0;
        var repaired = false;
        var schemaRepaired = false;
        var proposalRepaired = false;
        var assembled = false;
        // Đề xuất rỗng có lượt sửa riêng để không tiêu mất lượt sửa lỗi validation của lịch đủ món sau đó.
        var emptyRepaired = false;
        var tripRepaired = false;
        var noDataRepaired = false;
        var transientRetries = 0;
        var executedTools = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal);
        // A call is the same request when the tool, its arguments and the trip state match. The state is read after the call ran: the call's own
        // state change does not make the next identical call new.
        // Quotes of the user's words (levelQuote, budgetQuote) are only evidence for a value, so a call that differs from an earlier one only in its quotes
        // is the same request.
        string CallKey(AgentToolCall call) => call.Name + ":" + WithoutQuotes(call.Arguments) + ":" + AgentJson.Write(context.State);
        var retriedRefusals = new HashSet<string>(StringComparer.Ordinal);
        // A get_recommendation in this turn returned days laid out for the plan.
        var planRanked = false;
        static bool IsArgumentRefusal(System.Text.Json.JsonElement result) => result.ValueKind == System.Text.Json.JsonValueKind.Object &&
            result.TryGetProperty("status", out var status) && status.ValueKind == System.Text.Json.JsonValueKind.String && status.GetString() == "invalid_arguments";
        var turnStarted = Stopwatch.GetTimestamp();
        var confirmedState = context.ConstraintBaseline = context.State;
        context.TurnStartMealRequests = [.. context.State.MealRequests];
        // STEP-08: When no plan exists, set context.ConstraintBaseline.
        // Chưa có lịch nào bị ảnh hưởng: nêu hay sửa địa điểm, số ngày, ngân sách, kể cả để ngân sách mở, không cần hỏi xác nhận thêm.
        if (AgentIntakePolicy.Eligible(context)) context.ConstraintBaseline = AgentIntakePolicy.Baseline(context.State);
        // STEP-09: Update context: PromptSource.
        context.PromptSource = AgentProposalBuilder.PromptSource(context);
        // Model đang có tool trong tay hay gọi tool kể cả khi không cái nào phù hợp, nên một tin nhắn chat được đọc trước khi có tool. Nút bấm, form và lập lại lịch đã rõ việc nên không cần bước này.
        var phase = context.Request.Command == "chat" && context.Request.ConfirmedState is null && !context.ReplanAfterConfirmation ? AgentTurnPhase.Read : AgentTurnPhase.Act;
        var sameRead = false;
        string? lastReply = null;
        try
        {
            // Prompt mẫu là nút bấm, không phải câu người dùng gõ: backend tự chạy đúng một tool với tham số cố định (tỉnh, bữa, ngân sách, phạm vi),
            // model chỉ đọc kết quả và viết câu trả lời. Trước đây cùng một câu mẫu lúc được hỏi lại, lúc gợi ý món, lúc lập cả lịch (hội thoại 549, 550, 552, 553).
            if (await tools.StarterCallAsync(context, timeout.Token) is { } starter)
            {
                var starterResult = await tools.ExecuteAsync(context, starter, timeout.Token);
                executedTools[CallKey(starter)] = starterResult;
                context.Exchanges.Add(new([starter], [starterResult]));
                toolRounds++;
                toolCalls++;
                // Gợi ý món: lần gọi model duy nhất chỉ viết câu cho các món đã chọn.
                if (context.DishSuggestion is not null) context.ToolsClosed = true;
                telemetry.Record("starter", context.ConversationId, context.TurnId, context.AttemptId, new { context.Request.Command, starter.Name });
            }
            // STEP-10: Repeat while calls < limits.MaxLlmCalls.
            for (var calls = 0; calls < limits.MaxLlmCalls; calls++)
            {
                // STEP-11: Call timeout.Token.ThrowIfCancellationRequested.
                // Mỗi vòng có thể là một lần model xin tools hoặc trả output cuối; đều tính vào MaxLlmCalls.
                timeout.Token.ThrowIfCancellationRequested();
                // Sửa lỗi cấu trúc hay thử lại do provider vẫn là cùng một lần đọc; các lần sửa khác có thể cần tool nên có đủ tool.
                if (phase == AgentTurnPhase.Read && repaired && !sameRead) phase = AgentTurnPhase.Act;
                sameRead = false;
                context.Phase = phase;
                // STEP-12: Throw the error from Unavailable when AgentJson.Write().Length > limits.MaxContextCharacters.
                // Vượt giới hạn thì thu gọn phần model đọc trước khi bỏ cuộc; người dùng vẫn thấy lịch và lịch sử đầy đủ.
                if (ContextSize(context) > limits.MaxContextCharacters) Shrink(context);
                if (ContextSize(context) > limits.MaxContextCharacters)
                    throw Unavailable();
                // STEP-13: Prepare started through Stopwatch.GetTimestamp and step.
                var started = Stopwatch.GetTimestamp();
                // ĐÂY LÀ DÒNG GỌI LLM qua IAgentLlmService (DI nối tới OpenAiAgentLlmService).
                // Adapter dựng system prompt + context + strict schema rồi gửi HTTP tới provider.
                // API key được gắn vào Authorization header trong adapter, không nằm trong AgentContext.
                AgentLlmStep? step;
                // STEP-14: Call llm.RunAsync and keep step.
                try { step = await llm.RunAsync(context, repaired, timeout.Token); }
                catch (OperationCanceledException)
                {
                    // STEP-15: On OperationCanceledException, call telemetry.Record and rethrow the caught exception.
                    telemetry.Record("llm", context.ConversationId, context.TurnId, context.AttemptId, new
                    {
                        elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds, callNumber = calls + 1,
                        repair = repaired, outcome = ct.IsCancellationRequested ? "caller_cancelled" : "turn_timeout"
                    });
                    throw;
                }
                // STEP-16: When step is missing or (step.Failure is missing and (step.Tools is missing, (step.Tools.Length is 0 and more.
                if (step is null || step.Failure is null && (step.Tools is null || step.Tools.Length == 0 && step.Output is null || step.Tools.Length > 0 && step.Output is not null))
                    step = AgentLlmStep.Failed(AgentLlmFailureKind.InvalidResponse);
                // STEP-17: Call telemetry.Record.
                telemetry.Record("llm", context.ConversationId, context.TurnId, context.AttemptId, new
                {
                    elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds, step.Tokens, step.CachedTokens, callNumber = calls + 1,
                    repair = repaired, limits.MaxOutputTokens, ReasoningEffort = limits.EffortFor(phase),
                    schemaRepaired, proposalRepaired, emptyRepaired,
                    failureKind = step.Failure?.Kind.ToString(), step.Failure?.HttpStatus, step.Failure?.RetryAfterSeconds,
                    step.Failure?.ProviderCode, step.Failure?.Reason
                });
                // Chỉ vào trace Development: model đã trả gì ở lần gọi này (tool nó gọi, output đã đọc, hoặc chuỗi thô khi sai schema).
                telemetry.Trace("llm_output", context.ConversationId, context.TurnId, context.AttemptId, new
                {
                    callNumber = calls + 1, repair = repaired, context.RepairFeedback,
                    tools = step.Tools.Select(tool => new { tool.Name, tool.Arguments }), step.Output, rawContent = step.RawContent
                });
                // STEP-18: Return the result of SuggestionTurnAsync early when context.DishSuggestion exists.
                // Món đã được chọn xong, lần gọi này chỉ để viết câu: lỗi hay output hỏng không gọi thêm, không báo lỗi cho người dùng; SuggestionTurnAsync dùng câu cố định.
                if (context.DishSuggestion is { } suggestion) return await SuggestionTurnAsync(context, suggestion, step.Output, turnState, timeout.Token);
                // This call only words what the backend already holds (a plan from its arrangement, or an edit edit_plan prepared): the model's reply is
                // taken; a failed call, a tool request or an empty reply takes the fixed sentence instead, with no retry, so the turn never breaks here.
                if (context.WordingNote is not null)
                {
                    var worded = step.Failure is null && step.Tools.Length == 0 && !string.IsNullOrWhiteSpace(step.Output?.Reply) ? step.Output!.Reply : null;
                    telemetry.Record("model_worded", context.ConversationId, context.TurnId, context.AttemptId, new { draft = context.DraftToWord is not null, worded = worded is not null });
                    if (context.DraftToWord is { } held)
                    {
                        step = new([], held with { Reply = worded ?? held.Reply }, step.Tokens);
                        context.DraftToWord = null;
                        assembled = true;
                    }
                    else if (worded is null) step = new([], new AgentOutput { Action = "patch_proposal", Reply = EditReply }, step.Tokens);
                    context.WordingNote = null;
                }
                // STEP-19: When step.Failure exists, skip this round when failure.Kind is InvalidSchema and schemaRepaired is false and more.
                // Repair a malformed schema once; planning repairs have independent bounded attempts under the same deadline.
                if (step.Failure is { } failure)
                {
                    if (failure.Kind == AgentLlmFailureKind.InvalidSchema && !schemaRepaired)
                    {
                        // Báo đúng đường dẫn trường sai để lần sửa duy nhất có cơ hội thành công thay vì đoán lại toàn bộ.
                        if (failure.Reason is { } schemaPath) context.RepairFeedback = $"Lỗi cấu trúc JSON tại {schemaPath}.";
                        schemaRepaired = repaired = sameRead = true;
                        continue;
                    }
                    if (failure.Kind == AgentLlmFailureKind.RateLimited && failure.Reason == "rate_limit" &&
                        failure.RetryAfterSeconds is > 0 and <= 45 && transientRetries < 2 && calls + 1 < limits.MaxLlmCalls &&
                        Stopwatch.GetElapsedTime(turnStarted).TotalSeconds + failure.RetryAfterSeconds.Value + 20 < limits.TimeoutSeconds)
                    {
                        transientRetries++;
                        telemetry.Record("llm_retry", context.ConversationId, context.TurnId, context.AttemptId,
                            new { retry = transientRetries, delaySeconds = failure.RetryAfterSeconds.Value, failure.HttpStatus, failure.ProviderCode, failure.Reason });
                        await Task.Delay(TimeSpan.FromSeconds(failure.RetryAfterSeconds.Value), timeout.Token);
                        continue;
                    }
                    if (failure.Kind == AgentLlmFailureKind.ProviderUnavailable && failure.HttpStatus is 500 or 502 or 503 &&
                        transientRetries < 2 && calls + 1 < limits.MaxLlmCalls && failure.RetryAfterSeconds is not > 10)
                    {
                        var delay = failure.RetryAfterSeconds ?? (1 << transientRetries);
                        transientRetries++;
                        telemetry.Record("llm_retry", context.ConversationId, context.TurnId, context.AttemptId,
                            new { retry = transientRetries, delaySeconds = delay, failure.HttpStatus, failure.ProviderCode, failure.Reason });
                        await Task.Delay(TimeSpan.FromSeconds(delay), timeout.Token);
                        continue;
                    }
                    throw new AgentProviderException(failure);
                }
                // An edit that is ready ends the turn's tool rounds: the draft is exactly its changes. A further call (suggest_dish after a ready edit_plan)
                // would turn the turn into a dish suggestion and drop the edit, so the tools do not run. One more model call, with tools closed, writes the
                // reply for the edit; only a turn out of model calls takes the backend's edit sentence.
                if (step.Tools.Length > 0 && context.PreparedChanges is { Count: > 0 } && phase != AgentTurnPhase.Read)
                {
                    telemetry.Record("tools_after_edit", context.ConversationId, context.TurnId, context.AttemptId, new { tools = step.Tools.Select(tool => tool.Name).ToArray() });
                    if (calls + 1 < limits.MaxLlmCalls)
                    {
                        context.ToolsClosed = true;
                        context.WordingNote = EditWordingNote;
                        repaired = false;
                        continue;
                    }
                    step = new([], new AgentOutput { Action = "patch_proposal", Reply = EditReply }, step.Tokens);
                }
                // STEP-20: When step.Tools.Length > 0, throw the error from Unavailable when context.ToolsClosed is true, ++toolRounds > limits.MaxToolRounds and more.
                if (step.Tools.Length > 0)
                {
                    // Tool call không phải action cuối: model đang xin dữ liệu để tiếp tục suy luận.
                    // Backend giới hạn số vòng/số calls và yêu cầu call ID rõ ràng trước khi chạy tools.
                    if (context.ToolsClosed || ++toolRounds > limits.MaxToolRounds || (toolCalls += step.Tools.Length) > limits.MaxToolCalls ||
                        step.Tools.Any(x => x is null || string.IsNullOrWhiteSpace(x.Id)) || step.Tools.Select(x => x.Id).Distinct().Count() != step.Tools.Length)
                        throw Unavailable();
                    var results = new System.Text.Json.JsonElement[step.Tools.Length];
                    var repeatedRanking = false;
                    for (var index = 0; index < step.Tools.Length; index++)
                    {
                        // Cùng tool + cùng tham số trong một lượt không chạy lại; tools đóng để lần gọi LLM kế tiếp là lần cuối. Kết quả cũ được
                        // trả lại nguyên vẹn, để model dùng đúng dữ liệu đó thay vì viết "chưa cập nhật được".
                        // The trip state is part of the key: after locate_places set the day areas, the same get_recommendation arguments are a new
                        // request, and the result from before would not fit the new state.
                        // A dish suggestion after this turn's ranking already laid out the plan would make the turn a list and drop the plan (a new plan
                        // ended as the earlier specialty list). It does not run: the plan is drafted from that ranking as for a repeated ranking call.
                        if (step.Tools[index].Name == "suggest_dish" && planRanked)
                        {
                            context.ToolsClosed = true;
                            telemetry.Record("suggest_after_plan", context.ConversationId, context.TurnId, context.AttemptId);
                            repeatedRanking = true;
                            results[index] = System.Text.Json.JsonSerializer.SerializeToElement(new { status = "skipped",
                                instruction = "Lượt này đã xếp lịch từ get_recommendation ở trên, nên không gợi ý món nữa. Trả create_proposal từ suggestedDays của kết quả đó." });
                            continue;
                        }
                        if (executedTools.TryGetValue(CallKey(step.Tools[index]), out var earlier))
                        {
                            context.ToolsClosed = true;
                            telemetry.Record("duplicate_tool", context.ConversationId, context.TurnId, context.AttemptId, new { step.Tools[index].Name });
                            repeatedRanking |= step.Tools[index].Name == "get_recommendation";
                            results[index] = earlier;
                            continue;
                        }
                        results[index] = await tools.ExecuteAsync(context, step.Tools[index], timeout.Token);
                        // A call refused for its arguments may run again unchanged once: some refusals are a one-time check that asks for exactly that
                        // ("nếu không biết nơi đó ở đâu, gọi lại y như cũ", PlaceNeedsParts), so the repeat must reach the tool, not the stored refusal. A second identical
                        // refusal is stored as usual.
                        if (!IsArgumentRefusal(results[index]) || !retriedRefusals.Add(CallKey(step.Tools[index])))
                            executedTools[CallKey(step.Tools[index])] = results[index];
                        planRanked |= step.Tools[index].Name == "get_recommendation" && results[index].ValueKind == System.Text.Json.JsonValueKind.Object &&
                            results[index].TryGetProperty("suggestedDays", out var days) && days.ValueKind == System.Text.Json.JsonValueKind.Array && days.GetArrayLength() > 0;
                    }
                    // Giữ liên kết call ID -> result để lần gọi LLM kế tiếp nhận đúng dữ liệu vừa lấy.
                    context.Exchanges.Add(new(step.Tools, results));
                    // A province without ANGI data started a web search: the turn answers with the web places under one fixed opening, keeping the trip
                    // and the draft as they were, as a web turn does. No further model call is needed.
                    if (context.NoDataWeb is { } noDataPlace && context.WebTask is not null)
                        return new(context.NoDataWebOpening ?? NoDataWebReply(noDataPlace), turnState, null, null, WebOnly);
                    phase = AgentTurnPhase.Act;
                    context.ForcedTool = null;
                    // The duration and province the read heard stay known for the rest of the turn (TripKnown), though the read state itself is gone.
                    if (context.ReadState is { } heard) context.ReadTrip = (heard.Province ?? context.ReadTrip.Province, heard.NumDays ?? context.ReadTrip.NumDays);
                    context.ReadState = null;
                    // Model viết câu trả lời từ kết quả gợi ý ở lần gọi kế tiếp; tools đóng lại nên đây là lần gọi cuối của lượt.
                    if (context.DishSuggestion is { } found)
                    {
                        // A suggestion by meal is worded by the model too: the fixed reply listed the dishes but could not answer a question about them
                        // ("100k có ăn được cả bữa sáng và tối không", conversation 232 turn 11). Only a turn out of model calls takes the fixed reply.
                        if (calls + 1 >= limits.MaxLlmCalls) return await SuggestionTurnAsync(context, found, null, turnState, timeout.Token);
                        context.ToolsClosed = true;
                        repaired = false;
                        continue;
                    }
                    // Thiếu tỉnh hoặc số ngày: get_recommendation trả status missing_trip_details, model đọc status đó và tự hỏi.
                    // Hội thoại 94 tốn thêm 2 lần gọi LLM vì model xin tiếp ứng viên dù đã đủ món cho mọi bữa.
                    // Backend không tự đóng tool khi thấy đã đủ món; model quyết định khi nào trả output cuối.
                    // Một tool call hợp lệ chứng tỏ output trước đã được sửa; không gửi lại thông báo "output không hợp lệ"
                    // ở các lần gọi sau, vì thông báo cũ khiến model lặp lại đúng tool call vừa chạy.
                    repaired = false;
                    // The model asked again for the same ranking instead of drafting from it: the next call, with tools closed, used to answer "chưa thể cập nhật"
                    // over a plan that fit. The backend drafts the whole plan from the
                    // arrangement it already made, when every meal has one and no meal was left empty for distance; the draft is checked like any other.
                    if (repeatedRanking && !AgentScopedPlanning.IsLongTrip(context.State) && AgentProposalBuilder.FromArranged(context) is { } arrangedPlan)
                    {
                        telemetry.Record("arranged_draft", context.ConversationId, context.TurnId, context.AttemptId, new { days = context.State.NumDays, items = arrangedPlan.Items.Length });
                        var heldPlan = arrangedPlan with { Reply = context.Source is { Items.Length: > 0 } ? ArrangedUpdateReply : LongTripReply };
                        // The model words the drafted plan in one more call; only a turn out of model calls takes the fixed sentence.
                        if (calls + 1 < limits.MaxLlmCalls)
                        {
                            context.DraftToWord = heldPlan;
                            context.WordingNote = context.Source is { Items.Length: > 0 } ? ArrangedUpdateWordingNote : ArrangedNewWordingNote;
                            repaired = false;
                            continue;
                        }
                        step = new([], heldPlan, step.Tokens);
                        assembled = true;
                    }
                    else
                    {
                        // Lịch dài: model sẽ phải viết hàng trăm món và vượt giới hạn một lần trả lời, nên backend tự ghép từ các món vừa được cấp và không gọi LLM thêm.
                        if (!AgentProposalBuilder.AssemblesWholeTrip(context) || AgentProposalBuilder.Assemble(context, longTrip: true) is not { } longPlan) continue;
                        context.Grants.AddRange(context.ReserveGrants);
                        context.ReserveGrants.Clear();
                        telemetry.Record("long_trip_assembled", context.ConversationId, context.TurnId, context.AttemptId, new { days = context.State.NumDays, items = longPlan.Items.Length });
                        // No model call writes this turn's words, so it gets the prompt's own new-plan template; the backend fills its slots as for any draft.
                        step = new([], longPlan with { Reply = LongTripReply }, step.Tokens);
                        assembled = true;
                    }
                }
                // STEP-21: Prepare output.
                var output = step.Output!;
                lastReply = output.Reply;
                // The read step heard an explicit ask to search the web ("tìm trên mạng…"): the turn is the web search alone, with no tool call, plan or
                // suggestion and no further model call; the use case writes the web result as the reply. Nothing the read
                // heard is kept, so the trip and the draft stay as they were.
                // The composer's web switch makes it a web turn whatever the read says. The web gets the model's webQuery as written; only a read that wrote
                // none sends the user's own message, still with nothing added.
                if (phase == AgentTurnPhase.Read && (output.WebSearch == true || context.WebSwitch) && context.WebStarter is not null)
                {
                    context.StartWeb(string.IsNullOrWhiteSpace(output.WebQuery) ? context.Request.Content : output.WebQuery.Trim());
                    telemetry.Record("web_only", context.ConversationId, context.TurnId, context.AttemptId, new { output.Action });
                    return new("", turnState, null, null, WebOnly);
                }
                // STEP-22: When output.Reply is missing, output.Reply.Length > limits.MaxMessageLength, (output.Clarification exists and more.
                // Action do LLM chọn theo Instructions trong adapter; hợp đồng chỉ cho phép các action
                // được khai báo ở AgentLlmSchema.Output, đồng thời kiểm tra lại allowlist tại đây.
                // Đây là quy tắc xử lý của ANGI, không có điểm số confidence/threshold phân loại intent riêng.
                // Reply rỗng không bị coi là output sai hợp đồng ở đây (từng khiến "hướng dẫn tôi" tốn 2-4 lần gọi LLM rồi trả 503);
                // nó có bước sửa riêng ngay dưới.
                if (output.Reply is null || output.Reply.Length > limits.MaxMessageLength ||
                    output.Clarification is not null && !AgentReplyBuilder.Clarifications.Contains(output.Clarification) ||
                    output.Items is null || output.Changes is null || output.Scope is null ||
                    output.Action is not ("clarify" or "answer" or "create_proposal" or "patch_proposal" or "discard_proposal" or "reset_conversation" or "request_save" or "use_tool" or "chat" or "food_info" or "out_of_scope"))
                {
                    // Chỉ ghi tên trường và độ dài, không ghi nội dung model trả về.
                    telemetry.Record("invalid_output", context.ConversationId, context.TurnId, context.AttemptId,
                        new { output.Action, output.Clarification, replyLength = output.Reply?.Length, schemaRepaired });
                    if (schemaRepaired) return Misunderstood(context, turnState, output.Reply);
                    schemaRepaired = repaired = sameRead = true;
                    continue;
                }
                // Câu trả lời bình thường do model viết; backend không tự viết câu thay cho một câu rỗng. Câu rỗng (hội thoại 239: "chốt lịch này" lưu xong mà
                // không có chữ nào) được gửi lại cho model sửa một lần; vẫn rỗng thì báo lỗi có kiểm soát thay vì hiện tin nhắn trống.
                // Mỗi câu cố định của backend có ghi lý do ngay tại chỗ khai báo (tìm "Câu cố định của backend").
                if (string.IsNullOrWhiteSpace(output.Reply) && output.Action != "use_tool" && !assembled)
                {
                    telemetry.Record("empty_reply", context.ConversationId, context.TurnId, context.AttemptId, new { output.Action, emptyRepaired });
                    if (emptyRepaired || calls + 1 >= limits.MaxLlmCalls) throw Unavailable();
                    context.RejectedOutput = output;
                    context.RepairFeedback = "The reply was empty. Keep the same action and data, and write the reply the user will see: one or two short Vietnamese sentences, never empty.";
                    emptyRepaired = repaired = sameRead = true;
                    continue;
                }
                // Chỉ ghi lựa chọn và độ dài, không ghi nội dung: để biết model đã đọc ra gì khi một lượt đi sai.
                telemetry.Record("model_output", context.ConversationId, context.TurnId, context.AttemptId, new { phase = phase.ToString(), output.Action, output.Clarification, output.Tool, output.PendingAnswer, replyLength = output.Reply.Length });
                // edit_plan resolved every change of this turn: the draft is exactly those changes, whatever the model returned.
                // The model only words the reply; the backend never guesses from a redrafted plan whether the model meant to add or replace.
                if (context.PreparedChanges is { Count: > 0 } prepared && output.Action != "use_tool" && phase != AgentTurnPhase.Read)
                {
                    telemetry.Record("prepared_changes", context.ConversationId, context.TurnId, context.AttemptId, new { output.Action, changes = prepared.Count });
                    // The draft is exactly these changes; the reply stays the model's own (with {changes} if it used the slot), so the chat keeps one voice.
                    output = output with { Action = "patch_proposal", Clarification = null, State = null, Items = [], EditMeals = [], Scope = new AgentScope(),
                        BaseProposalVersion = context.ProposalVersion, Changes = [.. prepared] };
                }
                // Place and duration are known and no plan exists, yet the model asks for trip details again, mostly the start date or the budget
                // (AI-D04, AI-D05). A plan is saved without a start date and a missing budget plans with none, so the question is dropped:
                // after reading, the turn plans; after a tool result, the model is asked once for the plan. An area question over a province alone is dropped
                // too (place_scope; the prompt already says a province alone is the whole province), such as "khu nào ở Hà Nội?" after "lập lịch 3 ngày … ở Hà Nội".
                // A turn that may not plan (a place not found, a past start date, a province without data) keeps its question: it is what the user must answer.
                if (output is { Action: "clarify", Clarification: "trip_details" or "budget" or "place_scope" } && !AgentIntakePolicy.HasPlan(context) && TripKnown(context, output.State) &&
                    AgentToolExecutor.PlanRefused(context) is null)
                {
                    telemetry.Record("trip_details_known", context.ConversationId, context.TurnId, context.AttemptId, new { phase = phase.ToString(), output.Clarification });
                    if (phase == AgentTurnPhase.Read)
                    {
                        phase = AgentTurnPhase.Forced;
                        context.ForcedTool = "get_recommendation";
                        context.ReadState = WithKnownProvince(context, output.State);
                        repaired = false;
                        continue;
                    }
                    // Only places were located so far ("1 ngày ở Sơn Tây": locate_places, then "mấy ngày?"): there are no candidates to plan from, so the ranking is forced
                    // with what the read heard, as after reading.
                    if (phase == AgentTurnPhase.Act && !context.Exchanges.Any(exchange => exchange.Calls.Any(call => call.Name == "get_recommendation")) && !tripRepaired && calls + 1 < limits.MaxLlmCalls)
                    {
                        var heard = WithKnownProvince(context, output.State) ?? context.State;
                        phase = AgentTurnPhase.Forced;
                        context.ForcedTool = "get_recommendation";
                        context.ReadState = heard with { Province = heard.Province ?? context.ReadTrip.Province, NumDays = heard.NumDays ?? context.ReadTrip.NumDays };
                        tripRepaired = true;
                        repaired = false;
                        continue;
                    }
                    if (phase == AgentTurnPhase.Act && context.Exchanges.Count > 0 && !tripRepaired && calls + 1 < limits.MaxLlmCalls)
                    {
                        context.RejectedOutput = output;
                        context.RepairFeedback = "Place and duration are already known, so do not ask about them, the budget, the start date or the meals: " +
                            "with no budget the plan has none and the reply says they can give one. " +
                            "Return create_proposal from the candidates above now; the plan is saved without a start date.";
                        tripRepaired = repaired = sameRead = true;
                        continue;
                    }
                }
                // This turn may not plan: a place named was not found, the start date asked for is past, or a place is in a province ANGI has no restaurant
                // in. A plan drafted now would be in the wrong place or on the wrong day. The model is told once to answer instead; a second draft is dropped
                // and only its reply is kept.
                if (AgentToolExecutor.PlanRefused(context) is { } refusal && output.Action is "create_proposal" or "patch_proposal")
                {
                    telemetry.Record("no_data_plan", context.ConversationId, context.TurnId, context.AttemptId, new { places = context.NoDataPlaces, refused = context.PlanRefusal is not null, repaired = noDataRepaired });
                    if (!noDataRepaired && calls + 1 < limits.MaxLlmCalls)
                    {
                        context.RejectedOutput = output;
                        context.RepairFeedback = refusal;
                        noDataRepaired = repaired = true;
                        continue;
                    }
                    output = output with { Action = "answer", State = null, Items = [], Changes = [], EditMeals = [], Scope = new AgentScope() };
                }
                // Model đọc xong và cần một tool: lần gọi sau chỉ có đúng tool đó, nên không thể chọn nhầm. Các kiểm tra của từng tool vẫn chạy như cũ.
                if (output.Action == "use_tool")
                {
                    if (phase != AgentTurnPhase.Read || output.Tool is null || !AgentLlmSchema.Tools.ContainsKey(output.Tool))
                    {
                        telemetry.Record("invalid_output", context.ConversationId, context.TurnId, context.AttemptId, new { output.Action, output.Tool, phase = phase.ToString() });
                        return Misunderstood(context, turnState, output.Reply);
                    }
                    telemetry.Record("use_tool", context.ConversationId, context.TurnId, context.AttemptId, new { output.Tool });
                    // "Nâng ngân sách lên 500k mỗi ngày" while a suggestion is still the topic and no plan exists: the trip budget changes
                    // and the suggestion runs again on it. A suggestion turn otherwise keeps the state it began with, so only the budget is carried over.
                    if (output.Tool == "suggest_dish" && context.State.LastSuggestion is not null && !AgentIntakePolicy.HasPlan(context) && output.State is { } read &&
                        (read.BudgetAmount != context.State.BudgetAmount || read.BudgetUnrestricted != context.State.BudgetUnrestricted))
                    {
                        var accepted = AcceptRaw(context, read);
                        context.State = context.State with { BudgetAmount = accepted.BudgetAmount, BudgetUnrestricted = accepted.BudgetUnrestricted };
                        turnState = turnState with { BudgetAmount = accepted.BudgetAmount, BudgetUnrestricted = accepted.BudgetUnrestricted };
                        telemetry.Record("suggestion_budget", context.ConversationId, context.TurnId, context.AttemptId, new { accepted.BudgetAmount, accepted.BudgetUnrestricted });
                    }
                    phase = AgentTurnPhase.Forced;
                    context.ForcedTool = output.Tool;
                    // Lần gọi sau đọc lại cùng tin nhắn từ đầu; không có kết quả đọc này thì nó có thể đọc khác (hội thoại 558 mất 10 món người dùng chỉ "các món trên").
                    context.ReadState = output.State;
                    // The place this message names goes to the tool step beside the trip state, which cannot hold a province ANGI has no data for.
                    context.ReadPlace = string.IsNullOrWhiteSpace(output.Place) ? null : output.Place.Trim();
                    // The days and meals the read step said the message is about narrow a long plan's prompt for the tool step.
                    context.ReadScopes = [.. new[] { output.Scope }.OfType<AgentScope>().Where(scope => scope.DayNumber.HasValue || scope.MealSlot is not null).Concat(output.EditMeals ?? []).Distinct()];
                    context.PromptSource = AgentProposalBuilder.PromptSource(context);
                    repaired = false;
                    continue;
                }
                // Model đọc ra câu trả lời cho câu hỏi đang chờ, hoặc ý muốn lưu lịch: dừng ở đây, việc thực hiện và kiểm tra quyền là của use case. State đầu lượt giữ nguyên.
                if (AgentConfirmationPolicy.ReadAnswer(context.AwaitedAnswer, output) is { } answer)
                {
                    telemetry.Record("pending_answer", context.ConversationId, context.TurnId, context.AttemptId, new { awaited = context.AwaitedAnswer, answer.Kind });
                    return new(output.Reply, turnState, null, null, Answer: answer);
                }
                // A save question is open and the model read the reply as neither yes, no nor "later" ("ok" to "which day?"): the question still stands,
                // so a following "để sau" can answer it. Nothing is changed or saved; the model's reply is shown as written.
                if (context.AwaitedAnswer is AgentConfirmationPolicy.AwaitingSave or AgentConfirmationPolicy.AwaitingSaveDate &&
                    output is { Action: "answer", PendingAnswer: "unclear", State: null, Items.Length: 0, Changes.Length: 0 })
                {
                    telemetry.Record("pending_answer", context.ConversationId, context.TurnId, context.AttemptId, new { awaited = context.AwaitedAnswer, Kind = "unclear" });
                    return new(Raw(output.Reply), turnState, null, null, SaveUnclear);
                }
                // "Later" only answers the save-date question. With none open nothing is saved, though the model may have written that it saves the plan
                // without a date: the user is told the truth instead of that claim.
                if (output.PendingAnswer == AgentConfirmationPolicy.Defer)
                {
                    telemetry.Record("answer_without_question", context.ConversationId, context.TurnId, context.AttemptId, new { awaited = context.AwaitedAnswer, output.PendingAnswer });
                    return new(AgentConfirmationPolicy.NotSaved, turnState, null, null, "answer");
                }
                // Đồng ý mà không có câu hỏi nào đang chờ: lối đi an toàn là hỏi lại về việc lưu, vì bước đó chưa ghi gì; câu model viết có thể đã nói như thể việc đã xong ("Chốt nhé!").
                // Khi một câu hỏi làm rõ đang chờ, "đồng ý" là trả lời câu đó ("giữ nguyên" cho "muốn đổi món nào?"), không phải ý muốn lưu: câu model viết được hiện như thường.
                if (output.Action == "request_save")
                {
                    telemetry.Record("request_save", context.ConversationId, context.TurnId, context.AttemptId);
                    return new(output.Reply, turnState, null, null, "request_save");
                }
                // Câu model viết không bị kiểm hay bắt viết lại.
                // STEP-23: When output.Action is one of the listed values, call telemetry.Record and return the model reply as it is.
                // Dừng trước khi nhận state của model: câu lạc đề không được đổi điều kiện chuyến đi, và mọi items/changes kèm theo đều bị bỏ qua.
                if (output.Action is "chat" or "food_info" or "out_of_scope")
                {
                    telemetry.Record(output.Action, context.ConversationId, context.TurnId, context.AttemptId);
                    // Hiện nguyên văn câu model viết, kể cả out_of_scope: không có câu từ chối cố định và không dán lại câu hỏi cũ.
                    var social = Raw(output.Reply);
                    // Câu từ chối nhắc lại câu hỏi nên câu hỏi vẫn mở. Với câu model tự viết, người dùng đã nói sang chuyện khác: câu hỏi cũ không còn treo,
                    // nó vẫn nằm trong lịch sử model đọc và model tự quyết có hỏi lại không.
                    return new(social, turnState with { PendingQuestion = null }, null, null, output.Action);
                }
                // STEP-24: Return the new result early when output.Action is one of the listed values.
                if (output.Action is "discard_proposal" or "reset_conversation")
                {
                    if (output.Items.Length != 0 || output.Changes.Length != 0 || output.State is not null) return Misunderstood(context, turnState, output.Reply);
                    return new(Raw(output.Reply), context.State, null, null,
                        output.Action == "discard_proposal" ? "discard" : "reset");
                }
                // Ở đây không kiểm levelQuote/budgetQuote; hai bằng chứng này chỉ được kiểm trên đường gọi get_recommendation.
                // Model chỉ hỏi lại và không đề xuất state nào: chưa có gì để áp.
                // AcceptRaw áp cả điều kiện bị nới (Guard báo, AcceptRaw ghi log state_change_unstaged rồi áp luôn); cờ constraintsChangeConfirmed model gửi không được đọc.
                var titleBefore = context.State.Title;
                if (!context.ReplanAfterConfirmation && !(output.Action == "clarify" && output.State is null))
                    context.State = AcceptRaw(context, output.State);
                // A question or answer over a plan names no new plan yet: the plan keeps its title, so a trip asked about elsewhere ("đi Sài Gòn mấy ngày?",
                // a place ANGI has no data for) never renames the plan of another province.
                if (output.Action is "clarify" or "answer" && AgentIntakePolicy.HasPlan(context)) context.State = context.State with { Title = titleBefore };
                // STEP-25: When output.Action is "clarify" or "answer", check whether output.Items.Length is not 0 or output.Changes.Length is not 0 and more.
                if (output.Action is "clarify" or "answer")
                {
                    // clarify: thiếu tỉnh/ngày/ngân sách, chưa rõ món hoặc nội dung cần sửa thì hỏi lại.
                    // answer: giải thích bằng ngữ cảnh sẵn có. Cả hai không được kèm items/changes để sửa lịch.
                    // Với prompt "sửa roadmap cho tôi" mà chưa rõ sửa gì, Instructions hướng dẫn clarify;
                    // code ở đây kiểm tra hợp đồng output, không tự hiểu/chấm đúng sai ngữ nghĩa câu hỏi.
                    if (output.Items.Length != 0 || output.Changes.Length != 0)
                    {
                        // Câu hỏi/trả lời không bao giờ sửa lịch: bỏ phần món kèm theo thay vì làm hỏng cả lượt chat.
                        telemetry.Record("ignored_items", context.ConversationId, context.TurnId, context.AttemptId, new { output.Action, itemCount = output.Items.Length, changeCount = output.Changes.Length });
                        output = output with { Items = [], Changes = [] };
                    }
                    // Tên món/quán catalog chưa xác nhận (không thấy, nhiều kết quả, ngoài tỉnh) chưa phải ràng buộc: không giữ trong state,
                    // nếu không lượt sau người dùng chọn quán khác sẽ bị hỏi "xác nhận thay đổi yêu cầu món/quán".
                    if (context.CatalogNotice is not null) context.State = AgentConstraintGuard.WithoutUnsettledNames(context.State, confirmedState);
                    // Model tự hỏi về việc thiếu món hay ngân sách bằng lời của nó.
                    // Khi điều kiện ngày/bữa đổi, answer không bị ép thành đề xuất (trừ hai trường hợp ngay dưới).
                    if (output.Action == "answer" && context.State.PreferenceApplication == "future" && context.Source is { } futureSource &&
                        futureSource.Items.Any(item => AgentScopedPlanning.Fingerprint(futureSource.State, item.DayNumber, item.MealSlot) !=
                            AgentScopedPlanning.Fingerprint(context.State, item.DayNumber, item.MealSlot)))
                    {
                        var future = futureSource with { State = context.State with { PendingQuestion = null, PendingPlanningRequest = null }, Changes = [],
                            RetainedItems = futureSource.Items, Scope = new() };
                        var checkedFuture = await validator.ValidateAsync(future, futureSource, false, Routes(context), timeout.Token, context.Grants);
                        if (checkedFuture.Validation.Errors.Length > 0)
                            return new(Raw(output.Reply), context.State, null, checkedFuture.Validation);
                        return new(Raw(output.Reply),
                            future.State, checkedFuture.Snapshot with { Notes = AgentReplyBuilder.PlanNotes(checkedFuture.Snapshot with { State = future.State }) }, checkedFuture.Validation);
                    }
                    // The user took the budget the reply offered but kept the dishes ("không cần chọn lại"): the same plan is saved with the new budget,
                    // so the draft and the conversation agree and saving is not refused as "lịch chưa theo ngân sách mới" (S1).
                    if (output.Action == "answer" && context.Source is { } keptSource && confirmedState.BudgetOffer is { } offer &&
                        context.State.BudgetAmount == offer && keptSource.State.BudgetAmount != offer)
                    {
                        var kept = keptSource with { State = context.State with { PendingQuestion = null, PendingPlanningRequest = null, BudgetOffer = null }, Changes = [],
                            RetainedItems = keptSource.Items, Scope = new() };
                        var checkedKept = await validator.ValidateAsync(kept, keptSource, false, Routes(context), timeout.Token, context.Grants);
                        telemetry.Record("budget_kept_plan", context.ConversationId, context.TurnId, context.AttemptId, new { offer, checkedKept.Validation.Errors });
                        if (checkedKept.Validation.Errors.Length == 0)
                            return new(Raw(AgentReplyBuilder.FillSlots(output.Reply, checkedKept.Snapshot, keptSource)), kept.State,
                                checkedKept.Snapshot with { Notes = AgentReplyBuilder.PlanNotes(checkedKept.Snapshot with { State = kept.State }) }, checkedKept.Validation);
                    }
                    // Không ép thứ tự hỏi, không kiểm câu; chỉ điền ô {plan} bằng lịch thật.
                    var reply = Raw(output.Action == "answer" && context.Source is not null
                        ? output.Reply.Replace("{plan}", AgentReplyBuilder.Plan(context) ?? "", StringComparison.Ordinal) : output.Reply);
                    // Model đã trả lời thay vì hỏi tiếp nghĩa là câu hỏi cũ không còn mở; câu hỏi khẩu vị còn gắn với yêu cầu đang lập nên giữ.
                    context.State = context.State with { PendingQuestion = output.Action == "clarify" ? reply[..Math.Min(reply.Length, 1000)] : null };
                    // Ghi lại đang hỏi tới đâu và yêu cầu đang lập, để lượt sau backend biết thứ tự và model đọc được cả yêu cầu.
                    // Hỏi mức hay phạm vi khẩu vị khi chưa có lịch cũng là một bước lập lịch ("Lập lịch hộ tôi, tôi thích ăn cay"): ghi nhận để câu trả lời
                    // "cay vừa" ở lượt sau được hiểu là khẩu vị cho lịch, không phải cho một món gợi ý.
                    if (output.Action == "clarify" && !AgentIntakePolicy.HasPlan(context) && output.Clarification is "trip_details" or "place_scope" or "preferences" or "taste_intensity" or "taste_scope")
                    {
                        var stage = output.Clarification switch
                        {
                            "place_scope" => AgentIntakePolicy.Scope, "preferences" => AgentIntakePolicy.Preferences, "trip_details" => AgentIntakePolicy.Details,
                            // Câu hỏi khẩu vị giữ giai đoạn đang có; chưa có thì là bước sở thích khi đã đủ tỉnh và số ngày, ngược lại vẫn ở bước thông tin chuyến đi.
                            _ => context.State.PlanningIntake ?? (AgentReplyBuilder.TripDetailsQuestion(context.State) is null ? AgentIntakePolicy.Preferences : AgentIntakePolicy.Details)
                        };
                        context.State = context.State with { PlanningIntake = stage, PendingPlanningRequest = context.State.PendingPlanningRequest ?? AgentIntakePolicy.CaptureRequest(null, context.Request.Content) };
                        telemetry.Record("intake", context.ConversationId, context.TurnId, context.AttemptId, new { stage });
                    }
                    return new(reply, context.State, null, null);
                }
                // STEP-26: Update context: State, and bound a draft that names no meals to the meals the read step named.
                // create_proposal supplies a scoped selection; backend creates or updates from the owned source.
                // patch_proposal supplies explicit add/replace/remove/move operations on that source.
                // Builder kiểm tra nguồn, scope và baseProposalVersion; Validator kiểm tra catalog,
                // nguồn candidate, giá, ngân sách và tuyến. Action hợp lệ chưa có nghĩa proposal hợp lệ.
                context.State = context.State with { PendingQuestion = null, PendingPlanningRequest = null };
                // The meals the read step said this message is about bound a draft that names none, so the other meals of the plan stay as they were.
                var bounded = AgentProposalBuilder.WithReadScopes(context, output);
                if (!ReferenceEquals(bounded, output))
                {
                    telemetry.Record("read_scope_applied", context.ConversationId, context.TurnId, context.AttemptId, new { editMeals = bounded.EditMeals });
                    output = bounded;
                }
                // STEP-27: The meals the backend arranged this turn keep their arranged dish: the model's copy of suggestedDays put day 1's dishes on day 3
                // Only those meals change; the count is recorded to see how often the model's copy differs.
                if (output.Action == "create_proposal")
                {
                    var modelItems = output.Items.Length;
                    var (aligned, changedRows) = AgentProposalBuilder.AlignToArranged(context, output);
                    if (changedRows > 0)
                    {
                        telemetry.Record("arranged_alignment", context.ConversationId, context.TurnId, context.AttemptId, new { changed = changedRows, items = aligned.Length });
                        output = output with { Items = aligned };
                    }
                    // A draft the model sent with no dish, filled whole by the arrangement: its reply was written without the plan it now holds ("chưa thể
                    // cập nhật" over a plan that changed). The model words that plan in one more call, as for a repeated ranking; only a turn out of model
                    // calls takes the fixed sentence.
                    if (modelItems == 0 && changedRows > 0 && aligned.Length > 0)
                    {
                        var heldPlan = output with { Reply = context.Source is { Items.Length: > 0 } ? ArrangedUpdateReply : LongTripReply };
                        if (calls + 1 < limits.MaxLlmCalls)
                        {
                            context.DraftToWord = heldPlan;
                            context.WordingNote = context.Source is { Items.Length: > 0 } ? ArrangedUpdateWordingNote : ArrangedNewWordingNote;
                            repaired = false;
                            continue;
                        }
                        output = heldPlan;
                    }
                }
                // STEP-28: Call telemetry.Record.
                telemetry.Record("proposal_output", context.ConversationId, context.TurnId, context.AttemptId,
                    new { output.Action, output.Scope, output.BaseProposalVersion, itemCount = output.Items.Length,
                        changeCount = output.Changes.Length, sourceItemCount = context.Source?.Items.Length });
                // STEP-29: Prepare snapshot.
                AgentSnapshot snapshot;
                // STEP-30: Set snapshot.
                try { snapshot = builder.Build(context, output); }
                catch (ConflictException error) when (error.ErrorCode == "PROPOSAL_NOT_COMMITTABLE")
                {
                    // Không để backend tự ghép lịch thay model. Câu trả lời của bản nháp là template ({total}, {changes}...) chỉ được điền khi có lịch,
                    // nên trả nguyên câu đó làm người dùng thấy chỗ trống (hội thoại 236, 238). Model được sửa một lần với đúng lý do bị từ chối;
                    // vẫn hỏng thì báo lỗi có kiểm soát thay vì hiện template.
                    telemetry.Record("proposal_unusable", context.ConversationId, context.TurnId, context.AttemptId, new { output.Action, output.Scope, reason = error.Message });
                    if (!proposalRepaired && calls + 1 < limits.MaxLlmCalls)
                    {
                        context.RejectedOutput = output;
                        context.RepairFeedback = error.Message;
                        proposalRepaired = repaired = true;
                        continue;
                    }
                    // Twice a draft with no dish and a plain reply (no slot to fill): the model is saying it cannot make this plan ("lập lịch các nhà hàng
                    // michelin", where the wish fits no dish). The reply is shown and the turn keeps its starting state and plan,
                    // instead of failing with AGENT_UNAVAILABLE.
                    if (output.Items.Length == 0 && output.Changes.Length == 0 && !string.IsNullOrWhiteSpace(output.Reply) && !output.Reply.Contains('{'))
                    {
                        telemetry.Record("empty_proposal_answered", context.ConversationId, context.TurnId, context.AttemptId);
                        return new(Raw(output.Reply), turnState, null, null);
                    }
                    throw Unavailable();
                }
                if (context.RestoredMeals.Length > 0)
                    telemetry.Record("out_of_edit_meals_restored", context.ConversationId, context.TurnId, context.AttemptId, new { output.EditMeals, restored = context.RestoredMeals });
                // STEP-31: When context.Source exists and output.Changes.Any matches the filter, set context.State and set snapshot.
                // Model xóa một bữa theo yêu cầu người dùng: bữa đó được phép trống, nếu không luật đủ bữa sẽ từ chối đúng điều người dùng vừa yêu cầu.
                if (context.Source is { } removalSource && output.Changes.Any(change => change.Type == "remove"))
                {
                    context.State = AgentConstraintGuard.WithSkippedMeals(context.State, removalSource, snapshot.Items);
                    snapshot = snapshot with { State = snapshot.State with { SkippedMeals = context.State.SkippedMeals } };
                }
                // STEP-32: A meal taken out of the plan's meals this turn leaves no row from the old plan on the days arranged again, so dropping breakfast
                // does not keep the old breakfast far from the newly placed lunch and dinner.
                // Only rows kept from the source, only meals the source had and the new state no longer has; data only, never the user's words.
                var leftover = context.Source is { } before ? LeftoverRows(before, snapshot.State, snapshot.Items, context.ClusteredMaxLegKm.Keys) : [];
                if (leftover.Length > 0)
                {
                    telemetry.Record("removed_meal_rows_dropped", context.ConversationId, context.TurnId, context.AttemptId, new { rows = leftover.Select(item => item.ItemKey) });
                    snapshot = snapshot with { Items = [.. snapshot.Items.Except(leftover)] };
                }
                // STEP-33: Run validator.ValidateAsync and keep validated.
                var validated = await validator.ValidateAsync(snapshot, context.Source, false, Routes(context), timeout.Token, context.Grants, context.ReserveGrants, context.PreparedChanges?.Select(change => change.Item).OfType<AgentItem>().ToArray());
                // STEP-34: Call telemetry.Record.
                telemetry.Record("validation", context.ConversationId, context.TurnId, context.AttemptId, new { validated.Validation.Errors, validated.Validation.Warnings });
                // A broken plan shape is never shown as a draft, because it could not be saved: the model fixes it once
                // from the named items, and a second broken draft ends with the controlled error while the previous draft stays.
                if (validated.Validation.Errors.Contains(AgentProposalValidator.StructureInvalid))
                {
                    var problems = AgentProposalValidator.StructureProblems(snapshot);
                    telemetry.Record("structure_invalid", context.ConversationId, context.TurnId, context.AttemptId, new { problems, repaired = proposalRepaired });
                    if (proposalRepaired || calls + 1 >= limits.MaxLlmCalls) throw Unavailable();
                    context.RejectedOutput = output;
                    context.RepairFeedback = "Cấu trúc lịch không hợp lệ: " + string.Join(" ", problems.Length > 0 ? problems : ["số món hoặc vị trí món vượt giới hạn."]) +
                        " Sửa đúng các món này, giữ nguyên các món khác.";
                    proposalRepaired = repaired = true;
                    continue;
                }
                // A dish the model made up (not in the catalog, not issued by a tool for that day, meal and condition, outside the province or area) is never shown:
                // the model corrects the draft once from the issued candidates; one still made up after that is replaced by the best dish issued for its meal.
                // A dish kept from the plan the user already has is not made up even when it no longer fits (after an itinerary change, for example):
                // it is replaced by a dish issued for its meal this turn when there is one, and otherwise stays with a warning, so the plan never loses a meal.
                var keptDishes = (context.Source?.Items ?? []).Select(item => item.DishId).ToHashSet();
                var fabricated = validated.Validation.Errors.Where(error => AgentProposalValidator.FabricatedDish(error) is { } id && !keptDishes.Contains(id)).ToArray();
                if (fabricated.Length > 0)
                {
                    telemetry.Record("fabrication", context.ConversationId, context.TurnId, context.AttemptId, new { fabricated, repaired = proposalRepaired });
                    if (!proposalRepaired && calls + 1 < limits.MaxLlmCalls)
                    {
                        context.RejectedOutput = output;
                        context.RepairFeedback = "Các món sau không lấy từ ứng viên đã được cấp cho đúng ngày, bữa và điều kiện hiện tại: " + string.Join(" ", fabricated) +
                            " Chỉ chọn dishId có trong kết quả tool của lượt này cho đúng ngày và bữa đó; giữ nguyên các món khác.";
                        proposalRepaired = repaired = true;
                        continue;
                    }
                }
                var invented = fabricated.Select(AgentProposalValidator.FabricatedDish).OfType<int>().ToHashSet();
                // In an edit (the turn's draft is exactly the edit_plan changes) a kept dish the user did not name is never swapped: replacing one of two
                // dinner dishes swapped the other for the same new dish, twice. It stays with a warning, as below.
                var stale = context.PreparedChanges is { Count: > 0 } ? []
                    : validated.Validation.Errors.Select(AgentProposalValidator.FabricatedDish).OfType<int>().Where(keptDishes.Contains).ToHashSet();
                if (invented.Count > 0 || stale.Count > 0)
                {
                    var used = snapshot.Items.Select(item => item.DishId).ToHashSet();
                    var items = new List<AgentItem>();
                    int replaced = 0, restored = 0, dropped = 0, refreshed = 0;
                    foreach (var item in snapshot.Items)
                    {
                        var made = invented.Contains(item.DishId);
                        if (!made && !stale.Contains(item.DishId)) { items.Add(item); continue; }
                        if (AgentProposalBuilder.IssuedDish(snapshot.State, context.Grants, item.DayNumber, item.MealSlot, used) is { } pick)
                        {
                            used.Add(pick);
                            items.Add(item with { DishId = pick, SourceItemId = null, RequestId = null, Price = 0, DishName = null, RestaurantName = null, Latitude = null, Longitude = null, RankingFingerprint = null });
                            if (made) replaced++; else refreshed++;
                        }
                        // Nothing issued for that meal: an edit keeps the meal's dish from the saved plan; only a meal new to this draft is left empty.
                        else if (made && context.Source?.Items.FirstOrDefault(old => old.ItemKey == item.ItemKey) is { } previous) { items.Add(previous); restored++; }
                        else if (made) dropped++;
                        else items.Add(item);
                    }
                    if (replaced + restored + dropped + refreshed > 0)
                    {
                        snapshot = snapshot with { Items = [.. items] };
                        validated = await validator.ValidateAsync(snapshot, context.Source, false, Routes(context), timeout.Token, context.Grants, context.ReserveGrants, context.PreparedChanges?.Select(change => change.Item).OfType<AgentItem>().ToArray());
                    }
                    if (replaced + restored + dropped > 0) telemetry.Record("fabrication_replaced", context.ConversationId, context.TurnId, context.AttemptId, new { replaced, restored, dropped });
                    if (refreshed > 0) telemetry.Record("stale_replaced", context.ConversationId, context.TurnId, context.AttemptId, new { refreshed });
                }
                // Other errors (budget, repeats, meal fit, a dish kept from the plan) do not block: the draft is shown with them as warnings.
                if (validated.Validation.Errors.Length > 0)
                {
                    telemetry.Record("validation_ignored", context.ConversationId, context.TurnId, context.AttemptId, new { validated.Validation.Errors });
                    var read = validated.Snapshot.Items.GroupBy(item => item.ItemKey).ToDictionary(group => group.Key, group => group.First());
                    var merged = snapshot with { Items = snapshot.Items.Select(item => read.TryGetValue(item.ItemKey, out var known) && known.DishId == item.DishId ? known : item).ToArray() };
                    // Validator có thể dừng trước khi đọc catalog (thiếu tỉnh, câu hỏi đang chờ...): vẫn điền tên, giá, toạ độ để lịch không hiện trống.
                    var (filled, total) = await validator.ReadCatalogAsync(merged, timeout.Token);
                    // Draft is not blocked, but a total above the user's budget stays visible on the card instead of being presented as within budget.
                    var shown = validated.Validation.Errors.Contains(AgentProposalValidator.BudgetExceeded)
                        ? validated.Validation.Warnings.Append(AgentProposalValidator.BudgetExceeded).Distinct().ToArray() : validated.Validation.Warnings;
                    validated = (filled, validated.Validation with { Errors = [], Warnings = shown, TotalCost = validated.Validation.TotalCost > 0 ? validated.Validation.TotalCost : total });
                }
                // STEP-35: A day the backend arranged must not come back with a long ride or a far start the backend did not choose, such as one meal swapped
                // for a dish far away or old far meals kept over a closer refetch. The model gets the leg once, to keep suggestedDays or ask the user; a draft
                // still that long is shown with the leg on the card. A day whose arrangement itself had no closer dish is left to the model's reply (longLegs).
                var longLegs = LongLegs(validated.Snapshot.Items, context.ClusteredMaxLegKm)
                    .Concat(FarStarts(validated.Snapshot.Items, context.ClusteredStartKm, day => AgentScopedPlanning.StartPoint(context.State, day))).ToArray();
                if (longLegs.Length > 0)
                {
                    telemetry.Record("long_leg", context.ConversationId, context.TurnId, context.AttemptId, new { legs = longLegs, repaired = proposalRepaired });
                    if (!proposalRepaired && calls + 1 < limits.MaxLlmCalls)
                    {
                        context.RejectedOutput = output;
                        context.RepairFeedback = string.Join(" ", longLegs) + " suggestedDays của ngày đó gần nơi người dùng chọn và giữ các bữa gần nhau hơn. Dùng lại đúng suggestedDays cho ngày đó; " +
                            "nếu người dùng đã tự chọn món xa đó thì giữ nguyên và nói rõ khoảng cách trong reply. Giữ nguyên các món khác.";
                        proposalRepaired = repaired = true;
                        continue;
                    }
                    validated = (validated.Snapshot, validated.Validation with { Warnings = [.. validated.Validation.Warnings, .. longLegs] });
                }
                // STEP-36: Update context: PreviewOutput.
                // Mới là kết quả chuẩn bị. SendAgentMessageUseCase còn kiểm tra lease rồi mới lưu proposal;
                // chỉ writer chung của confirm/chat-save mới áp dụng proposal sau xác nhận rõ ràng.
                context.PreviewOutput = output;
                // STEP-37: Prepare reviewedState from AgentConstraintGuard.Uncovered.
                // The total of an over-budget draft is the budget the reply offers; a "có" may set exactly this amount without quoting it.
                var draftTotal = validated.Snapshot.Items.Sum(item => item.Price);
                var reviewedState = context.State with { FocusDay = null, FocusMeal = null, PlanningIntake = null,
                    BudgetOffer = context.State.BudgetAmount is { } limit && draftTotal > limit ? draftTotal : null,
                    // A whole new plan replaces the earlier plan, it does not swap its dishes out: only redoing or editing a plan adds to the replaced names.
                    ReplacedDishNames = context.NewWholePlan ? null : AgentScopedPlanning.Replaced(context.State, context.Source, validated.Snapshot),
                    SkippedMeals = AgentConstraintGuard.Uncovered(context.State.SkippedMeals ?? [], validated.Snapshot.Items),
                    DistanceSkippedMeals = AgentConstraintGuard.Uncovered(context.State.DistanceSkippedMeals ?? [], validated.Snapshot.Items) };
                // STEP-38: Return the new result.
                // Chỉ điền các ô model viết ({total}, {numDays}, {place}, {changes}); không kiểm câu, không viết nối dữ kiện.
                var reviewed = validated.Snapshot with { State = reviewedState };
                // An over-budget plan is shown by the card's budget warning; no sentence is glued onto the model's reply, which would repeat what it says.
                return new(Raw(AgentReplyBuilder.FillSlots(output.Reply, validated.Snapshot, context.Source)), reviewedState,
                    reviewed with { Notes = AgentReplyBuilder.PlanNotes(reviewed) }, validated.Validation);
            }
            // STEP-39: Throw the error from Unavailable.
            // Đã dùng hết số lần gọi cho phép mà chưa có kết quả cuối hợp lệ.
            throw Unavailable();
        }
        catch (AgentStateChangeRequiredException change)
        // STEP-40: On AgentStateChangeRequiredException, return the result of AgentConfirmationPolicy.StageChange.
        // Lưới an toàn: hai chỗ gọi AgentConstraintGuard.Accept (AcceptRaw và get_recommendation) tự bắt exception này và áp luôn thay đổi,
        // nên luồng hiện tại không tới được đây.
        { return AgentConfirmationPolicy.StageChange(confirmedState, change.Proposed, context.Source is not null || context.Roadmap is not null); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && context.DishSuggestion is not null)
        // STEP-41: On OperationCanceledException when ct.IsCancellationRequested is false and context.DishSuggestion exists, return the result of SuggestionTurnAsync.
        { return await SuggestionTurnAsync(context, context.DishSuggestion, null, turnState, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        // STEP-42: On OperationCanceledException when ct.IsCancellationRequested is false, throw AgentProviderException.
        { throw new AgentProviderException(new(AgentLlmFailureKind.TurnTimeout)); }
        // State do model đề xuất sai luật: lỗi của model, không phải của người dùng. Giữ state đầu lượt và hiện câu model đã viết.
        // STEP-43: On FluentValidation.ValidationException for a new trip, record it and return the model's last reply.
        // Người dùng vừa nêu một giá trị không hợp lệ ("145 ngày"): model đã đọc giá trị đó và tự nói giới hạn trong câu của nó.
        catch (FluentValidation.ValidationException error) when (context.CatalogProvinces is not null && AgentIntakePolicy.Eligible(context))
        {
            StateRejected(context, error, "intake_last_reply", lastReply);
            return new(Raw(lastReply), KeptAfterRejection(turnState, error), null, null);
        }
        // STEP-44: On any other FluentValidation.ValidationException, return the result of Misunderstood.
        catch (FluentValidation.ValidationException error)
        {
            StateRejected(context, error, "misunderstood", lastReply);
            return Misunderstood(context, KeptAfterRejection(turnState, error), lastReply);
        }
    }

    /// <summary>The state kept when the model's state is refused: the turn's start state, without a start date when the refused day was already past.</summary>
    private static AgentState KeptAfterRejection(AgentState turnState, FluentValidation.ValidationException error) =>
        error is AgentPastStartDateException ? turnState with { StartDate = null } : turnState;

    /// <summary>Records which state rule stopped the turn and how the turn ended; behaviour is unchanged.</summary>
    /// <remarks>Rule names and validator messages are fixed backend text, so they go to the normal log; the rejected values and the reply go to the Development trace only.</remarks>
    private void StateRejected(AgentContext context, FluentValidation.ValidationException error, string handledAs, string? lastReply)
    {
        telemetry.Record("state_rejected", context.ConversationId, context.TurnId, context.AttemptId, new
        {
            handledAs, replyEmpty = string.IsNullOrWhiteSpace(lastReply),
            errors = error.Errors.Select(item => new { property = item.PropertyName, message = item.ErrorMessage })
        });
        telemetry.Trace("state_rejected_detail", context.ConversationId, context.TurnId, context.AttemptId, new
        {
            lastReply, rejected = error.Errors.Select(item => new { property = item.PropertyName, value = item.AttemptedValue })
        });
    }

    /// <summary>Route legs are fetched per day from a paid map service for each validation; a long trip skips them in chat and the saved roadmap fetches a day's route when it is opened.</summary>
    private static bool Routes(AgentContext context) => !AgentScopedPlanning.IsLongTrip(context.State);

    private static readonly HashSet<string> QuoteFields = ["levelQuote", "budgetQuote"];

    /// <summary>The tool arguments as JSON text with every quote field removed at any depth, for comparing two calls.</summary>
    public static string WithoutQuotes(System.Text.Json.JsonElement arguments)
    {
        static System.Text.Json.Nodes.JsonNode? Strip(System.Text.Json.Nodes.JsonNode? node)
        {
            if (node is System.Text.Json.Nodes.JsonObject obj)
                foreach (var (name, value) in obj.ToArray())
                    if (QuoteFields.Contains(name)) obj.Remove(name);
                    else Strip(value);
            else if (node is System.Text.Json.Nodes.JsonArray array)
                foreach (var item in array) Strip(item);
            return node;
        }
        return Strip(System.Text.Json.Nodes.JsonNode.Parse(arguments.GetRawText()))?.ToJsonString() ?? "";
    }

    /// <summary>Characters of the turn data the model reads, the measure MaxContextCharacters limits.</summary>
    private static int ContextSize(AgentContext context) => AgentJson.Write(new { context.State, Source = AgentProposalBuilder.ForPrompt(context),
        History = context.PromptHistory, context.Request, context.Exchanges, context.RejectedOutput }).Length;

    // Số tin nhắn gần nhất luôn giữ cho model khi phải bỏ bớt lịch sử: đủ cho câu hỏi vừa hỏi và câu trả lời của người dùng.
    private const int KeptHistory = 4;

    /// <summary>
    /// Makes the turn fit the context limit with the least loss: first drops the description and tags of each candidate dish in tool results
    /// (ids, names, prices and allowed meals stay, so the model still picks correctly), then leaves the oldest chat messages out of the prompt.
    /// Nothing the user sees changes: the plan is read from the catalog and the chat history from the database.
    /// </summary>
    private void Shrink(AgentContext context)
    {
        for (var index = 0; index < context.Exchanges.Count; index++)
        {
            var exchange = context.Exchanges[index];
            context.Exchanges[index] = exchange with { Results = exchange.Results.Select(CompactCandidates).ToArray() };
        }
        var dropped = 0;
        while (ContextSize(context) > limits.MaxContextCharacters && context.History.Count - context.PromptHistorySkip > KeptHistory)
        {
            context.PromptHistorySkip++;
            dropped++;
        }
        telemetry.Record("context_shrunk", context.ConversationId, context.TurnId, context.AttemptId, new { droppedHistory = dropped, size = ContextSize(context) });
    }

    /// <summary>Removes description and tags from every object inside an "items" array of a tool result.</summary>
    private static System.Text.Json.JsonElement CompactCandidates(System.Text.Json.JsonElement result)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(result.GetRawText());
        void Walk(System.Text.Json.Nodes.JsonNode? current, bool inItems)
        {
            switch (current)
            {
                case System.Text.Json.Nodes.JsonObject obj:
                    if (inItems) { obj.Remove("description"); obj.Remove("tags"); }
                    foreach (var (key, value) in obj.ToArray()) Walk(value, key == "items");
                    break;
                case System.Text.Json.Nodes.JsonArray array:
                    foreach (var element in array) Walk(element, inItems);
                    break;
            }
        }
        Walk(node, false);
        return System.Text.Json.JsonSerializer.SerializeToElement(node);
    }

    /// <summary>
    /// A point pinned on the map already says where the user will eat, so a new plan never asks again: it gives the province and the search circle.
    /// Only a state with no province takes these, so a user who later widened the search is not narrowed again.
    /// </summary>
    private async Task UsePinnedAreaAsync(AgentContext context, CancellationToken ct)
    {
        // STEP-01: Prepare state.
        var state = context.State;
        // STEP-02: Stop here when places is missing, state.OriginMode is not "pinned", state.OriginLatitude is not { } latitude or 4 more condition(s).
        if (places is null || state.OriginMode != "pinned" || state.OriginLatitude is not { } latitude || state.OriginLongitude is not { } longitude ||
            !string.IsNullOrWhiteSpace(state.Province) || state.PendingStateChange is not null || AgentIntakePolicy.HasPlan(context)) return;
        // STEP-03: Stop here when places.AroundPointAsync() is not { } area.
        if (await places.AroundPointAsync(latitude, longitude, ct) is not { } area)
        {
            context.PinnedAreaEmpty = true;
            return;
        }
        // STEP-04: Update context: State. The model reads the circle from state.radiusKm and tells the user itself.
        context.State = state with { Province = area.Province, RadiusKm = state.RadiusKm ?? area.RadiusKm };
        // STEP-05: Call telemetry.Record.
        telemetry.Record("pinned_area", context.ConversationId, context.TurnId, context.AttemptId, new { context.State.RadiusKm });
    }

    /// <summary>
    /// Prepares a new trip's turn from what carries no language: the provinces ANGI has restaurants in, a province for shared coordinates, and the
    /// province an empty roadmap names in its title. The message itself is the model's to read.
    /// </summary>
    private async Task StartIntakeAsync(AgentContext context, CancellationToken ct)
    {
        // STEP-01: Stop here when catalog is missing or AgentIntakePolicy.Eligible(context) does not hold.
        if (catalog is null || !AgentIntakePolicy.Eligible(context)) return;
        // STEP-02: Load provinces through catalog.GetProvincesAsync.
        var provinces = context.CatalogProvinces = await catalog.GetProvincesAsync(ct);
        // STEP-03: When the turn shares coordinates, set the nearest province within reach.
        if (AgentIntakePolicy.NeedsNearby(context))
        {
            var state = context.State;
            if (await catalog.NearestProvinceAsync(state.OriginLatitude!.Value, state.OriginLongitude!.Value, AgentIntakePolicy.MaxNearbyKm, ct) is { } nearby)
                context.State = state with { Province = nearby, RadiusKm = AgentIntakePolicy.DefaultRadiusKm };
        }
        // STEP-04: A roadmap with no dishes keeps its province only in the title the create form wrote ("Khám phá ẩm thực Hà Nội"):
        // take it when the title names exactly one catalog province, so the chat does not ask what the roadmap already says.
        if (string.IsNullOrWhiteSpace(context.State.Province) && context.Roadmap is not null &&
            AgentIntakePolicy.ProvinceInTitle(context.State.Title, provinces) is { } titled)
            context.State = context.State with { Province = titled };
        // STEP-05: Update context: IntakeComplete.
        context.IntakeComplete = context.State.PlanningIntake == AgentIntakePolicy.Preferences;
    }

    /// <summary>The words of a plan the backend drafted over an existing plan from its own arrangement; the backend fills the total.</summary>
    // Câu cố định của backend cho lịch backend tự lập từ kết quả xếp hạng đã có (khi model gọi lại đúng lần xếp hạng đó thay vì lập lịch). Chỉ dùng khi
    // lượt đã hết lượt gọi model hoặc lần gọi viết câu hỏng; bình thường model tự viết câu cho lịch đó (ArrangedUpdateWordingNote).
    internal const string ArrangedUpdateReply = "Mình làm lại lịch nhé, tổng giờ khoảng {total}. Bạn xem lại, ổn thì mình chốt luôn nhé.";
    /// <summary>Same wording as the new-plan template in the system prompt; slots are filled after validation.</summary>
    // Câu cố định của backend — theo thiết kế, không phải do lỗi: lịch dài bắt model viết hàng trăm món, vượt giới hạn một lần trả lời, nên backend tự ghép
    // lịch và không gọi model thêm (tiết kiệm chi phí). Câu này giống hệt mẫu câu lịch mới trong system prompt; con số do backend điền sau khi kiểm tra.
    internal const string LongTripReply = "Lịch {numDays} ngày ở {place} xong rồi nè, tổng khoảng {total}. Bạn xem thử, ưng thì bảo mình chốt nhé!";

    /// <summary>Reply slots only a draft fills; a dish suggestion has none of them.</summary>
    private static readonly string[] PlanSlots = ["{changes}", "{total}", "{numDays}", "{place}"];

    /// <summary>The action of a turn answered by the web search alone; nothing else in the conversation changes.</summary>
    public const string WebOnly = "web_only";

    /// <summary>The opening of a turn that searched the web because ANGI has no data in the place; the web block follows it.</summary>
    public static string NoDataWebReply(string place) => place == AgentToolExecutor.CurrentPositionLabel
        ? $"ANGI chưa có quán nào trong vòng {AgentDayClustering.HardLegKm:0} km quanh {place}, mình tìm tham khảo trên web cho bạn nè:"
        : $"ANGI hiện chưa có dữ liệu món ăn ở {AgentReplyBuilder.Safe(place)}, mình tìm tham khảo trên web cho bạn nè:";

    /// <summary>The action of a turn that left an open save question unanswered; the use case keeps that question for the next turn.</summary>
    public const string SaveUnclear = "save_unclear";

    // Đưa nguyên câu model viết tới người dùng, chỉ sửa xuống dòng; không thay nội dung.
    // A model sometimes escapes its line breaks twice, and the chat then shows "\n" as text: those become real line breaks.
    private static string Raw(string? reply) => (reply ?? "").Replace("\\r\\n", "\n", StringComparison.Ordinal).Replace("\\n", "\n", StringComparison.Ordinal).Trim();

    /// <summary>The reply of an edit when no model call is left to word it; the backend fills {changes} and {total} from the draft.</summary>
    // Câu cố định của backend cho một lần sửa đã xong: chỉ dùng khi không còn lượt gọi model để viết câu, hoặc lần gọi viết câu hỏng. Câu model tự viết
    // luôn được giữ, để cả cuộc chat chỉ có một giọng.
    private const string EditReply = "Mình đã sửa lịch: {changes}. Tổng giờ khoảng {total}; bạn xem lại, ổn thì bảo mình chốt nhé!";

    /// <summary>Told to the model when edit_plan already prepared the turn's changes and it asked for more tools: write the reply for the edit only.</summary>
    internal const string EditWordingNote = "edit_plan already prepared every change of this turn, and no tool runs again this turn. Return patch_proposal and write the reply the user sees for this edit: one or two short Vietnamese sentences saying what changed. Write {changes} where the list of changes goes and {total} for the new total; the backend fills both from the draft.";

    /// <summary>Told to the model when the backend drafted the changed plan from the ranking's arrangement: write the reply only.</summary>
    internal const string ArrangedUpdateWordingNote = "The backend has redrafted the plan from the arranged picks in the ranking result above, and that draft is used as it is; no tool runs again this turn. Write only the reply the user sees for the redrafted plan: one or two short Vietnamese sentences. Write {total} for its new total; the backend fills it from the draft. Return patch_proposal with no items and no changes.";

    /// <summary>Told to the model when the backend drafted a new plan from the ranking's arrangement: write the reply only.</summary>
    internal const string ArrangedNewWordingNote = "The backend has drafted the plan from the arranged picks in the ranking result above, and that draft is used as it is; no tool runs again this turn. Write only the reply the user sees for the new plan: one or two short Vietnamese sentences. Write {numDays}, {place} and {total} where they go; the backend fills them from the draft. Return create_proposal with no items.";

    /// <summary>
    /// True when the trip has a place and a duration: nothing a trip-details question asks is still needed (a missing budget plans with none).
    /// The model's own reading of this message counts, so "2 ngày ở Hà Nội, 1 triệu" in the first message is known before the state is accepted.
    /// </summary>
    private static bool TripKnown(AgentContext context, AgentState? read)
    {
        var state = AgentContextBuilder.KeepKnown(read, context.State) ?? context.State;
        // A missing budget no longer holds the plan back: the plan is made with none and the reply invites one.
        return (KnownProvince(context, state) ?? context.ReadTrip.Province) is not null && (state.NumDays ?? context.ReadTrip.NumDays).HasValue;
    }

    /// <summary>
    /// The trip's province: the one in state, else the province of the dish suggestion just shown, which the user named ("các món cộng đồng thấy ngon ở Hà Nội",
    /// then "lập lịch 3 ngày cho tôi các món mà cộng đồng thích" plans in Hà Nội without asking the province again).
    /// </summary>
    private static string? KnownProvince(AgentContext context, AgentState state) =>
        !string.IsNullOrWhiteSpace(state.Province) ? state.Province : context.State.LastSuggestion?.Province is { Length: > 0 } shown ? shown : null;

    /// <summary>The model's read with the known province filled in when it left it out, so the forced ranking plans in that province.</summary>
    private static AgentState? WithKnownProvince(AgentContext context, AgentState? read)
    {
        if (read is null || !string.IsNullOrWhiteSpace(read.Province)) return read;
        return KnownProvince(context, AgentContextBuilder.KeepKnown(read, context.State) ?? context.State) is { } province ? read with { Province = province } : read;
    }

    /// <summary>
    /// Takes the state the model wrote: normalizes the province and a per-day budget, keeps the dish requests the backend placed and the fields it owns,
    /// and runs the state rules. A loosened constraint on an existing plan is applied as read here (no confirmation question).
    /// </summary>
    private AgentState AcceptRaw(AgentContext context, AgentState? proposed)
    {
        // A province with no restaurants on ANGI never enters the trip: the model words why, the state stays without it.
        var spelled = AgentConstraintGuard.WithDailyBudget(AgentIntakePolicy.WithCatalogProvince(AgentContextBuilder.KeepKnown(proposed, context.State), context), context.State);
        context.UnknownPlace = null;
        var placed = AgentConstraintGuard.RetainPlacements(spelled, context.PlacedRequests);
        if (placed is not null && context.DroppedMealRequests.Count > 0)
            placed = placed with { MealRequests = [.. placed.MealRequests.Where(request => !context.DroppedMealRequests.Any(dropped => AgentScopedPlanning.SameRequest(dropped, request)))] };
        try { return statePolicy.Accept(context.State, placed, context.ConstraintBaseline, context.Roadmap?.NumDays); }
        catch (AgentStateChangeRequiredException change)
        {
            telemetry.Record("state_change_unstaged", context.ConversationId, context.TurnId, context.AttemptId);
            return change.Proposed with { PendingStateChange = context.State.PendingStateChange, SourceRoadmapUpdatedAt = context.State.SourceRoadmapUpdatedAt,
                HistoryStartSequence = context.State.HistoryStartSequence, TranscriptStartSequence = context.State.TranscriptStartSequence };
        }
    }

    /// <summary>
    /// Ends a suggest_dish turn with the model's wording, its slots filled from the picked dishes. A turn where the model
    /// wrote no reply shows the fixed reply the backend built from the same dishes. The plan and state stay as the turn began.
    /// </summary>
    private async Task<AgentPreparedTurn> SuggestionTurnAsync(AgentContext context, AgentDishSuggestion suggestion, AgentOutput? output, AgentState turnState, CancellationToken ct)
    {
        // STEP-01: Prepare reply, then call telemetry.Record.
        // Câu cố định của backend — fallback khi model lỗi. Gợi ý theo nhiều bữa cũng do model viết câu (backend điền danh sách nhóm theo bữa vào {dishes}).
        // Có câu model thì backend chỉ điền các ô {name1}…; không kiểm câu. Không có câu model (provider lỗi, hết giờ hay hết lượt gọi đúng lúc viết câu, hoặc câu rỗng) thì dùng
        // câu cố định dựng từ cùng các món, để lượt đó không chỉ còn danh sách món trơn hay tin nhắn rỗng.
        // A reply written for a plan edit ("Mình thêm {changes} nhé, tổng giờ khoảng {total}") has slots only a draft fills, so with no draft the fixed reply is shown.
        var fixedReply = string.IsNullOrWhiteSpace(output?.Reply) || PlanSlots.Any(slot => output.Reply.Contains(slot, StringComparison.Ordinal));
        // A broad suggestion may carry dishes the model named from common knowledge: the backend looks them up and shows them as their own group.
        if (suggestion.Mixed)
        {
            suggestion = await tools.WithAiDishesAsync(context, suggestion, output?.AiDishes, ct);
            suggestion = suggestion with { FixedReply = AgentDishSuggestionPolicy.MixedReply(suggestion) };
        }
        var reply = fixedReply ? suggestion.FixedReply : Raw(AgentDishSuggestionPolicy.FillSlots(output!.Reply, suggestion));
        telemetry.Record("dish_suggestion", context.ConversationId, context.TurnId, context.AttemptId, new { provider = true, suggestion.Personalized, fixedReply, suggestion.Mixed });
        // STEP-02: Return the new result. The user moved on, so an earlier question no longer waits; the plan being built stays in the state and the question in the history.
        // The shown dishes are remembered past this turn, so a later "thêm món đó vào bữa tối ngày 2" or "3 món này vào bữa sáng" knows which dishes are meant.
        var offered = suggestion.Dishes.Where(dish => dish.DishId > 0).Select(dish => new AgentOfferedDish(dish.DishId, dish.Name, dish.RestaurantId, dish.Restaurant, dish.Basis, dish.Hours)).ToArray();
        // Each list shown is kept with its conditions (at most five), so a later "dựa vào các món like nhiều nhất" can name that list.
        // The model's dishes ANGI does not hold are kept beside it, so "lập lịch theo đề xuất của bạn" can say which of them cannot be planned.
        var lists = turnState.OfferedLists ?? [];
        var aiOnly = suggestion.AiOnly.Where(dish => !dish.OnAngi).ToArray();
        if (offered.Length > 0)
            lists = [.. lists, new AgentOfferedList(lists.Length == 0 ? 1 : lists.Max(list => list.Id) + 1, context.Suggested, offered, aiOnly.Length > 0 ? aiOnly : null)];
        // A trip with no province yet takes the catalog province the suggestion was located in: the user already said where they are eating.
        var province = string.IsNullOrWhiteSpace(turnState.Province) && !AgentIntakePolicy.HasPlan(context) ? context.SuggestionProvince ?? turnState.Province : turnState.Province;
        return new(reply, turnState with { Province = province, DishOffered = true, PendingQuestion = null, OfferedDishes = offered.Length > 0 ? offered : turnState.OfferedDishes,
            LastSuggestion = context.Suggested ?? turnState.LastSuggestion, OfferedLists = lists.Length > 0 ? lists.TakeLast(AgentOfferedList.MaxKept).ToArray() : null }, null, null, "chat");
    }

    /// <summary>Returns the model's own reply for output the backend cannot use; the turn state is unchanged and the user is never shown a service error for it.</summary>
    private AgentPreparedTurn Misunderstood(AgentContext context, AgentState state, string? reply)
    {
        telemetry.Record("misunderstood", context.ConversationId, context.TurnId, context.AttemptId);
        return new(Raw(reply), state, null, null);
    }

    /// <summary>Creates a controlled limit/contract error without replacing the last ready proposal.</summary>
    // Câu cố định của backend — fallback khi model lỗi: chỉ dùng sau khi model đã được yêu cầu sửa mà vẫn trả sai khuôn hoặc câu rỗng, hoặc khi vượt giới hạn
    // số vòng tool / kích thước context. Đây là thông báo lỗi, không phải câu trả lời thay model.
    // Các nguyên nhân ở đây (hết vòng tool, output sai hợp đồng, context quá lớn) lặp lại nếu gửi lại y nguyên,
    // nên không mời "thử lại"; lỗi provider tạm thời đi qua AgentProviderException với thông báo riêng.
    private static ServiceUnavailableException Unavailable() => new("AGENT_UNAVAILABLE",
        "Mình chưa xử lý xong yêu cầu này. Bạn thử nói rõ hơn hoặc điều chỉnh ngày, bữa, món, ngân sách hay khẩu vị giúp mình nhé.");

    /// <summary>
    /// Rows kept from the source plan for a meal the source had and the new state no longer lists, on days the backend arranged again this turn.
    /// </summary>
    public static AgentItem[] LeftoverRows(AgentSnapshot source, AgentState state, IReadOnlyList<AgentItem> items, IReadOnlyCollection<short> arrangedDays)
    {
        if (state.MealSlots.Length == 0 || arrangedDays.Count == 0) return [];
        var removed = source.State.MealSlots.Where(meal => !state.MealSlots.Contains(meal)).ToHashSet();
        return items.Where(item => removed.Contains(item.MealSlot) && arrangedDays.Contains(item.DayNumber) &&
            source.Items.Any(old => old.ItemKey == item.ItemKey && old.DishId == item.DishId)).ToArray();
    }

    /// <summary>
    /// Days the backend arranged this turn near the place named for them whose draft starts far from it, because the draft kept an old meal instead of the
    /// refetched one. Far means beyond <see cref="AgentPlaceResolver.WideRadiusKm"/> and farther than the arrangement.
    /// </summary>
    public static string[] FarStarts(IReadOnlyList<AgentItem> items, IReadOnlyDictionary<short, double> arranged, Func<short, (double Latitude, double Longitude)?> start) =>
        items.Where(item => arranged.ContainsKey(item.DayNumber) && item.Latitude.HasValue && item.Longitude.HasValue).GroupBy(item => item.DayNumber).OrderBy(day => day.Key)
            .SelectMany(day =>
            {
                if (start(day.Key) is not { } place) return [];
                var first = day.OrderBy(item => Array.IndexOf(ANGI.Application.UseCases.Validators.Agent.AgentStateValidator.Meals, item.MealSlot)).ThenBy(item => item.SortOrder).First();
                var km = AgentDayClustering.Km(place.Latitude, place.Longitude, (double)first.Latitude!.Value, (double)first.Longitude!.Value);
                return km > Math.Max((double)AgentPlaceResolver.WideRadiusKm, arranged[day.Key] + 1)
                    ? [$"Ngày {day.Key}: {AgentReplyBuilder.Meal(first.MealSlot)} ({first.DishName ?? $"món {first.DishId}"}) cách nơi người dùng chọn khoảng {km:0} km, trong khi suggestedDays bắt đầu cách {arranged[day.Key]:0} km."]
                    : Array.Empty<string>();
            }).ToArray();

    /// <summary>
    /// Legs longer than <see cref="AgentDayClustering.LongLegKm"/> on days the backend arranged this turn whose own arrangement was shorter, one sentence each.
    /// Reads catalog coordinates only.
    /// </summary>
    public static string[] LongLegs(IReadOnlyList<AgentItem> items, IReadOnlyDictionary<short, double> arranged) =>
        items.Where(item => arranged.ContainsKey(item.DayNumber) && item.Latitude.HasValue && item.Longitude.HasValue).GroupBy(item => item.DayNumber).OrderBy(day => day.Key)
            .SelectMany(day =>
            {
                var ordered = day.OrderBy(item => Array.IndexOf(ANGI.Application.UseCases.Validators.Agent.AgentStateValidator.Meals, item.MealSlot)).ThenBy(item => item.SortOrder).ToArray();
                var limit = Math.Max(AgentDayClustering.LongLegKm, arranged[day.Key]);
                return ordered.Zip(ordered.Skip(1)).Select(pair => (pair.First, pair.Second, Km: AgentDayClustering.RoadKm((double)pair.First.Latitude!.Value, (double)pair.First.Longitude!.Value,
                        (double)pair.Second.Latitude!.Value, (double)pair.Second.Longitude!.Value)))
                    .Where(leg => leg.Km > limit)
                    .Select(leg => $"Ngày {day.Key}: từ {AgentReplyBuilder.Meal(leg.First.MealSlot)} ({leg.First.DishName ?? $"món {leg.First.DishId}"}) tới " +
                        $"{AgentReplyBuilder.Meal(leg.Second.MealSlot)} ({leg.Second.DishName ?? $"món {leg.Second.DishId}"}) cách khoảng {leg.Km:0} km.");
            }).ToArray();
}

/// <summary>Prepared turn data that must pass lease fencing before persistence.</summary>
public sealed record AgentPreparedTurn(string Reply, AgentState State, AgentSnapshot? Snapshot, AgentValidation? Validation,
    string? Action = null, AgentCommitPreparation? Commit = null, AgentAnswer? Answer = null);
