using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ANGI.Application.Common.Interfaces.Services.Agent;
using ANGI.Application.Common.Models.Agent;
using ANGI.Infrastructure.Services.Ai;
using Microsoft.Extensions.Options;

namespace ANGI.Infrastructure.Services.Agent;

/// <summary>Sends the prompt AgentPromptBuilder built for one step to the provider (strict Chat Completions function calls and JSON output) and maps the answer to Application-owned contracts.</summary>
public sealed class OpenAiAgentLlmService(HttpClient http, IOptions<AiSettings> settings, AgentLimits limits, TimeProvider clock) : IAgentLlmService
{
    // The rules, the choice of rules per step and the message list live in AgentPromptBuilder; this class sends them and checks the answer.
    private readonly AgentPromptBuilder prompts = new(limits, clock);

    /// <summary>Calls the configured provider once, preserving tool call IDs and rejecting malformed or truncated output; the step carries how many input tokens came from the prompt cache.</summary>
    public async Task<AgentLlmStep?> RunAsync(AgentContext context, bool repair, CancellationToken ct)
    {
        var cached = new StrongBox<int?>();
        var step = await SendAsync(context, repair, cached, ct);
        return step is null ? null : step with { CachedTokens = cached.Value };
    }

    private async Task<AgentLlmStep?> SendAsync(AgentContext context, bool repair, StrongBox<int?> cached, CancellationToken ct)
    {
        // STEP-01: Return the result of AgentLlmStep.Failed early when settings.Value.ApiKey is blank, settings.Value.Model is blank or http.BaseAddress is missing.
        // settings là IOptions<AiSettings>, được AiModule bind từ section "Ai" của cấu hình backend.
        // ApiKey tương ứng Ai:ApiKey (biến môi trường Ai__ApiKey); Model/BaseUrl dùng cùng section.
        // Thiếu cấu hình là lỗi vận hành; không gọi provider và không yêu cầu model sửa schema.
        if (string.IsNullOrWhiteSpace(settings.Value.ApiKey) || string.IsNullOrWhiteSpace(settings.Value.Model) || http.BaseAddress is null)
            return AgentLlmStep.Failed(AgentLlmFailureKind.Configuration);
        // STEP-02: Prepare httpStatus and tokens.
        int? httpStatus = null;
        int? tokens = null;
        try
        {
            // STEP-03: Prepare request as HttpRequestMessage.
            // Body chỉ chứa model, instructions, context và schema; API key không nằm trong prompt/JSON.
            using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions")
            {
                Content = JsonContent.Create(BuildBody(context, repair), options: AgentJson.Options)
            };
            // STEP-04: Update request.Headers: Authorization.
            // ĐÂY LÀ NƠI TRUYỀN API KEY LLM: header HTTP Authorization: Bearer <Ai:ApiKey>.
            // Đây là key của project OpenAI, khác với JWT của Traveler gọi Web API.
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Value.ApiKey);
            // STEP-05: Call http.SendAsync and keep response.
            // AgentOrchestrator gọi method này gián tiếp qua interface IAgentLlmService.
            using var response = await http.SendAsync(request, ct);
            // STEP-06: Set httpStatus.
            httpStatus = (int)response.StatusCode;
            // STEP-07: When response.IsSuccessStatusCode is false, run the branch below.
            if (!response.IsSuccessStatusCode)
            {
                // STEP-08: Prepare status and kind, then call FailureMetadataAsync and keep (code, reason, retry).
                var status = (int)response.StatusCode;
                var kind = status switch
                {
                    401 or 403 => AgentLlmFailureKind.Authentication,
                    408 or 504 => AgentLlmFailureKind.Timeout,
                    429 => AgentLlmFailureKind.RateLimited,
                    >= 500 => AgentLlmFailureKind.ProviderUnavailable,
                    _ => AgentLlmFailureKind.RejectedRequest
                };
                var (code, reason, retry) = await FailureMetadataAsync(response, ct);
                // STEP-09: When reason is "budget_control", set kind.
                if (reason == "budget_control") kind = AgentLlmFailureKind.Configuration;
                // STEP-10: Return the new result.
                return new([], null, Failure: new(kind, status, RetryDelay(response) ?? retry, code, reason));
            }
            // STEP-11: Prepare document through JsonDocument.Parse, root and choices through root.GetProperty.
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = document.RootElement;
            var choices = root.GetProperty("choices");
            // STEP-12: Return the result of AgentLlmStep.Failed early when choices.ValueKind is not JsonValueKind.Array or choices.GetArrayLength() is 0.
            if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                return AgentLlmStep.Failed(AgentLlmFailureKind.InvalidResponse, (int)response.StatusCode);
            // STEP-13: Prepare choice, finish through choice.GetProperty().GetString and message through choice.GetProperty.
            var choice = choices[0];
            var finish = choice.GetProperty("finish_reason").GetString();
            var message = choice.GetProperty("message");
            // STEP-14: Set tokens.
            tokens = root.TryGetProperty("usage", out var usage) && usage.TryGetProperty("total_tokens", out var total) ? total.GetInt32() : null;
            // Chat Completions báo phần input đọc từ prompt cache ở usage.prompt_tokens_details.cached_tokens; dùng để đo tỉ lệ trúng cache.
            cached.Value = usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty("prompt_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object &&
                details.TryGetProperty("cached_tokens", out var hit) && hit.ValueKind == JsonValueKind.Number ? hit.GetInt32() : null;
            // STEP-15: Return the result of AgentLlmStep.Failed early when (message.TryGetProperty(...) holds and refusal.ValueKind is not JsonValueKind.Null) or finish is "content_filter".
            if (message.TryGetProperty("refusal", out var refusal) && refusal.ValueKind != JsonValueKind.Null || finish == "content_filter")
                return AgentLlmStep.Failed(AgentLlmFailureKind.Refused, (int)response.StatusCode, tokens: tokens);
            // STEP-16: Return the result of AgentLlmStep.Failed early when finish is "length".
            if (finish == "length") return AgentLlmStep.Failed(AgentLlmFailureKind.Truncated, (int)response.StatusCode, tokens: tokens);
            // STEP-17: Return the result of AgentLlmStep.Failed early when finish is not ("stop" or "tool_calls").
            if (finish is not ("stop" or "tool_calls")) return AgentLlmStep.Failed(AgentLlmFailureKind.InvalidResponse, (int)response.StatusCode, tokens: tokens);
            // STEP-18: When finish is "tool_calls", message.TryGetProperty(...) holds, calls.ValueKind is JsonValueKind.Array and 1 more condition(s), run the branch below.
            if (finish == "tool_calls" && message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array && calls.GetArrayLength() > 0)
            {
                // STEP-19: Return the result of InvalidSchema early when calls.GetArrayLength() > limits.MaxToolCalls.
                // Model đang xin dữ liệu: trả tool calls cho Orchestrator, chưa tự thực thi tool trong adapter.
                if (calls.GetArrayLength() > limits.MaxToolCalls) return InvalidSchema(tokens, "tool_call_count");
                // STEP-20: Prepare tools as List<AgentToolCall>.
                var tools = new List<AgentToolCall>();
                // STEP-21: Go through each call in calls.EnumerateArray().
                foreach (var call in calls.EnumerateArray())
                {
                    // STEP-22: Return the result of InvalidSchema early when call.GetProperty().GetString() is not "function".
                    if (call.GetProperty("type").GetString() != "function") return InvalidSchema(tokens, "tool_type");
                    // STEP-23: Prepare function through call.GetProperty, name from function.GetProperty and arguments through ParseModelJson.
                    var function = call.GetProperty("function");
                    var name = function.GetProperty("name").GetString()!;
                    using var arguments = ParseModelJson(function.GetProperty("arguments").GetString());
                    // STEP-24: Return the result of InvalidSchema early when AgentLlmSchema.Tools has no entry for name.
                    if (!AgentLlmSchema.Tools.TryGetValue(name, out var schema)) return InvalidSchema(tokens, "tool_name");
                    // STEP-25: Return the result of InvalidSchema early when arguments is missing.
                    if (arguments is null) return InvalidSchema(tokens, $"tool_json:{name}");
                    // STEP-26: Return the result of InvalidSchema early when AgentLlmSchema.FindMismatch() exists.
                    if (AgentLlmSchema.FindMismatch(arguments.RootElement, schema) is { } argumentPath)
                        return InvalidSchema(tokens, $"tool_args:{name}:{argumentPath}");
                    // STEP-27: Add the built entry to tools.
                    tools.Add(new(call.GetProperty("id").GetString()!, name, arguments.RootElement.Clone())
                    {
                        ProviderExtraContent = call.TryGetProperty("extra_content", out var extra) && extra.ValueKind == JsonValueKind.Object
                            ? extra.Clone() : null
                    });
                }
                // STEP-28: Return the new result.
                return new(tools.ToArray(), null, tokens);
            }
            // STEP-29: Return the result of InvalidSchema early when message.TryGetProperty(...) holds, unexpected.ValueKind is JsonValueKind.Array and unexpected.GetArrayLength() > 0.
            if (message.TryGetProperty("tool_calls", out var unexpected) && unexpected.ValueKind == JsonValueKind.Array && unexpected.GetArrayLength() > 0)
                return InvalidSchema(tokens, $"tool_calls_with_finish:{(finish == "stop" ? "stop" : "other")}");
            // STEP-30: Prepare content through message.GetProperty().GetString.
            var content = message.GetProperty("content").GetString();
            // STEP-31: Return the result of AgentLlmStep.Failed early when content is blank.
            if (string.IsNullOrWhiteSpace(content)) return AgentLlmStep.Failed(AgentLlmFailureKind.InvalidResponse, (int)response.StatusCode, tokens: tokens);
            // STEP-32: Prepare output through ParseModelJson.
            using var output = ParseModelJson(content);
            // STEP-33: Return the result of InvalidSchema early when output is missing.
            // Kiểm tra lại strict schema ở backend trước khi deserialize action.
            // Schema hợp lệ chỉ chứng minh đúng cấu trúc, không chứng minh model hiểu đúng ý người dùng.
            if (output is null) return InvalidSchema(tokens, "output_json") with { RawContent = content };
            // STEP-34: Return the result of InvalidSchema early when AgentLlmSchema.FindMismatch() exists.
            if (AgentLlmSchema.FindMismatch(output.RootElement, AgentLlmSchema.Output) is { } outputPath)
                return InvalidSchema(tokens, $"output:{outputPath}") with { RawContent = content };
            // STEP-35: Return the new result.
            return new([], AgentJson.Read<AgentOutput>(content), tokens);
        }
        // STEP-36: On OperationCanceledException when ct.IsCancellationRequested is true, rethrow the caught exception.
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        // STEP-37: On OperationCanceledException, return the result of AgentLlmStep.Failed.
        catch (OperationCanceledException) { return AgentLlmStep.Failed(AgentLlmFailureKind.Timeout, httpStatus, tokens: tokens); }
        // STEP-38: On Exception when error is one of the listed values, return the result of AgentLlmStep.Failed.
        catch (Exception error) when (error is HttpRequestException or IOException) { return AgentLlmStep.Failed(AgentLlmFailureKind.Network, httpStatus, tokens: tokens); }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException or OverflowException or FormatException)
        // STEP-39: On Exception when error is one of the listed values, return the result of AgentLlmStep.Failed.
        { return AgentLlmStep.Failed(AgentLlmFailureKind.InvalidResponse, httpStatus, tokens: tokens); }
    }

    /// <summary>Returns a repairable failure with a schema-path reason; prompts and model values are never included.</summary>
    // Path length is bounded by schema depth and masked field names, so the reason needs no truncation.
    private static AgentLlmStep InvalidSchema(int? tokens, string reason) =>
        new([], null, tokens, new(AgentLlmFailureKind.InvalidSchema, 200, Reason: reason));

    /// <summary>Classifies provider errors into fixed labels; raw messages, prompts and credentials are never logged.</summary>
    private static async Task<(string? Code, string? Reason, int? Retry)> FailureMetadataAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (body.Length > 16384) return (null, null, null);
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            // Gemini's compatibility endpoint also wraps HTTP failures in a one-element JSON array.
            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0) root = root[0];
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object) return (null, null, null);
            var code = error.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String ? status.GetString() :
                error.TryGetProperty("code", out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
            // Hard limit chi tiêu của project/organization OpenAI chỉ mở lại khi quản trị viên nâng hạn mức hoặc sang kỳ mới:
            // không thử lại, báo người dùng "liên hệ quản trị viên" thay vì coi như rate limit tạm thời.
            if (code is "project_spend_limit_exceeded" or "organization_spend_limit_exceeded")
                return ("budget_control", "budget_control", null);
            if (code is not ("UNAVAILABLE" or "RESOURCE_EXHAUSTED" or "INTERNAL" or "INVALID_ARGUMENT" or "PERMISSION_DENIED" or
                "UNAUTHENTICATED" or "NOT_FOUND" or "DEADLINE_EXCEEDED" or "insufficient_quota" or "rate_limit_exceeded")) code = null;
            var message = error.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() ?? "" : "";
            string? reason = message.Contains("high demand", StringComparison.OrdinalIgnoreCase) || message.Contains("overload", StringComparison.OrdinalIgnoreCase)
                ? "high_demand" : code == "insufficient_quota" ? "quota_exhausted" :
                body.Contains("PerDay", StringComparison.OrdinalIgnoreCase) ? "daily_quota_exceeded" :
                body.Contains("PerMinute", StringComparison.OrdinalIgnoreCase) ? "rate_limit" :
                message.Contains("quota", StringComparison.OrdinalIgnoreCase) ? "quota_exceeded" :
                code is "RESOURCE_EXHAUSTED" or "rate_limit_exceeded" ? "rate_limit" : null;
            int? retry = null;
            if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
                foreach (var detail in details.EnumerateArray())
                    if (detail.ValueKind == JsonValueKind.Object && detail.TryGetProperty("retryDelay", out var delay) && delay.ValueKind == JsonValueKind.String &&
                        double.TryParse(delay.GetString()?.TrimEnd('s'), System.Globalization.NumberStyles.AllowDecimalPoint,
                            System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and <= 86400)
                        retry = (int)Math.Ceiling(seconds);
            return (code, reason, retry);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return (null, null, null); }
    }

    /// <summary>Separates malformed model JSON from an invalid transport-level provider envelope.</summary>
    private static JsonDocument? ParseModelJson(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try { return JsonDocument.Parse(value); }
        catch (JsonException) { return null; }
    }

    /// <summary>Reads a bounded numeric retry delay without persisting or returning an upstream error body.</summary>
    private int? RetryDelay(HttpResponseMessage response)
    {
        try
        {
            var retry = response.Headers.RetryAfter;
            var seconds = retry?.Delta?.TotalSeconds ?? (retry?.Date - clock.GetUtcNow())?.TotalSeconds;
            return seconds is > 0 ? (int)Math.Min(int.MaxValue, Math.Ceiling(seconds.Value)) : null;
        }
        catch (FormatException) { return null; }
    }

    /// <summary>Adds the model, the strict output schema, the tools of the step and the cache key to the messages AgentPromptBuilder built.</summary>
    private object BuildBody(AgentContext context, bool repair)
    {
        // STEP-01: Build the rules and messages of this step.
        var prompt = prompts.Build(context, repair);
        var (rules, messages, toolsExhausted) = (prompt.Rules, prompt.Messages, prompt.ToolsExhausted);
        // STEP-02: Prepare body as Dictionary<string, object?>.
        // Strict tools và response_format giới hạn các tham số và action trong allowlist.
        // Không đưa key vào body; key chỉ được gắn vào HTTP header trong RunAsync phía trên.
        var body = new Dictionary<string, object?>
        {
            ["model"] = settings.Value.Model, ["messages"] = messages,
            ["max_completion_tokens"] = limits.MaxOutputTokens,
            ["response_format"] = new { type = "json_schema", json_schema = new { name = "angi_agent_turn", strict = true, schema = AgentLlmSchema.Output } },
            // Các request cùng luật và cùng bộ tool có chung phần đầu; cùng key giúp OpenAI đưa chúng tới cùng một cache. Mỗi key nên dưới khoảng 15 request/phút.
            ["prompt_cache_key"] = CacheKey(context, rules)
        };
        // Bước đọc không có tool. Bước theo yêu cầu chỉ có đúng một tool và buộc phải gọi.
        if (context.Phase != AgentTurnPhase.Read)
        {
            body["parallel_tool_calls"] = false;
            body["tool_choice"] = context.Phase == AgentTurnPhase.Forced ? new { type = "function", function = new { name = context.ForcedTool } } : toolsExhausted ? "none" : "auto";
            body["tools"] = AgentLlmSchema.Tools.Where(pair => context.Phase != AgentTurnPhase.Forced || pair.Key == context.ForcedTool).Select(pair => new { type = "function", function = new
                { name = pair.Key, description = $"Read-only ANGI {pair.Key}; backend validates ownership, source and scope.", strict = true, parameters = pair.Value } });
        }
        // STEP-03: When settings.Value.Model is "gpt-6-luna", set body["reasoning_effort"], with further cases after it.
        // GPT-6 Luna only supports Chat Completions function calling with reasoning disabled.
        // Enforce this even when an older deployment still configures low effort.
        // The read step sends no tools, so a configured ReadReasoningEffort applies to it on any model.
        if (context.Phase == AgentTurnPhase.Read && limits.ReadReasoningEffort is { } readEffort) body["reasoning_effort"] = readEffort;
        else if (settings.Value.Model == "gpt-6-luna") body["reasoning_effort"] = "none";
        else if (limits.ReasoningEffort is { } effort) body["reasoning_effort"] = effort;
        // STEP-04: Return body.
        return body;
    }

    /// <summary>
    /// Names the cacheable prefix of a request: the step (which decides the tools sent) and a short hash of the rules, so requests share a key exactly when
    /// their prefix can match, and a changed prompt starts a new key. The user is not part of it, because every user's prefix is the same.
    /// </summary>
    internal static string CacheKey(AgentContext context, string rules)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rules)))[..12].ToLowerInvariant();
        return $"angi-agent-{context.Phase.ToString().ToLowerInvariant()}-{(context.Phase == AgentTurnPhase.Forced ? context.ForcedTool : "all")}-{hash}";
    }
}
