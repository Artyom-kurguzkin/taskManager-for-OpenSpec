using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Notes;
using Notes.PublicDTOs;
using OpenSpecStore;
using Radzen;
using TaskManager.AppState;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi215 1.11-1.14 (owner, 4 Dec): a feed entry or the description is edited by a double-click (Shift-click does nothing there any more); the feed shows the app user's
/// entries by default; Ctrl+Tab cycles the item's and the Settings page's tabs (app.js presses the radios of the group marked data-ctrl-tab); Tab from a just-created item's
/// title goes into the description's editor.
/// </summary>
public sealed class EditingTheFeedByDoubleClickTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private const string Me = "Ann Owner", Agent = "Claude helper";
    private readonly DemoRepo repo = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-dblclick-settings-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        repo.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    private BunitContext NewContext()
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        SettingsStore settings = new(settingsFile);
        settings.Update(s => s with { Name = Me });
        ctx.Services.AddSingleton(settings);
        ctx.Services.AddSingleton<Workspace>();
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        return ctx;
    }

    /// <summary>An item with a description and one note of the app's user and one of an agent; the ids of the two notes.</summary>
    private (int Item, int Mine, int Agents) Item()
    {
        int item = repo.CreateItem("Feed item");
        using IDisposable inRepo = OpenSpecStoreApi.InRepo(repo.Path);
        Assert.True(WorkItemsApi.SetDescription(item, "The first post").Success);
        (bool ok, string why, int mine) = NotesApi.Create(item, Me);
        Assert.True(ok, why);
        Assert.True(NotesApi.SaveBody(mine, "my note").Success);
        (ok, why, int agents) = NotesApi.Create(item, Agent);
        Assert.True(ok, why);
        Assert.True(NotesApi.SaveBody(agents, "the agent's note").Success);
        return (item, mine, agents);
    }

    private IRenderedComponent<Worklog> Feed(BunitContext ctx, int item)
    {
        WorkItem shown;
        using (OpenSpecStoreApi.InRepo(repo.Path)) shown = WorkItemsApi.Get(item)!;
        IRenderedComponent<Worklog> feed = ctx.Render<Worklog>(p => p.Add(c => c.Item, shown).Add(c => c.Root, repo.Path));
        feed.WaitForElement(".wk-desc", Wait);
        return feed;
    }

    // #wi215 n993 (owner, 4 Dec): a double-click on a feed entry opens its menu (Edit, the conversions), as the right-click does; it no longer goes straight into the editor.
    [Fact(DisplayName = "A double-click on a note opens its menu with Edit and the conversions; Edit opens the editor; a Shift-click opens nothing")]
    public async Task DoubleClickOpensANotesMenu()
    {
        (int item, int mine, _) = Item();
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        feed.WaitForElement($".wk-e[data-note='{mine}']", Wait);

        await feed.InvokeAsync(() => feed.Find($".wk-e[data-note='{mine}']").Click(new MouseEventArgs { ShiftKey = true }));
        Assert.Empty(feed.FindAll("[role=menu]"));
        Assert.Empty(feed.FindAll(".wk-edit"));

        await feed.InvokeAsync(() => feed.Find($".wk-e[data-note='{mine}']").DoubleClick());
        feed.WaitForElement("[role=menu]", Wait);
        Assert.Empty(feed.FindAll(".wk-edit"));   // the menu, not the editor
        string[] choices = [.. feed.FindAll("[role=menu] [role=menuitem]").Select(i => i.TextContent.Trim())];
        Assert.Equal("Edit", choices[0]);
        Assert.Contains("Make it a subtask", choices);
        Assert.Contains("Make it a bug", choices);
        Assert.Contains("Make it a decision", choices);

        await feed.InvokeAsync(() => feed.FindAll("[role=menu] [role=menuitem]").First(i => i.TextContent.Trim() == "Edit").Click());
        feed.WaitForAssertion(() => Assert.Equal("my note", feed.Find(".wk-edit textarea").GetAttribute("value")), Wait);
    }

    // #wi215 1.35 (n1052): these events were drawn as their raw kind ("note-deleted") in the feed
    [Fact(DisplayName = "A deleted note, a resolved bug and a reopened bug read as sentences in the feed, not as raw event kinds")]
    public async Task EventsReadAsSentences()
    {
        (int item, int mine, int agents) = Item();
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            Assert.True(NotesApi.ConvertKind(agents, NoteKinds.Bug).Success);
            Assert.True(NotesApi.SetResolved(agents, true).Success);
            Assert.True(NotesApi.SetResolved(agents, false).Success);
            Assert.True(NotesApi.SetTitle(mine, "my note").Success);   // a draft that never got a title is not shown when it goes (#wi283)
            Assert.True(NotesApi.Delete(mine).Success);
        }
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = "all" }));
        feed.WaitForElement(".wk-e[data-kind='note-deleted']", Wait);
        string Text(string kind) => feed.Find($".wk-e[data-kind='{kind}']").TextContent;
        Assert.Contains("deleted", Text("note-deleted"));
        Assert.Contains("resolved bug", Text("bug-resolved"));
        Assert.Contains("reopened bug", Text("bug-reopened"));
        foreach (string kind in new[] { "note-deleted", "bug-resolved", "bug-reopened" }) Assert.DoesNotContain(kind, Text(kind));
    }

    // #wi215 1.40: the day menu (Shift-click on a date) picks by the same letters as Add entry
    [Fact(DisplayName = "The day menu shows Add entry's letters and a letter picks its entry")]
    public async Task DayMenuHasAddEntrysLetters()
    {
        (int item, _, _) = Item();
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);

        await feed.InvokeAsync(() => feed.Find(".wk-date").Click(new MouseEventArgs { ShiftKey = true }));
        feed.WaitForElement(".wk-day-menu [role=menuitem]", Wait);
        var keys = feed.FindAll(".wk-day-menu [role=menuitem]").ToDictionary(i => i.TextContent.Trim(), i => i.GetAttribute("data-key"));
        Assert.Equal(["n", "d", "b", "q", "p", "s", "l", "t", "c"],
            new[] { "Add note", "Add decision", "Add bug", "Add question", "Add pending decision", "Add subtask", "Link document", "Link test", "Link commit" }.Select(t => keys[t]));

        await feed.InvokeAsync(() => feed.Find(".wk-day-menu [role=menuitem][tabindex='0']").KeyDown(new KeyboardEventArgs { Key = "s" }));
        feed.WaitForElement(".wk-edit.wk-subtask-new", Wait);
    }

    // #wi215 n995 (owner, 4 Dec): Add entry > Subtask is written like a note, at the top of the feed with a description, marked as a subtask, and promoted on save in one step.
    [Fact(DisplayName = "Add entry's Subtask opens a green note editor at the top of the feed; on save its title becomes a subtask and its text stays in the note")]
    public async Task AddEntrySubtaskIsWrittenLikeANote()
    {
        (int item, _, _) = Item();
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);

        ui.WorklogOpen!.AddSubtask();
        feed.WaitForElement(".wk-edit.wk-subtask-new", Wait);
        Assert.Contains("wk-subtask-new", feed.FindAll(".wk-e")[0].ClassList);   // the first entry of the feed
        Assert.Empty(feed.FindAll(".wk-add-subtask"));   // no one-line box any more
        await feed.InvokeAsync(() => feed.Find(".wk-edit .wk-title-in").Input("Write the guide"));
        await feed.InvokeAsync(() => feed.Find(".wk-edit textarea").Input("What goes in it, and for whom"));
        await feed.InvokeAsync(() => feed.Find(".wk-edit").FocusOut());   // leaving the editor saves it

        await Quiet.WritersAsync();   // the save runs in the board writer, on the pool: its queue is empty once it ran
        Subtask? made;
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            made = WorkItemsApi.Get(item)?.Subtasks.SingleOrDefault(s => s.Text.StartsWith("Write the guide"));
            Assert.True(made is not null, "no subtask was made");
            (string _, int? noteId) = NotesApi.SubtaskReference(made!.Text);
            Assert.NotNull(noteId);
            Assert.True(NotesApi.Get(noteId!.Value)?.Body.Trim() == "What goes in it, and for whom", "the note does not hold the description");   // the note keeps the description
        }
        feed.WaitForAssertion(() => Assert.Empty(feed.FindAll(".wk-subtask-new")), Wait);
    }

    // #wi215 n1003 (owner, 4 Dec): the entry Add entry's Subtask saved was drawn as a plain note (yellow); a promoted note is a subtask entry: green, with the Subtask tag.
    [Fact(DisplayName = "An entry saved from Add entry's Subtask stays green in the feed with the Subtask tag")]
    public async Task SavedSubtaskEntryStaysGreen()
    {
        (int item, _, _) = Item();
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);

        ui.WorklogOpen!.AddSubtask();
        feed.WaitForElement(".wk-edit.wk-subtask-new", Wait);
        Assert.Contains("kind-subtasks", feed.Find(".wk-edit").ClassList);   // the draft wears the subtasks' colour too
        int draft = int.Parse(feed.Find(".wk-edit").GetAttribute("data-note") ?? "0");
        await feed.InvokeAsync(() => feed.Find(".wk-edit .wk-title-in").Input("test subtask"));
        await feed.InvokeAsync(() => feed.Find(".wk-edit textarea").Input("test subtask description"));
        await feed.InvokeAsync(() => feed.Find(".wk-edit").FocusOut());

        feed.WaitForAssertion(() =>
        {
            IElement row = feed.Find($"article.wk-e[data-note='{draft}']");
            Assert.Equal("subtask", row.GetAttribute("data-kind"));
            Assert.Contains("kind-subtasks", row.ClassList);
            Assert.Contains("wk-subtask", row.ClassList);
            Assert.Equal("Subtask", row.QuerySelector(".wk-tag")?.TextContent.Trim());
        }, Wait);
    }

    [Fact(DisplayName = "A note made a subtask from its menu shows in the feed as a subtask: green mark and the Subtask tag")]
    public async Task NoteMadeASubtaskShowsAsASubtask()
    {
        (int item, int mine, _) = Item();
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        feed.WaitForElement($".wk-e[data-note='{mine}']", Wait);
        Assert.Equal("note", feed.Find($".wk-e[data-note='{mine}']").GetAttribute("data-kind"));

        await feed.InvokeAsync(() => feed.Find($".wk-e[data-note='{mine}']").DoubleClick());
        feed.WaitForElement("[role=menu]", Wait);
        await feed.InvokeAsync(() => feed.FindAll("[role=menu] [role=menuitem]").First(i => i.TextContent.Trim() == "Make it a subtask").Click());

        feed.WaitForAssertion(() =>
        {
            IElement row = feed.Find($".wk-e[data-note='{mine}']");
            Assert.Equal("subtask", row.GetAttribute("data-kind"));
            Assert.Contains("kind-subtasks", row.ClassList);
            Assert.Equal("Subtask", row.QuerySelector(".wk-tag")?.TextContent.Trim());
        }, Wait);
        string css = AppCss();
        Assert.Matches(@"\.kind-subtasks\s*\{[^}]*--kind:\s*color-mix\(in srgb, var\(--green\)", css);   // the subtasks' colour is the theme's green
        Assert.Matches(@"\.wk-mark\s*\{[^}]*background:\s*var\(--kind", css);                         // every mark takes its kind's colour
    }

    // #wi215 1.21 (n1004): the filter chips and the feed share one colour per kind of entry: every row carries the class of the filter that shows or hides it.
    [Fact(DisplayName = "Every feed entry carries the colour class of the filter that shows or hides it")]
    public async Task FeedEntriesCarryTheirFiltersColourClass()
    {
        (int item, int mine, _) = Item();
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            (bool ok, string why, int decision) = NotesApi.Create(item, Me);
            Assert.True(ok, why);
            Assert.True(NotesApi.SaveBody(decision, "we decided").Success);
            Assert.True(NotesApi.ConvertKind(decision, NoteKinds.Decision).Success);
        }
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = "all" }));
        feed.WaitForElement(".wk-e[data-kind='decision']", Wait);

        Assert.Contains("kind-notes", feed.Find($".wk-e[data-note='{mine}']").ClassList);
        Assert.Contains("kind-decisions", feed.Find(".wk-e[data-kind='decision']").ClassList);
        Assert.Contains("kind-events", feed.Find(".wk-e[data-kind='created']").ClassList);
        Assert.All(feed.FindAll("article.wk-e:not(.wk-desc)"), e => Assert.Contains(e.ClassList, c => c.StartsWith("kind-")));
    }

    // #wi215 1.25-1.26 (n1012, n1013, owner 4 Dec): a subtask's or a bug's mark in the feed is its tick box: big enough to hit, empty while pending, ticked once done.

    /// <summary>The item with a pending subtask note, a done one, an open bug and a resolved one, all the app user's; their ids and the done subtask's number.</summary>
    private (int Item, int Pending, int Done, int Bug, int Fixed) ItemWithStates()
    {
        (int item, _, _) = Item();
        using IDisposable inRepo = OpenSpecStoreApi.InRepo(repo.Path);
        int Note(string body)
        {
            (bool ok, string why, int id) = NotesApi.Create(item, Me);
            Assert.True(ok, why);
            Assert.True(NotesApi.SaveBody(id, body).Success);
            return id;
        }
        int pending = Note("still to do"), done = Note("done already"), bug = Note("it breaks"), fixedBug = Note("it broke");
        Assert.True(NotesApi.ConvertToSubtask(pending).Success);
        (bool made, string message, string number) = NotesApi.ConvertToSubtask(done);
        Assert.True(made, message);
        Assert.True(WorkItemsApi.SetSubtaskDone(item, number, true).Success);
        Assert.True(NotesApi.ConvertKind(bug, NoteKinds.Bug).Success);
        Assert.True(NotesApi.ConvertKind(fixedBug, NoteKinds.Bug).Success);
        Assert.True(NotesApi.SetResolved(fixedBug, true).Success);
        return (item, pending, done, bug, fixedBug);
    }

    // #wi215 (owner, 8 Dec): the tick box on the rail is the entry's only checkbox; the tag no longer carries a small square of its own.
    [Fact(DisplayName = "A subtask or bug in the feed shows an empty square while pending and a ticked square once done, on its mark only; its tag has no square")]
    public async Task PendingAndDoneMarksDiffer()
    {
        (int item, int pending, int done, int bug, int fixedBug) = ItemWithStates();
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        feed.WaitForElement($".wk-e[data-note='{fixedBug}']", Wait);

        void Is(int note, string state)
        {
            IElement row = feed.Find($"article.wk-e[data-note='{note}']");
            IElement tick = row.QuerySelector(".wk-mark.wk-tick") ?? throw new Xunit.Sdk.XunitException($"#n{note} has no tick box");
            Assert.Equal("checkbox", tick.GetAttribute("role"));
            Assert.Equal(state == "done" ? "true" : "false", tick.GetAttribute("aria-checked"));
            Assert.Null(row.QuerySelector(".wk-tag")!.GetAttribute("data-state"));   // the tag is a plain word: no second box
        }
        Is(pending, "pending");
        Is(done, "done");
        Is(bug, "pending");
        Is(fixedBug, "done");

        string css = AppCss();
        Assert.Matches(@"\.wk-tick::before\s*\{[^}]*border:\s*2px solid var\(--kind\)", css);                     // pending: an empty square in the kind's colour
        Assert.Matches(@"\.wk-tick\[aria-checked=""true""\]::before\s*\{[^}]*content:\s*""✓""[^}]*background:\s*var\(--kind\)", css);   // done: the square filled and ticked
        Assert.DoesNotMatch(@"\.wk-tag\[data-state", css);                                                         // and no square drawn on the tag
    }

    [Fact(DisplayName = "A subtask's or bug's tick box in the feed is at least 18 px with a 28 px hit area, and a click ticks the subtask or resolves the bug")]
    public async Task TickBoxesAreBigAndTick()
    {
        (int item, int pending, _, int bug, _) = ItemWithStates();
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        feed.WaitForElement($".wk-e[data-note='{pending}'] .wk-tick", Wait);

        await feed.InvokeAsync(() => feed.Find($".wk-e[data-note='{pending}'] .wk-tick").Click());
        await feed.InvokeAsync(() => feed.Find($".wk-e[data-note='{bug}'] .wk-tick").Click());
        await Quiet.WritersAsync();   // the ticks are commands of the board writer, on the pool
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            bool ticked = WorkItemsApi.Get(item)?.Subtasks.Any(s => NotesApi.SubtaskReference(s.Text).Note == pending && s.Done) == true;
            Assert.True(ticked && NotesApi.Get(bug)?.ResolvedAt is not null, "the click did not tick the subtask and resolve the bug");
        }
        feed.WaitForAssertion(() => Assert.Equal("true", feed.Find($".wk-e[data-note='{pending}'] .wk-tick").GetAttribute("aria-checked")), Wait);

        string css = AppCss();
        Assert.Matches(@"\.wk-mark\.wk-tick\s*\{[^}]*width:\s*28px;[^}]*height:\s*28px", css);   // the hit area
        Assert.Matches(@"\.wk-tick::before\s*\{[^}]*width:\s*18px;[^}]*height:\s*18px", css);     // the box
        Assert.Matches(@"\.sub \.tick-hit\s*\{[^}]*width:\s*28px;[^}]*height:\s*28px", css);        // Linked tasks' boxes: the same hit area...
        Assert.Matches(@"\.sub \.tick-hit input\s*\{[^}]*width:\s*18px;[^}]*height:\s*18px", css);  // ...and box
    }

    // #wi215 1.27 (n1014, owner 4 Dec): Add entry > Subtask saved without a title showed as "New note"; the first line of the text is the subtask's title, and nothing written discards it.
    [Fact(DisplayName = "Add entry's Subtask saved with no title takes the text's first line as its title and keeps the text as its description")]
    public async Task UntitledSubtaskTakesItsFirstLine()
    {
        (int item, _, _) = Item();
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);

        ui.WorklogOpen!.AddSubtask();
        feed.WaitForElement(".wk-edit.wk-subtask-new", Wait);
        int draft = int.Parse(feed.Find(".wk-edit").GetAttribute("data-note") ?? "0");
        await feed.InvokeAsync(() => feed.Find(".wk-edit textarea").Input("Check the export\nfor every format"));
        await feed.InvokeAsync(() => feed.Find(".wk-edit").FocusOut());

        await Quiet.WritersAsync();
        using (OpenSpecStoreApi.InRepo(repo.Path))
            Assert.True(WorkItemsApi.Get(item)?.Subtasks.Any(s => s.Text == $"Check the export #n{draft}") == true && NotesApi.Get(draft)?.Title == "Check the export", "the subtask or the note's title is not the first line");
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.Equal("Check the export\nfor every format", NotesApi.Get(draft)!.Body.Trim());
        feed.WaitForAssertion(() =>
        {
            IElement row = feed.Find($"article.wk-e[data-note='{draft}']");
            Assert.Equal("subtask", row.GetAttribute("data-kind"));
            Assert.Equal("Check the export", row.QuerySelector(".wk-title")?.TextContent.Trim());
        }, Wait);
    }

    [Fact(DisplayName = "Add entry's Subtask saved with nothing written is discarded, never kept as a note")]
    public async Task EmptySubtaskIsDiscarded()
    {
        (int item, _, _) = Item();
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);

        ui.WorklogOpen!.AddSubtask();
        feed.WaitForElement(".wk-edit.wk-subtask-new", Wait);
        int draft = int.Parse(feed.Find(".wk-edit").GetAttribute("data-note") ?? "0");
        await feed.InvokeAsync(() => feed.Find(".wk-edit textarea").Input("  \n "));   // blanks only: nothing written
        await feed.InvokeAsync(() => feed.Find(".wk-edit").FocusOut());

        await Quiet.WritersAsync();
        using (OpenSpecStoreApi.InRepo(repo.Path))
            Assert.True(NotesApi.Get(draft) is null, "the empty subtask was kept as a note");
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.Empty(WorkItemsApi.Get(item)!.Subtasks);
        feed.WaitForAssertion(() => Assert.Empty(feed.FindAll($"article.wk-e[data-note='{draft}']")), Wait);
    }

    // #wi283: "deleted #n1143 New note" after "attached pasted-….png to #n1143": the Subtask draft with only an image was deleted with its image
    [Fact(DisplayName = "Add entry's Subtask left with only a pasted image keeps the note and its image, and nothing is deleted")]
    public async Task SubtaskDraftWithOnlyAnImageIsKept()
    {
        (int item, _, _) = Item();
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);

        ui.WorklogOpen!.AddSubtask();
        feed.WaitForElement(".wk-edit.wk-subtask-new", Wait);
        int draft = int.Parse(feed.Find(".wk-edit").GetAttribute("data-note") ?? "0");
        await feed.InvokeAsync(() => feed.Instance.PastedImage("pasted-1.png", Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 1, 2, 3])));
        await feed.InvokeAsync(() => feed.Find(".wk-edit").FocusOut());   // no title, no text: only the image

        await Quiet.WritersAsync();
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            Note kept = NotesApi.Get(draft) ?? throw new Xunit.Sdk.XunitException("the draft with an image was deleted");
            string image = Assert.Single(kept.Attachments);
            Assert.True(File.Exists(Path.Combine(repo.Path, image.Replace('/', Path.DirectorySeparatorChar))), "the image file is gone");
            Assert.Empty(WorkItemsApi.Get(item)!.Subtasks);   // a plain note, not a subtask
            Assert.DoesNotContain(WorkItemsApi.GetEvents(item), e => e.Kind == "note-deleted");
        }
        feed.WaitForAssertion(() => Assert.NotEmpty(feed.FindAll($"article.wk-e[data-note='{draft}']")), Wait);
    }

    [Fact(DisplayName = "A draft left with nothing in it goes without a trace in the feed: no deleted line, no added line")]
    public async Task DiscardedDraftLeavesNoRowInTheFeed()
    {
        (int item, _, _) = Item();
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = "all" }));

        ui.WorklogOpen!.AddSubtask();
        feed.WaitForElement(".wk-edit.wk-subtask-new", Wait);
        int draft = int.Parse(feed.Find(".wk-edit").GetAttribute("data-note") ?? "0");
        await feed.InvokeAsync(() => feed.Find(".wk-edit").FocusOut());

        await Quiet.WritersAsync();
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            Assert.Null(NotesApi.Get(draft));
            Assert.Contains(WorkItemsApi.GetEvents(item), e => e.Kind == "note-deleted");   // the tombstone stays in the log, for the sync
            Assert.DoesNotContain(NotesApi.GetWorklog(item), w => w.Kind == "note-deleted" || w.Text.StartsWith($"n{draft}:"));
        }
        feed.WaitForAssertion(() => Assert.Empty(feed.FindAll(".wk-e[data-kind='note-deleted'], .wk-e[data-kind='note-added']")), Wait);
    }

    // #wi215 1.32 (n1032, owner 5 Dec): a bug or a subtask entry is promoted to a work item of its own from its menu; any note is moved to another work item through a picker with a search box.
    private const string PromoteChoice = "Promote to a work item", MoveChoice = "Move to another work item…";

    private async Task<string[]> MenuOf(IRenderedComponent<Worklog> feed, int note)
    {
        await feed.InvokeAsync(() => feed.Find($".wk-e[data-note='{note}']").DoubleClick());
        feed.WaitForElement("[role=menu]", Wait);
        string[] choices = [.. feed.FindAll("[role=menu] [role=menuitem]").Select(i => i.TextContent.Trim())];
        await feed.InvokeAsync(() => feed.Find(".menu-backdrop").Click());
        feed.WaitForAssertion(() => Assert.Empty(feed.FindAll("[role=menu]")), Wait);
        return choices;
    }

    [Fact(DisplayName = "A bug's menu offers Promote to a work item and Move to another work item, a subtask's only the promotion, a plain note's only the move")]
    public async Task MenuOffersPromoteAndMove()
    {
        (int item, int pending, _, int bug, _) = ItemWithStates();
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        feed.WaitForElement($".wk-e[data-note='{bug}']", Wait);
        int note = int.Parse(feed.Find(".wk-e[data-kind='note']").GetAttribute("data-note")!);

        string[] subtask = await MenuOf(feed, pending), bugs = await MenuOf(feed, bug), notes = await MenuOf(feed, note);
        Assert.Contains(PromoteChoice, subtask);
        Assert.DoesNotContain(MoveChoice, subtask);   // the note stays with the subtask line that refers to it
        Assert.Contains(PromoteChoice, bugs);
        Assert.Contains(MoveChoice, bugs);
        Assert.DoesNotContain(PromoteChoice, notes);
        Assert.Contains(MoveChoice, notes);
    }

    [Fact(DisplayName = "Promote to a work item makes a Backlog item titled after the entry with its text and a from line as the description, labelled bug for a bug, and ticks the subtask or resolves the bug")]
    public async Task PromoteMakesAWorkItem()
    {
        (int item, int pending, _, int bug, _) = ItemWithStates();
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        feed.WaitForElement($".wk-e[data-note='{bug}']", Wait);

        async Task<WorkItem> Promote(int note)
        {
            await feed.InvokeAsync(() => feed.Find($".wk-e[data-note='{note}']").DoubleClick());
            feed.WaitForElement("[role=menu]", Wait);
            await feed.InvokeAsync(() => feed.FindAll("[role=menu] [role=menuitem]").First(i => i.TextContent.Trim() == PromoteChoice).Click());
            await Quiet.WritersAsync();   // the promotion is one command of the board writer, on the pool
            WorkItem? made;
            using (OpenSpecStoreApi.InRepo(repo.Path))
                made = WorkItemsApi.GetAll().FirstOrDefault(w => w.Id != item && WorkItemsApi.GetDescription(w.Id).Contains($"#n{note}"));
            Assert.True(made is not null, "no work item was made from the entry");
            feed.WaitForAssertion(() => Assert.Equal("true", feed.Find($".wk-e[data-note='{note}'] .wk-tick").GetAttribute("aria-checked")), Wait);
            Assert.True(repo.Events(made!.Id).Any(e => e.Kind == "made-from-note"), "the new item's feed does not say where it came from");
            using IDisposable read = OpenSpecStoreApi.InRepo(repo.Path);
            return WorkItemsApi.Get(made!.Id)!;   // as it is once every write landed
        }

        WorkItem fromSubtask = await Promote(pending), fromBug = await Promote(bug);
        using IDisposable inRepo = OpenSpecStoreApi.InRepo(repo.Path);
        Assert.Equal("still to do", fromSubtask.Title);
        Assert.Equal("Backlog", fromSubtask.Status);
        Assert.Null(fromSubtask.Label);
        string description = WorkItemsApi.GetDescription(fromSubtask.Id);
        Assert.Contains("still to do", description);
        Assert.Contains($"from #wi{item} #n{pending}", description);
        Assert.True(WorkItemsApi.Get(item)!.Subtasks.Single(s => NotesApi.SubtaskReference(s.Text).Note == pending).Done);
        Assert.Contains(repo.Events(item), e => e.Kind == "note-promoted" && e.Text.Contains($"#n{pending}") && e.Text.Contains($"#wi{fromSubtask.Id}"));
        Assert.Contains(repo.Events(fromSubtask.Id), e => e.Kind == "made-from-note" && e.Text.Contains($"#wi{item}"));

        Assert.Equal("it breaks", fromBug.Title);
        Assert.Equal("bug", fromBug.Label);
        Assert.Equal("Backlog", fromBug.Status);
        Assert.Contains($"from #wi{item} #n{bug}", WorkItemsApi.GetDescription(fromBug.Id));
        Assert.NotNull(NotesApi.Get(bug)!.ResolvedAt);
        Assert.Equal(fromBug.Features.Select(f => f.Path), WorkItemsApi.Get(item)!.Features.Select(f => f.Path));
    }

    [Fact(DisplayName = "Move to another work item opens a picker that filters by number and title; picking moves the note with its attachments to that item and logs the move in both feeds")]
    public async Task MoveNoteToAnotherItem()
    {
        (int item, int mine, _) = Item();
        int other = repo.CreateItem("Other home"), third = repo.CreateItem("Elsewhere");
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.True(NotesApi.AttachBytes(mine, "shot.png", [0x89, 0x50, 0x4E, 0x47, 1, 2, 3]).Success);
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        feed.WaitForElement($".wk-e[data-note='{mine}']", Wait);

        await feed.InvokeAsync(() => feed.Find($".wk-e[data-note='{mine}']").DoubleClick());
        feed.WaitForElement("[role=menu]", Wait);
        await feed.InvokeAsync(() => feed.FindAll("[role=menu] [role=menuitem]").First(i => i.TextContent.Trim() == MoveChoice).Click());
        feed.WaitForElement(".menu-filter", Wait);
        string[] offered = [.. feed.FindAll("[role=menu] [role=menuitem]").Select(i => i.TextContent.Trim())];
        Assert.Contains(offered, o => o.Contains($"#wi{other}") && o.Contains("Other home"));
        Assert.Contains(offered, o => o.Contains($"#wi{third}"));
        Assert.DoesNotContain(offered, o => o.Contains($"#wi{item}"));   // not the item the note is in

        await feed.InvokeAsync(() => feed.Find(".menu-filter").Input("other"));
        feed.WaitForAssertion(() => Assert.Single(feed.FindAll("[role=menu] [role=menuitem]")), Wait);   // the search narrows the list as you type
        await feed.InvokeAsync(() => feed.Find(".menu-filter").Input($"wi{third}"));
        feed.WaitForAssertion(() => Assert.Contains($"#wi{third}", Assert.Single(feed.FindAll("[role=menu] [role=menuitem]")).TextContent), Wait);   // by number too
        await feed.InvokeAsync(() => feed.Find(".menu-filter").Input("Other"));
        await feed.InvokeAsync(() => feed.Find("[role=menu] [role=menuitem]").Click());

        await Quiet.WritersAsync();   // the move is one command of the board writer, on the pool
        Note? moved;
        using (OpenSpecStoreApi.InRepo(repo.Path))
            moved = NotesApi.Get(mine);
        Assert.True(moved?.WorkItemId == other && repo.Events(other).Any(e => e.Kind == "note-moved-in"), "the note did not move");   // the events are the move's last writes
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            Assert.StartsWith(WorkItemsApi.Get(other)!.Path, moved!.Path);   // the file lives in the other item's folder, under its own number still
            Assert.Equal("my note", moved.Body.Trim());
            string attachment = Assert.Single(moved.Attachments);
            Assert.Contains($"/wi{other}/n{mine}/", attachment);
            Assert.True(File.Exists(Path.Combine(repo.Path, attachment)), attachment);
            Assert.False(Directory.Exists(Path.Combine(repo.Path, "local", "task-tracking", $"wi{item}", $"n{mine}")));
        }
        Assert.Contains(repo.Events(item), e => e.Kind == "note-moved" && e.Text.Contains($"#n{mine}") && e.Text.Contains($"#wi{other}"));
        Assert.Contains(repo.Events(other), e => e.Kind == "note-moved-in" && e.Text.Contains($"#n{mine}") && e.Text.Contains($"#wi{item}"));
        feed.WaitForAssertion(() => Assert.Empty(feed.FindAll($".wk-e[data-note='{mine}']")), Wait);
    }

    private static string AppCss()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "css", "app.css"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, "TaskManager", "wwwroot", "css", "app.css"));
    }

    [Fact(DisplayName = "A double-click on the description edits it in place; a Shift-click opens nothing")]
    public async Task DoubleClickEditsTheDescription()
    {
        (int item, _, _) = Item();
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);

        try { await feed.InvokeAsync(() => feed.Find(".wk-desc").Click(new MouseEventArgs { ShiftKey = true })); }
        catch (MissingEventHandlerException) { }   // the description has no click handler at all
        Assert.Empty(feed.FindAll("[role=menu]"));
        Assert.Empty(feed.FindAll(".wk-first textarea"));

        await feed.InvokeAsync(() => feed.Find(".wk-desc").DoubleClick());
        feed.WaitForAssertion(() => Assert.Equal("The first post", feed.Find(".wk-first textarea").GetAttribute("value")), Wait);
    }

    [Fact(DisplayName = "No hint on the feed's entries or description mentions Shift-click; they say double-click")]
    public async Task HintsSayDoubleClick()
    {
        (int item, int mine, _) = Item();
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        feed.WaitForElement($".wk-e[data-note='{mine}']", Wait);

        IElement[] hinted = [.. feed.FindAll(".wk-e[data-hint]")];
        Assert.NotEmpty(hinted);
        Assert.All(hinted, e => Assert.DoesNotContain("Shift", e.GetAttribute("data-hint")));
        Assert.Contains("Double-click", feed.Find(".wk-desc").GetAttribute("data-hint"));
        Assert.Contains("Double-click", feed.Find($".wk-e[data-note='{mine}']").GetAttribute("data-hint"));
    }

    [Fact(DisplayName = "The feed shows only the app user's entries by default, and everyone's once the who filter says so")]
    public async Task FeedShowsMyEntriesByDefault()
    {
        (int item, int mine, int agents) = Item();
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);

        feed.WaitForElement($".wk-e[data-note='{mine}']", Wait);
        Assert.Empty(feed.FindAll($".wk-e[data-note='{agents}']"));
        Assert.Equal(Me, ui.WorklogFilter.Who);

        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = "all" }));
        feed.WaitForElement($".wk-e[data-note='{agents}']", Wait);
    }

    [Fact(DisplayName = "Ctrl+Tab's tab groups: the work item's Worklog and Linked tasks, and the Settings page's tabs")]
    public async Task CtrlTabGroups()
    {
        (int item, _, _) = Item();
        await using BunitContext ctx = NewContext();
        IRenderedComponent<WorkItemPage> page = ctx.Render<WorkItemPage>(p => p.Add(c => c.Id, item));
        page.WaitForElement("[data-ctrl-tab]", Wait);
        // The page still draws as its pool reads land, so its DOM is read on the renderer's thread only: bUnit's Nodes cache, read from the test's thread while a draw
        // updates the markup, could keep the older markup and its event handler ids, and the Change below then hit a handler the newer draw removed.
        await page.InvokeAsync(() =>
        {
            IElement group = Assert.Single(page.FindAll("[data-ctrl-tab]"));
            Assert.Equal(["worklog", "linked"], group.QuerySelectorAll("input[type=radio]").Select(r => r.GetAttribute("value")));
            page.Find("[data-ctrl-tab] input[value=linked]").Change(true);   // what app.js's Ctrl+Tab does: the next radio of the group
        });
        page.WaitForAssertion(() => Assert.NotNull(page.Find("[data-ctrl-tab] input[value=linked][checked]")), Wait);

        IRenderedComponent<SettingsPage> settings = ctx.Render<SettingsPage>();
        await settings.InvokeAsync(() =>
        {
            IElement tabs = Assert.Single(settings.FindAll("[data-ctrl-tab]"));
            Assert.Contains("general", tabs.QuerySelectorAll("input[type=radio]").Select(r => r.GetAttribute("value")));
        });
    }

    [Fact(DisplayName = "app.js routes Ctrl+N to the button marked data-ctrl-n and Ctrl+Tab / Ctrl+Shift+Tab to the radios of the group marked data-ctrl-tab")]
    public void AppJsRoutesTheShortcuts()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "js", "app.js"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        string js = File.ReadAllText(Path.Combine(dir!, "TaskManager", "wwwroot", "js", "app.js"));
        Assert.Contains("[data-ctrl-n=entry]", js);
        Assert.Contains("[data-ctrl-n=item]", js);
        Assert.Contains("[data-ctrl-tab]", js);
    }

    [Fact(DisplayName = "Tab from a just-created item's title opens the description's editor with the caret in it; on an older item Tab does not")]
    public async Task TabFromANewTitleEditsTheDescription()
    {
        int older = repo.CreateItem("Older item");
        int fresh = repo.CreateItem("New work item");
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();

        IRenderedComponent<WorkItemPage> old = ctx.Render<WorkItemPage>(p => p.Add(c => c.Id, older));
        old.WaitForElement(".wk-desc", Wait);
        await old.InvokeAsync(() => old.Find(".title-in").KeyDown(new KeyboardEventArgs { Key = "Tab" }));
        Assert.Empty(old.FindAll(".wk-first textarea"));
        old.Dispose();

        ui.JustCreated = fresh;   // what New work item sets before it opens the page
        IRenderedComponent<WorkItemPage> page = ctx.Render<WorkItemPage>(p => p.Add(c => c.Id, fresh));
        page.WaitForElement(".wk-desc", Wait);
        Assert.Contains(ctx.JSInterop.Invocations, i => i.Identifier == "Blazor._internal.domWrapper.focus");   // the title has the focus
        await page.InvokeAsync(() => page.Find(".title-in").KeyDown(new KeyboardEventArgs { Key = "Tab" }));
        page.WaitForElement(".wk-first textarea", Wait);
        Assert.Null(ui.JustCreated);   // once: a second visit is an older item's
    }

    // #wi258 n999 (owner, 4 Dec): a picture pasted into the description (a markdown image with a repository-relative path under the attachments folder) shows as the image,
    // as a note's attachment does, in the description, and while it is edited above the text box (under the box, the box filling the window pushed it out of sight).
    [Fact(DisplayName = "A picture pasted into the description shows as the image in the description, and above the text box while it is edited")]
    public async Task PastedPictureShowsInTheDescription()
    {
        int item = repo.CreateItem("With a picture");
        (bool ok, string path) = NotesApi.AttachItemImage(repo.Path, item, "pasted-1.png", [0x89, 0x50, 0x4E, 0x47, 1, 2, 3]);
        Assert.True(ok, path);
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.True(WorkItemsApi.SetDescription(item, "The words" + Environment.NewLine + Environment.NewLine + $"![]({path})").Success);
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);

        feed.WaitForAssertion(() => Assert.StartsWith("data:image/png;base64,", feed.Find(".wk-desc .desc img").GetAttribute("src")), Wait);
        Assert.DoesNotContain("![](", feed.Find(".wk-desc").TextContent);

        await feed.InvokeAsync(() => feed.Find(".wk-desc").DoubleClick());
        feed.WaitForAssertion(() => Assert.StartsWith("data:image/png;base64,", feed.Find(".wk-first .wk-edit .wk-atts img").GetAttribute("src")), Wait);
        List<string> order = [.. feed.Find(".wk-first .wk-edit .wk-main").Children.Select(c => c.ClassList.Contains("wk-atts") ? "preview" : c.LocalName)];
        Assert.True(order.IndexOf("preview") < order.IndexOf("textarea"), string.Join(", ", order));
    }

    // #wi215 1.29 (n1020, reopened n1047): the author and time share the header line (a flex row, the author and time pushed right), the text and pictures are plain blocks below it; the grid that
    // gave the time a column of its own let a wide picture squeeze the header column to a letter.
    // #wi215 1.29 / bug n1047 (owner, 5 and 8 Dec, reopened twice): the author and time share the header line with the title, never a column or a row of their own; the title, text and
    // pictures reflow at any width. The meta floats at the right end of the first line (first in the line's markup, so it is on the first line), the title and text wrap around it.
    [Fact(DisplayName = "A feed entry's author and time float at the right of its first line, the title and text wrap around them; no column or row of their own")]
    public async Task AuthorAndTimeShareTheHeaderLine()
    {
        (int item, int mine, _) = Item();
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.True(NotesApi.AttachBytes(mine, "shot.png", [0x89, 0x50, 0x4E, 0x47, 1, 2, 3]).Success);
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter.ShowAllKinds() with { Who = "all" }));   // the events too
        feed.WaitForElement(".wk-list .wk-ev", Wait);
        feed.WaitForElement($".wk-e[data-note='{mine}'] .wk-atts img", Wait);
        var entry = feed.Find($".wk-e[data-note='{mine}']");
        Assert.NotNull(entry.QuerySelector(".wk-line > .wk-meta:first-child"));         // the author and time open the header line, so they float on its first line...
        Assert.Single(entry.QuerySelectorAll(".wk-meta"));
        Assert.Null(entry.QuerySelector(".wk-atts")!.Closest(".wk-line"));               // ...and the pictures are not in it
        Assert.Null(entry.QuerySelector(".wk-body")?.Closest(".wk-line"));
        foreach (var e in feed.FindAll(".wk-list .wk-e")) Assert.NotNull(e.QuerySelector(".wk-line > .wk-meta:first-child"));   // an event's too

        string css = AppCss();
        Assert.Matches(@"\.wk-meta\s*\{[^}]*float:\s*right", css);                          // at the right end of the first line; the title and text flow around it
        Assert.DoesNotMatch(@"\.wk-line\s*\{[^}]*display:\s*flex", css);                     // not a flex row, whose wrap put the meta on a row of its own under a long title
        Assert.Matches(@"\.wk-main\s*\{[^}]*display:\s*flow-root", css);                    // the float stays inside its entry
        Assert.DoesNotMatch(@"\.wk-main\s*\{[^}]*display:\s*contents", css);            // no shared grid for a picture to distort
    }

    // #wi215 1.37 (n1081, owner 8 Dec): an entry edited today shows under today, not under the day it was written; its writing stays as an event on that day.
    [Fact(DisplayName = "A note written on an earlier day and edited today shows under today, and its writing stays as an event on the day it was written")]
    public async Task EditedNoteMovesToTheDayOfItsEdit()
    {
        int item = repo.CreateItem("Feed item");
        DateTime then = DateTime.Today.AddDays(-3).AddHours(9);
        int edited, untouched;
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            (bool ok, string why, edited) = NotesApi.Create(item, Me, then);
            Assert.True(ok, why);
            (ok, why, untouched) = NotesApi.Create(item, Me, then);
            Assert.True(ok, why);
            Assert.True(NotesApi.SaveBody(edited, "the big description, edited today").Success);
        }
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter.ShowAllKinds() with { Who = "all" }));
        string today = $".wk-day[data-day='{DateTime.Today:yyyy-MM-dd}']", earlier = $".wk-day[data-day='{then:yyyy-MM-dd}']";
        feed.WaitForElement($"{today} .wk-e[data-note='{edited}']", Wait);                  // edited today: under today
        Assert.Empty(feed.FindAll($"{earlier} .wk-e[data-note='{edited}']"));
        Assert.NotNull(feed.Find($"{earlier} .wk-e[data-note='{untouched}']"));            // never edited since: where it was written
        var written = feed.FindAll($"{earlier} .wk-e[data-kind='note-added']");             // the writing of the edited one, an event on its own day
        Assert.Contains(written, e => e.TextContent.Contains($"#n{edited}"));
        Assert.DoesNotContain(written, e => e.TextContent.Contains($"#n{untouched}"));     // a note still on its day needs no second line
    }

    // #wi215 1.37 (n1100, owner 8 Dec): the edit must re-place the entry at once, not only on the next load of the page. Editing in place showed the saved text in the row
    // where it stood (its own echo of the write is skipped), so the entry stayed under its old day until the item was closed and opened again.
    [Fact(DisplayName = "A note or subtask entry edited in place jumps to the top of today's feed at once, without reopening the item")]
    public async Task EditedEntryJumpsToTodayWithoutReopening()
    {
        int item = repo.CreateItem("Feed item");
        DateTime then = DateTime.Today.AddDays(-3).AddHours(9);
        int plain, subtask;
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            (bool ok, string why, plain) = NotesApi.Create(item, Me, then);
            Assert.True(ok, why);
            (ok, why, subtask) = NotesApi.Create(item, Me, then);
            Assert.True(ok, why);
            using (Events.Quiet())   // written long ago: no edit event of today
            {
                Assert.True(NotesApi.SaveBody(plain, "an old note").Success);
                Assert.True(NotesApi.SaveBody(subtask, "an old subtask").Success);
                Assert.True(NotesApi.SaveAsSubtask(subtask, null, "Old subtask").Success);
            }
        }
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter.ShowAllKinds() with { Who = "all" }));
        string today = $".wk-day[data-day='{DateTime.Today:yyyy-MM-dd}']", earlier = $".wk-day[data-day='{then:yyyy-MM-dd}']";
        feed.WaitForElement($"{earlier} .wk-e[data-note='{subtask}']", Wait);
        Assert.Empty(feed.FindAll($"{today} .wk-e[data-note='{subtask}']"));

        foreach ((int id, string text) in new[] { (subtask, "the subtask, edited just now"), (plain, "the note, edited just now") })
        {
            await Task.Delay(1100);   // events are stamped to the second: the second edit is later than the first
            await feed.InvokeAsync(() => feed.Find($".wk-e[data-note='{id}']").DoubleClick());
            feed.WaitForElement("[role=menu]", Wait);
            await feed.InvokeAsync(() => feed.FindAll("[role=menu] [role=menuitem]").First(i => i.TextContent.Trim() == "Edit").Click());
            feed.WaitForElement(".wk-edit textarea", Wait);
            await feed.InvokeAsync(() => feed.Find(".wk-edit textarea").Input(text));
            await feed.InvokeAsync(() => feed.Find(".wk-edit").FocusOut());
            // under today, in this very page: nothing closed, nothing reopened
            feed.WaitForAssertion(() => Assert.NotNull(feed.Find($"{today} .wk-e[data-note='{id}']")), Wait);
            Assert.Empty(feed.FindAll($"{earlier} .wk-e[data-note='{id}']"));
        }
        // the last one edited is on top of the day
        string[] order = [.. feed.FindAll($"{today} .wk-e[data-note]").Select(e => e.GetAttribute("data-note")!)];
        Assert.Equal([plain.ToString(), subtask.ToString()], order.Take(2));
    }

    // #wi215 1.35 (n1052, owner 6 Dec): two more kinds of entry next to the decision and the bug: a question and a pending decision.
    [Fact(DisplayName = "A note's menu offers Make it a question and Make it a pending decision; picking one tags the entry Question or Pending decision")]
    public async Task MenuMakesAQuestionAndAPendingDecision()
    {
        (int item, int mine, _) = Item();
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        feed.WaitForElement($".wk-e[data-note='{mine}']", Wait);
        await feed.InvokeAsync(() => feed.Find($".wk-e[data-note='{mine}']").DoubleClick());
        feed.WaitForElement("[role=menu]", Wait);
        string[] choices = [.. feed.FindAll("[role=menu] [role=menuitem]").Select(i => i.TextContent.Trim())];
        Assert.Contains("Make it a question", choices);
        Assert.Contains("Make it a pending decision", choices);

        await feed.InvokeAsync(() => feed.FindAll("[role=menu] [role=menuitem]").First(i => i.TextContent.Trim() == "Make it a question").Click());
        feed.WaitForAssertion(() => Assert.Equal("Question", feed.Find($".wk-e[data-note='{mine}'] .wk-tag").TextContent.Trim()), Wait);
        Assert.Contains("kind-questions", feed.Find($".wk-e[data-note='{mine}']").ClassList);

        await feed.InvokeAsync(() => feed.Find($".wk-e[data-note='{mine}']").DoubleClick());
        feed.WaitForElement("[role=menu]", Wait);
        var items = feed.FindAll("[role=menu] [role=menuitem]").Select(i => i.TextContent.Trim()).ToList();
        Assert.DoesNotContain("Make it a question", items);   // it is one already
        await feed.InvokeAsync(() => feed.FindAll("[role=menu] [role=menuitem]").First(i => i.TextContent.Trim() == "Make it a pending decision").Click());
        feed.WaitForAssertion(() => Assert.Equal("Pending decision", feed.Find($".wk-e[data-note='{mine}'] .wk-tag").TextContent.Trim()), Wait);
        Assert.Contains("kind-pending", feed.Find($".wk-e[data-note='{mine}']").ClassList);
    }

    [Fact(DisplayName = "A question is filtered by its Questions chip and a pending decision by its Pending chip")]
    public async Task QuestionsAndPendingDecisionsHaveTheirChips()
    {
        (int item, int plain, _) = Item();
        int question, pending;
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            int Note(string body, string kind)
            {
                (bool ok, string why, int id) = NotesApi.Create(item, Me, DateTime.Now, kind);
                Assert.True(ok, why);
                Assert.True(NotesApi.SaveBody(id, body).Success);
                return id;
            }
            question = Note("which database", NoteKinds.Question);
            pending = Note("buy or build", NoteKinds.PendingDecision);
        }
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        feed.WaitForElement($".wk-e[data-note='{question}']", Wait);
        Assert.Equal("Question", feed.Find($".wk-e[data-note='{question}'] .wk-tag").TextContent.Trim());
        Assert.Equal("Pending decision", feed.Find($".wk-e[data-note='{pending}'] .wk-tag").TextContent.Trim());
        Assert.Contains("Questions", WorklogFilters.Kinds);
        Assert.Contains("Pending", WorklogFilters.Kinds);

        await feed.InvokeAsync(() => ui.ClickWorklogKind("Questions"));
        feed.WaitForAssertion(() => Assert.Empty(feed.FindAll($".wk-e[data-note='{plain}']")), Wait);
        Assert.NotEmpty(feed.FindAll($".wk-e[data-note='{question}']"));
        Assert.Empty(feed.FindAll($".wk-e[data-note='{pending}']"));

        await feed.InvokeAsync(() => ui.ClickWorklogKind("Pending"));
        feed.WaitForElement($".wk-e[data-note='{pending}']", Wait);
        Assert.NotEmpty(feed.FindAll($".wk-e[data-note='{question}']"));
        Assert.Empty(feed.FindAll($".wk-e[data-note='{plain}']"));
    }

    // #wi215 1.30 (n1023, owner 5 Dec): a picture attached to a note, or embedded in the description, can be taken off again while editing.
    [Fact(DisplayName = "While a note or the description is edited, each attached picture has a Remove button: the note's attachment goes, the description's image link goes from the text")]
    public async Task EditorsRemoveAttachedPictures()
    {
        (int item, int mine, _) = Item();
        string path;
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            Assert.True(NotesApi.AttachBytes(mine, "shot.png", [0x89, 0x50, 0x4E, 0x47, 1, 2, 3]).Success);
            (bool ok, path) = NotesApi.AttachItemImage(repo.Path, item, "pasted-1.png", [0x89, 0x50, 0x4E, 0x47, 1, 2, 3]);
            Assert.True(ok, path);
            Assert.True(WorkItemsApi.SetDescription(item, "The words" + Environment.NewLine + Environment.NewLine + $"![]({path})").Success);
        }
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        feed.WaitForElement($".wk-e[data-note='{mine}'] .wk-atts img", Wait);
        Assert.Empty(feed.FindAll($".wk-e[data-note='{mine}'] .wk-atts .att-x"));   // read-only: no Remove

        await feed.InvokeAsync(() => feed.Find($".wk-e[data-note='{mine}']").DoubleClick());
        feed.WaitForElement("[role=menu]", Wait);
        await feed.InvokeAsync(() => feed.FindAll("[role=menu] [role=menuitem]").First(i => i.TextContent.Trim() == "Edit").Click());
        feed.WaitForElement(".wk-edit .wk-atts .att-x", Wait);
        await feed.InvokeAsync(() => feed.Find(".wk-edit .wk-atts .att-x").Click());
        await Quiet.WritersAsync();
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.True(NotesApi.Get(mine)?.Attachments.Count == 0, "the attachment stayed on the note");
        feed.WaitForAssertion(() => Assert.Empty(feed.FindAll(".wk-edit .wk-atts img")), Wait);

        await feed.InvokeAsync(() => feed.Find(".wk-edit").FocusOut());
        await feed.InvokeAsync(() => feed.Find(".wk-desc").DoubleClick());
        feed.WaitForElement(".wk-first .wk-edit .wk-atts .att-x", Wait);
        await feed.InvokeAsync(() => feed.Find(".wk-first .wk-edit .wk-atts .att-x").Click());
        feed.WaitForAssertion(() => Assert.DoesNotContain("![](", feed.Find(".wk-first .wk-edit textarea").GetAttribute("value")), Wait);
        await feed.InvokeAsync(() => feed.Find(".wk-first .wk-edit").FocusOut());
        await Quiet.WritersAsync();
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.True(WorkItemsApi.GetDescription(item).Trim() == "The words", "the description kept the picture's link");
    }

    // #wi215 1.31 (n1024, owner 5 Dec): a note whose text only repeats its title said it twice.
    [Fact(DisplayName = "A note whose text is its title again shows the title line only; one whose text differs shows both")]
    public async Task TextThatRepeatsTheTitleShowsOnce()
    {
        (int item, int mine, _) = Item();
        int twice;
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            (bool ok, string why, int id) = NotesApi.Create(item, Me);
            Assert.True(ok, why);
            twice = id;
            Assert.True(NotesApi.SetTitle(twice, "Fix the lamp").Success);
            Assert.True(NotesApi.SaveBody(twice, "  fix the LAMP \n").Success);
            Assert.True(NotesApi.SetTitle(mine, "A title of its own").Success);
        }
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        feed.WaitForElement($".wk-e[data-note='{twice}']", Wait);

        Assert.Equal("Fix the lamp", feed.Find($".wk-e[data-note='{twice}'] .wk-title").TextContent);
        Assert.Empty(feed.FindAll($".wk-e[data-note='{twice}'] .wk-body"));
        Assert.Equal("A title of its own", feed.Find($".wk-e[data-note='{mine}'] .wk-title").TextContent);
        Assert.Contains("my note", feed.Find($".wk-e[data-note='{mine}'] .wk-body").TextContent);
    }

    // #wi215 1.36 (n1060, owner 6 Dec): a plain note saved with the default title "New note" shows no bold heading, as a decision or bug with its default title does; its text stays.
    [Fact(DisplayName = "A note saved without a title shows no New note heading, only its text")]
    public async Task UntitledNoteShowsNoNewNoteHeading()
    {
        (int item, int mine, _) = Item();
        int untitled;
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            (bool ok, string why, int id) = NotesApi.Create(item, Me);
            Assert.True(ok, why);
            untitled = id;
            Assert.True(NotesApi.SaveBody(untitled, "a note with no title").Success);
        }
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        feed.WaitForElement($".wk-e[data-note='{untitled}']", Wait);

        Assert.Empty(feed.FindAll($".wk-e[data-note='{untitled}'] .wk-title"));
        Assert.DoesNotContain("New note", feed.Find($".wk-e[data-note='{untitled}']").TextContent);
        Assert.Contains("a note with no title", feed.Find($".wk-e[data-note='{untitled}'] .wk-body").TextContent);
    }

    // #wi215 1.33 (n1025, owner 5 Dec): with Bugs and Subtasks chosen alone, the subtask events (added, ticked...) still showed; they are events, shown with Events.
    [Fact(DisplayName = "With only Bugs and Subtasks chosen the feed shows the bug and subtask notes but not their events; the events come back once Events is chosen too")]
    public async Task SubtaskEventsNeedTheEventsChip()
    {
        (int item, int pending, _, int bug, _) = ItemWithStates();
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Worklog> feed = Feed(ctx, item);
        feed.WaitForElement($".wk-e[data-note='{bug}']", Wait);
        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = "all" }));   // the events are the app's, not the user's
        feed.WaitForElement(".wk-e[data-kind='subtask-added']", Wait);   // every chip on: the events show

        await feed.InvokeAsync(() => ui.FilterWorklog(new WorklogFilters(Notes: false, Decisions: false, Events: false, Links: false, Subtasks: true, Edits: false, Who: "all", Bugs: true)));
        feed.WaitForAssertion(() => Assert.Empty(feed.FindAll(".wk-e[data-kind='subtask-added']")), Wait);
        Assert.Empty(feed.FindAll(".wk-e[data-kind='subtask-done']"));
        Assert.NotEmpty(feed.FindAll($".wk-e[data-note='{pending}']"));
        Assert.NotEmpty(feed.FindAll($".wk-e[data-note='{bug}']"));

        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Events = true }));
        feed.WaitForElement(".wk-e[data-kind='subtask-added']", Wait);
    }

    // #wi215 1.34 (n1026, owner 5 Dec): a bug note promoted to a subtask was ticked in the feed (its subtask's box) yet Linked tasks listed it again as an open bug with an empty box.
    [Fact(DisplayName = "Linked tasks lists a bug promoted to a subtask once, as its subtask with the subtask's box; a bug that is no subtask keeps its own row")]
    public async Task PromotedBugIsItsSubtaskInLinkedTasks()
    {
        (int item, _, _) = Item();
        int promotedBug, plainBug;
        string number;
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            int Note(string body)
            {
                (bool ok, string why, int id) = NotesApi.Create(item, Me);
                Assert.True(ok, why);
                Assert.True(NotesApi.SaveBody(id, body).Success);
                Assert.True(NotesApi.ConvertKind(id, NoteKinds.Bug).Success);
                return id;
            }
            promotedBug = Note("it is yellow");
            plainBug = Note("it is late");
            (bool made, string message, number) = NotesApi.ConvertToSubtask(promotedBug);
            Assert.True(made, message);
            Assert.True(WorkItemsApi.SetSubtaskDone(item, number, true).Success);
        }
        await using BunitContext ctx = NewContext();
        IRenderedComponent<WorkItemPage> page = ctx.Render<WorkItemPage>(p => p.Add(c => c.Id, item));
        page.WaitForElement("[data-ctrl-tab]", Wait);
        await page.InvokeAsync(() => page.Find("[data-ctrl-tab] input[value=linked]").Change(true));
        page.WaitForElement($".sub.bug[data-bug='{plainBug}']", Wait);

        Assert.Empty(page.FindAll($".sub.bug[data-bug='{promotedBug}']"));   // not an open bug: it is its subtask, done
        await page.InvokeAsync(() => page.Find(".sub-fold").Click());
        page.WaitForAssertion(() => Assert.NotNull(page.Find($".sub.done[data-sub='{number}'] input[type=checkbox][checked]")), Wait);
    }
}
