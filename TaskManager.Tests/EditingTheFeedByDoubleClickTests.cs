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

        Subtask? made = null;
        Assert.True(SpinWait.SpinUntil(() =>   // the save runs in the board writer, on the pool
        {
            using IDisposable inRepo = OpenSpecStoreApi.InRepo(repo.Path);
            made = WorkItemsApi.Get(item)?.Subtasks.SingleOrDefault(s => s.Text.StartsWith("Write the guide"));
            return made is not null;
        }, Wait), "no subtask was made");
        using (OpenSpecStoreApi.InRepo(repo.Path))
        {
            (string _, int? noteId) = NotesApi.SubtaskReference(made!.Text);
            Assert.NotNull(noteId);
            Assert.True(SpinWait.SpinUntil(() => NotesApi.Get(noteId!.Value)?.Body.Trim() == "What goes in it, and for whom", Wait), "the note does not hold the description");   // the note keeps the description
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
}
