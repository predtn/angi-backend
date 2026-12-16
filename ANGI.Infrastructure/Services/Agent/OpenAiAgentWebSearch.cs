using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ANGI.Application.Common.Interfaces.Services.Agent;
using ANGI.Application.Common.Models.Agent;
using ANGI.Infrastructure.Services.Ai;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace ANGI.Infrastructure.Services.Agent;

/// <summary>
/// One bounded web search on the OpenAI Responses API (tool web_search) for a chat turn. The caps are the same whatever the user asks:
/// max_tool_calls <see cref="AgentLimits.WebSearchMaxToolCalls"/> (the provider may report a few more web_search_call items), at most
/// <see cref="AgentWebRequest.MaxDays"/> days of three meals for a schedule or <see cref="AgentWebRequest.MaxPlaces"/> places otherwise, a timeout of <see cref="AgentLimits.WebSearchSeconds"/> seconds (a cap, not the usual length), and
/// <see cref="AgentLimits.WebSearchesPerDay"/> searches per user per day, counted in memory, so a backend restart resets the count.
/// Prices are never asked: an unbounded search spends most of its calls chasing them, and the caps keep time and cost bounded.
/// Whether the message asks for a schedule is the provider model's reading; the backend only enforces the caps and writes the day and meal headings.
/// A call that comes back with nothing to read (no final message, or a provider error 429/5xx) is sent once more when at least
/// <see cref="RetryMinSecondsLeft"/> seconds of the timeout are left, since such a call can end with searches started and none finished while the same
/// request works the next time. Both calls count as one of the user's daily searches.
/// </summary>
public sealed class OpenAiAgentWebSearch(HttpClient http, IOptions<AiSettings> settings, IMemoryCache cache, AgentLimits limits) : IAgentWebSearch
{
    private const string Rules = """
        Bạn tìm chỗ ăn ở Việt Nam trên web cho ANGI, một ứng dụng lên lịch ăn uống. Đọc yêu cầu tìm kiếm (và "Nơi đang nói tới" nếu có), rồi trả về các địa điểm ăn uống có thật, hợp với tin nhắn.
        Quy tắc:
        - Tin nhắn xin lịch ăn (lập lịch, lên lịch, food tour, ăn gì trong N ngày): xếp theo ngày, mỗi ngày bữa sáng (breakfast), trưa (lunch), tối (dinner), mỗi bữa đúng một địa điểm hợp bữa đó (sáng là món ăn sáng). Số ngày là số ngày tin nhắn nói, không nói thì lấy "Số ngày chuyến đi", không có cả hai thì 1 ngày; tối đa 3 ngày. Ghi day (1, 2, 3) và meal cho từng địa điểm. Mỗi quán chỉ xuất hiện một lần trong cả lịch; cần thêm quán thì tìm thêm trong trang đã mở. Các bữa cùng ngày nên gần nhau.
        - Tin nhắn khác (gợi ý chỗ ăn, món ngon): tối đa 5 địa điểm, day và meal đều null.
        - Tìm ít lần nhất có thể, mỗi lần tìm lấy được nhiều quán. Không tìm giá.
        - Chỉ ghi địa điểm thấy trên trang web đã tìm; không bịa. url là trang bạn thấy địa điểm đó.
        - name: tên quán; dish: món nên ăn ở đó; address: địa chỉ như trang web ghi (null nếu không có); why: lý do, tối đa 12 chữ.
        - note: một câu tiếng Việt chỉ khi tin nhắn xin nhiều hơn mức trên (ví dụ lịch 5 ngày: "Đây là gợi ý 3 ngày đầu để tham khảo, lịch đầy đủ do ANGI lập."); còn lại null.
        - Viết tiếng Việt.
        """;

    private static readonly object Text = new { type = "string" };
    private static readonly object OptionalText = new { anyOf = new object[] { new { type = "string" }, new { type = "null" } } };
    private static readonly object OptionalDay = new { anyOf = new object[] { new { type = "integer" }, new { type = "null" } } };
    private static readonly object OptionalMeal = new { anyOf = new object[] { new { type = "string", @enum = AgentWebRequest.Meals }, new { type = "null" } } };

    private static readonly object Schema = new
    {
        type = "object", additionalProperties = false, required = new[] { "places", "note" },
        properties = new
        {
            places = new
            {
                type = "array",
                items = new
                {
                    type = "object", additionalProperties = false, required = new[] { "name", "dish", "address", "url", "why", "day", "meal" },
                    properties = new { name = Text, dish = Text, address = OptionalText, url = OptionalText, why = OptionalText, day = OptionalDay, meal = OptionalMeal }
                }
            },
            note = OptionalText
        }
    };

    /// <inheritdoc />
    /// <summary>The time a second call needs: normal calls took 9–18 s, the slowest that worked 38 s.</summary>
    internal const int RetryMinSecondsLeft = 40;

    /// <inheritdoc />
    public bool HasSearchLeft(int userId) => Configured && (cache.TryGetValue(DayKey(userId), out int used) ? used : 0) < limits.WebSearchesPerDay;

    private bool Configured => !string.IsNullOrWhiteSpace(settings.Value.ApiKey) && !string.IsNullOrWhiteSpace(settings.Value.Model) && http.BaseAddress is not null;

    // The day is Vietnam's day: the count starts again at midnight for the user.
    private static string DayKey(int userId) => $"agent-web:{userId}:{DateTime.UtcNow.AddHours(7):yyyy-MM-dd}";

    public async Task<AgentWebResult> SearchAsync(AgentWebRequest request, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        if (!Configured) return AgentWebResult.Failed(0);
        var key = DayKey(request.UserId);
        var used = cache.GetOrCreate(key, entry => { entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(26); return 0; });
        if (used >= limits.WebSearchesPerDay) return new("limit", [], null, 0, 0, 0, 0, 0, used, limits.WebSearchesPerDay);
        cache.Set(key, used + 1, TimeSpan.FromHours(26));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(limits.WebSearchSeconds));
        var first = await CallAsync(request, used + 1, clock, timeout.Token, ct);
        if (first.Status != "failed" || first.Trace is not { } failure || failure.Error is not null && failure.HttpStatus is null ||
            failure.HttpStatus is { } code && code != 429 && code < 500 || limits.WebSearchSeconds - clock.Elapsed.TotalSeconds < RetryMinSecondsLeft)
            return first;
        var second = await CallAsync(request, used + 1, clock, timeout.Token, ct);
        // The usage of both calls is reported, so the logged cost of the turn stays true.
        return second with { Searches = second.Searches + first.Searches, InputTokens = second.InputTokens + first.InputTokens,
            CachedTokens = second.CachedTokens + first.CachedTokens, OutputTokens = second.OutputTokens + first.OutputTokens,
            Trace = (second.Trace ?? new AgentWebTrace()) with { Retried = true, FirstTry = Summary(failure) } };
    }

    /// <summary>The first try's failure in a few words for the logs: "incomplete/no message, search:searching=24" or "http 503".</summary>
    private static string Summary(AgentWebTrace failure) => failure.HttpStatus is { } code ? $"http {code}" :
        $"{failure.ProviderStatus ?? "none"}{(failure.IncompleteReason is { } reason ? $" ({reason})" : "")}/{(failure.HasMessage ? "message" : "no message")}, " +
        string.Join(", ", (failure.Actions ?? []).Select(action => $"{action.Key}={action.Value}"));

    /// <summary>One provider call within the turn's web timeout; never throws for provider problems.</summary>
    private async Task<AgentWebResult> CallAsync(AgentWebRequest request, int usedToday, Stopwatch clock, CancellationToken timeout, CancellationToken ct)
    {
        try
        {
            var body = new Dictionary<string, object?>
            {
                ["model"] = settings.Value.Model,
                ["instructions"] = Rules,
                // The Agent sends only the query, which already states the place and any days (Place null), so the input is that query as is;
                // NumDays then only caps the days kept.
                ["input"] = request.Place is null ? request.Message.Trim()
                    : $"Tin nhắn: {request.Message.Trim()}\nNơi đang nói tới: {request.Place ?? "chưa rõ, đọc trong tin nhắn"}" +
                    (request.NumDays is { } days ? $"\nSố ngày chuyến đi: {days}" : ""),
                ["tools"] = new object[] { new { type = "web_search", search_context_size = "low", user_location = new { type = "approximate", country = "VN" } } },
                ["max_tool_calls"] = limits.WebSearchMaxToolCalls,
                ["max_output_tokens"] = limits.WebSearchMaxOutputTokens,
                ["text"] = new { format = new { type = "json_schema", name = "angi_web_places", strict = true, schema = Schema } }
            };
            if (settings.Value.Model == "gpt-6-luna") body["reasoning"] = new { effort = "none" };
            using var message = new HttpRequestMessage(HttpMethod.Post, "responses") { Content = JsonContent.Create(body) };
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Value.ApiKey);
            using var response = await http.SendAsync(message, timeout);
            if (!response.IsSuccessStatusCode) return AgentWebResult.Failed(clock.ElapsedMilliseconds, new AgentWebTrace(HttpStatus: (int)response.StatusCode));
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout));
            return Read(document.RootElement, clock.ElapsedMilliseconds, usedToday, request.NumDays);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException
            or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return AgentWebResult.Failed(clock.ElapsedMilliseconds, new AgentWebTrace(Error: exception.GetType().Name));
        }
    }

    /// <summary>Reads the places, the number of searches and the token usage from a Responses API answer; a cut-off answer keeps what parsed.</summary>
    /// <param name="numDays">The trip's days when known: a schedule keeps no day past them.</param>
    public AgentWebResult Read(JsonElement root, long elapsedMs, int usedToday, short? numDays = null)
    {
        var output = root.TryGetProperty("output", out var items) && items.ValueKind == JsonValueKind.Array ? items.EnumerateArray().ToArray() : [];
        var searches = output.Count(item => item.TryGetProperty("type", out var type) && type.GetString() == "web_search_call");
        var text = output.Where(item => item.TryGetProperty("type", out var type) && type.GetString() == "message")
            .SelectMany(item => item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array ? content.EnumerateArray() : Enumerable.Empty<JsonElement>())
            .Where(part => part.TryGetProperty("type", out var type) && type.GetString() == "output_text" && part.TryGetProperty("text", out _))
            .Select(part => part.GetProperty("text").GetString()).LastOrDefault(value => !string.IsNullOrWhiteSpace(value));
        int Usage(string name, string? detail = null)
        {
            if (!root.TryGetProperty("usage", out var usage)) return 0;
            if (detail is null) return usage.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : 0;
            return usage.TryGetProperty(name, out var details) && details.ValueKind == JsonValueKind.Object && details.TryGetProperty(detail, out var inner) && inner.TryGetInt32(out var count) ? count : 0;
        }
        AgentWebPlace[] places = [];
        string? note = null;
        if (text is not null)
        {
            try
            {
                using var parsed = JsonDocument.Parse(text);
                places = Capped(parsed.RootElement.TryGetProperty("places", out var list) && list.ValueKind == JsonValueKind.Array
                    ? list.EnumerateArray().Select(Place).OfType<AgentWebPlace>().ToArray() : [], numDays);
                note = Optional(parsed.RootElement, "note");
            }
            catch (JsonException) { }
        }
        var status = text is null && places.Length == 0 ? "failed" : "ok";
        // Each web_search_call counted by what it did and how it ended, so a call with many items shows whether they were searches or page reads.
        var actions = output.Where(item => item.TryGetProperty("type", out var type) && type.GetString() == "web_search_call")
            .Select(item => $"{(item.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.Object && action.TryGetProperty("type", out var kind) ? kind.GetString() : "none")}:" +
                $"{(item.TryGetProperty("status", out var state) ? state.GetString() : "none")}")
            .GroupBy(name => name).ToDictionary(group => group.Key, group => group.Count());
        var trace = new AgentWebTrace(ProviderText(root, "status"), root.TryGetProperty("incomplete_details", out var incomplete) && incomplete.ValueKind == JsonValueKind.Object ? ProviderText(incomplete, "reason") : null,
            actions, Usage("output_tokens_details", "reasoning_tokens"), text is not null,
            Error: root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object ? ProviderText(error, "code") : null);
        return new(status, places, note, searches, Usage("input_tokens"), Usage("input_tokens_details", "cached_tokens"), Usage("output_tokens"), elapsedMs,
            usedToday, limits.WebSearchesPerDay, trace);
    }

    private static string? ProviderText(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>
    /// The caps on what the provider returned. A place with a day and a meal makes the answer a schedule: only places with a day inside the cap (and the
    /// trip's days when known) and a known meal stay, one per day and meal, ordered by day then breakfast, lunch, dinner, and a restaurant stays only at
    /// its first meal, so the schedule never sends the user back to one place (its later meal stays empty). Otherwise the first
    /// <see cref="AgentWebRequest.MaxPlaces"/> places stay, without day or meal.
    /// </summary>
    public static AgentWebPlace[] Capped(AgentWebPlace[] places, short? numDays)
    {
        var lastDay = Math.Min(AgentWebRequest.MaxDays, numDays is > 0 ? numDays.Value : AgentWebRequest.MaxDays);
        var scheduled = places.Where(place => place.Day is { } day && day >= 1 && day <= lastDay && place.Meal is not null && AgentWebRequest.Meals.Contains(place.Meal))
            .DistinctBy(place => (place.Day, place.Meal)).OrderBy(place => place.Day).ThenBy(place => Array.IndexOf(AgentWebRequest.Meals, place.Meal))
            .DistinctBy(place => AgentScopedPlanning.Normalize(place.Name) ?? place.Name).ToArray();
        return scheduled.Length > 0 ? scheduled
            : places.Take(AgentWebRequest.MaxPlaces).Select(place => place with { Day = null, Meal = null }).ToArray();
    }

    private static AgentWebPlace? Place(JsonElement item) => Optional(item, "name") is { Length: > 0 } name
        ? new(Cut(name, 120), Optional(item, "dish") is { } dish ? Cut(dish, 120) : null, Optional(item, "address") is { } address ? Cut(address, 200) : null,
            Optional(item, "url") is { } url ? Cut(url, 500) : null, Optional(item, "why") is { } why ? Cut(why, 160) : null,
            item.TryGetProperty("day", out var day) && day.ValueKind == JsonValueKind.Number && day.TryGetInt32(out var number) ? number : null, Optional(item, "meal"))
        : null;

    private static string? Optional(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()!.Trim() : null;

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max].TrimEnd() + "…";
}
