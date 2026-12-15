using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using TaskManager.Components.Pages;
using WorkItems.PublicDTOs;
using TaskManager.Helpers;

namespace TaskManager.Components.Pages;

public partial class Roadmap : IDisposable
{
    // A click draws the calendar only for what it changed: the handlers below say so (StateHasChanged). A click on a bar or row is the board's (it draws, and the
    // calendar with it as its parameters are set); the controls stop the click, so it is not taken for one on the background, which lets go of the examined item.
    protected override bool Strict => true;

    /// <summary>The open projects' boards: each board column is a group.</summary>
    [Parameter, EditorRequired] public IReadOnlyList<RoadmapSource> Projects { get; set; } = [];

    /// <summary>Several projects are open: group names carry the project's name.</summary>
    [Parameter] public bool Multi { get; set; }

    /// <summary>The field the bars and dots are coloured by (the board's colour option).</summary>
    [Parameter] public string ColorBy { get; set; } = "status";

    /// <summary>A row or bar was clicked: the project's root, the work item's id and the click (its modifiers and count).</summary>
    [Parameter] public EventCallback<(string Root, int Id, MouseEventArgs E)> OnOpen { get; set; }
    /// <summary>Whether an item is selected, as the board's cards wear it.</summary>
    [Parameter] public Func<string, int, bool>? SelectedOf { get; set; }
    /// <summary>A click that did not come from an item (the board lets go of the examined one).</summary>
    [Parameter] public EventCallback OnBackground { get; set; }
    /// <summary>The examine mark of an item (ex-on, ex-waits, ex-needs) or null, as the board's cards wear it.</summary>
    [Parameter] public Func<string, int, string?>? ExamineOf { get; set; }

    /// <summary>The menu of a column's group (project root, column key): the board's column actions. Null leaves the group names plain text.</summary>
    [Parameter] public RenderFragment<(string Root, string Column)>? GroupMenu { get; set; }

    /// <summary>Whether a column (key) is collapsed: the saved choice the board's columns and the list's groups share (#wi278). Null: the calendar's own folds only.</summary>
    [Parameter] public Func<string, bool>? ColumnShut { get; set; }
    /// <summary>The chevron of a column's group: collapses or expands the column (key) in the saved options.</summary>
    [Parameter] public EventCallback<string> OnColumnFold { get; set; }

    /// <summary>The saved resolution (day, week, fortnight, month, year), first day in view and fold of the items column (null: never chosen, folded): read when the calendar opens (#wi259).</summary>
    [Parameter] public string? Scale { get; set; }
    [Parameter] public DateOnly? At { get; set; }
    [Parameter] public bool? ItemsOpen { get; set; }
    /// <summary>The resolution, the first day in view or the fold changed: the view options keep them. The fold stays null until the user clicks its control (#n1021).</summary>
    [Parameter] public EventCallback<(string Scale, DateOnly At, bool? ItemsOpen)> OnView { get; set; }
    /// <summary>The items column's saved width in px (null: the default) and the splitter's drag that changes it: the view options keep it (#wi256 1.1).</summary>
    [Parameter] public int? ItemsPx { get; set; }
    [Parameter] public EventCallback<int?> OnItemsWidth { get; set; }
    /// <summary>The list's way to move a selected item with the arrow keys (the board page's), for the calendar to ask (#wi256 2.1).</summary>
    [Parameter] public EventCallback<KeyboardEventArgs> OnKey { get; set; }
    /// <summary>A bar was dragged (#wi259): the project's root, the item and its new start and due dates.</summary>
    [Parameter] public EventCallback<(string Root, int Id, DateOnly? Started, DateOnly? Due)> OnDates { get; set; }

    /// <summary>
    /// "New milestone on <paramref name="Day"/>" was chosen from a sprint line (#wi274): the root of the project whose sprints are drawn and the day. The board makes the work item,
    /// due that day and marked as a milestone, and opens it for its title.
    /// </summary>
    [Parameter] public EventCallback<(string Root, DateOnly Day)> OnMilestone { get; set; }
    /// <summary>"Make milestone on <c>Day</c>" was chosen after a bar's end was let go on a sprint line (#wi274 1.14): the item's root and id and the day; the board marks it a milestone due that day.</summary>
    [Parameter] public EventCallback<(string Root, int Id, DateOnly Day)> OnMakeMilestone { get; set; }

    [Inject] private IServiceProvider Services { get; set; } = default!;
    [Inject] private IJSRuntime Js { get; set; } = default!;

    /// <summary>The day by the app's clock.</summary>
    private DateOnly Today => Ui.Today(Ui.ClockOf(Services));
    private string scale = "day";
    private bool? itemsOpen;
    private bool itemsShut => itemsOpen != true;
    private int? itemsPx;   // the saved width of the items column (null: the stylesheet's default)
    private RoadmapWindow? window;
    private RoadmapWindow Window => window!;
    private (DateOnly First, DateOnly Last) seen;   // the days in view, as the script last said
    private readonly HashSet<string> collapsed = [];   // groups folded shut, by key
    private ElementReference scroller;
    private DotNetObjectReference<Roadmap>? self;
    private double? scrollTo;   // after the next draw: scroll the timeline to this many pixels ...
    private double shift;       // ... or by this many (columns were added on the left)

    private IReadOnlyList<RoadmapGroup>? groups;
    private IReadOnlyList<RoadmapGroup> Groups => groups ??= RoadmapModel.Groups(Projects, Multi);

    protected override void OnParametersSet()
    {
        groups = null;
        if (window is not null) return;   // the saved spot is read once, when the calendar opens; after that the calendar keeps its own
        scale = RoadmapModel.ScaleOf(Scale);
        itemsOpen = ItemsOpen;
        itemsPx = ItemsPx is int w ? RoadmapModel.ItemsWidthOf(w) : null;
        Place(At ?? RoadmapModel.Lead(Today, scale));
    }

    /// <summary>Draws the window around <paramref name="first"/> and scrolls it to be the first day in view after the draw.</summary>
    private void Place(DateOnly first)
    {
        window = RoadmapModel.Window(first, scale);
        seen = (first, first.AddDays((int)(1200 / Window.Pd)));
        scrollTo = Window.DayOf(first) * Window.Pd;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            self = DotNetObjectReference.Create(this);
            double px = scrollTo ?? 0;
            scrollTo = null;
            shift = 0;
            await Js.InvokeVoidAsync("rtm.rmWatch", scroller, self, px);
            return;
        }
        if (scrollTo is double to) { scrollTo = null; shift = 0; await Js.InvokeVoidAsync("rtm.rmScrollTo", scroller, to); }
        else if (shift != 0) { double by = shift; shift = 0; await Js.InvokeVoidAsync("rtm.rmShift", scroller, by); }
    }

    public void Dispose() => self?.Dispose();

    /// <summary>The script: the view scrolled near an edge; a chunk of columns more on that side (on the left, the view is moved by as much so it stays on the same days).</summary>
    [JSInvokable]
    public void Extend(int dir)
    {
        RoadmapWindow before = Window;
        window = RoadmapModel.Extend(before, dir);
        double by = dir < 0 ? (before.Start.DayNumber - Window.Start.DayNumber) * Window.Pd : 0;
        if (scrollTo is double to) scrollTo = to + by;   // a spot waiting for the next draw (a resolution change) moves with the columns added before it
        else shift += by;
        StateHasChanged();
    }

    /// <summary>The script: the scroll settled with these days (from the window's start) in view. The header names them; the first is kept as the view's spot.</summary>
    [JSInvokable]
    public async Task Seen(int first, int last)
    {
        (DateOnly First, DateOnly Last) now = (Window.Start.AddDays(first), Window.Start.AddDays(Math.Max(first, last)));
        if (now == seen) return;
        string label = RangeLabel;
        seen = now;
        if (RangeLabel != label) StateHasChanged();
        await Saved();
    }

    /// <summary>The script: a bar was dragged by <paramref name="days"/> days by an edge (start, end) or its middle (move); the new dates go to the board, which writes them.</summary>
    [JSInvokable]
    public async Task BarDragged(int id, string root, string edge, int days)
    {
        if (Groups.SelectMany(g => g.Rows).FirstOrDefault(r => r.Root == root && r.Item.Id == id) is not { } row) return;
        if (RoadmapModel.Dragged(row.Item, edge, days) is not { } to) return;
        await OnDates.InvokeAsync((root, id, to.Started, to.Due));
        // #wi274 1.14: an end let go on a sprint line asks, in a small menu, whether the item becomes a milestone on that day; any other drop asks nothing
        if (RoadmapModel.SprintsOf(Projects) is { } sprints && RoadmapModel.SprintDrop(row.Item, edge, to, sprints, Window.Pd) is DateOnly day)
        {
            asked = new MilestoneAsk(root, id, day, ++pickSeq);
            StateHasChanged();
        }
    }

    private sealed record MilestoneAsk(string Root, int Id, DateOnly Day, int Seq);
    private MilestoneAsk? asked;

    private void AskClosed()
    {
        asked = null;
        StateHasChanged();
    }

    private async Task MakeMilestone(MilestoneAsk ask) => await OnMakeMilestone.InvokeAsync((ask.Root, ask.Id, ask.Day));

    /// <summary>The script: the splitter on the items column's edge was dragged (or moved by key) to <paramref name="px"/>; null puts the default back (a double click). Kept with the view options.</summary>
    [JSInvokable]
    public async Task ItemsResized(int? px)
    {
        itemsPx = px is int w ? RoadmapModel.ItemsWidthOf(w) : null;
        StateHasChanged();
        await OnItemsWidth.InvokeAsync(itemsPx);
    }

    private Task Saved() => OnView.InvokeAsync((scale, seen.First, itemsOpen));

    /// <summary>
    /// The script (#n1022): Ctrl+wheel over the timeline, <paramref name="dir"/> above 0 for finer (wheel up: year, month, fortnight, week, day), below for coarser. The view is <paramref name="left"/>
    /// pixels from the window's start and <paramref name="width"/> wide. It is placed so that the today line stays where it is on screen, or the view's centre when today is out of view (#n1048).
    /// </summary>
    [JSInvokable]
    public async Task WheelScale(int dir, double left, double width)
    {
        int i = RoadmapModel.Scales.ToList().FindIndex(s => s.Key == scale) - Math.Sign(dir);
        if (i < 0 || i >= RoadmapModel.Scales.Count) return;
        double x = (Window.DayOf(Today) + 0.5) * Window.Pd;   // the anchor, in pixels from the window's start: the today line ...
        if (x < left || x > left + width) x = left + width / 2;   // ... or the centre
        double days = x / Window.Pd, at = x - left;
        DateOnly anchor = Window.Start.AddDays((int)Math.Floor(days));
        scale = RoadmapModel.Scales[i].Key;
        Place(anchor.AddDays(-(int)(at / RoadmapModel.PxPerDay(scale))));
        scrollTo = (Window.DayOf(anchor) + days - Math.Floor(days)) * Window.Pd - at;   // the anchor, as far into the view as it was
        StateHasChanged();
        await Saved();
    }

    private sealed record SprintPick(DateOnly Day, double Y, int Seq);
    private SprintPick? picked;
    private int pickSeq;

    /// <summary>A sprint line was clicked: its menu opens where the click was, offering a milestone on the line's day.</summary>
    private void SprintClicked(DateOnly day, MouseEventArgs e)
    {
        picked = new SprintPick(day, e.OffsetY, ++pickSeq);
        StateHasChanged();
    }

    private void SprintMenuClosed()
    {
        picked = null;
        StateHasChanged();
    }

    private async Task NewMilestone(DateOnly day)
    {
        if (RoadmapModel.SprintSource(Projects) is not { } source) return;
        await OnMilestone.InvokeAsync((source.Root, day));
    }

    private void GoToday()
    {
        Place(RoadmapModel.Lead(Today, scale));
        StateHasChanged();
    }

    private async Task Fold()
    {
        itemsOpen = itemsShut;
        StateHasChanged();
        await Saved();
    }

    private string Colour(RoadmapRow r)
    {
        RoadmapSource? p = Projects.FirstOrDefault(p => p.Root == r.Root);
        return BoardModel.ColourOf(r.Item, ColorBy, Today, p?.Colours);
    }

    /// <summary>The days in view, by month (by year at the year resolution).</summary>
    private string RangeLabel
    {
        get
        {
            Func<DateOnly, string> name = scale == "year" ? d => d.Year.ToString(CultureInfo.InvariantCulture) : Ui.Month;
            string a = name(seen.First), b = name(seen.Last);
            return a == b ? a : a + " – " + b;
        }
    }

    /// <summary>The header's upper line: the months across it (the years at the month and year resolutions), each from its first day to the next one's.</summary>
    private IEnumerable<(string Label, int X, int Days)> Spans
    {
        get
        {
            RoadmapWindow w = Window;
            bool years = scale is "month" or "year";
            for (DateOnly d = w.Start; d <= w.End;)
            {
                DateOnly next = years ? new DateOnly(d.Year, 1, 1).AddYears(1) : new DateOnly(d.Year, d.Month, 1).AddMonths(1);
                DateOnly end = next > w.End ? w.End.AddDays(1) : next;
                yield return (years ? d.Year.ToString(CultureInfo.InvariantCulture) : scale == "day" ? Ui.MonthLong(d) : Ui.Month(d), w.DayOf(d), end.DayNumber - d.DayNumber);
                d = next;
            }
        }
    }

    /// <summary>A column's tick: its day of the month, the month's short name at the month resolution, the year at the year resolution; "first" where a month (a year) begins in it.</summary>
    private (string Label, bool First) Tick(DateOnly day, int days) => scale switch
    {
        "month" => (day.ToString("MMM", CultureInfo.InvariantCulture), day.Month == 1),
        "year" => (day.Year.ToString(CultureInfo.InvariantCulture), false),
        _ => (day.Day.ToString(CultureInfo.InvariantCulture), day.Day <= days),
    };

    private static string Num(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private (RoadmapBar Bar, string Text)? GroupBar(IReadOnlyList<RoadmapRow> rows)
    {
        if (RoadmapModel.GroupSpan(rows.Select(r => r.Item)) is not { } span) return null;
        (DateOnly s, DateOnly e) = span;
        return RoadmapModel.Clip(s, e, Window) is { } bar ? (bar, $"{Ui.DayWithWeekday(s)} - {Ui.DayWithWeekday(e)}") : null;
    }

    private static string ToggleLabel(string name, bool shut) => (shut ? "Expand " : "Collapse ") + name;

    private void Toggle(string key, string? column = null)
    {
        if (column is not null && ColumnShut is not null) { OnColumnFold.InvokeAsync(column); return; }
        if (!collapsed.Remove(key)) collapsed.Add(key);
        StateHasChanged();
    }

    /// <summary>A group folded: a column's by the saved choice, a row's by the calendar's own folds.</summary>
    private bool Shut(string key, string? column) => column is not null && ColumnShut is not null ? ColumnShut(column) : collapsed.Contains(key);

    private static string Describe(WorkItem it) =>
        $"#wi{it.Id} {it.Title} · {it.Status}" + (it.Started is DateOnly s ? $" · started {Ui.Day(s)}" : "") + (it.Due is DateOnly d ? $" · due {Ui.Day(d)}" : "");
}
