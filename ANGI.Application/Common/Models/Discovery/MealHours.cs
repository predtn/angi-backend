using System.Collections.Concurrent;
using System.Linq.Expressions;
using ANGI.Domain.Entities;

namespace ANGI.Application.Common.Models.Discovery;

/// <summary>
/// The hours each meal is eaten, and whether a restaurant's business hours reach into them. One expression decides it: the
/// repository sends it to SQL to filter candidates, the Agent validator compiles it to check a plan, so the two never disagree.
/// </summary>
public static class MealHours
{
    /// <summary>The hours of one meal; an end at or before the start runs past midnight.</summary>
    public sealed record Window(TimeOnly Start, TimeOnly End)
    {
        public bool CrossesMidnight => End <= Start;
    }

    // A restaurant only has to be open for part of the meal, not all of it.
    private static readonly IReadOnlyDictionary<string, Window> Windows = new Dictionary<string, Window>(StringComparer.Ordinal)
    {
        ["breakfast"] = new(new(6, 0), new(10, 0)),
        ["lunch"] = new(new(10, 30), new(14, 0)),
        ["snack"] = new(new(14, 0), new(17, 0)),
        ["dinner"] = new(new(17, 0), new(21, 0)),
        ["late_night"] = new(new(21, 0), new(2, 0))
    };

    private static readonly ConcurrentDictionary<(string Meal, short? Day), Func<RestaurantBusinessHour, bool>> Compiled = new();

    /// <summary>The hours of a meal code, or null for a code that names no meal.</summary>
    public static Window? For(string? meal) => meal is not null && Windows.TryGetValue(meal, out var window) ? window : null;

    /// <summary>A one-minute window at a moment, so the same rule answers "open right now".</summary>
    public static Window At(TimeOnly time) => new(time, time.AddMinutes(1));

    /// <summary>How long a restaurant must stay open for a "right now" suggestion, so nobody is sent to one about to close.</summary>
    public const int MinOpenMinutes = 30;

    /// <summary>
    /// The two moments a restaurant must be open at to count as open now: this minute and the last of the next <see cref="MinOpenMinutes"/>,
    /// which falls on the next weekday when it passes midnight. Hours are stored in whole minutes, so closing exactly then is enough.
    /// </summary>
    public static (Window Window, short? Day)[] StaysOpen(TimeOnly time, short? day)
    {
        var last = time.AddMinutes(MinOpenMinutes - 1);
        var lastDay = last < time && day is { } today ? (short)((today + 1) % 7) : day;
        return [(At(time), day), (At(last), lastDay)];
    }

    /// <summary>The meal whose hours hold the moment, or null between meals (10:00-10:30 and 02:00-06:00).</summary>
    public static string? MealAt(TimeOnly time) => Windows.FirstOrDefault(pair => pair.Value.CrossesMidnight
        ? time >= pair.Value.Start || time < pair.Value.End
        : time >= pair.Value.Start && time < pair.Value.End).Key;

    /// <summary>The weekdays (0 = Sunday, as business hours store them) of the given trip days; empty while the start date is unknown.</summary>
    public static short[] Weekdays(DateOnly? startDate, IEnumerable<short> dayNumbers) => startDate is { } start
        ? dayNumbers.Select(day => (short)start.AddDays(day - 1).DayOfWeek).Distinct().Order().ToArray()
        : [];

    /// <summary>
    /// Whether a business-hour row reaches into the meal on the given weekday, or on any weekday when day is null.
    /// A row whose close is at or before its open runs past midnight, so it also covers the start of the next day.
    /// </summary>
    public static Expression<Func<RestaurantBusinessHour, bool>> Overlaps(Window window, short? day)
    {
        var start = window.Start;
        var end = window.End;
        var anyDay = day is null;
        var same = day ?? 0;
        var previous = (short)((same + 6) % 7);
        var next = (short)((same + 1) % 7);
        if (!window.CrossesMidnight)
            return hour =>
                (anyDay || hour.DayOfWeek == same) && hour.OpenTime < end && (hour.CloseTime <= hour.OpenTime || hour.CloseTime > start) ||
                (anyDay || hour.DayOfWeek == previous) && hour.CloseTime <= hour.OpenTime && hour.CloseTime > start;
        // A meal past midnight: the same day's row reaches its start, or the next day's row opens before it ends.
        return hour =>
            (anyDay || hour.DayOfWeek == same) && (hour.CloseTime <= hour.OpenTime || hour.CloseTime > start) ||
            (anyDay || hour.DayOfWeek == previous) && hour.CloseTime <= hour.OpenTime && hour.CloseTime > start ||
            (anyDay || hour.DayOfWeek == next) && hour.OpenTime < end;
    }

    /// <summary>
    /// Whether a restaurant serves the meal on every given weekday, or on at least one weekday when none is given.
    /// A restaurant without business hours is never left out, and neither is an unknown meal.
    /// </summary>
    public static bool IsOpen(IReadOnlyCollection<RestaurantBusinessHour> hours, string? meal, IReadOnlyCollection<short> weekdays)
    {
        if (hours.Count == 0 || meal is null || For(meal) is not { } window) return true;
        IEnumerable<short?> days = weekdays.Count > 0 ? weekdays.Select(day => (short?)day) : [null];
        return days.All(day => hours.Any(Compiled.GetOrAdd((meal, day), key => Overlaps(window, key.Day).Compile())));
    }

    // Vietnamese short day names in week order Monday..Sunday, paired with .NET's day numbers (Sunday is 0).
    private static readonly (short Day, string Name)[] WeekOrder = [(1, "T2"), (2, "T3"), (3, "T4"), (4, "T5"), (5, "T6"), (6, "T7"), (0, "CN")];

    /// <summary>
    /// A restaurant's weekly opening hours in short form for a reply, e.g. "T2–T6 07:00–21:00; T7–CN 08:00–22:00": consecutive days with the
    /// same hours are joined, a day with several shifts lists them all, and days with no hours are left out. No hours at all gives "chưa khai giờ mở cửa".
    /// </summary>
    public static string Describe(IEnumerable<RestaurantBusinessHour>? hours)
    {
        // STEP-01: Write each day's shifts as text, keeping only days that have hours.
        var byDay = (hours ?? []).GroupBy(hour => hour.DayOfWeek).ToDictionary(day => day.Key,
            day => string.Join(", ", day.OrderBy(hour => hour.OpenTime).Select(hour => $"{Clock(hour.OpenTime)}–{Clock(hour.CloseTime)}")));
        if (byDay.Count == 0) return "chưa khai giờ mở cửa";
        // STEP-02: Walk the week from Monday, joining a run of consecutive days with the same text.
        var runs = new List<(string First, string Last, string Text)>();
        foreach (var (day, name) in WeekOrder)
        {
            if (!byDay.TryGetValue(day, out var text)) { runs.Add((name, name, "")); continue; }
            if (runs.Count > 0 && runs[^1].Text == text) runs[^1] = (runs[^1].First, name, text);
            else runs.Add((name, name, text));
        }
        // STEP-03: Return the runs that have hours, each as its day range and hours.
        return string.Join("; ", runs.Where(run => run.Text.Length > 0)
            .Select(run => $"{(run.First == run.Last ? run.First : $"{run.First}–{run.Last}")} {run.Text}"));
    }

    /// <summary>A time as 24-hour HH:mm, the same in every culture.</summary>
    private static string Clock(TimeOnly time) => time.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
}
