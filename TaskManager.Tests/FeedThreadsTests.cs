using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using OpenSpecStore;
using TaskManager.Agents;
using TaskManager.Agents.Acp;
using TaskManager.AppState;
using TaskManager.Components.Chat;
using TaskManager.Components.Layout;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi280 H: a thread (a chat that branches from the feed at an entry) is one row of the feed, collapsed by default: its own rows are not among the feed's. Its menu (double-click) offers Expand here (its rows join the feed by
/// time with a thread mark; per view, never saved), Open in a new pane (the item's feed there shows the thread alone: its anchor entry and its rows), Rename (inline) and Ask in this thread. "Ask from here" and "Edit and ask again"
/// make the thread and open the Ask input bound to the thread's own session. After an app restart Ask continues the item's feed-chat (and a thread its chat) in the same chat file. The chat pane draws a run line like a tool bubble.
/// Everything in temporary folders, against the scripted fake agent.
/// </summary>
public sealed class FeedThreadsTests : FeedChatHarness
{
    private static DateTime At(int hour, int minute) => new(2026, 12, 10, hour, minute, 0);

    /// <summary>The window's chats over one scripted agent: the window's own chat, and a new chat for every pane or feed that asks for one.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        public FakeAcpAgent Agent { get; }
        public ChatSession Window { get; }
        public ChatSessions Sessions { get; }
        public List<ChatSession> Made { get; } = [];

        public Rig(ChatStore store, FakeAcpAgent? agent = null)
        {
            Agent = agent ?? new FakeAcpAgent("reply");
            Window = new ChatSession(new FakeAcpAgent("reply"), store: store);
            Sessions = new ChatSessions(Window, () =>
            {
                ChatSession made = new(Agent, store: store);
                lock (Made) Made.Add(made);
                return made;
            });
        }

        public async ValueTask DisposeAsync()
        {
            await Sessions.DisposeAsync();
            await Window.DisposeAsync();
            await Agent.DisposeAsync();
        }
    }

    private void WriteNote(int item, int id, string title, DateTime created)
    {
        using IDisposable inRepo = OpenSpecStoreApi.InRepo(repo.Path);
        string folder = Path.Combine(WorkItemsApi.Get(item)!.Path, "notes");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, $"n{id}.md"), $"---\nid: {id}\nby: {Me}\ncreated: {created:yyyy-MM-ddTHH:mm:ss}\n---\n# {title}\n\nThe text of {title}.\n");
    }

    /// <summary>Two notes (09:00, 09:05), the item's feed-chat (09:10: "main ask", "main reply") and a thread anchored at the first note (09:30: "thread question", "thread answer").</summary>
    private (ChatLog Main, ChatLog Thread) Seed(int item)
    {
        WriteNote(item, 9001, "Anchor note", At(9, 0));
        WriteNote(item, 9002, "Other note", At(9, 5));
        Clock = At(9, 10);
        ChatLog main = store.Start(repo.Path, ChatSettings.DefaultCommand, null, "s-main", item: item);
        main.Prompt("main ask");
        main.Reply("main reply", At(9, 11));
        main.End("end_turn", null);
        Clock = At(9, 30);
        ChatLog thread = store.StartThread(repo.Path, ChatSettings.DefaultCommand, null, FakeAcpAgent.SessionId, item, "n9001");
        thread.Prompt("thread question");
        thread.Reply("thread answer", At(9, 31));
        thread.End("end_turn", null);
        Clock = null;
        return (main, thread);
    }

    private IReadOnlyList<ChatSummary> ThreadsOf(int item) => [.. store.List(repo.Path).Where(c => c.Item == item && c.Thread is not null)];

    private static IElement ThreadRow(IRenderedComponent<Worklog> feed) => feed.Find("article.wk-chat[data-kind=thread]");

    private static string[] Texts(IRenderedComponent<Worklog> feed) => [.. feed.FindAll("article.wk-chat").Select(e => e.GetAttribute("data-kind") + ":" + e.TextContent)];

    private static async Task<string[]> OpenMenu(IRenderedComponent<Worklog> feed, Func<IElement> row)
    {
        await feed.InvokeAsync(() => row().DoubleClick());
        feed.WaitForElement("[role=menu]", Wait);
        return [.. feed.FindAll("[role=menu] [role=menuitem]").Select(i => i.TextContent.Trim())];
    }

    private static async Task Choose(IRenderedComponent<Worklog> feed, string choice) =>
        await feed.InvokeAsync(() => feed.FindAll("[role=menu] [role=menuitem]").First(i => i.TextContent.Trim() == choice).Click());

    /// <summary>An event on the Ask input: the element is found in the input's own rendered component, inside the dispatcher: its drawing is the input's own latest, and no render lands between finding it and using it.</summary>
    private static Task OnInput(IRenderedComponent<Worklog> feed, Action<IElement> act) =>
        feed.InvokeAsync(() => act(feed.FindComponent<ChatInput>().Find("textarea.chat-input")));

    private static Task Type(IRenderedComponent<Worklog> feed, string text) => OnInput(feed, e => e.Input(text));

    private static Task Enter(IRenderedComponent<Worklog> feed) => OnInput(feed, e => e.KeyDown(new KeyboardEventArgs { Key = "Enter" }));

    private static string[] PromptBlocks(FakeAcpAgent agent, int which = -1)
    {
        JsonObject[] prompts = [.. agent.Received.Where(m => (string?)m["method"] == "session/prompt")];
        JsonObject prompt = which < 0 ? prompts[^1] : prompts[which];
        return [.. prompt["params"]!["prompt"]!.AsArray().Select(b => (string)b!["text"]!)];
    }

    private static string[] Methods(FakeAcpAgent agent) => [.. agent.Received.Select(m => (string?)m["method"] ?? "").Where(m => m.StartsWith("session/"))];

    /// <summary>The prompts a chat's file holds, read beside the store's writer (it may be appending a line right then: a plain File.ReadAllLines would meet a sharing violation).</summary>
    private int PromptsOf(string chatId) =>
        LinesOf(chatId).Select(l => (JsonObject)JsonNode.Parse(l)!).Count(l => (string?)l["k"] == "prompt" && l["injected"] is null);

    private string[] LinesOf(string chatId)
    {
        using FileStream file = new(Path.Combine(store.Folder(repo.Path), chatId + ".jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using StreamReader reader = new(file);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    // ── collapsed by default ──

    [Fact(DisplayName = "A thread is one row in the feed, collapsed: its name, number and anchor show, its own rows do not")]
    public async Task AThreadIsCollapsedByDefault()
    {
        int item = repo.CreateItem("Item");
        Seed(item);
        await using Rig rig = new(store);
        await using BunitContext ctx = NewContext(rig.Window, rig.Sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        Assert.Equal(["ask", "reply", "thread"], ChatKinds(feed).OrderBy(k => k));   // the feed-chat's two rows and the thread's one
        string all = string.Join("\n", Texts(feed));
        Assert.Contains("main ask", all);
        Assert.DoesNotContain("thread question", all);
        Assert.DoesNotContain("thread answer", all);
        ChatSummary thread = ThreadsOf(item).Single();
        string row = ThreadRow(feed).TextContent;
        Assert.Contains(thread.Name!, row);
        Assert.Contains(thread.Label, row);
        Assert.Contains("Anchor note", ThreadRow(feed).QuerySelector(".wk-thread-anchor")!.TextContent);   // where it starts from
        Assert.Empty(feed.FindAll(".wk-thread-mark"));
    }

    // ── expand and collapse ──

    [Fact(DisplayName = "A thread row's menu offers Expand here, Open in a new pane, Rename and Ask in this thread")]
    public async Task TheThreadRowsMenu()
    {
        int item = repo.CreateItem("Item");
        Seed(item);
        await using Rig rig = new(store);
        await using BunitContext ctx = NewContext(rig.Window, rig.Sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        string[] choices = await OpenMenu(feed, () => ThreadRow(feed));

        Assert.Equal(["Expand here", "Open in a new pane", "Rename", "Ask in this thread"], choices);
    }

    [Fact(DisplayName = "Expand here puts the thread's rows into the feed by time with a thread mark, and Collapse takes them out; a new view starts collapsed")]
    public async Task ExpandAndCollapse()
    {
        int item = repo.CreateItem("Item");
        Seed(item);
        await using Rig rig = new(store);
        await using BunitContext ctx = NewContext(rig.Window, rig.Sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        await OpenMenu(feed, () => ThreadRow(feed));
        await Choose(feed, "Expand here");

        feed.WaitForAssertion(() => Assert.Contains("thread answer", string.Join("\n", Texts(feed))), Wait);
        string[] order = [.. Texts(feed).Select(t => t.Split(':')[0] + ":" + (t.Contains("thread") && !t.StartsWith("thread:") ? "thread" : t.Contains("main") ? "main" : "row"))];
        Assert.Equal(["reply:thread", "ask:thread", "thread:row", "reply:main", "ask:main"], order);   // newest first, by their times; the thread's row where it began
        string mark = ThreadsOf(item).Single().Thread!;
        Assert.Equal([mark, mark], feed.FindAll(".wk-thread-mark").Select(m => m.TextContent.Trim()));   // its ask and its reply carry the mark
        Assert.Empty(feed.FindAll("article.wk-chat[data-kind=ask]:not(.wk-in-thread) .wk-thread-mark"));

        string[] again = await OpenMenu(feed, () => ThreadRow(feed));
        Assert.Equal("Collapse", again[0]);
        await Choose(feed, "Collapse");
        feed.WaitForAssertion(() => Assert.DoesNotContain("thread answer", string.Join("\n", Texts(feed))), Wait);
        Assert.Empty(feed.FindAll(".wk-thread-mark"));

        await OpenMenu(feed, () => ThreadRow(feed));
        await Choose(feed, "Expand here");
        feed.WaitForAssertion(() => Assert.Contains("thread answer", string.Join("\n", Texts(feed))), Wait);
        await using BunitContext other = NewContext(rig.Window, rig.Sessions);   // another view of the same feed: its own state, nothing saved
        IRenderedComponent<Worklog> fresh = await Feed(other, item);
        Assert.DoesNotContain("thread answer", string.Join("\n", Texts(fresh)));
    }

    // ── open in a new pane ──

    [Fact(DisplayName = "Open in a new pane opens the item's feed in a new pane showing only the thread: its anchor entry and its rows")]
    public async Task OpenInANewPane()
    {
        int item = repo.CreateItem("Item");
        (_, ChatLog thread) = Seed(item);
        await using Rig rig = new(store);
        await using BunitContext ctx = NewContext(rig.Window, rig.Sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        int before = ui.Panes.All.Count;

        await OpenMenu(feed, () => ThreadRow(feed));
        await Choose(feed, "Open in a new pane");

        Assert.Equal(before + 1, ui.Panes.All.Count);
        Pane pane = ui.Panes.Active;
        Assert.Equal($"item/{item}", pane.Path);
        Assert.Equal(thread.Id, pane.Thread);
        Assert.Empty(feed.FindAll(".wk-thread-mark"));   // the pane it was opened from stays as it was: collapsed

        WorkItem shown;
        using (OpenSpecStoreApi.InRepo(repo.Path)) shown = WorkItemsApi.Get(item)!;
        IRenderedComponent<Worklog> only = ctx.Render<Worklog>(p => p.Add(c => c.Item, shown).Add(c => c.Root, repo.Path).AddCascadingValue(pane));
        only.WaitForAssertion(() => Assert.Contains("thread answer", string.Join("\n", Texts(only))), Wait);

        string all = string.Join("\n", Texts(only));
        Assert.Contains("thread question", all);
        Assert.DoesNotContain("main ask", all);                      // the feed-chat is not the thread
        Assert.NotEmpty(only.FindAll(".wk-e[data-note='9001']"));    // the anchor entry
        Assert.Empty(only.FindAll(".wk-e[data-note='9002']"));       // nothing else of the item
        Assert.Empty(only.FindAll(".wk-desc"));                      // not the description either
        Assert.Equal(["ask", "reply", "thread"], ChatKinds(only).OrderBy(k => k));
    }

    private static WorklogActions NoActions() => new(() => { }, () => { }, () => { }, () => { }, () => { }, () => { });

    [Fact(DisplayName = "Opening a thread in a new pane keeps the original pane's who: the window splitting draws its feed again in its pane, and the thread's pane starts on everyone")]
    public void SplittingTheWindowKeepsTheOriginalPanesWho()
    {
        foreach (bool closedFirst in new[] { false, true })
        {
            UiService ui = new();
            WorklogActions single = NoActions(), again = NoActions(), thread = NoActions();
            ui.OpenWorklog(single, null, Me);   // the window is not split: the feed's page has no pane
            Assert.Equal(Me, ui.WorklogFilter.Who);
            ui.FilterWorklog(ui.WorklogFilter with { Who = "all" });
            Pane original = ui.Panes.Active;

            Pane added = ui.Panes.OpenThread(1, "c2");   // the window splits: every page is drawn in its own pane, the old one's feed anew
            if (closedFirst) ui.CloseWorklog(single);
            ui.OpenWorklog(again, original, Me);
            if (!closedFirst) ui.CloseWorklog(single);
            ui.OpenWorklog(thread, added, null);

            Assert.Equal("all", ui.WorklogFilterOf(again).Who);
            Assert.Equal("all", ui.WorklogFilterOf(thread).Who);
            ui.Panes.Activate(original);
            Assert.Equal("all", ui.WorklogFilter.Who);
        }
    }

    [Fact(DisplayName = "Closing the thread's pane keeps the remaining feed's who: back to one pane, the feed drawn again with no pane takes its pane's filters")]
    public void ClosingBackToOnePaneKeepsTheWho()
    {
        foreach (bool closedFirst in new[] { false, true })
        {
            UiService ui = new();
            WorklogActions single = NoActions(), split = NoActions(), thread = NoActions(), back = NoActions();
            ui.OpenWorklog(single, null, Me);
            ui.FilterWorklog(ui.WorklogFilter with { Who = "all" });
            Pane original = ui.Panes.Active;
            Pane added = ui.Panes.OpenThread(1, "c2");
            ui.CloseWorklog(single);
            ui.OpenWorklog(split, original, Me);
            ui.OpenWorklog(thread, added, null);

            ui.Panes.Close(added);   // back to one pane: the remaining page is drawn again without a pane
            ui.CloseWorklog(thread);
            if (closedFirst) ui.CloseWorklog(split);
            ui.OpenWorklog(back, null, Me);
            if (!closedFirst) ui.CloseWorklog(split);

            Assert.Equal("all", ui.WorklogFilterOf(back).Who);
            Assert.Equal("all", ui.WorklogFilter.Who);
        }
    }

    [Fact(DisplayName = "Switching who to everyone from a feed changes that feed's pane, whichever pane is the active one")]
    public void SwitchingWhoWritesToTheFeedsOwnPane()
    {
        UiService ui = new();
        WorklogActions first = NoActions(), second = NoActions();
        Pane a = ui.Panes.Active;
        Pane b = ui.Panes.Open("item/2");
        ui.OpenWorklog(first, a, Me);
        ui.OpenWorklog(second, b, Me);
        Assert.Same(b, ui.Panes.Active);

        ui.FilterWorklog(ui.WorklogFilterOf(first) with { Who = "all" }, first);

        Assert.Equal("all", ui.WorklogFilterOf(first).Who);
        Assert.Equal(Me, ui.WorklogFilterOf(second).Who);
        Assert.Equal(Me, ui.WorklogFilter.Who);   // the active pane's is the one it was
    }

    // ── rename ──

    [Fact(DisplayName = "Rename edits the thread's name in place: the chat is named <item title>-feed-<new name>")]
    public async Task RenameInline()
    {
        int item = repo.CreateItem("Item");
        (_, ChatLog thread) = Seed(item);
        await using Rig rig = new(store);
        await using BunitContext ctx = NewContext(rig.Window, rig.Sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        await OpenMenu(feed, () => ThreadRow(feed));
        await Choose(feed, "Rename");
        feed.WaitForElement("input.wk-rename-in", Wait);
        await feed.InvokeAsync(() => feed.Find("input.wk-rename-in").Input("perf"));
        await feed.InvokeAsync(() => feed.Find("input.wk-rename-in").KeyDown(new KeyboardEventArgs { Key = "Enter" }));

        feed.WaitForAssertion(() => Assert.Contains("Item-feed-perf", ThreadRow(feed).TextContent), Wait);
        Assert.Empty(feed.FindAll("input.wk-rename-in"));
        Assert.Equal("Item-feed-perf", store.List(repo.Path).Single(c => c.Id == thread.Id).Name);
        Assert.Equal(thread.Id, ThreadsOf(item).Single().Id);   // the same chat, renamed

        await OpenMenu(feed, () => ThreadRow(feed));   // Esc leaves the name as it is
        await Choose(feed, "Rename");
        feed.WaitForElement("input.wk-rename-in", Wait);
        await feed.InvokeAsync(() => feed.Find("input.wk-rename-in").Input("never"));
        await feed.InvokeAsync(() => feed.Find("input.wk-rename-in").KeyDown(new KeyboardEventArgs { Key = "Escape" }));
        feed.WaitForAssertion(() => Assert.Empty(feed.FindAll("input.wk-rename-in")), Wait);
        Assert.Equal("Item-feed-perf", store.List(repo.Path).Single(c => c.Id == thread.Id).Name);
    }

    // ── ask from here, edit and ask again ──

    [Fact(DisplayName = "Ask from here makes the thread and opens the Ask input on the thread's own session: the prompt goes to the thread with the thread hint, and its rows show as they come")]
    public async Task AskFromHereSendsInTheThread()
    {
        int item = repo.CreateItem("Item");
        WriteNote(item, 9001, "Anchor note", At(9, 0));
        await using Rig rig = new(store);
        await using BunitContext ctx = NewContext(rig.Window, rig.Sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        string[] choices = await OpenMenu(feed, () => feed.Find(".wk-e[data-note='9001']"));
        Assert.Equal("Ask from here", choices[^1]);
        await Choose(feed, "Ask from here");

        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        ChatSummary thread = ThreadsOf(item).Single();
        Assert.Equal("n9001", thread.Anchor);
        Assert.Equal("", feed.Find(".wk-askbox textarea.chat-input").GetAttribute("value") ?? "");   // Ask from here: nothing prefilled
        await Type(feed, "why is it so?");
        await Enter(feed);

        feed.WaitForAssertion(() =>
        {
            Assert.Contains("why is it so?", feed.Find("article.wk-chat[data-kind=ask]").TextContent);   // the thread expanded: its rows are seen
            Assert.Contains(FakeAcpAgent.ReplyChunks("why is it so?")[0].Trim(), feed.Find("article.wk-chat[data-kind=reply]").TextContent);
        }, Wait);
        Assert.NotEmpty(feed.FindAll(".wk-thread-mark"));
        Assert.Single(store.List(repo.Path));                      // only the thread: no feed-chat was started
        Assert.Equal(thread.Id, store.List(repo.Path).Single().Id);
        Assert.Equal(1, PromptsOf(thread.Id));
        Assert.Same(rig.Sessions.Find(thread.Id), rig.Made.Single(s => s.Id == thread.Id));   // the thread has its own session
        string[] blocks = PromptBlocks(rig.Agent);
        Assert.Equal(2, blocks.Length);
        Assert.Contains($"#wi{item}", blocks[0]);
        Assert.Contains("until=2026-12-10T09:00:00", blocks[0]);   // the thread hint: the feed up to its anchor's time
        Assert.Contains("up to 2026-12-10T09:00:00", blocks[0]);
        Assert.Equal("why is it so?", blocks[1]);
    }

    [Fact(DisplayName = "A command the agent asks permission for in a thread waits for the owner in the feed, like in the feed-chat, and runs once allowed")]
    public async Task ACommandInAThreadAsksThePermission()
    {
        int item = repo.CreateItem("Item");
        WriteNote(item, 9001, "Anchor note", At(9, 0));
        FakeAcpAgent agent = new("permission") { PermissionKind = "execute" };
        await using Rig rig = new(store, agent);
        await using BunitContext ctx = NewContext(rig.Window, rig.Sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        await OpenMenu(feed, () => feed.Find(".wk-e[data-note='9001']"));
        await Choose(feed, "Ask from here");
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        ChatSummary thread = ThreadsOf(item).Single();
        await Type(feed, "run tree command for me");
        await Enter(feed);

        await agent.PermissionAsked.Task.WaitAsync(Wait);
        ChatSession session = rig.Sessions.Find(thread.Id)!;
        Assert.True(session.Running, "the turn waits for the owner's answer");
        feed.WaitForAssertion(() => Assert.Equal(["Allow once", "Reject"], feed.FindAll("article.wk-chat[data-kind=permission] .perm-option").Select(b => b.TextContent.Trim())), Wait);
        await feed.InvokeAsync(() => feed.Find("article.wk-chat[data-kind=permission] .perm-option[data-option=allow]").Click());

        JsonObject answer = await agent.PermissionAnswer.Task.WaitAsync(Wait);
        Assert.Equal("allow", (string?)answer["result"]?["outcome"]?["optionId"]);
        feed.WaitForAssertion(() => Assert.False(session.Running), Wait);
        Assert.DoesNotContain(session.Turns.Single().Parts.OfType<ToolPart>(), t => t.Status == "failed");
    }

    /// <summary>Ask from here on note 9001, a first ask answered by the "reply" script: the thread's session, its turn over (#wi255 1.36: the next ask is the second of an adopted chat).</summary>
    private async Task<(ChatSummary Thread, ChatSession Session)> ThreadAskedOnce(IRenderedComponent<Worklog> feed, Rig rig)
    {
        await OpenMenu(feed, () => feed.Find(".wk-e[data-note='9001']"));
        await Choose(feed, "Ask from here");
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        ChatSummary thread = ThreadsOf(ThreadItem).Single();
        await Type(feed, "first");
        await Enter(feed);
        ChatSession session = rig.Sessions.Find(thread.Id)!;
        feed.WaitForAssertion(() => Assert.False(session.Running), Wait);
        feed.WaitForAssertion(() => Assert.Contains(FakeAcpAgent.ReplyChunks("first")[0].Trim(), string.Join("\n", Texts(feed))), Wait);
        return (thread, session);
    }

    private int ThreadItem;

    private async Task AskAgainInTheThread(IRenderedComponent<Worklog> feed, string text)
    {
        await OpenMenu(feed, () => ThreadRow(feed));
        await Choose(feed, "Ask in this thread");
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        await Type(feed, text);
        await Enter(feed);
    }

    [Fact(DisplayName = "A plan to approve in a thread's second ask waits for the owner in the feed, with its plan and options, and the item wears the red dot until it is answered")]
    public async Task APlanInAThreadsSecondAskWaitsInTheFeed()
    {
        int item = ThreadItem = repo.CreateItem("Item");
        WriteNote(item, 9001, "Anchor note", At(9, 0));
        FakeAcpAgent agent = new("reply");
        await using Rig rig = new(store, agent);
        await using BunitContext ctx = NewContext(rig.Window, rig.Sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        (ChatSummary thread, ChatSession session) = await ThreadAskedOnce(feed, rig);

        agent.Script = "plan";
        await AskAgainInTheThread(feed, "plan it");

        await agent.PermissionAsked.Task.WaitAsync(Wait);
        feed.WaitForAssertion(() => Assert.True(session.WaitsForOwner), Wait);
        Assert.Equal(item, session.FeedItem);   // the thread is still the item's after its first turn
        Assert.Contains(item, rig.Sessions.WaitingItems(repo.Path));   // the red dot
        feed.WaitForAssertion(() =>
        {
            Assert.Equal(["Yes, manually approve edits", "Yes, and bypass permissions", "Yes, and use auto mode", "No, keep planning"], feed.FindAll("article.wk-chat[data-kind=permission] .perm-option").Select(b => b.TextContent.Trim()));
            Assert.Equal(2, feed.FindAll("article.wk-chat[data-kind=command] .tool-plan li").Count);   // the plan, as markdown
        }, Wait);
        await feed.InvokeAsync(() => feed.Find("article.wk-chat[data-kind=permission] .perm-option[data-option=exit-plan-default]").Click());
        JsonObject answer = await agent.PermissionAnswer.Task.WaitAsync(Wait);
        Assert.Equal("exit-plan-default", (string?)answer["result"]?["outcome"]?["optionId"]);
        feed.WaitForAssertion(() => Assert.False(session.Running), Wait);
        Assert.DoesNotContain(item, rig.Sessions.WaitingItems(repo.Path));
        // the approved plan stays readable once the turn is over: its chat file keeps it with the call's end
        JsonObject end = LinesOf(thread.Id).Select(l => (JsonObject)JsonNode.Parse(l)!).Last(l => (string?)l["k"] == "tool" && (string?)l["id"] == "plan-1");
        Assert.Equal("completed", (string?)end["status"]);
        Assert.Equal(FakeAcpAgent.PlanText, (string?)end["out"]);
        feed.WaitForAssertion(() => Assert.Equal(2, feed.FindAll("article.wk-chat[data-kind=command] .tool-plan li").Count), Wait);
    }

    [Fact(DisplayName = "Esc in the feed's Ask while its turn runs closes the box and never cancels the turn: no session/cancel, the command goes on")]
    public async Task EscInTheFeedsAskNeverCancels()
    {
        int item = ThreadItem = repo.CreateItem("Item");
        WriteNote(item, 9001, "Anchor note", At(9, 0));
        FakeAcpAgent agent = new("hold");
        await using Rig rig = new(store, agent);
        await using BunitContext ctx = NewContext(rig.Window, rig.Sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        await OpenMenu(feed, () => feed.Find(".wk-e[data-note='9001']"));
        await Choose(feed, "Ask from here");
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        ChatSummary thread = ThreadsOf(item).Single();
        await Type(feed, "run tree command for me");
        await Enter(feed);
        await agent.Held.Task.WaitAsync(Wait);   // the command is announced, not run yet (as in #n1168)
        ChatSession session = rig.Sessions.Find(thread.Id)!;

        await OnInput(feed, e => e.KeyDown(new KeyboardEventArgs { Key = "Escape" }));

        feed.WaitForAssertion(() => Assert.Empty(feed.FindAll(".wk-askbox")), Wait);
        Assert.True(session.Running, "the turn goes on");
        Assert.DoesNotContain(agent.Received, m => (string?)m["method"] == "session/cancel");
        agent.HoldRelease.TrySetResult();
        feed.WaitForAssertion(() => Assert.False(session.Running), Wait);
        Assert.Equal(StopReason.EndTurn, session.Turns.Single().StopReason);
    }

    [Fact(DisplayName = "A command still pending in a thread's running second ask shows as pending in the feed, not as ended, until it completes")]
    public async Task APendingCommandOfALiveThreadIsNotEnded()
    {
        int item = ThreadItem = repo.CreateItem("Item");
        WriteNote(item, 9001, "Anchor note", At(9, 0));
        FakeAcpAgent agent = new("reply");
        await using Rig rig = new(store, agent);
        await using BunitContext ctx = NewContext(rig.Window, rig.Sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        (_, ChatSession session) = await ThreadAskedOnce(feed, rig);

        agent.Script = "hold";
        await AskAgainInTheThread(feed, "run tree");
        await agent.Held.Task.WaitAsync(Wait);
        feed.WaitForAssertion(() =>
        {
            string command = feed.Find("article.wk-chat[data-kind=command]").TextContent;
            Assert.Contains("pending", command);
            Assert.DoesNotContain(ChatSession.ToolEnded, command);
        }, Wait);
        Assert.True(session.Running);
        agent.HoldRelease.TrySetResult();
        feed.WaitForAssertion(() => Assert.False(session.Running), Wait);
    }

    [Fact(DisplayName = "A thread's turn keeps running when its Ask box closes or the feed draws again after the first command appears: no session/cancel reaches the agent")]
    public async Task ClosingTheAskBoxNeverCancelsTheTurn()
    {
        int item = repo.CreateItem("Item");
        WriteNote(item, 9001, "Anchor note", At(9, 0));
        FakeAcpAgent agent = new("hold");
        await using Rig rig = new(store, agent);
        await using BunitContext ctx = NewContext(rig.Window, rig.Sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        await OpenMenu(feed, () => feed.Find(".wk-e[data-note='9001']"));
        await Choose(feed, "Ask from here");
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        ChatSummary thread = ThreadsOf(item).Single();
        await Type(feed, "run tree command for me");
        await Enter(feed);
        await agent.Held.Task.WaitAsync(Wait);   // the first command is pending
        ChatSession session = rig.Sessions.Find(thread.Id)!;

        // the box loses the focus with nothing typed: it closes itself (and is disposed), as it does after a send
        await feed.InvokeAsync(() => feed.FindComponent<ChatInput>().Find(".chat-compose").FocusOut());
        feed.WaitForAssertion(() => Assert.Empty(feed.FindAll(".wk-askbox")), Wait);
        // the feed draws again (a filter change) and the box is opened again on the same thread: a new input on the running session
        ChatSession again = rig.Sessions.ForThread(item, thread.Id);
        Assert.Same(session, again);
        await OpenMenu(feed, () => ThreadRow(feed));
        await Choose(feed, "Ask in this thread");
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = "all" }));
        await feed.InvokeAsync(() => feed.FindComponent<ChatInput>().Find(".chat-compose").FocusOut());
        feed.WaitForAssertion(() => Assert.Empty(feed.FindAll(".wk-askbox")), Wait);

        Assert.True(session.Running, "the turn is still running");
        Assert.DoesNotContain(agent.Received, m => (string?)m["method"] == "session/cancel");
        agent.HoldRelease.TrySetResult();
        feed.WaitForAssertion(() => Assert.False(session.Running), Wait);
        Assert.Equal(StopReason.EndTurn, session.Turns.Single().StopReason);
        Assert.DoesNotContain(agent.Received, m => (string?)m["method"] == "session/cancel");
    }

    [Fact(DisplayName = "New thread (h), in Add entry and the day menu, makes a thread anchored at no entry and opens the Ask input on it: the first ask goes into it")]
    public async Task NewThreadFromTheMenus()
    {
        int item = repo.CreateItem("Item");
        await using Rig rig = new(store);
        await using BunitContext ctx = NewContext(rig.Window, rig.Sessions);
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo($"item/{item}");
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        ctx.Services.GetRequiredService<UiService>().SetMenuExpanded(true);
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();

        nav.WaitForElement("button.nav-add", Wait);
        await nav.InvokeAsync(() => nav.Find("button.nav-add").Click());
        nav.WaitForElement(".nav-add-menu [role=menuitem]", Wait);
        string[] side = [.. nav.FindAll(".nav-add-menu [role=menuitem]").Where(i => i.TextContent.Trim() == "New thread").Select(i => i.GetAttribute("data-key")!)];
        Assert.Equal(["h"], side);
        await OpenDayMenu(feed);
        string[] day = [.. feed.FindAll(".wk-day-menu [role=menuitem]").Where(i => i.TextContent.Trim() == "New thread").Select(i => i.GetAttribute("data-key")!)];
        Assert.Equal(["h"], day);
        Assert.Equal(1, feed.FindAll(".wk-day-menu [role=menuitem]").Count(i => i.GetAttribute("data-key") == "h"));   // the letter h is taken by no other entry

        await feed.InvokeAsync(() => feed.Find(".wk-day-menu [role=menuitem][tabindex='0']").KeyDown(new KeyboardEventArgs { Key = "h" }));
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        ChatSummary thread = ThreadsOf(item).Single();
        Assert.Null(thread.Anchor);
        Assert.Equal("thread-2", thread.Thread);
        Assert.NotEmpty(feed.FindAll("article.wk-chat[data-kind=thread]"));   // the thread's row shows in the feed
        await Type(feed, "a fresh start");
        await Enter(feed);

        feed.WaitForAssertion(() => Assert.Contains("a fresh start", feed.Find("article.wk-chat[data-kind=ask]").TextContent), Wait);
        feed.WaitForAssertion(() => Assert.Equal(1, PromptsOf(thread.Id)), Wait);
        Assert.Single(store.List(repo.Path));   // only the thread: no feed-chat was started
        Assert.Equal("a fresh start", PromptBlocks(rig.Agent)[^1]);
        Assert.DoesNotContain("ignore what came after", PromptBlocks(rig.Agent)[0]);   // no entry to stop at: the whole feed is its context
    }

    [Fact(DisplayName = "Edit and ask again makes the thread and opens the input with the ask's text; the edited text goes to the thread")]
    public async Task EditAndAskAgainPrefillsTheInput()
    {
        int item = repo.CreateItem("Item");
        (ChatLog main, _) = Seed(item);
        await using Rig rig = new(store);
        await using BunitContext ctx = NewContext(rig.Window, rig.Sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        string key = feed.Find("article.wk-chat[data-kind=ask]").GetAttribute("data-chat-key")!;

        await OpenMenu(feed, () => feed.Find("article.wk-chat[data-kind=ask]"));
        await Choose(feed, "Edit and ask again");

        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        Assert.Equal("main ask", feed.Find(".wk-askbox textarea.chat-input").GetAttribute("value"));
        ChatSummary thread = ThreadsOf(item).Single(t => t.Anchor == key);   // anchored at that ask (the seeded thread is anchored at the note)
        await Type(feed, "main ask, better");
        await Enter(feed);

        feed.WaitForAssertion(() => Assert.Equal(1, PromptsOf(thread.Id)), Wait);
        feed.WaitForAssertion(() => Assert.False(rig.Sessions.Find(thread.Id)!.Running), Wait);
        Assert.Equal("main ask, better", PromptBlocks(rig.Agent)[^1]);
        Assert.Equal(1, PromptsOf(main.Id));   // the feed-chat did not hear it
        Assert.Contains($"up to 2026-12-10T09:10", PromptBlocks(rig.Agent)[0]);
    }

    [Fact(DisplayName = "Ask in this thread, on its row, opens the input on the thread: a later ask goes to the same thread, and its rows are seen")]
    public async Task AskInThisThreadFromItsRow()
    {
        int item = repo.CreateItem("Item");
        (_, ChatLog thread) = Seed(item);
        await using Rig rig = new(store);
        await using BunitContext ctx = NewContext(rig.Window, rig.Sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        await OpenMenu(feed, () => ThreadRow(feed));
        await Choose(feed, "Ask in this thread");
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        await Type(feed, "and then?");
        await Enter(feed);

        feed.WaitForAssertion(() => Assert.Equal(2, PromptsOf(thread.Id)), Wait);   // the thread's file: the seeded ask and this one
        feed.WaitForAssertion(() => Assert.False(rig.Sessions.Find(thread.Id)!.Running), Wait);
        Assert.Equal(2, store.List(repo.Path).Count);   // the feed-chat and the thread: nothing new
        Assert.Contains("thread question", string.Join("\n", Texts(feed)));   // expanded: the earlier rows too
        Assert.Contains("and then?", string.Join("\n", Texts(feed)));
        Assert.Contains(rig.Agent.Received, m => (string?)m["method"] == "session/new" || (string?)m["method"] == "session/resume");
    }

    [Fact(DisplayName = "In the thread's pane, Add entry's Ask targets the thread")]
    public async Task AskInTheThreadsPane()
    {
        int item = repo.CreateItem("Item");
        (_, ChatLog thread) = Seed(item);
        await using Rig rig = new(store);
        await using BunitContext ctx = NewContext(rig.Window, rig.Sessions);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        Pane pane = ui.Panes.OpenThread(item, thread.Id);
        WorkItem shown;
        using (OpenSpecStoreApi.InRepo(repo.Path)) shown = WorkItemsApi.Get(item)!;
        IRenderedComponent<Worklog> only = ctx.Render<Worklog>(p => p.Add(c => c.Item, shown).Add(c => c.Root, repo.Path).AddCascadingValue(pane));
        only.WaitForElement(".wk-date", Wait);

        await PickByLetter(only, "a");
        only.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        await Type(only, "in the pane");
        await Enter(only);

        only.WaitForAssertion(() => Assert.Equal(2, PromptsOf(thread.Id)), Wait);
        only.WaitForAssertion(() => Assert.False(rig.Sessions.Find(thread.Id)!.Running), Wait);
        Assert.Equal(2, store.List(repo.Path).Count);
        Assert.Equal("in the pane", PromptBlocks(rig.Agent)[^1]);
        only.WaitForAssertion(() => Assert.Contains("in the pane", string.Join("\n", Texts(only))), Wait);
        Assert.DoesNotContain("main ask", string.Join("\n", Texts(only)));
    }

    // ── a restart ──

    /// <summary>Opens Ask in the feed of <paramref name="item"/>, sends <paramref name="text"/> and waits for the turn to end.</summary>
    private static async Task AskInTheFeed(IRenderedComponent<Worklog> feed, Rig rig, string text)
    {
        await PickByLetter(feed, "a");
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        await Type(feed, text);
        await Enter(feed);
        feed.WaitForAssertion(() => Assert.Contains(text, string.Join("\n", Texts(feed))), Wait);
        feed.WaitForAssertion(() => Assert.All(rig.Made, s => Assert.False(s.Running)), Wait);
    }

    [Fact(DisplayName = "After a restart Ask continues the item's feed-chat in the same chat file, resuming its agent session")]
    public async Task AfterARestartAskContinuesTheFeedChat()
    {
        int item = repo.CreateItem("Item");
        string chatId;
        await using (Rig first = new(store))
        await using (BunitContext ctx = NewContext(first.Window, first.Sessions))
        {
            IRenderedComponent<Worklog> feed = await Feed(ctx, item);
            await AskInTheFeed(feed, first, "first");
            chatId = Assert.Single(store.List(repo.Path)).Id;
        }

        FakeAcpAgent agent = new("reply") { Resume = true };   // the agent still has the session
        await using Rig second = new(store, agent);
        await using BunitContext again = NewContext(second.Window, second.Sessions);
        IRenderedComponent<Worklog> restarted = await Feed(again, item);
        await AskInTheFeed(restarted, second, "second");

        ChatSummary only = Assert.Single(store.List(repo.Path));   // no new chat file
        Assert.Equal(chatId, only.Id);
        Assert.Equal(2, PromptsOf(chatId));
        Assert.Equal(["session/resume", "session/prompt"], Methods(agent).Where(m => m != "session/set_config_option" && m != "session/set_mode" && m != "session/set_model").ToArray());
        Assert.Equal(["second"], PromptBlocks(agent));   // the session knows the feed already: no hint again
        Assert.Equal(2, restarted.FindAll("article.wk-chat[data-kind=ask]:not(.wk-in-thread)").Count(e => e.TextContent.Contains("first") || e.TextContent.Contains("second")));
    }

    [Fact(DisplayName = "After a restart, with an agent that cannot resume, Ask goes on in the same chat file in a new session and the hint is sent again")]
    public async Task AfterARestartWithoutResumeTheHintGoesAgain()
    {
        int item = repo.CreateItem("Item");
        string chatId;
        await using (Rig first = new(store))
        await using (BunitContext ctx = NewContext(first.Window, first.Sessions))
        {
            IRenderedComponent<Worklog> feed = await Feed(ctx, item);
            await AskInTheFeed(feed, first, "first");
            chatId = Assert.Single(store.List(repo.Path)).Id;
        }

        FakeAcpAgent agent = new("reply");   // cannot resume or load a session
        await using Rig second = new(store, agent);
        await using BunitContext again = NewContext(second.Window, second.Sessions);
        IRenderedComponent<Worklog> restarted = await Feed(again, item);
        await AskInTheFeed(restarted, second, "second");

        Assert.Equal(chatId, Assert.Single(store.List(repo.Path)).Id);
        Assert.Equal(2, PromptsOf(chatId));
        Assert.Contains("session/new", Methods(agent));
        string[] blocks = PromptBlocks(agent);
        Assert.Contains(blocks, b => b.StartsWith($"You are working in work item #wi{item}"));   // told again where the feed is: it is a new session
        Assert.Equal("second", blocks[^1]);
        Assert.Contains(blocks, b => b.Contains("first"));   // and the chat so far, as context
    }

    [Fact(DisplayName = "After a restart Run command goes in the item's existing feed-chat too, not a new chat file")]
    public async Task AfterARestartRunCommandContinuesTheFeedChat()
    {
        int item = repo.CreateItem("Item");
        string chatId;
        await using (Rig first = new(store))
        await using (BunitContext ctx = NewContext(first.Window, first.Sessions))
        {
            IRenderedComponent<Worklog> feed = await Feed(ctx, item);
            await AskInTheFeed(feed, first, "first");
            chatId = Assert.Single(store.List(repo.Path)).Id;
        }

        await using Rig second = new(store);
        await using BunitContext again = NewContext(second.Window, second.Sessions);
        IRenderedComponent<Worklog> restarted = await Feed(again, item);
        await PickByLetter(restarted, "r");
        restarted.WaitForElement(".wk-runbox input.wk-run-in", Wait);
        await restarted.InvokeAsync(() => restarted.Find(".wk-runbox input.wk-run-in").Input("git status"));
        await restarted.InvokeAsync(() => restarted.Find(".wk-runbox input.wk-run-in").KeyDown(new KeyboardEventArgs { Key = "Enter" }));

        restarted.WaitForAssertion(() => Assert.NotEmpty(restarted.FindAll("article.wk-chat[data-kind=run]")), Wait);
        Assert.Equal(chatId, Assert.Single(store.List(repo.Path)).Id);
        Assert.Contains(LinesOf(chatId), l => l.Contains("\"k\":\"run\"") && l.Contains("git status"));
    }

    [Fact(DisplayName = "After a restart a thread's Ask goes on in the thread's own chat file, with the thread hint")]
    public async Task AfterARestartAThreadContinuesItsChat()
    {
        int item = repo.CreateItem("Item");
        (ChatLog main, ChatLog thread) = Seed(item);
        FakeAcpAgent agent = new("reply") { Resume = true };
        agent.KnownSessions.Add(FakeAcpAgent.SessionId);
        await using Rig rig = new(store, agent);
        await using BunitContext ctx = NewContext(rig.Window, rig.Sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        await OpenMenu(feed, () => ThreadRow(feed));
        await Choose(feed, "Ask in this thread");
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        Assert.DoesNotContain(agent.Received, m => (string?)m["method"] is "session/new" or "session/resume");   // adopted lazily: no agent until the first send
        await Type(feed, "carry on");
        await Enter(feed);

        feed.WaitForAssertion(() => Assert.Equal(2, PromptsOf(thread.Id)), Wait);
        feed.WaitForAssertion(() => Assert.False(rig.Sessions.Find(thread.Id)!.Running), Wait);
        Assert.Equal(2, store.List(repo.Path).Count);
        Assert.Equal(1, PromptsOf(main.Id));
        Assert.Contains("session/resume", Methods(agent));
        Assert.Equal("carry on", PromptBlocks(agent)[^1]);
    }

    [Fact(DisplayName = "A thread or feed-chat written under the agent's reported name is not read only for a session that has only its command name yet")]
    public async Task AChatOfTheAgentsReportedNameIsNotReadOnly()
    {
        int item = repo.CreateItem("Item");
        WriteNote(item, 9001, "Anchor note", At(9, 0));
        // the head as a running app writes it: by the name the agent reported once a session connected (the window's), not the command that starts it
        ChatLog thread = store.StartThread(repo.Path, "@agentclientprotocol/" + ChatSettings.DefaultCommand, null, null, item, "n9001");
        await using Rig rig = new(store);
        await using BunitContext ctx = NewContext(rig.Window, rig.Sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        await OpenMenu(feed, () => ThreadRow(feed));
        await Choose(feed, "Ask in this thread");
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        feed.WaitForAssertion(() => Assert.False(feed.Find(".wk-askbox textarea.chat-input").HasAttribute("disabled")), Wait);
        Assert.NotEqual(ChatKind.ReadOnly, rig.Sessions.Find(thread.Id)!.Kind);
        await Type(feed, "go on");
        await Enter(feed);
        feed.WaitForAssertion(() => Assert.Equal(1, PromptsOf(thread.Id)), Wait);

        Assert.True(ChatSession.SameAgent("@agentclientprotocol/claude-agent-acp", "claude-agent-acp"));
        Assert.False(ChatSession.SameAgent("codex-acp", "claude-agent-acp"));
    }

    // ── run lines in the chat pane ──

    private IReadOnlyList<ChatSession.Turn> Stored(string chatId)
    {
        StoredChat chat = store.Load(repo.Path, chatId)!;
        return StoredTurns.From(chat, _ => false);
    }

    [Fact(DisplayName = "The chat pane draws a run line like a tool bubble: the command, where it ran, its exit code and its output folded")]
    public async Task RunLinesInTheChatPane()
    {
        int item = repo.CreateItem("Item");
        Clock = At(9, 0);
        ChatLog log = store.Start(repo.Path, ChatSettings.DefaultCommand, null, "s", item: item);
        log.Run("r1", "git status", "this chat's sandbox", 0, "On branch main", At(9, 1));   // before any prompt
        Clock = At(9, 10);
        log.Prompt("an ask");
        log.Reply("a reply", At(9, 11));
        log.End("end_turn", null);
        log.Run("r2", "make all", "the item's sandbox", 2, string.Join("\n", Enumerable.Range(1, 40).Select(i => "line " + i)), At(9, 20));
        Clock = null;

        await using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        IRenderedComponent<ChatStream> pane = ctx.Render<ChatStream>(p => p.Add(c => c.Turns, Stored(log.Id)).Add(c => c.Root, repo.Path).Add(c => c.Live, false));

        IReadOnlyList<IElement> runs = pane.FindAll(".chat-entry.run");
        Assert.Equal(2, runs.Count);
        Assert.Contains("git status", runs[0].TextContent);
        Assert.Contains("this chat's sandbox", runs[0].TextContent);
        Assert.Contains("exit 0", runs[0].TextContent);
        Assert.Contains("make all", runs[1].TextContent);
        Assert.Contains("exit 2", runs[1].TextContent);
        Assert.Contains("the item's sandbox", runs[1].TextContent);
        Assert.NotNull(runs[1].QuerySelector(".tool-out"));                   // the output, folded like a tool's
        Assert.Contains("Show all", runs[1].TextContent);
        Assert.Single(pane.FindAll(".chat-entry.prompt:not(.injected)"));   // a run before the first prompt is no prompt
        Assert.Contains("an ask", pane.Find(".chat-entry.prompt:not(.injected)").TextContent);
    }

    /// <summary>A launcher that runs the owner's command at once, as the sandbox's does (output, then an exit code).</summary>
    private sealed class RunsLauncher(IAgentLauncher agent) : IAgentLauncher
    {
        public Task<IAgentConnection> StartAsync(string cwd, CancellationToken ct, Action<string>? progress = null) => agent.StartAsync(cwd, ct, progress);

        public Task<int> RunCommandAsync(string repo, string chat, int? item, string command, Action<string> output, Action<string> where, CancellationToken ct)
        {
            where("this chat's sandbox");
            output("hello from " + command);
            return Task.FromResult(0);
        }
    }

    [Fact(DisplayName = "A command run from the feed shows in the chat pane of the live chat as a run bubble")]
    public async Task ALiveRunShowsInThePane()
    {
        int item = repo.CreateItem("Item");
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession session = new(new RunsLauncher(agent), store: store) { Feed = new FeedLink(item) };

        await session.RunAsync("git status", repo.Path);

        await using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        IRenderedComponent<ChatStream> pane = ctx.Render<ChatStream>(p => p.Add(c => c.Turns, session.Turns).Add(c => c.Root, repo.Path));
        IElement run = Assert.Single(pane.FindAll(".chat-entry.run"));
        Assert.Contains("git status", run.TextContent);
        Assert.Contains("hello from git status", run.TextContent);
        Assert.Contains("exit 0", run.TextContent);
    }
}
