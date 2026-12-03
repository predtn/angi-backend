using ANGI.Application.Common.Models.Agent;

namespace ANGI.Application.Services.Agent.Conversation;

/// <summary>
/// Writes the web search result under the turn's reply, as its own labelled block: the label and how long it took
/// (so the wait is visible), then one line per place with its source; a schedule is grouped under "Ngày N:" with the meal at the start of each line.
/// A place the schedule already used is kept and marked with the day it first appeared: dropping it would leave that meal empty (conversation 190
/// repeated four places across three days before the provider was told to use each place once).
/// The backend writes the label, the headings and the facts so a web place is never presented as an ANGI dish; the provider's words are only the place
/// facts and the note.
/// </summary>
public static class AgentWebBlock
{
    // Edits and saving act on the ANGI plan only (measured 2026-12-02: "đổi bữa trưa ngày 1" changed the ANGI proposal and left this block as it was).
    // Shortened 2026-12-03 (conversation 191: the long label, search count, full addresses and notes made the block hard to read).
    public const string Label = "🌐 Tham khảo từ web (chưa có trên ANGI; sửa hay chốt chỉ áp dụng cho lịch ANGI)";

    private static readonly Dictionary<string, string> MealNames = new() { ["breakfast"] = "Sáng", ["lunch"] = "Trưa", ["dinner"] = "Tối" };

    /// <summary>The reply with the block appended; the reply alone when the search was not run.</summary>
    public static string Append(string reply, AgentWebResult web)
    {
        var block = Block(web);
        return string.IsNullOrWhiteSpace(reply) ? block : $"{reply.TrimEnd()}\n\n{block}";
    }

    public static string Block(AgentWebResult web)
    {
        var seconds = Math.Max(1, (int)Math.Round(web.ElapsedMs / 1000.0));
        if (web.Status == "limit")
            return $"🌐 Hôm nay bạn đã dùng hết {web.PerDay} lượt tìm trên web, mai bạn thử lại nhé.";
        if (web.Status != "ok")
            return $"🌐 Mình chưa tìm được trên web lần này (sau {seconds} giây), bạn thử lại sau nhé.";
        var head = $"{Label} · {seconds} giây:";
        if (web.Places.Length == 0) return $"{head}\nMình chưa thấy địa điểm nào đủ tin cậy trên web.";
        var firstDay = new Dictionary<string, int>();
        string Line(AgentWebPlace place)
        {
            var key = AgentScopedPlanning.Normalize(place.Name) ?? place.Name;
            var repeat = place.Day is not null && firstDay.TryGetValue(key, out var first) ? $" (quán đã gợi ý ở Ngày {first})" : "";
            if (place.Day is { } day) firstDay.TryAdd(key, day);
            var meal = place.Meal is { } slot && MealNames.TryGetValue(slot, out var name) ? $"{name}: " : "";
            var dish = string.IsNullOrWhiteSpace(place.Dish) ? "" : $"{Safe(place.Dish)} – ";
            var address = Short(place.Address) is { } shortAddress ? $" ({shortAddress})" : "";
            // A schedule line names the dish and the place; the reason is kept only in a plain list of places, where it says why each one is there.
            var why = place.Day is null && !string.IsNullOrWhiteSpace(place.Why) ? $": {Safe(place.Why)}" : "";
            var url = Uri.TryCreate(place.Url, UriKind.Absolute, out var link) && link.Scheme is "https" or "http" ? $" {link.AbsoluteUri}" : "";
            return $"- {meal}{dish}{Safe(place.Name)}{repeat}{address}{why}{url}";
        }
        var lines = web.Places.Any(place => place.Day is not null)
            ? web.Places.GroupBy(place => place.Day).SelectMany(day => day.Select(Line).Prepend($"Ngày {day.Key}:"))
            : web.Places.Select(Line);
        var note = string.IsNullOrWhiteSpace(web.Note) ? "" : $"\n{Safe(web.Note)}";
        return $"{head}\n{string.Join('\n', lines)}{note}";
    }

    /// <summary>
    /// The first two parts of an address without a map plus code, postal code or country: "Trần Quang Khải, Phố Hiến" from
    /// "M3C5+FPX, Trần Quang Khải, Phố Hiến, Hưng Yên, Việt Nam".
    /// </summary>
    private static string? Short(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        var parts = address.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !part.Contains('+') && !part.All(c => char.IsDigit(c) || c == ' ') && !part.Equals("Việt Nam", StringComparison.OrdinalIgnoreCase) &&
                !part.Equals("Vietnam", StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        return parts.Length == 0 ? null : Safe(string.Join(", ", parts));
    }

    /// <summary>Provider text on one line, without list or bold markers that would change how the chat lays it out.</summary>
    private static string Safe(string text) => AgentReplyBuilder.Safe(text.Replace('\n', ' ').Replace("**", "").Trim());
}
