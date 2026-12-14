using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Notes;
using Notes.PublicDTOs;
using OpenSpecStore;
using Radzen;
using TaskManager.Agents;
using TaskManager.AppState;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi280 F: the double-click menus of the chat rows in a work item's feed. An ask offers Show replies (when the filter hides them), Turn into a note, decision, bug or question, Edit and ask again and Ask from here; a reply or
/// a command the conversions and Ask from here; a note or an event Ask from here; a thread row its own menu (#wi280 H). A note made of chat text is the owner's, with the chat and the prompt as its <c>via</c>. Everything in temporary folders.
/// </summary>
public sealed class ChatEntryMenusTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private const string Me = "Ann Owner";
    private readonly DemoRepo repo = new();
    private readonly string temp = Directory.CreateTempSubdirectory("rtm-chat-menus-").FullName;
    private DateTime clock = new(2026, 12, 10, 9, 10, 0);
    private readonly ChatStore store;

    public ChatEntryMenusTests()
    {
        BoardStorageSettings settings = new(Path.Combine(temp, "data"), StorageProviders.Builtin);
        store = new ChatStore(settings) { Secrets = () => [], Now = () => clock, ItemIsOpen = (_, _) => true, EventSay = (_, _, _) => null, ItemTitle = (_, item) => "Feed item " + item };
    }

    public void Dispose()
    {
        try { IndexDb.Release(repo.Path); } catch (Exception e) when (e is InvalidOperationException) { }
        repo.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(temp, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private DateTime At(int hour, int minute) => new(2026, 12, 10, hour, minute, 0);

    private BunitContext NewContext()
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        SettingsStore settings = new(Path.Combine(temp, "settings.json"));
        settings.Update(s => s with { Name = Me });
        ctx.Services.AddSingleton(settings);
        ctx.Services.AddSingleton<Workspace>();
        ctx.Services.AddSingleton(store);
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        return ctx;
    }

    private async Task<IRenderedComponent<Worklog>> Feed(BunitContext ctx, int item)
    {
        WorkItem shown;
        using (OpenSpecStoreApi.InRepo(repo.Path)) shown = WorkItemsApi.Get(item)!;
        IRenderedComponent<Worklog> feed = ctx.Render<Worklog>(p => p.Add(c => c.Item, shown).Add(c => c.Root, repo.Path));
        feed.WaitForElement(".wk-desc", Wait);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = "all" }));
        return feed;
    }

    /// <summary>One chat of the item: ask 1 (09:10) with a reply and a command, ask 2 (09:20) with a reply.</summary>
    private ChatLog TwoAsks(int item)
    {
        clock = At(9, 10);
        ChatLog log = store.Start(repo.Path, "Fake", null, "s-" + item, item: item);
        log.Prompt("first ask");
        log.Reply("first reply", At(9, 11));
        log.Tool("t1", "git status", "execute", "completed", [], "nothing to commit", At(9, 12));
        log.End("end_turn", null);
        clock = At(9, 20);
        log.Prompt("second ask");
        log.Reply("second reply", At(9, 21));
        log.End("end_turn", null);
        return log;
    }

    private void WriteNote(int item, int id, string title, DateTime created)
    {
        using IDisposable inRepo = OpenSpecStoreApi.InRepo(repo.Path);
        string folder = Path.Combine(WorkItemsApi.Get(item)!.Path, "notes");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, $"n{id}.md"), $"---\nid: {id}\nby: {Me}\ncreated: {created:yyyy-MM-ddTHH:mm:ss}\n---\n# {title}\n\nThe text of {title}.\n");
    }

    private static string[] ChatKinds(IRenderedComponent<Worklog> feed) => [.. feed.FindAll("article.wk-chat").Select(e => e.GetAttribute("data-kind")!)];

    private static IElement Row(IRenderedComponent<Worklog> feed, string kind, string containing) =>
        feed.FindAll($"article.wk-chat[data-kind={kind}]").First(e => e.TextContent.Contains(containing));

    private static async Task<string[]> OpenMenu(IRenderedComponent<Worklog> feed, Func<IElement> row)
    {
        await feed.InvokeAsync(() => row().DoubleClick());
        feed.WaitForElement("[role=menu]", Wait);
        return [.. feed.FindAll("[role=menu] [role=menuitem]").Select(i => i.TextContent.Trim())];
    }

    private static async Task Choose(IRenderedComponent<Worklog> feed, string choice) =>
        await feed.InvokeAsync(() => feed.FindAll("[role=menu] [role=menuitem]").First(i => i.TextContent.Trim() == choice).Click());

    private IReadOnlyList<Note> NotesOf(int item)
    {
        using IDisposable inRepo = OpenSpecStoreApi.InRepo(repo.Path);
        return [.. NotesApi.GetForWorkItem(item).OrderBy(n => n.Id)];
    }

    /// <summary>The one note the item has once it is written whole (the command makes it, then saves its text, then stamps it).</summary>
    private Note Made(IRenderedComponent<Worklog> feed, int item, Func<Note, bool> ready)
    {
        feed.WaitForAssertion(() => Assert.True(NotesOf(item) is [var only] && ready(only)), Wait);
        return NotesOf(item).Single();
    }

    private IReadOnlyList<ChatSummary> ThreadsOf(int item) => [.. store.List(repo.Path).Where(c => c.Item == item && c.Thread is not null)];

    // ── an ask ──

    [Fact(DisplayName = "An ask's menu offers the four conversions, Edit and ask again and Ask from here, and Show replies only when the filter hides them")]
    public async Task AnAsksMenu()
    {
        int item = repo.CreateItem("Item");
        TwoAsks(item);
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        string[] choices = await OpenMenu(feed, () => Row(feed, "ask", "first ask"));

        Assert.Equal(["Turn into a note", "Turn into a decision", "Turn into a bug", "Turn into a question", "Edit and ask again", "Ask from here"], choices);   // every row shows: nothing to bring back
    }

    [Fact(DisplayName = "Show replies brings back one ask's replies and commands only, for that ask, and Hide replies puts them away")]
    public async Task ShowRepliesForOneAsk()
    {
        int item = repo.CreateItem("Item");
        TwoAsks(item);
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        await feed.InvokeAsync(() => ui.ClickWorklogKind("Asks"));   // the filter: asks only
        Assert.Equal(["ask", "ask"], ChatKinds(feed));

        string[] choices = await OpenMenu(feed, () => Row(feed, "ask", "first ask"));
        Assert.Equal("Show replies", choices[0]);
        await Choose(feed, "Show replies");

        feed.WaitForAssertion(() => Assert.Equal(["ask", "command", "reply", "ask"], ChatKinds(feed)), Wait);   // the first ask's reply and command, not the second ask's
        Assert.DoesNotContain("second reply", feed.Markup);
        Assert.Contains("first reply", feed.Markup);
        Assert.Equal("Hide replies", (await OpenMenu(feed, () => Row(feed, "ask", "first ask")))[0]);
        Assert.Equal("Show replies", (await OpenMenu(feed, () => Row(feed, "ask", "second ask")))[0]);   // each ask on its own

        await Choose(feed, "Show replies");
        feed.WaitForAssertion(() => Assert.Equal(5, ChatKinds(feed).Length), Wait);   // both asks' rows now
        await OpenMenu(feed, () => Row(feed, "ask", "first ask"));
        await Choose(feed, "Hide replies");
        feed.WaitForAssertion(() => Assert.Equal(["reply", "ask", "ask"], ChatKinds(feed)), Wait);   // the first ask's put away again, the second's still shown
        Assert.DoesNotContain("first reply", feed.Markup);
        Assert.Equal(["Asks"], WorklogFiltersKinds(ui));   // nothing was saved into the filter
    }

    private static string[] WorklogFiltersKinds(UiService ui) => [.. WorklogFilters.Kinds.Where(ui.WorklogFilter.Has)];

    [Fact(DisplayName = "Show replies also brings back the agent's rows when who is the owner, and is not offered when nothing is hidden")]
    public async Task ShowRepliesUnderWhoIsMe()
    {
        int item = repo.CreateItem("Item");
        TwoAsks(item);
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = Me }));   // the owner's own entries: the agent's rows are hidden
        Assert.Equal(["ask", "ask"], ChatKinds(feed));

        await OpenMenu(feed, () => Row(feed, "ask", "second ask"));
        await Choose(feed, "Show replies");

        feed.WaitForAssertion(() => Assert.Equal(["reply", "ask", "ask"], ChatKinds(feed)), Wait);
        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = "all" }));
        string[] choices = await OpenMenu(feed, () => Row(feed, "ask", "second ask"));
        Assert.DoesNotContain("Hide replies", choices);   // the filter shows them now: nothing to hide or show
        Assert.DoesNotContain("Show replies", choices);
    }

    [Theory(DisplayName = "Turn into a note, decision, bug or question makes a feed note of the ask's text, the owner's, with the chat and the prompt as its via")]
    [InlineData("Turn into a note", null)]
    [InlineData("Turn into a decision", "decision")]
    [InlineData("Turn into a bug", "bug")]
    [InlineData("Turn into a question", "question")]
    public async Task AnAskBecomesANote(string choice, string? kind)
    {
        int item = repo.CreateItem("Item");
        ChatLog log = TwoAsks(item);
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        await OpenMenu(feed, () => Row(feed, "ask", "second ask"));
        await Choose(feed, choice);

        Note made = Made(feed, item, n => n.Body.Contains("second ask"));
        Assert.Equal(kind, made.Kind);
        Assert.Equal(Me, made.By);
        Assert.Null(made.AgentBy);   // the owner wrote the ask: it is not an agent's note
        Assert.Contains(repo.Events(item), e => e.Kind == "note-added" && e.Text.StartsWith($"n{made.Id}") && e.Via == $"chat:{log.Id}#p2");
        feed.WaitForAssertion(() => Assert.Contains(feed.FindAll(".wk-day article.wk-e"), e => e.GetAttribute("data-note") == made.Id.ToString()), Wait);   // and it is in the feed
        Assert.Equal(5, ChatKinds(feed).Length);   // every chat row stays where it is
    }

    // ── a reply and a command ──

    [Fact(DisplayName = "A reply's menu offers the conversions and Ask from here; turned into a decision it is the owner's note stamped as the agent's, via its prompt")]
    public async Task AReplyBecomesADecision()
    {
        int item = repo.CreateItem("Item");
        ChatLog log = TwoAsks(item);
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        string[] choices = await OpenMenu(feed, () => Row(feed, "reply", "first reply"));
        Assert.Equal(["Turn into a note", "Turn into a decision", "Turn into a bug", "Turn into a question", "Ask from here"], choices);
        await Choose(feed, "Turn into a decision");

        Note made = Made(feed, item, n => n.AgentBy is not null);   // written, then stamped
        Assert.True(made.IsDecision);
        Assert.Equal(Me, made.By);
        Assert.Equal(ChatSession.AgentName, made.AgentBy);   // as "Turn into decision" of the chat pane does
        Assert.Contains("first reply", made.Body);
        Assert.Contains(repo.Events(item), e => e.Kind == "note-added" && e.Via == $"chat:{log.Id}#p1");
    }

    [Fact(DisplayName = "A command's menu turns its command and output into a note")]
    public async Task ACommandBecomesANote()
    {
        int item = repo.CreateItem("Item");
        ChatLog log = TwoAsks(item);
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        string[] choices = await OpenMenu(feed, () => Row(feed, "command", "git status"));
        Assert.Equal(["Turn into a note", "Turn into a decision", "Turn into a bug", "Turn into a question", "Ask from here"], choices);
        await Choose(feed, "Turn into a note");

        Note made = Made(feed, item, n => n.Body.Contains("nothing to commit"));
        Assert.Contains("git status", made.Title);
        Assert.Contains("git status", made.Body);
        Assert.Contains("nothing to commit", made.Body);
        Assert.Contains(repo.Events(item), e => e.Kind == "note-added" && e.Via == $"chat:{log.Id}#p1");
    }

    // ── Ask from here and Edit and ask again ──

    [Fact(DisplayName = "Ask from here on a note or an event starts a thread anchored at that entry; its row shows in the feed")]
    public async Task AskFromHereOnNotesAndEvents()
    {
        int item = repo.CreateItem("Item");
        WriteNote(item, 9001, "A note", At(9, 0));
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        string[] choices = await OpenMenu(feed, () => feed.Find(".wk-e[data-note='9001']"));
        Assert.Equal("Ask from here", choices[^1]);
        await Choose(feed, "Ask from here");

        feed.WaitForAssertion(() => Assert.Single(ThreadsOf(item)), Wait);
        ChatSummary thread = ThreadsOf(item).Single();
        Assert.Equal("n9001", thread.Anchor);
        Assert.Equal("thread-2", thread.Thread);
        feed.WaitForAssertion(() => Assert.Equal(["thread"], ChatKinds(feed)), Wait);

        string[] eventChoices = await OpenMenu(feed, () => feed.Find(".wk-e[data-kind=created]"));   // the item's first event
        Assert.Equal("Ask from here", eventChoices[^1]);
    }

    [Fact(DisplayName = "Ask from here and Edit and ask again on an ask both start a thread anchored at that ask")]
    public async Task EditAndAskAgainStartsAThread()
    {
        int item = repo.CreateItem("Item");
        TwoAsks(item);
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        string key = Row(feed, "ask", "first ask").GetAttribute("data-chat-key")!;

        await OpenMenu(feed, () => Row(feed, "ask", "first ask"));
        await Choose(feed, "Edit and ask again");
        feed.WaitForAssertion(() => Assert.Single(ThreadsOf(item)), Wait);
        Assert.Equal(key, ThreadsOf(item)[0].Anchor);

        await OpenMenu(feed, () => Row(feed, "ask", "second ask"));
        await Choose(feed, "Ask from here");
        feed.WaitForAssertion(() => Assert.Equal(2, ThreadsOf(item).Count), Wait);
        Assert.Contains(Row(feed, "ask", "second ask").GetAttribute("data-chat-key")!, ThreadsOf(item).Select(t => t.Anchor));
        Assert.Equal(["thread-2", "thread-3"], ThreadsOf(item).Select(t => t.Thread).Order());
    }

    [Fact(DisplayName = "A thread's row's menu offers Expand here, Open in a new pane and Rename (no Ask where the window keeps no chats)")]
    public async Task ThreadRowsHaveTheirOwnMenu()
    {
        int item = repo.CreateItem("Item");
        store.StartThread(repo.Path, "Fake", null, "th", item, "n1124");
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        string[] choices = await OpenMenu(feed, () => feed.Find("article.wk-chat[data-kind=thread]"));   // #wi280 H gave it its own menu

        Assert.Equal(["Expand here", "Open in a new pane", "Rename"], choices);
    }
}
