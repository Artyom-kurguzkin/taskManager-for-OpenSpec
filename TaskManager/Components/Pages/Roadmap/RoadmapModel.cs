using WorkItems.PublicDTOs;

namespace TaskManager.Components.Pages;

/// <summary>
/// The days the calendar has drawn (#wi259): from <see cref="Start"/> (the first day of a column) to <see cref="End"/>, at a resolution (<see cref="Scale"/>: day, week,
/// fortnight, month or year per column). Everything on it is placed by its day: <see cref="DayOf"/> days from the start, <see cref="Pd"/> pixels a day.
/// </summary>
public sealed record RoadmapWindow(DateOnly Start, DateOnly End, string Scale)
{
    public int Days => End.DayNumber - Start.DayNumber + 1;
    public int DayOf(DateOnly day) => day.DayNumber - Start.DayNumber;
    public double Pd => RoadmapModel.PxPerDay(Scale);
    public bool Holds(DateOnly day) => day >= Start && day <= End;

    /// <summary>The columns: each one's first day and its length in days.</summary>
    public IEnumerable<(DateOnly Day, int Days)> Columns()
    {
        for (DateOnly d = Start; d <= End;)
        {
            DateOnly next = RoadmapModel.Step(d, Scale, 1);
            yield return (d, next.DayNumber - d.DayNumber);
            d = next;
        }
    }
}

/// <summary>A work item drawn on the roadmap: <see cref="X"/> days from the window's start, <see cref="Days"/> long; the flags say it continues past an edge.</summary>
public sealed record RoadmapBar(int X, int Days, bool StartsBefore, bool EndsAfter);

/// <summary>A project's board sections, the roadmap's source (its columns are the groups).</summary>
public sealed record RoadmapSource(string Root, string Name, IReadOnlyList<BoardSection> Sections, IReadOnlyDictionary<string, string>? Colours = null);

public sealed record RoadmapRow(string Root, WorkItem Item);

/// <summary>A column inside a row's group: its items.</summary>
public sealed record RoadmapSubgroup(string Key, string Name, IReadOnlyList<RoadmapRow> Rows, string? Root = null, string? Column = null);

/// <summary>
/// One roadmap group (with the project's name in front when several projects are open): a board column and its items, or, when the board
/// has rows, a row with its columns as <see cref="Subgroups"/> (<see cref="Rows"/> then holds the row's items, each once).
/// </summary>
public sealed record RoadmapGroup(string Key, string Name, IReadOnlyList<RoadmapRow> Rows, IReadOnlyList<RoadmapSubgroup>? Subgroups = null, string? Root = null, string? Column = null);

/// <summary>Pure layout for the calendar view, a roadmap (no IO, unit-tested directly).</summary>
public static class RoadmapModel
{
    /// <summary>The whole weeks (Monday to Sunday) that cover a month (the date-range picker's grid).</summary>
    public static IReadOnlyList<IReadOnlyList<DateOnly>> Weeks(DateOnly month)
    {
        DateOnly first = new(month.Year, month.Month, 1), last = first.AddMonths(1).AddDays(-1);
        List<IReadOnlyList<DateOnly>> weeks = [];
        for (DateOnly monday = Monday(first); monday <= last; monday = monday.AddDays(7))
            weeks.Add(Enumerable.Range(0, 7).Select(monday.AddDays).ToList());
        return weeks;
    }

    public static DateOnly Monday(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    /// <summary>The resolutions, each the calendar's column.</summary>
    public static readonly IReadOnlyList<(string Key, string Label)> Scales = [("day", "Day"), ("week", "Week"), ("fortnight", "Fortnight"), ("month", "Month"), ("year", "Year")];

    /// <summary>The items column's width until the user drags it (px), and the limits of a dragged one (#wi256 1.1).</summary>
    public const int DefaultItemsWidth = 340, MinItemsWidth = 200, MaxItemsWidth = 900;

    /// <summary>The items column's width: the saved one kept between the limits, the default when none was saved.</summary>
    public static int ItemsWidthOf(int? saved) => saved is int w ? Math.Clamp(w, MinItemsWidth, MaxItemsWidth) : DefaultItemsWidth;

    public static string ScaleOf(string? key) => Scales.Any(s => s.Key == key) ? key! : "day";

    /// <summary>Pixels a day: a day column is 26px, a week 56px, a fortnight 70px, a month about 91px, a year about 219px.</summary>
    public static double PxPerDay(string scale) => scale switch { "week" => 8, "fortnight" => 5, "month" => 3, "year" => 0.6, _ => 26 };

    /// <summary>Columns drawn at once on each side, and added when the view scrolls near an edge: about a screen's width.</summary>
    private static int Chunk(string scale) => scale switch { "week" => 26, "fortnight" => 20, "month" => 16, "year" => 7, _ => 60 };

    /// <summary>The first day of the column that holds <paramref name="day"/>: itself, its Monday, its fortnight's Monday (counted from 1 Jan 0001, a Monday), the 1st, 1 January.</summary>
    public static DateOnly Align(DateOnly day, string scale) => scale switch
    {
        "week" => Monday(day),
        "fortnight" => DateOnly.FromDayNumber(day.DayNumber - day.DayNumber % 14),
        "month" => new(day.Year, day.Month, 1),
        "year" => new(day.Year, 1, 1),
        _ => day,
    };

    /// <summary>The first day of a column <paramref name="n"/> columns on from the column starting on <paramref name="day"/>.</summary>
    public static DateOnly Step(DateOnly day, string scale, int n) => scale switch
    {
        "week" => day.AddDays(7 * n),
        "fortnight" => day.AddDays(14 * n),
        "month" => day.AddMonths(n),
        "year" => day.AddYears(n),
        _ => day.AddDays(n),
    };

    /// <summary>The window around <paramref name="at"/> (the first day in view): a chunk of columns before it and two after.</summary>
    public static RoadmapWindow Window(DateOnly at, string scale)
    {
        scale = ScaleOf(scale);
        DateOnly first = Align(at, scale);
        return new(Step(first, scale, -Chunk(scale)), Step(first, scale, 2 * Chunk(scale)).AddDays(-1), scale);
    }

    /// <summary>The window with a chunk of columns more before it (<paramref name="dir"/> below 0) or after it.</summary>
    public static RoadmapWindow Extend(RoadmapWindow w, int dir) =>
        dir < 0 ? w with { Start = Step(w.Start, w.Scale, -Chunk(w.Scale)) } : w with { End = Step(w.End.AddDays(1), w.Scale, Chunk(w.Scale)).AddDays(-1) };

    /// <summary>Where Today scrolls to: the column before today's, so today is near the left with a little of the past in view.</summary>
    public static DateOnly Lead(DateOnly today, string scale) => Step(Align(today, scale), scale, -1);

    /// <summary>
    /// The dates after a bar is dragged <paramref name="days"/> days (#wi259): by its left edge (start) or right edge (end) that end moves, never past the other, and both
    /// dates are set; by its middle (move) both move, and a date not set stays unset. Null when nothing changes.
    /// </summary>
    public static (DateOnly? Started, DateOnly? Due)? Dragged(WorkItem it, string edge, int days)
    {
        if (days == 0 || Range(it) is not { } r) return null;
        (DateOnly? Started, DateOnly? Due) to = edge switch
        {
            "start" => (r.Start.AddDays(days) > r.End ? r.End : r.Start.AddDays(days), r.End),
            "end" => (r.Start, r.End.AddDays(days) < r.Start ? r.Start : r.End.AddDays(days)),
            _ => (it.Started?.AddDays(days), it.Due?.AddDays(days)),
        };
        return to == (it.Started, it.Due) ? null : to;
    }

    /// <summary>The calendar's order for a Shift+click range (#wi253): the dated items by start day, then end day, then number; undated ones are not on it.</summary>
    public static IReadOnlyList<int> DateOrder(IEnumerable<WorkItem> items) =>
        [.. items.DistinctBy(i => i.Id).Select(i => (i.Id, R: Range(i))).Where(x => x.R is not null).OrderBy(x => x.R!.Value.Start).ThenBy(x => x.R!.Value.End).ThenBy(x => x.Id).Select(x => x.Id)];

    private static (DateOnly Start, DateOnly End)? Range(WorkItem it)
    {
        if ((it.Started ?? it.Due) is not DateOnly s) return null;
        DateOnly e = it.Due ?? s;
        return e < s ? (e, s) : (s, e);
    }

    /// <summary>The bar from the start date to the due date (one day when only one is set), clipped to the window; null when undated or outside it.</summary>
    public static RoadmapBar? Bar(WorkItem item, RoadmapWindow w)
    {
        return Range(item) is { } r ? Clip(r.Start, r.End, w) : null;
    }

    /// <summary>A start-to-end span (a group's, say) as a bar clipped to the window; null when it lies outside it.</summary>
    public static RoadmapBar? Clip(DateOnly s, DateOnly e, RoadmapWindow w)
    {
        if (e < w.Start || s > w.End) return null;
        DateOnly from = s > w.Start ? s : w.Start, to = e < w.End ? e : w.End;
        return new(w.DayOf(from), to.DayNumber - from.DayNumber + 1, s < w.Start, e > w.End);
    }

    /// <summary>The earliest start and latest due date of the dated items, or null when none has a date.</summary>
    public static (DateOnly Start, DateOnly End)? GroupSpan(IEnumerable<WorkItem> items)
    {
        List<(DateOnly Start, DateOnly End)> ranges = items.Select(Range).OfType<(DateOnly, DateOnly)>().ToList();
        return ranges.Count == 0 ? null : (ranges.Min(r => r.Start), ranges.Max(r => r.End));
    }

    /// <summary>
    /// The board's columns as roadmap groups (an item in several columns is in each); with rows, a group per row, the columns inside it as subgroups.
    /// Empty ones are drawn too, as on the board (#wi278 2.1).
    /// </summary>
    public static IReadOnlyList<RoadmapGroup> Groups(IEnumerable<RoadmapSource> sources, bool multi)
    {
        List<RoadmapGroup> groups = [];
        foreach (RoadmapSource p in sources)
        {
            string Name(string label) => multi ? p.Name + " · " + label : label;
            List<RoadmapRow> Of(IEnumerable<WorkItem> items) => items.Select(i => new RoadmapRow(p.Root, i)).ToList();
            foreach (BoardSection s in p.Sections)
                if (s.Rows is null)
                    groups.AddRange(s.Columns.Select(c => new RoadmapGroup(p.Root + "|" + c.Key, Name(c.Label), Of(c.Items), null, p.Root, c.Key)));
                else
                    groups.AddRange(s.Rows.Select(r => new RoadmapGroup(p.Root + "|" + r.Key, Name(r.Label), Of(r.Items),
                        [.. r.Columns.Select(c => new RoadmapSubgroup(p.Root + "|" + r.Key + "|" + c.Key, c.Label, Of(c.Items), p.Root, c.Key))])));
        }
        return groups;
    }
}
