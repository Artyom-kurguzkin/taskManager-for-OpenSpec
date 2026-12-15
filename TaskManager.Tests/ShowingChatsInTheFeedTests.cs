using System.Diagnostics;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OpenSpecStore;
using Radzen;
using TaskManager.Agents;
using TaskManager.AppState;
using TaskManager.Components.Chat;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi280 D: the feed of a work item shows the rows of its chats (an ask, a reply, a command, a permission waiting, a line the app injected, a thread) among its notes and events, each by its own time, newest on top,
/// each in its kind's colour and behind its own pill; a turn that runs shows its rows as they stream; the chat pane and the feed share one live session per chat. Everything in temporary folders.
/// </summary>
public sealed class ShowingChatsInTheFeedTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private const string Me = "Ann Owner", Day = "2026-12-10";
    private readonly DemoRepo repo = new();
    private readonly string temp = Directory.CreateTempSubdirectory("rtm-feed-chats-").FullName;
    private DateTime clock = new(2026, 12, 10, 9, 10, 0);
    private readonly ChatStore store;

    public ShowingChatsInTheFeedTests()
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

    private BunitContext NewContext(ChatSessions? sessions = null)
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
        if (sessions is not null) ctx.Services.AddSingleton(sessions);
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(Wait), "opening did not finish on the pool");
        return ctx;
    }

    private async Task<IRenderedComponent<Worklog>> Feed(BunitContext ctx, int item, bool everyone = true)
    {
        WorkItem shown;
        using (OpenSpecStoreApi.InRepo(repo.Path)) shown = WorkItemsApi.Get(item)!;
        IRenderedComponent<Worklog> feed = ctx.Render<Worklog>(p => p.Add(c => c.Item, shown).Add(c => c.Root, repo.Path));
        feed.WaitForElement(".wk-desc", Wait);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        if (everyone) await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = "all" }));
        return feed;
    }

    /// <summary>A note of the app's user, written with the time it says (a note's time is its own file's).</summary>
    private void Note(int item, int id, string title, DateTime created, string by = Me)
    {
        using IDisposable inRepo = OpenSpecStoreApi.InRepo(repo.Path);
        string folder = Path.Combine(WorkItemsApi.Get(item)!.Path, "notes");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, $"n{id}.md"), $"---\nid: {id}\nby: {by}\ncreated: {created:yyyy-MM-ddTHH:mm:ss}\n---\n# {title}\n\nThe text of {title}.\n");
    }

    /// <summary>The feed-chat of <paramref name="item"/>: an ask at 09:10, its reply at 09:11 and a command at 09:12 that appears pending and then completes.</summary>
    private ChatLog FeedChat(int item)
    {
        clock = At(9, 10);
        ChatLog log = store.Start(repo.Path, "Fake", null, "s-" + item, item: item);
        log.Prompt($"ask of {item}");
        log.Reply($"reply of {item}", At(9, 11));
        log.Tool("t1", "git status", "execute", "pending", [], null, At(9, 12));
        log.Tool("t1", "git status", "execute", "completed", [], "nothing to commit", At(9, 12));
        log.End("end_turn", null);
        return log;
    }

    /// <summary>What the feed shows, newest first, for one day: a note as note:Title, a chat row as its kind.</summary>
    private static string[] Shown(IRenderedComponent<Worklog> feed, string day = Day) =>
        [.. feed.FindAll($".wk-day[data-day='{day}'] article.wk-e").Select(e => e.GetAttribute("data-note") is { Length: > 0 } ? "note:" + e.QuerySelector(".wk-title")?.TextContent : e.GetAttribute("data-kind")!)];

    private static string[] ChatKinds(IRenderedComponent<Worklog> feed) => [.. feed.FindAll("article.wk-chat").Select(e => e.GetAttribute("data-kind")!)];

    [Fact(DisplayName = "An item's feed shows the rows of the chats that name it, and no other chat's")]
    public async Task OnlyTheItemsChatsShow()
    {
        int a = repo.CreateItem("Item A"), b = repo.CreateItem("Item B");
        FeedChat(a);
        FeedChat(b);
        clock = At(9, 20);
        store.Start(repo.Path, "Fake", null, "free").Prompt("a question of a chat of its own");   // no item
        ChatLog touching = store.Start(repo.Path, "Fake", null, "touching");   // a chat pane's chat that wrote an event on A: not in A's feed
        touching.Prompt("log it on A");
        touching.Event(a, "e1", "note-added", "n7: a note");
        touching.End("end_turn", null);
        await using BunitContext ctx = NewContext();

        IRenderedComponent<Worklog> feed = await Feed(ctx, a);

        Assert.Equal(["command", "reply", "ask"], ChatKinds(feed));
        string text = feed.Markup;
        Assert.Contains("ask of " + a, text);
        Assert.Contains("reply of " + a, text);
        Assert.Contains("git status", text);
        Assert.Contains("nothing to commit", text);   // the command's output, folded in its row
        Assert.DoesNotContain($"ask of {b}", text);
        Assert.DoesNotContain("a question of a chat of its own", text);
        Assert.DoesNotContain("log it on A", text);
        Assert.Single(feed.FindAll("article.wk-chat[data-kind=command]"));   // the tool line written twice is one row
        Assert.Contains("completed", feed.Find("article.wk-chat[data-kind=command]").TextContent);
        Assert.Contains("c1", feed.Find("article.wk-chat[data-kind=ask]").TextContent);   // each row names its chat by number
    }

    [Fact(DisplayName = "Chat rows sit among the notes by their own time, newest on top")]
    public async Task RowsAreOrderedByTheirOwnTime()
    {
        int item = repo.CreateItem("Item");
        Note(item, 9001, "Early note", At(9, 0));
        FeedChat(item);   // ask 09:10, reply 09:11, command 09:12
        Note(item, 9002, "Middle note", At(9, 11).AddSeconds(30));
        Note(item, 9003, "Late note", At(10, 0));
        await using BunitContext ctx = NewContext();

        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        Assert.Equal(["note:Late note", "command", "note:Middle note", "reply", "ask", "note:Early note"], Shown(feed));
    }

    [Fact(DisplayName = "A chat's lines written before they had a time of their own take their prompt's time and keep their order")]
    public async Task OldLinesTakeThePromptsTime()
    {
        int item = repo.CreateItem("Item");
        Directory.CreateDirectory(store.Folder(repo.Path));
        string id = "20261210-091000-abcd";
        File.WriteAllLines(Path.Combine(store.Folder(repo.Path), id + ".jsonl"),
        [
            $$"""{"k":"chat","id":"{{id}}","agent":"Fake","created":"{{At(9, 10):o}}","computer":"{{new BoardStorageSettings(Path.Combine(temp, "data"), StorageProviders.Builtin).DeviceId()}}","no":1,"name":"old","item":{{item}}}""",
            $$"""{"k":"prompt","n":1,"at":"{{At(9, 10):o}}","text":"an old ask","att":[]}""",
            """{"k":"reply","n":1,"text":"an old reply"}""",
            """{"k":"end","n":1,"stopReason":"end_turn"}""",
        ]);
        await using BunitContext ctx = NewContext();

        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        Assert.Equal(["reply", "ask"], ChatKinds(feed));   // one time, so the later line is above
    }

    [Fact(DisplayName = "Each of the four new pills shows its kind of chat row; a command and a waiting permission are Commands")]
    public async Task EachPillFiltersItsKind()
    {
        int item = repo.CreateItem("Item");
        ChatLog log = FeedChat(item);
        clock = At(9, 15);
        log.Prompt("a line the app wrote", injected: true);
        log.Perm("Edit README.md", ["Allow", "Reject"], null, At(9, 16));
        store.StartThread(repo.Path, "Fake", null, "th", item, "n1124");   // a thread: a row of its own, no lines
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        Assert.Equal(new[] { "ask", "command", "injected", "permission", "reply", "thread" }, ChatKinds(feed).OrderBy(k => k));   // everything shows with who: everyone and no pill off

        await feed.InvokeAsync(() => ui.ClickWorklogKind("Asks"));
        Assert.Equal(["ask", "injected"], ChatKinds(feed).OrderBy(k => k));   // a line the app injected is an ask's kind
        await feed.InvokeAsync(() => ui.ClickWorklogKind("Asks"));   // the last pill off brings every kind back
        Assert.Equal(6, ChatKinds(feed).Length);

        foreach ((string pill, string[] kinds) in new[] { ("Replies", new[] { "reply" }), ("Commands", ["command", "permission"]), ("Threads", ["thread"]) })
        {
            await feed.InvokeAsync(() => ui.ClickWorklogKind(pill));   // with every kind on a click shows only that kind
            Assert.Equal(kinds.OrderBy(k => k), ChatKinds(feed).OrderBy(k => k));
            await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter.ShowAllKinds()));
        }
    }

    [Fact(DisplayName = "Who is the owner for asks and the agent for the rest")]
    public async Task WhoIsTheOwnerForAsksAndTheAgentForTheRest()
    {
        int item = repo.CreateItem("Item");
        ChatLog log = FeedChat(item);
        log.Prompt("hint", injected: true);
        store.StartThread(repo.Path, "Fake", null, "th", item, "n1124");
        await using BunitContext ctx = NewContext();
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = Me }));
        Assert.Equal(["ask", "injected"], ChatKinds(feed).OrderBy(k => k));

        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = ChatSession.AgentName }));
        Assert.Equal(["command", "reply", "thread"], ChatKinds(feed).OrderBy(k => k));
        Assert.Contains(ChatSession.AgentName, ui.WorklogPeople);
        Assert.Contains(Me, ui.WorklogPeople);
    }

    [Fact(DisplayName = "A line the app injected shows as its own row, even with the app user's own entries only")]
    public async Task InjectedRowsAreVisible()
    {
        int item = repo.CreateItem("Item");
        ChatLog log = store.Start(repo.Path, "Fake", null, "s", item: item);
        log.Prompt("This chat is the feed of #wi" + item + "; read it with the board tools.", injected: true);
        log.Prompt("my own ask");
        log.End("end_turn", null);
        await using BunitContext ctx = NewContext();

        IRenderedComponent<Worklog> feed = await Feed(ctx, item, everyone: false);   // who: the app user

        IElement hint = feed.Find("article.wk-chat[data-kind=injected]");
        Assert.Contains("read it with the board tools", hint.TextContent);
        Assert.Contains("Context", hint.TextContent);   // named for what it is, not passed off as the owner's own ask
        Assert.Equal(["ask", "injected"], ChatKinds(feed).OrderBy(k => k));
    }

    [Fact(DisplayName = "A thread is one row at its creation time, with its name and number")]
    public async Task AThreadIsOneRow()
    {
        int item = repo.CreateItem("Item");
        Note(item, 9001, "Before", At(9, 0));
        clock = At(9, 30);
        ChatLog thread = store.StartThread(repo.Path, "Fake", null, "th", item, "n1124");
        thread.Rename("retry idea");
        Note(item, 9002, "After", At(10, 0));
        await using BunitContext ctx = NewContext();

        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        Assert.Equal(["note:After", "thread", "note:Before"], Shown(feed));
        IElement row = feed.Find("article.wk-chat[data-kind=thread]");
        Assert.Contains("retry idea", row.TextContent);
        Assert.Contains("c1", row.TextContent);
        Assert.Contains("kind-threads", row.ClassList);
    }

    [Fact(DisplayName = "Replies are drawn as markdown and commands as the chat's tool body, with the output folded")]
    public async Task RepliesAndCommandsAreDrawnAsTheChatDrawsThem()
    {
        int item = repo.CreateItem("Item");
        ChatLog log = store.Start(repo.Path, "Fake", null, "s", item: item);
        log.Prompt("go");
        log.Reply("Here is **bold** and a list:\n\n- one\n- two", At(9, 11));
        log.Tool("t1", "dotnet test", "execute", "completed", [], string.Join("\n", Enumerable.Range(1, 40).Select(i => "line " + i)), At(9, 12));
        log.End("end_turn", null);
        await using BunitContext ctx = NewContext();

        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        IElement reply = feed.Find("article.wk-chat[data-kind=reply]");
        Assert.Equal("bold", reply.QuerySelector("strong")!.TextContent);
        Assert.Equal(2, reply.QuerySelectorAll("li").Length);
        IElement command = feed.Find("article.wk-chat[data-kind=command]");
        Assert.Equal("dotnet test", command.QuerySelector("pre.tool-cmd")!.TextContent);
        Assert.NotNull(command.QuerySelector(".tool-out"));   // the output is the chat's folded block
        Assert.DoesNotContain("line 40", command.QuerySelector(".tool-out")!.TextContent);   // folded to its first lines
        Assert.Contains("completed", command.TextContent);
    }

    [Fact(DisplayName = "A command row's head is the tool's own title, its first line when it has several, and its kind only when it has no title")]
    public async Task ACommandRowIsTitledByItsToolNotItsKind()
    {
        int item = repo.CreateItem("Item");
        ChatLog log = store.Start(repo.Path, "Fake", null, "s", item: item);
        log.Prompt("go");
        log.Tool("t1", "Run the unit tests", "execute", "completed", [], "ok", At(9, 12));
        log.Tool("t2", "git status\ngit diff", "execute", "completed", [], null, At(9, 13));
        log.Tool("t3", null, "other", "completed", [], null, At(9, 14));
        log.End("end_turn", null);
        await using BunitContext ctx = NewContext();

        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        string[] heads = [.. feed.FindAll("article.wk-chat[data-kind=command] .wk-line .wk-chat-tool").Select(e => e.TextContent.Trim())];
        Assert.Equal(["other", "git status", "Run the unit tests"], heads);   // newest first
    }

    [Fact(DisplayName = "The four chat kinds have colours of their own, and the side menu's pills carry the same classes")]
    public void TheKindsHaveTheirOwnColours()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "css", "app.css"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        string css = File.ReadAllText(Path.Combine(dir!, "TaskManager", "wwwroot", "css", "app.css"));
        Dictionary<string, string> colour = Regex.Matches(css, @"\.kind-([a-z]+)\s*\{\s*--kind:\s*([^;]+);").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value.Trim());
        foreach (string kind in new[] { "asks", "replies", "commands", "threads" }) Assert.True(colour.ContainsKey(kind), $"app.css has no .kind-{kind}");
        Assert.Equal(colour.Count, colour.Values.Distinct().Count());   // no two kinds share a colour
        Assert.All(WorklogFilters.Kinds, kind => Assert.True(colour.ContainsKey(kind.ToLowerInvariant()), kind));   // every pill has its colour
    }

    [Fact(DisplayName = "The feed's pane never scrolls sideways, and a code block wider than it scrolls inside itself, so the feed's text is never cut at the pane's left edge")]
    public void TheFeedPaneDoesNotScrollSideways()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "css", "app.css"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        string css = Path.Combine(dir!, "TaskManager", "wwwroot", "css");
        string chat = File.ReadAllText(Path.Combine(css, "chat.css")), app = File.ReadAllText(Path.Combine(css, "app.css"));
        // the feed's pane hides its scrollbar (the strip is its thumb), so a sideways scroll would be invisible: it has none
        Assert.Matches(@"(?m:^)\.feed-strip-host, \.pane:has\(\.feed-strip\)\s*\{[^}]*overflow-x:\s*hidden", chat);
        // a short fenced block in a reply is a plain <pre>: it scrolls on its own, as a table does, instead of widening the pane
        Assert.Matches(@"\.desc pre\s*\{[^}]*max-width:\s*100%;[^}]*overflow-x:\s*auto", app);
        // the panes' row is clipped, not scrollable: focusing a pane beside the others (the chat settings) cannot slide the earlier ones out of sight
        Assert.Matches(@"(?m:^)main\.panes\s*\{[^}]*overflow:\s*clip", app);
    }

    [Fact(DisplayName = "The chat pills follow the pill rules: a click with every kind on shows only that kind, and the last one off brings all back")]
    public void TheNewPillsFollowThePillRules()
    {
        WorklogFilters all = new();
        WorklogFilters onlyAsks = all.Click("Asks");
        Assert.Equal(["Asks"], WorklogFilters.Kinds.Where(onlyAsks.Has));
        Assert.True(onlyAsks.Click("Asks").AllKinds);   // taking out the last kind brings every kind back
        Assert.Equal(["Asks", "Replies"], WorklogFilters.Kinds.Where(onlyAsks.Click("Replies").Has));
    }

    // ── live ──

    [Fact(DisplayName = "While a turn of the item's chat runs, its rows appear in the feed as they stream, and a waiting permission is answered from the feed")]
    public async Task RowsStreamIntoTheFeed()
    {
        int item = repo.CreateItem("Item");
        await using FakeAcpAgent agent = new("all");
        await using ChatSession chat = new(agent, store: store);
        ChatSessions sessions = new(chat, null);
        sessions.ForFeed(item);   // the item's feed-chat: this session
        Assert.Equal(item, chat.FeedItem);
        await using BunitContext ctx = NewContext(sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        Assert.Empty(ChatKinds(feed));
        clock = DateTime.Now;

        Task send = chat.SendAsync("edit the readme", repo.Path);
        await ChatTurns.WaitingPermissionAsync(chat);   // the turn is still running, held at a permission

        feed.WaitForAssertion(() =>
        {
            Assert.Contains("edit the readme", feed.Find("article.wk-chat[data-kind=ask]").TextContent);
            Assert.Contains(feed.FindAll("article.wk-chat[data-kind=reply]"), r => r.TextContent.Contains(FakeAcpAgent.All.First.Trim()));   // each message of the turn is a row; the newest is on top
            Assert.Contains(FakeAcpAgent.All.EditTitle, feed.Find("article.wk-chat[data-kind=command]").TextContent);
            Assert.Equal(["Allow once", "Reject"], feed.FindAll("article.wk-chat[data-kind=permission] .perm-option").Select(b => b.TextContent.Trim()));
        }, Wait);
        Assert.False(send.IsCompleted);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        await feed.InvokeAsync(() => ui.ClickWorklogKind("Commands"));   // a waiting permission counts as a command
        Assert.Equal(["command", "permission"], ChatKinds(feed).OrderBy(k => k));
        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter.ShowAllKinds()));

        await feed.InvokeAsync(() => feed.Find("article.wk-chat[data-kind=permission] .perm-option[data-option=allow]").Click());
        await send.WaitAsync(Wait);
        feed.WaitForAssertion(() =>
        {
            Assert.Empty(feed.FindAll("article.wk-chat[data-kind=permission]"));   // answered
            Assert.Single(feed.FindAll("article.wk-chat[data-kind=ask]"));   // the turn's rows now come from the stored chat: none twice
            Assert.Contains(FakeAcpAgent.All.Last, feed.Markup);
            Assert.Contains(FakeAcpAgent.All.EditOutput, feed.Find("article.wk-chat[data-kind=command]").TextContent);
        }, Wait);
    }

    [Fact(DisplayName = "A feed and a chat pane showing the same chat share one session, and a pane that closes does not end the feed's chat")]
    public async Task OneSessionPerChat()
    {
        int item = repo.CreateItem("Item");
        await using FakeAcpAgent window = new("reply"), made = new("reply");
        await using ChatSession windowChat = new(window, store: store), feedChat = new(made, store: store);
        ChatSessions sessions = new(windowChat, () => feedChat);
        await using BunitContext ctx = NewContext(sessions);
        UiService ui = ctx.Services.GetRequiredService<UiService>();

        ChatSession fed = sessions.ForFeed(item);
        Assert.Same(feedChat, fed);
        Assert.Same(fed, sessions.ForFeed(item));   // one live session per item's feed-chat
        Assert.Equal(item, fed.FeedItem);
        await fed.SendAsync("hello", repo.Path).WaitAsync(Wait);
        Assert.Same(fed, sessions.Find(fed.Id));   // found by the chat's id
        Assert.Equal([fed], sessions.Live(item));
        Assert.Empty(sessions.Live(item + 1));

        Pane pane = ui.Panes.Open(Panes.ChatPath);
        sessions.Attach(pane, fed);   // "Open in a pane": the pane shows the feed's session
        Assert.Same(fed, sessions.For(pane));
        Assert.Equal(1, sessions.All().Count(c => c == fed));

        // the pane draws the session's turns as it always did
        IRenderedComponent<ChatStream> column = ctx.Render<ChatStream>(p => p.Add(c => c.Turns, fed.Turns).Add(c => c.Root, repo.Path));
        Assert.Contains("hello", column.Find(".chat-entry.prompt:not(.injected)").TextContent);
        Assert.Contains("Hello from the fake agent", column.Find(".bubble.reply").TextContent);
        Assert.StartsWith("You are working in work item #wi", column.Find(".bubble.reply strong").TextContent);   // markdown, as before (the fake agent echoes the first block of the prompt: the feed hint, #wi280 C)

        sessions.Keep([]);   // the pane is gone
        Assert.Same(fed, sessions.ForFeed(item));
        Assert.Contains(fed, sessions.All());   // the feed still holds it
    }

    // ── a turn's end settles its commands (#wi280 fix2) ──

    private static string[] Commands(IReadOnlyList<ChatFeedRow> rows) => [.. rows.Where(r => r.Kind == ChatFeedRow.Command).Select(r => $"{r.Title}={r.Status}").Order(StringComparer.Ordinal)];

    [Fact(DisplayName = "When a turn ends, a command still pending or in progress shows as ended, in the session, read back from the chat and in the feed; one that completed stays completed")]
    public async Task ACommandStillPendingWhenTheTurnEndsShowsAsEnded()
    {
        int item = repo.CreateItem("Item");
        await using FakeAcpAgent agent = new("tools");
        await using ChatSession chat = new(agent, store: store);
        ChatSessions sessions = new(chat, null);
        sessions.ForFeed(item);

        await chat.SendAsync("run things", repo.Path).WaitAsync(Wait);

        Assert.Equal(["t-done=completed", "t-pending=ended", "t-terminal=ended"], chat.Turns[^1].Parts.OfType<ToolPart>().Select(t => $"{t.Id}={t.Status}").Order());
        Assert.Equal(["Terminal=ended", "git log -1=ended", "git status=completed"], Commands(ChatFeed.Rows(repo.Path, store, item)));
        await using BunitContext ctx = NewContext();
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        string[] shown = [.. feed.FindAll("article.wk-chat[data-kind=command] .tool-status").Select(e => e.TextContent.Trim())];
        Assert.Equal(3, shown.Length);
        Assert.DoesNotContain(shown, s => s.Contains("pending") || s.Contains("in_progress"));
    }

    [Fact(DisplayName = "A command's completion that comes after its turn ended is applied to the session and to the chat file")]
    public async Task ACompletionAfterTheTurnEndedIsApplied()
    {
        int item = repo.CreateItem("Item");
        await using FakeAcpAgent agent = new("late");
        await using ChatSession chat = new(agent, store: store);
        ChatSessions sessions = new(chat, null);
        sessions.ForFeed(item);

        await chat.SendAsync("run it", repo.Path);
        agent.LateRelease.SetResult();   // the turn has ended: now the agent's late report goes
        await agent.LateSettled.Task;    // the client handled it (it reads in order)
        await BoardWriter.Idle();        // and the chat file's new line is in the index

        Assert.Equal("completed", chat.Turns[^1].Parts.OfType<ToolPart>().Single().Status);
        Assert.Equal(["git log -1=completed"], Commands(ChatFeed.Rows(repo.Path, store, item)));
    }

    [Fact(DisplayName = "A command left pending in a chat file written before turns settled them is read back as ended, not pending")]
    public async Task AnOldPendingCommandReadsAsEnded()
    {
        int item = repo.CreateItem("Item");
        ChatLog log = store.Start(repo.Path, "Fake", null, "s", item: item);
        log.Prompt("go");
        log.Tool("t1", "Terminal", "execute", "pending", [], null, At(9, 12));
        log.End("end_turn", null);
        await using BunitContext ctx = NewContext();

        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        Assert.Equal(["Terminal=ended"], Commands(ChatFeed.Rows(repo.Path, store, item)));
        Assert.Contains("ended", feed.Find("article.wk-chat[data-kind=command] .tool-status").TextContent);
        await Task.CompletedTask;
    }

    [Fact(DisplayName = "A command's output that the agent wrote inside a markdown fence is shown as the plain output, in the feed and in the chat's tool body")]
    public async Task CommandOutputShowsWithoutItsFence()
    {
        int item = repo.CreateItem("Item");
        ChatLog log = store.Start(repo.Path, "Fake", null, "s", item: item);
        log.Prompt("go");
        log.Tool("t1", "git status", "execute", "completed", [], "```console\nnothing to commit\n```", At(9, 12));
        log.Tool("t2", "two blocks", "execute", "completed", [], "```\nfirst\n```\n```console\nsecond\n```", At(9, 13));
        log.Tool("t3", "its own backticks", "execute", "completed", [], "echo ```", At(9, 14));
        log.End("end_turn", null);
        await using BunitContext ctx = NewContext();

        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        string[] outputs = [.. feed.FindAll("article.wk-chat[data-kind=command] pre.tool-out").Select(e => e.TextContent)];
        Assert.Equal(["echo ```", "first\nsecond", "nothing to commit"], outputs);   // newest first
        IRenderedComponent<ChatToolBody> pane = ctx.Render<ChatToolBody>(p => p.Add(c => c.Tool, new ToolPart("t", "git status", "execute", "completed", [], [], "```console\nnothing to commit\n```")));
        Assert.Equal("nothing to commit", pane.Find("pre.tool-out").TextContent);
        await Task.CompletedTask;
    }

    // ── from the index ──

    [Fact(DisplayName = "With the chat index kept, the rows are read from it, with their own times, one command per tool call, a pending permission and the injected flag")]
    public async Task RowsComeFromTheIndex()
    {
        int item = repo.CreateItem("Item");
        ItemsCache.UseIndex(Path.Combine(temp, "index"));
        ChatLog log = FeedChat(item);
        clock = At(9, 15);
        log.Prompt("the hint", injected: true);
        log.Perm("Edit README.md", ["Allow", "Reject"], null, At(9, 16));
        await BoardWriter.For(repo.Path).IndexChats([log.Id]).WaitAsync(Wait);   // the board writer takes the chat into the index
        File.Delete(Path.Combine(store.Folder(repo.Path), log.Id + ".jsonl"));   // nothing is read from the file

        IReadOnlyList<ChatFeedRow> rows = ChatFeed.Rows(repo.Path, store, item);

        Assert.Equal(["ask", "reply", "command", "injected", "permission"], rows.Select(r => r.Kind));
        Assert.Equal([At(9, 10), At(9, 11), At(9, 12), At(9, 15), At(9, 16)], rows.Select(r => r.At));
        ChatFeedRow command = rows[2];
        Assert.Equal(("git status", "execute", "completed", "nothing to commit"), (command.Title, command.ToolKind, command.Status, command.Output));
        Assert.Equal("Edit README.md", rows[4].Text);
        Assert.All(rows, r => Assert.Equal(("c1", log.Id), (r.Label, r.Chat)));
    }

    [Fact(DisplayName = "An index made before chat lines had a time of their own and extras gets them from the files")]
    public async Task AnIndexOfVersionSixIsFilledAgain()
    {
        int item = repo.CreateItem("Item");
        ItemsCache.UseIndex(Path.Combine(temp, "index"));
        ChatLog log = FeedChat(item);
        await BoardWriter.For(repo.Path).IndexChats([log.Id]).WaitAsync(Wait);
        string db = IndexDb.PathFor(Path.Combine(temp, "index"), repo.Path);
        IndexDb.Release(repo.Path);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        using (Microsoft.Data.Sqlite.SqliteConnection c = new($"Data Source={db};Pooling=False"))
        {   // as version 6 left it: no data column, and every row at its prompt's time
            c.Open();
            using Microsoft.Data.Sqlite.SqliteCommand cmd = c.CreateCommand();
            cmd.CommandText = "ALTER TABLE chat_turns DROP COLUMN data; PRAGMA user_version = 6;";
            cmd.ExecuteNonQuery();
        }

        Assert.True(IndexDb.Of(repo.Path)!.IndexChats(store.Folder(repo.Path), null, null, null));   // opened again: the column is added and the chats read again

        IReadOnlyList<ChatFeedRow> rows = ChatFeed.Rows(repo.Path, store, item);
        Assert.Equal(["ask", "reply", "command"], rows.Select(r => r.Kind));
        Assert.Equal([At(9, 10), At(9, 11), At(9, 12)], rows.Select(r => r.At));
        Assert.Equal("completed", rows[2].Status);
        await Task.CompletedTask;
    }

    [Fact(DisplayName = "A chat of about 2,000 lines is read from the index quickly and the feed draws its rows")]
    public async Task ABigChatIsReadFromTheIndexQuickly()
    {
        int item = repo.CreateItem("Item");
        ItemsCache.UseIndex(Path.Combine(temp, "index"));
        ChatLog log = store.Start(repo.Path, "Fake", null, "s", item: item);
        string output = string.Join("\n", Enumerable.Range(1, 30).Select(i => "output line " + i));
        for (int turn = 1; turn <= 400; turn++)   // 400 turns x (prompt, reply, 2 tool calls written twice, end) = 2,800 lines
        {
            clock = At(9, 0).AddSeconds(turn * 5);
            log.Prompt("ask " + turn);
            log.Reply("a reply that says something of a length a person would write, number " + turn, clock.AddSeconds(1));
            for (int t = 0; t < 2; t++)
            {
                log.Tool($"t{turn}-{t}", $"dotnet build project {turn}-{t}", "execute", "pending", [], null, clock.AddSeconds(2 + t));
                log.Tool($"t{turn}-{t}", $"dotnet build project {turn}-{t}", "execute", "completed", [], output, clock.AddSeconds(2 + t));
            }
            log.End("end_turn", null);
        }
        string file = Path.Combine(store.Folder(repo.Path), log.Id + ".jsonl");
        int lines = File.ReadAllLines(file).Length;
        Assert.True(lines >= 2000, lines + " lines");
        Stopwatch indexing = Stopwatch.StartNew();
        await BoardWriter.For(repo.Path).IndexChats([log.Id]).WaitAsync(TimeSpan.FromSeconds(60));   // each End queued one already; this one is the last
        indexing.Stop();

        ChatFeed.Rows(repo.Path, store, item);   // warm
        Stopwatch read = Stopwatch.StartNew();
        IReadOnlyList<ChatFeedRow> rows = ChatFeed.Rows(repo.Path, store, item);
        read.Stop();

        Assert.Equal(400 * 4, rows.Count);   // ask, reply and two commands a turn
        Assert.Equal(800, rows.Count(r => r.Kind == "command" && r.Status == "completed" && r.Output!.StartsWith("output line 1")));
        Console.WriteLine($"PERF chat feed: {lines} lines indexed in {indexing.ElapsedMilliseconds} ms; {rows.Count} rows read from the index in {read.ElapsedMilliseconds} ms");
        Assert.True(read.Elapsed < TimeSpan.FromSeconds(2), $"reading {rows.Count} rows took {read.ElapsedMilliseconds} ms");

        // the feed draws them
        await using BunitContext ctx = NewContext();
        Stopwatch drawn = Stopwatch.StartNew();
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        feed.WaitForAssertion(() => Assert.Equal(1600, feed.FindAll("article.wk-chat").Count), TimeSpan.FromSeconds(60));
        drawn.Stop();
        Console.WriteLine($"PERF chat feed: the feed opened and drew {feed.FindAll("article.wk-chat").Count} chat rows in {drawn.ElapsedMilliseconds} ms");
        Assert.True(drawn.Elapsed < TimeSpan.FromSeconds(30), $"drawing took {drawn.ElapsedMilliseconds} ms");
    }
}
