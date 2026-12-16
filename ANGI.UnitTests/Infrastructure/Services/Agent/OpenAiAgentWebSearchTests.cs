using System.Net;
using System.Text;
using System.Text.Json;
using ANGI.Application.Common.Models.Agent;
using ANGI.Application.Services.Agent.Conversation;
using ANGI.Infrastructure.Services.Agent;
using ANGI.Infrastructure.Services.Ai;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace ANGI.UnitTests.Infrastructure.Services.Agent;

/// <summary>Verifies the bounded web search request, the reading of a Responses API answer, the daily limit and the reply block.</summary>
public sealed class OpenAiAgentWebSearchTests
{
    // TEST-01: The request carries the fixed budget (web_search tool, max_tool_calls, strict schema); the answer's places, searches and usage are read,
    // places beyond five are cut, and the reply block labels them as unverified web places with time and searches.
    /// <summary>The web search request has a fixed budget and its answer is read into at most five labelled places.</summary>
    [Fact]
    public async Task SearchAsync_SendsFixedBudgetAndReadsPlaces()
    {
        // STEP-01: Run ReadAsStringAsync and keep sent and handler.
        JsonElement sent = default;
        var handler = new Handler(async request =>
        {
            request.RequestUri!.AbsolutePath.Should().EndWith("/responses");
            sent = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone();
            var places = Enumerable.Range(1, 7).Select(i => new { name = $"Quán {i}", dish = "Phở", address = (string?)null, url = $"https://example.vn/{i}", why = "nổi tiếng" });
            return Answer(new { places, note = "Đây là 5 điểm nổi bật để tham khảo." }, searches: 2);
        });

        // STEP-02: Run SearchAsync and keep result.
        var result = await Search(handler).SearchAsync(new AgentWebRequest(7, "ăn ở Hà Nội 3 ngày", "Thành phố Hà Nội", 3), CancellationToken.None);

        // STEP-03: Assert the result of sent.GetProperty, result.Status and result.Places.
        sent.GetProperty("max_tool_calls").GetInt32().Should().Be(3);
        sent.GetProperty("max_output_tokens").GetInt32().Should().Be(5000);
        sent.GetProperty("tools")[0].GetProperty("type").GetString().Should().Be("web_search");
        sent.GetProperty("text").GetProperty("format").GetProperty("strict").GetBoolean().Should().BeTrue();
        sent.GetProperty("input").GetString().Should().Contain("Số ngày chuyến đi: 3");
        result.Status.Should().Be("ok");
        result.Places.Should().HaveCount(AgentWebRequest.MaxPlaces);
        result.Searches.Should().Be(2);
        (result.InputTokens, result.CachedTokens, result.OutputTokens).Should().Be((5000, 1000, 400));
        // STEP-04: Prepare block.
        var block = AgentWebBlock.Append("Lịch 3 ngày xong rồi nè.", result with { ElapsedMs = 61_400 });
        // STEP-05: Assert block.
        block.Should().StartWith("Lịch 3 ngày xong rồi nè.\n\n" + AgentWebBlock.Label + " · 61 giây:\n- Phở – Quán 1: nổi tiếng https://example.vn/1");
        block.Should().EndWith("Đây là 5 điểm nổi bật để tham khảo.");
    }

    // TEST-02: A schedule answer (places with day and meal) keeps one place per day and meal within three days and the trip's days, ordered by day
    // then breakfast, lunch, dinner; the block groups it under "Ngày N:" with the meal at the start of each line. The schema asks for day and meal.
    /// <summary>A schedule answer keeps one place per day and meal, in order, grouped by day.</summary>
    [Fact]
    public async Task SearchAsync_ScheduleByDayAndMeal()
    {
        // STEP-01: Run ReadAsStringAsync and keep sent and handler.
        JsonElement sent = default;
        var handler = new Handler(async request =>
        {
            sent = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone();
            object Place(string name, int? day, string? meal) => new { name, dish = "Phở", address = (string?)null, url = (string?)null, why = (string?)null, day, meal };
            var places = new[]
            {
                Place("Tối 1", 1, "dinner"), Place("Sáng 1", 1, "breakfast"), Place("Trưa 1", 1, "lunch"), Place("Trưa 1 lặp", 1, "lunch"),
                Place("Sáng 2", 2, "breakfast"), Place("Sáng 3", 3, "breakfast"), Place("Không bữa", 2, null), Place("Bữa lạ", 2, "snack")
            };
            return Answer(new { places, note = (string?)null }, searches: 3);
        });

        // STEP-02: Run SearchAsync and keep result.
        var result = await Search(handler).SearchAsync(new AgentWebRequest(7, "lập lịch ăn ở Hà Nội", "Thành phố Hà Nội", 2), CancellationToken.None);

        // STEP-03: Prepare item.
        var item = sent.GetProperty("text").GetProperty("format").GetProperty("schema").GetProperty("properties").GetProperty("places").GetProperty("items");
        // STEP-04: Assert the result of item.GetProperty, the result of result.Places.Select and the result of AgentWebBlock.Block.
        item.GetProperty("required").EnumerateArray().Select(name => name.GetString()).Should().Contain(["day", "meal"]);
        result.Places.Select(place => place.Name).Should().Equal("Sáng 1", "Trưa 1", "Tối 1", "Sáng 2");
        AgentWebBlock.Block(result with { ElapsedMs = 15_000 }).Should().Be(
            AgentWebBlock.Label + " · 15 giây:\nNgày 1:\n- Sáng: Phở – Sáng 1\n- Trưa: Phở – Trưa 1\n- Tối: Phở – Tối 1\nNgày 2:\n- Sáng: Phở – Sáng 2");
    }

    // TEST-03: A restaurant the schedule already used is dropped from its later meal (that meal stays empty), whatever the case of its name.
    /// <summary>A restaurant repeated in the schedule keeps only its first meal.</summary>
    [Fact]
    public void Capped_DropsRepeatedRestaurant()
    {
        // STEP-01: Prepare places with the first restaurant repeated at a later meal in another case.
        AgentWebPlace[] places = [new("Phở Gà Nguyệt", "Phở gà", null, null, null, 1, "breakfast"), new("Bún chả", "Bún chả", null, null, null, 1, "lunch"),
            new("phở gà nguyệt", "Phở gà", null, null, null, 1, "dinner"), new("Bánh cuốn", "Bánh cuốn", null, null, null, 2, "breakfast")];

        // STEP-02: Cap the places for a two-day schedule.
        var capped = OpenAiAgentWebSearch.Capped(places, 2);

        // STEP-03: Assert the repeat is gone and the block shows day 1 without dinner.
        capped.Select(place => place.Name).Should().Equal("Phở Gà Nguyệt", "Bún chả", "Bánh cuốn");
        AgentWebBlock.Block(new AgentWebResult("ok", capped, null, 3, 0, 0, 0, 20_000)).Should()
            .EndWith("Ngày 1:\n- Sáng: Phở gà – Phở Gà Nguyệt\n- Trưa: Bún chả – Bún chả\nNgày 2:\n- Sáng: Bánh cuốn – Bánh cuốn");
    }

    // TEST-04: A schedule line is the dish, the place and the first two address parts, without plus code, postal code, country or the provider's reason
    /// <summary>A schedule line is short: dish, place and two address parts.</summary>
    [Fact]
    public void Block_ScheduleLine_IsShort()
    {
        // STEP-01: Prepare place and web.
        var place = new AgentWebPlace("Bún thang Phố Hiến xưa", "Bún thang lươn", "M3C5+FPX, Trần Quang Khải, Phố Hiến, Hưng Yên 17000, Việt Nam",
            "https://example.vn/a", "Thử món bún thang lươn đặc trưng.", 1, "breakfast");
        var web = new AgentWebResult("ok", [place], null, 4, 0, 0, 0, 16_000);

        // STEP-02: Assert the result of AgentWebBlock.Block.
        AgentWebBlock.Block(web).Should().EndWith("Ngày 1:\n- Sáng: Bún thang lươn – Bún thang Phố Hiến xưa (Trần Quang Khải, Phố Hiến) https://example.vn/a");
    }

    // TEST-05: Without any day and meal the answer is a plain list of at most five places, and a stray day alone does not make it a schedule.
    /// <summary>An answer without days and meals is a plain list of at most five places.</summary>
    [Fact]
    public void Capped_PlainListWithoutSchedule()
    {
        // STEP-01: Prepare places.
        var places = Enumerable.Range(1, 7).Select(i => new AgentWebPlace($"Quán {i}", null, null, null, null, i == 1 ? 1 : null)).ToArray();

        // STEP-02: Prepare capped.
        var capped = OpenAiAgentWebSearch.Capped(places, null);

        // STEP-03: Assert capped.
        capped.Should().HaveCount(AgentWebRequest.MaxPlaces);
        capped.Should().OnlyContain(place => place.Day == null && place.Meal == null);
    }

    // TEST-06: The daily limit is counted per user: past it no provider call is made and the block says the searches are used up; a provider error is sent
    // once more and then failed, and the two calls count as one search of the day.
    /// <summary>The daily limit is per user, and a provider error is retried once and counted as one search.</summary>
    [Fact]
    public async Task SearchAsync_LimitAndFailure()
    {
        // STEP-01: Prepare handler and search.
        var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        var search = Search(handler, perDay: 1);

        // STEP-02: Run SearchAsync and keep first, second and other.
        var first = await search.SearchAsync(new AgentWebRequest(7, "phở", null, null), CancellationToken.None);
        var second = await search.SearchAsync(new AgentWebRequest(7, "phở", null, null), CancellationToken.None);
        var other = await search.SearchAsync(new AgentWebRequest(8, "phở", null, null), CancellationToken.None);

        // STEP-03: Assert first.Status, second.Status and other.Status.
        first.Status.Should().Be("failed");
        second.Status.Should().Be("limit");
        other.Status.Should().Be("failed");
        handler.Calls.Should().Be(4);
        AgentWebBlock.Block(second).Should().Be("🌐 Hôm nay bạn đã dùng hết 1 lượt tìm trên web, mai bạn thử lại nhé.");
    }

    /// <summary>A web search over the given HTTP handler with a daily limit.</summary>
    private static OpenAiAgentWebSearch Search(Handler handler, int perDay = 5) => new(new HttpClient(handler) { BaseAddress = new("https://api.example.test/v1/") },
        Options.Create(new AiSettings { ApiKey = "test-key", Model = "gpt-6-luna" }), new MemoryCache(new MemoryCacheOptions()),
        new AgentLimits { WebSearchesPerDay = perDay });

    // TEST-07: An answer without a final message is sent once more; when the second has none either the search is failed, and the trace keeps what the
    // provider said about it, so the logs can say why: status, incomplete reason, each call by action and status, reasoning tokens.
    // The usage of both calls is reported.
    /// <summary>An answer without a message is retried once, then failed with the provider's trace and both usages.</summary>
    [Fact]
    public async Task SearchAsync_NoMessage_IsSentOnceMoreThenFailedWithTheProviderTrace()
    {
        // STEP-01: Prepare handler.
        var handler = new Handler(_ => Task.FromResult(NoMessage()));

        // STEP-02: Run SearchAsync and keep result.
        var result = await Search(handler).SearchAsync(new AgentWebRequest(7, "michelin", "Hà Nội", 3), CancellationToken.None);

        // STEP-03: Assert handler.Calls, result.Status and result.Searches.
        handler.Calls.Should().Be(2);
        result.Status.Should().Be("failed");
        result.Searches.Should().Be(6);
        result.InputTokens.Should().Be(1800);
        result.Trace.Should().BeEquivalentTo(new AgentWebTrace("incomplete", "max_tool_calls",
            new Dictionary<string, int> { ["search:completed"] = 2, ["open_page:completed"] = 1 }, 40, false, Retried: true,
            FirstTry: "incomplete (max_tool_calls)/no message, search:completed=2, open_page:completed=1"));
    }

    // TEST-08: A second call that answers gives the places, marked as retried; a refused request (4xx other than 429) is not sent again.
    /// <summary>A retry that answers is used and marked; a refused request is not retried.</summary>
    [Fact]
    public async Task SearchAsync_SecondCallAnswers_RefusedIsNotRetried()
    {
        // STEP-01: Run SearchAsync and keep calls, handler and result.
        var calls = 0;
        var handler = new Handler(_ => Task.FromResult(++calls == 1 ? NoMessage() : Answer(new { places = new[] { new { name = "Quán 1", dish = "Phở", address = (string?)null, url = (string?)null, why = (string?)null } }, note = (string?)null }, searches: 1)));
        var result = await Search(handler).SearchAsync(new AgentWebRequest(7, "phở", "Hà Nội", null), CancellationToken.None);
        // STEP-02: Assert result.Status, result.Places and result.Trace!.Retried.
        result.Status.Should().Be("ok");
        result.Places.Should().ContainSingle();
        result.Trace!.Retried.Should().BeTrue();
        result.UsedToday.Should().Be(1);

        // STEP-03: Prepare refused.
        var refused = new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)));
        // STEP-04: Assert the result of Search and refused.Calls.
        (await Search(refused).SearchAsync(new AgentWebRequest(7, "phở", null, null), CancellationToken.None)).Status.Should().Be("failed");
        refused.Calls.Should().Be(1);
    }

    // TEST-09: A query that states its own place goes to the provider as it is, even with the days known; those days (1, 2, 3, 4) cap the schedule kept,
    // never past three, and the schema asks for a dish as text for every place.
    /// <summary>The Agent's query is sent as written, its days only cap the schedule kept, and every place needs a dish.</summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(4, 3)]
    public async Task SearchAsync_QueryWithDays_SentAsWrittenAndCapped(short days, int keptDays)
    {
        // STEP-01: Answer with three days of three meals, each at its own restaurant, and keep the request sent.
        JsonElement sent = default;
        var handler = new Handler(async request =>
        {
            sent = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone();
            var places = Enumerable.Range(1, 3).SelectMany(day => AgentWebRequest.Meals.Select(meal =>
                new { name = $"Quán {day}-{meal}", dish = "Phở", address = (string?)null, url = (string?)null, why = (string?)null, day = (int?)day, meal })).ToArray();
            return Answer(new { places, note = (string?)null }, searches: 2);
        });
        var query = $"Lịch ăn uống {days} ngày ở Thành phố Đà Nẵng: mỗi ngày bữa sáng, trưa, tối, món nên ăn và quán nên thử.";

        // STEP-02: Search with the query, no place and the days asked.
        var result = await Search(handler).SearchAsync(new AgentWebRequest(7, query, null, days), CancellationToken.None);

        // STEP-03: Assert the input is the query alone, the dish is required text and only the asked days are kept.
        sent.GetProperty("input").GetString().Should().Be(query);
        var item = sent.GetProperty("text").GetProperty("format").GetProperty("schema").GetProperty("properties").GetProperty("places").GetProperty("items");
        item.GetProperty("properties").GetProperty("dish").GetProperty("type").GetString().Should().Be("string");
        result.Places.Should().HaveCount(keptDays * 3);
        result.Places.Max(place => place.Day).Should().Be(keptDays);
    }

    /// <summary>A provider answer that ran searches but has no final message.</summary>
    private static HttpResponseMessage NoMessage() => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            status = "incomplete",
            incomplete_details = new { reason = "max_tool_calls" },
            output = new object[]
            {
                new { type = "web_search_call", status = "completed", action = new { type = "search" } },
                new { type = "web_search_call", status = "completed", action = new { type = "search" } },
                new { type = "web_search_call", status = "completed", action = new { type = "open_page" } }
            },
            usage = new { input_tokens = 900, output_tokens = 60, output_tokens_details = new { reasoning_tokens = 40 } }
        }), Encoding.UTF8, "application/json")
    };

    /// <summary>A provider answer with the given content and number of searches.</summary>
    private static HttpResponseMessage Answer(object content, int searches) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            status = "completed",
            output = Enumerable.Range(0, searches).Select(_ => (object)new { type = "web_search_call", status = "completed" })
                .Append(new { type = "message", content = new[] { new { type = "output_text", text = JsonSerializer.Serialize(content) } } }),
            usage = new { input_tokens = 5000, input_tokens_details = new { cached_tokens = 1000 }, output_tokens = 400 }
        }), Encoding.UTF8, "application/json")
    };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { Interlocked.Increment(ref Calls); return send(request); }
    }
}
