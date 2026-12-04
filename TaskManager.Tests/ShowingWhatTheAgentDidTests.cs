using Microsoft.AspNetCore.Components.Web;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OpenSpecStore;
using Radzen;
using TaskManager.Agents;
using TaskManager.Agents.Acp;
using TaskManager.AppState;
using TaskManager.Components.Chat;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi247 C4: the chat column. A turn of the scripted fake agent (its "all" script: board events of each kind, a file edit behind a permission) is drawn as bubbles by kind,
/// permissions are answered in the column, and an event bubble opens its entry in the item's worklog. Every board here is a temporary demo repository.
/// </summary>
public sealed class ShowingWhatTheAgentDidTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private const string Prompt = "log it and edit the readme";
    private readonly DemoRepo repo = new();
    private readonly string settingsFile = Path.Combine(Path.GetTempPath(), "rtm-c4-settings-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public void Dispose()
    {
        repo.Dispose();
        try { File.Delete(settingsFile); } catch (IOException) { }
    }

    private BunitContext NewContext(bool workspace = false)
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(settingsFile));
        ctx.Services.AddSingleton<Workspace>();
        if (workspace) Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);
        return ctx;
    }

    private static IRenderedComponent<ChatStream> Column(BunitContext ctx, ChatSession chat, string? root) => ctx.Render<ChatStream>(p => p
        .Add(c => c.Turns, chat.Turns)
        .Add(c => c.Root, root)
        .Add(c => c.OnAnswer, EventCallback.Factory.Create<(PermissionPart Part, string? OptionId)>(chat, a => chat.AnswerAsync(a.Part, a.OptionId))));

    /// <summary>The colour chat.css gives a bubble class: the theme variable its <c>--bub</c> is set to.</summary>
    private static string ColourOf(string bubbleClass)
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "css", "chat.css"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        string css = File.ReadAllText(Path.Combine(dir!, "TaskManager", "wwwroot", "css", "chat.css"));
        Match rule = Regex.Match(css, @"\.bubble\." + Regex.Escape(bubbleClass) + @"\s*\{[^}]*--bub:\s*var\((--[a-z-]+)\)");
        Assert.True(rule.Success, $"chat.css has no --bub for .bubble.{bubbleClass}");
        return rule.Groups[1].Value;
    }

    [Fact(DisplayName = "Note, decision and other board events show yellow, red and grey")]
    public async Task EventsByColour()
    {
        int item = repo.CreateItem("Demo item for the column");
        await using FakeAcpAgent agent = new("all") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge());
        await ChatTurns.AnsweredAsync(chat, Prompt, repo.Path, Wait);
        await using BunitContext ctx = NewContext();

        IRenderedComponent<ChatStream> column = Column(ctx, chat, repo.Path);

        IElement note = column.Find(".bubble.ev-note"), decision = column.Find(".bubble.ev-decision"), other = column.Find(".bubble.ev-board");
        Assert.Empty(column.FindAll(".bubble.ev-created"));   // #wi248: an agent no longer creates items
        // the kind is said in words, not by colour alone
        Assert.Contains("event: logged a note", note.TextContent);
        Assert.Contains(FakeAcpAgent.All.Note(Prompt), note.TextContent);
        Assert.Contains("event: logged a decision", decision.TextContent);
        Assert.Contains("event: changed the board", other.TextContent);
        Assert.Contains(FakeAcpAgent.All.Subtask, other.TextContent);
        Assert.Equal([note, decision, other], column.FindAll(".bubble.ev"));   // in the order they happened
        // blue (a created item, kept for items made in a turn), yellow, red and the app's neutral grey, from the theme (each theme sets them for light and dark)
        Assert.Equal(("--sky", "--sun", "--rose", "--stone"), (ColourOf("ev-created"), ColourOf("ev-note"), ColourOf("ev-decision"), ColourOf("ev-board")));
        // each bubble can be reached by the keyboard, and opens its menu from it
        Assert.All(column.FindAll(".bubble.ev"), b => Assert.Equal("0", b.GetAttribute("tabindex")));
    }

    [Fact(DisplayName = "A file edit shows as a purple tool bubble and is not written to the board")]
    public async Task FileEditIsAToolBubble()
    {
        int item = repo.CreateItem("Demo item for a file edit");
        await using FakeAcpAgent agent = new("all") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge());
        await ChatTurns.AnsweredAsync(chat, Prompt, repo.Path, Wait);
        await using BunitContext ctx = NewContext();

        IRenderedComponent<ChatStream> column = Column(ctx, chat, repo.Path);

        IElement tool = Assert.Single(column.FindAll(".bubble.tool"));   // the three board calls show as their events, not as tool bubbles
        Assert.Contains("tool: edit", tool.TextContent);
        Assert.Contains(FakeAcpAgent.All.EditTitle, tool.TextContent);
        Assert.Contains("completed", tool.TextContent);
        Assert.Contains(Path.Combine(repo.Path, "README.md"), tool.TextContent);   // a host path
        IElement diff = tool.QuerySelector("details")!;
        Assert.False(diff.HasAttribute("open"));   // the diff is there, collapsed
        Assert.Contains("Edited by the chat.", diff.TextContent);
        Assert.Equal("--lilac", ColourOf("tool"));
        // the board's logs know nothing of it: only the board changes are events
        foreach (string log in Directory.EnumerateFiles(Path.Combine(repo.Path, "openspec"), "events.log", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(log);
            Assert.DoesNotContain("README.md", text);
            Assert.DoesNotContain(FakeAcpAgent.All.EditId, text);
        }
    }

    [Fact(DisplayName = "A permission request shows its options and sends the one clicked")]
    public async Task PermissionAnsweredInline()
    {
        await using FakeAcpAgent agent = new("permission");
        await using ChatSession chat = new(agent);
        Task send = chat.SendAsync("edit the readme", repo.Path);
        await ChatTurns.WaitingPermissionAsync(chat, Wait);
        await using BunitContext ctx = NewContext();

        IRenderedComponent<ChatStream> column = Column(ctx, chat, repo.Path);

        IElement ask = column.Find(".bubble.perm");
        Assert.Contains("The agent asks to: Edit README.md", ask.TextContent);
        Assert.Equal(["Allow once", "Reject"], ask.QuerySelectorAll("button").Select(b => b.TextContent.Trim()));
        Assert.Equal("--lilac", ColourOf("perm"));   // the purple of the tool call it is about
        Assert.False(send.IsCompleted);   // nothing is answered for the owner

        await column.InvokeAsync(() => column.Find(".bubble.perm button:first-of-type").Click());

        JsonObject answer = await agent.PermissionAnswer.Task.WaitAsync(Wait);
        Assert.Equal("selected", (string?)answer["result"]!["outcome"]!["outcome"]);
        Assert.Equal("allow", (string?)answer["result"]!["outcome"]!["optionId"]);
        await send.WaitAsync(Wait);   // the turn went on and ended
        Assert.Equal(StopReason.EndTurn, chat.Turns[0].StopReason);
        column.Render(p => p.Add(c => c.Turns, chat.Turns));
        IElement answered = column.Find(".bubble.perm");
        Assert.Empty(answered.QuerySelectorAll("button"));
        Assert.Contains("Answered: Allow once", answered.TextContent);
    }

    [Fact(DisplayName = "Open within work item's feed opens the item and flashes the event")]
    public async Task OpenWithinFeed()
    {
        int item = repo.CreateItem("Demo item for the feed");
        await using FakeAcpAgent agent = new("all") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge());
        ChatSession.Turn turn = await ChatTurns.AnsweredAsync(chat, Prompt, repo.Path, Wait);
        await using BunitContext ctx = NewContext(workspace: true);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<ChatStream> column = Column(ctx, chat, repo.Path);
        EventPart decision = turn.Parts.OfType<EventPart>().Single(e => e.Bubble == EventPart.Decision);
        EventPart subtask = turn.Parts.OfType<EventPart>().Single(e => e.Bubble == EventPart.Board);

        // a double-click on the decision bubble opens its menu; its one entry opens the item at the entry
        await column.InvokeAsync(() => column.Find(".bubble.ev-decision").DoubleClick());
        IElement open = Assert.Single(column.FindAll("[role=menu] [role=menuitem]"));
        Assert.Equal("Open within work item's feed", open.TextContent.Trim());
        await column.InvokeAsync(() => open.Click());

        Assert.Equal($"item/{item}", ui.Panes.Active.Path);
        WorkItem shown;
        using (OpenSpecStoreApi.InRepo(repo.Path)) shown = WorkItemsApi.Get(item)!;
        IRenderedComponent<Worklog> feed = ctx.Render<Worklog>(p => p.Add(c => c.Item, shown).Add(c => c.Root, repo.Path));
        feed.WaitForAssertion(() => Assert.Contains("flash", feed.Find($".wk-e[data-note='{decision.Note}']").ClassList));   // the decision is a note: its entry is the note
        Assert.Single(feed.FindAll(".wk-e.flash"));

        // a JSON event's own row: by its id, while the item is already open
        await column.InvokeAsync(() => column.Find(".bubble.ev-board").DoubleClick());
        await column.InvokeAsync(() => column.Find("[role=menu] [role=menuitem]").Click());
        feed.WaitForAssertion(() => Assert.Contains("flash", feed.Find($".wk-e[data-event='{subtask.EventId}']").ClassList));
        Assert.Single(feed.FindAll(".wk-e.flash"));
        feed.WaitForAssertion(() => Assert.Equal($".wk-e[data-event='{subtask.EventId}']", ctx.JSInterop.Invocations["rtm.scrollToDay"].Last().Arguments[0]));
    }

    [Fact(DisplayName = "A plain click does not open a bubble's menu; a double-click, Enter and Space do, on replies, events and tool calls")]
    public async Task OnlyADoubleClickOpensTheMenu()
    {
        int item = repo.CreateItem("Demo item for the double-click");
        await using FakeAcpAgent agent = new("all") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge());
        await ChatTurns.AnsweredAsync(chat, Prompt, repo.Path, Wait);
        await using BunitContext ctx = NewContext();
        ctx.Services.AddSingleton(chat);
        Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);
        IRenderedComponent<ChatStream> column = Column(ctx, chat, repo.Path);
        void Opened(bool menu) { Assert.Equal(menu, column.FindAll(".menu-backdrop").Count == 1); Assert.Equal(menu, column.FindAll("[role=menu]").Count == 1); }
        string[] Entries() => [.. column.FindAll("[role=menu] [role=menuitem]").Select(i => i.TextContent.Trim())];

        foreach (string bubble in new[] { ".bubble.ev-decision", ".bubble.reply", ".bubble.tool" })
        {
            await column.InvokeAsync(() => column.Find(bubble).Click());
            Opened(false);   // a plain click (or the first click of a double-click, or one that ends a selection) opens nothing
            await column.InvokeAsync(() => column.Find(bubble).Click(new MouseEventArgs { Detail = 2 }));
            Opened(false);
            await column.InvokeAsync(() => column.Find(bubble).DoubleClick());
            Opened(true);    // the double-click does, at once
            if (bubble != ".bubble.ev-decision") Assert.Equal(["Turn into note", "Turn into decision", "New chat from this", "Copy"], Entries());
            await column.InvokeAsync(() => column.Find(".menu-backdrop").Click());
            Opened(false);

            await column.InvokeAsync(() => column.Find(bubble).KeyDown(new KeyboardEventArgs { Key = "Enter" }));
            Opened(true);    // the keyboard opens it too
            await column.InvokeAsync(() => column.Find(".menu-backdrop").Click());
            await column.InvokeAsync(() => column.Find(bubble).KeyDown(new KeyboardEventArgs { Key = " " }));
            Opened(true);
            await column.InvokeAsync(() => column.Find(".menu-backdrop").Click());
            Opened(false);
        }
        Assert.Empty(ctx.JSInterop.Invocations.Where(i => i.Identifier == "rtmChat.ignoresClick"));   // nothing waits for a second click
    }

    [Fact(DisplayName = "New chat from this starts a new chat with the entry's text in the message box")]
    public async Task NewChatFromThis()
    {
        await using FakeAcpAgent agent = new("reply");
        ChatStore store = new(new BoardStorageSettings(Path.Combine(Path.GetTempPath(), "rtm-c4-data-" + Guid.NewGuid().ToString("N")[..8]), StorageProviders.Builtin)) { Secrets = () => [] };
        await using ChatSession chat = new(agent, store: store);
        await chat.SendAsync("say something", repo.Path).WaitAsync(Wait);
        string reply = chat.Turns[0].Reply;
        Assert.NotEmpty(reply);
        await using BunitContext ctx = NewContext();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(store);
        Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();

        await panel.InvokeAsync(() => panel.Find(".chat-turns .bubble.reply").DoubleClick());
        await panel.InvokeAsync(() => panel.FindAll(".chat-turns [role=menu] [role=menuitem]").Single(i => i.TextContent.Trim() == "New chat from this").Click());

        panel.WaitForAssertion(() => Assert.Empty(chat.Turns), Wait);   // a new chat, as New chat starts one (nothing running: no question)
        panel.WaitForAssertion(() => Assert.Equal(reply, panel.Find("textarea.chat-input").GetAttribute("value")), Wait);   // seeded, not sent
        Assert.Empty(panel.FindAll(".chat-turns .chat-turn"));
    }

    [Fact(DisplayName = "A tool call shows which tool on its title line, its command and its output as code, long lines wrapped")]
    public async Task ToolCallIsCode()
    {
        int item = repo.CreateItem("Demo item for a tool's code");
        await using FakeAcpAgent agent = new("all") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge());
        await ChatTurns.AnsweredAsync(chat, Prompt, repo.Path, Wait);
        await using BunitContext ctx = NewContext();

        IRenderedComponent<ChatStream> column = Column(ctx, chat, repo.Path);

        IElement tool = Assert.Single(column.FindAll(".bubble.tool"));
        IElement head = tool.QuerySelector(".bubble-kind")!;
        Assert.Contains("tool: edit", head.TextContent);   // which tool (its name, else its kind), after its time
        Assert.Contains("completed", head.TextContent);
        Assert.Equal(FakeAcpAgent.All.EditTitle, tool.QuerySelector("pre.tool-cmd")!.TextContent);   // the command, apart from
        Assert.Equal(FakeAcpAgent.All.EditOutput, tool.QuerySelector("pre.tool-out")!.TextContent);   // its output
        string css = ChatCss();
        foreach (string block in new[] { "tool-cmd", "tool-out" })
            Assert.Matches(@"\." + block + @"[^{]*\{[^}]*white-space:\s*pre-wrap", css);   // monospace blocks whose long lines wrap
    }

    [Fact(DisplayName = "Every chat entry shows its day and time")]
    public async Task EntriesShowTheirTime()
    {
        int item = repo.CreateItem("Demo item for the times");
        await using FakeAcpAgent agent = new("all") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge());
        ChatSession.Turn turn = await ChatTurns.AnsweredAsync(chat, Prompt, repo.Path, Wait);
        await using BunitContext ctx = NewContext();

        IRenderedComponent<ChatStream> column = Column(ctx, chat, repo.Path);

        Assert.Equal(PromptFinder.When(turn.At), column.Find(".chat-turn > time.chat-when").TextContent);   // the prompt, "Fri 14:58" as the feed and the strip say it
        IReadOnlyList<IElement> bubbles = column.FindAll(".chat-turn .bubble");
        Assert.Equal(turn.Parts.Count, bubbles.Count);
        Assert.Equal(turn.Parts.Select(p => PromptFinder.When(p.At)), bubbles.Select(b => b.QuerySelector("time.bubble-when")?.TextContent));   // each reply, event, tool call, plan and question
        Assert.All(bubbles, b => Assert.Matches(@"^[A-Z][a-z]{2} \d\d:\d\d$", b.QuerySelector("time.bubble-when")!.TextContent));

    }

    private static string ChatCss()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "css", "chat.css"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, "TaskManager", "wwwroot", "css", "chat.css"));
    }

    [Fact(DisplayName = "An open project's empty chat says to type a message, until the first one is sent")]
    public async Task EmptyChatSaysWhatToDo()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent);
        await using BunitContext ctx = NewContext();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(new ChatStore(new BoardStorageSettings(Path.Combine(Path.GetTempPath(), "rtm-c4-data-" + Guid.NewGuid().ToString("N")[..8]), StorageProviders.Builtin)) { Secrets = () => [] });
        Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);

        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();

        Assert.Equal("Type a message and press Enter.", panel.Find(".chat-turns .ov-hint").TextContent.Trim());
        await chat.SendAsync("hello", repo.Path).WaitAsync(Wait);
        panel.WaitForAssertion(() => Assert.Empty(panel.FindAll(".chat-turns .ov-hint")), Wait);
    }

    [Fact(DisplayName = "The panel opens the agent's session before the first prompt, so model and mode can be picked at once, and the first prompt uses it")]
    public async Task PanelOpensTheSessionAhead()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent);
        await using BunitContext ctx = NewContext();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(new ChatStore(new BoardStorageSettings(Path.Combine(Path.GetTempPath(), "rtm-c4-data-" + Guid.NewGuid().ToString("N")[..8]), StorageProviders.Builtin)) { Secrets = () => [] });
        Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);

        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();

        panel.WaitForAssertion(() => Assert.False(panel.Find("button.chat-model").HasAttribute("disabled")), Wait);   // nothing typed, nothing sent
        Assert.False(panel.Find("button.chat-mode").HasAttribute("disabled"));
        Assert.DoesNotContain(agent.Received, m => (string?)m["method"] == "session/prompt");
        Assert.Empty(chat.Turns);

        await chat.SendAsync("hello", repo.Path).WaitAsync(Wait);
        Assert.Single(agent.Received, m => (string?)m["method"] == "initialize");
        Assert.Single(agent.Received, m => (string?)m["method"] == "session/new");
        Assert.Single(agent.ConnectionsClosed);   // one agent process
    }

    [Fact(DisplayName = "A running turn survives browsing: another project's item opened, its tab chosen, items changed, the panel drawn again; only New chat starts another chat")]
    public async Task RunningTurnSurvivesBrowsing()
    {
        using DemoRepo other = new();
        int mine = repo.CreateItem("Demo item of the chat's project"), theirs = other.CreateItem("Demo item in another project");
        await using FakeAcpAgent agent = new("permission");   // the turn waits on a permission: it is still running while the owner browses
        ChatStore store = new(new BoardStorageSettings(Path.Combine(Path.GetTempPath(), "rtm-c4-data-" + Guid.NewGuid().ToString("N")[..8]), StorageProviders.Builtin)) { Secrets = () => [] };
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(store);
        Workspace ws = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(ws.OpenTab(other.Path).Success);
        Assert.True(ws.OpenTab(repo.Path).Success);
        Assert.True(ws.Switch(repo.Path).Success);   // the owner's project: its tab chosen
        ctx.Render<ChatPanel>();

        Task turn = chat.SendAsync("edit the readme", repo.Path);
        await agent.PermissionAsked.Task.WaitAsync(Wait);
        ChatSummary kept = Assert.Single(store.List(repo.Path));   // the prompt is in the project's chat file before any reply
        Assert.Equal("edit the readme", kept.FirstPrompt);

        // the browse view: an item of another project opened (that project becomes the one pages read), items changed in both projects (each a board change), the panel drawn again
        Assert.True(ws.Open(other.Path).Success);
        ws.In(other.Path, () => { Assert.True(WorkItemsApi.SetStatus(theirs, "In Progress").Success); ws.Notify(); });
        ws.In(repo.Path, () => Assert.True(WorkItemsApi.SetStatus(mine, "In Progress").Success));
        ws.Notify();
        Assert.True(ws.Switch(other.Path).Success);   // the owner chose the other project's tab: the board moves, the chat does not
        ws.Notify();
        await ctx.DisposeComponentsAsync();   // the panel goes (a route change, the panel closed) and comes back
        IRenderedComponent<ChatPanel> again = ctx.Render<ChatPanel>();
        await Task.Delay(500);   // what the board changes set going has run

        Assert.True(chat.Running);
        Assert.DoesNotContain(agent.Received, m => (string?)m["method"] == "session/cancel");
        Assert.Equal(repo.Path, chat.Project);
        again.WaitForAssertion(() => Assert.Contains("edit the readme", again.Find(".chat-turns").TextContent), Wait);   // the new panel shows the running turn
        Assert.Equal(Path.GetFileName(repo.Path), again.Find(".chat-project").TextContent.Trim());   // and names its project, not the one browsed

        PermissionPart ask = Assert.Single(chat.Turns.Single().Parts.OfType<PermissionPart>());
        await chat.AnswerAsync(ask, ask.Options[0].OptionId);
        await turn.WaitAsync(Wait);
        Assert.Null(chat.Turns.Single().Error);
        Assert.Equal(kept.Id, Assert.Single(store.List(repo.Path)).Id);   // one chat file, ended
        Assert.Contains(store.Load(repo.Path, kept.Id)!.Lines, l => l.Kind == "end" && (string?)l.Json["stopReason"] == "end_turn");
        Assert.Empty(store.List(other.Path));
        Assert.Single(agent.Received, m => (string?)m["method"] == "session/new");   // one session throughout
        Assert.Equal(repo.Path, chat.Project);

        // New chat (the side menu's Chats section): the chat ends and stays in its project's list; the new, empty one is on the project chosen now
        IRenderedComponent<ChatList> chats = ctx.Render<ChatList>();
        await again.InvokeAsync(() => chats.Find("button.ov-new").Click());
        again.WaitForAssertion(() => { Assert.Empty(chat.Turns); Assert.Equal(other.Path, chat.Project); }, Wait);
        again.WaitForAssertion(() => Assert.Equal(Path.GetFileName(other.Path), again.Find(".chat-project").TextContent.Trim()), Wait);
        Assert.Equal(kept.Id, Assert.Single(store.List(repo.Path)).Id);
    }

    [Fact(DisplayName = "New chat asks first while a turn is running and Cancel keeps the chat; with nothing running it does not ask")]
    public async Task NewChatAsksWhileATurnRuns()
    {
        await using FakeAcpAgent agent = new("permission");   // the turn waits on a permission: it is running
        ChatStore store = new(new BoardStorageSettings(Path.Combine(Path.GetTempPath(), "rtm-c4-data-" + Guid.NewGuid().ToString("N")[..8]), StorageProviders.Builtin)) { Secrets = () => [] };
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(store);
        Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();
        Task turn = chat.SendAsync("edit the readme", repo.Path);
        await agent.PermissionAsked.Task.WaitAsync(Wait);

        // New chat while it runs: the question comes first; Cancel leaves the turn running and the chat as it was
        IRenderedComponent<ChatList> chats = ctx.Render<ChatList>();
        Task asked = panel.InvokeAsync(() => chats.Find("button.ov-new").ClickAsync(new MouseEventArgs()));
        panel.WaitForAssertion(() => Assert.NotNull(ui.Dialog), Wait);
        Assert.Equal("A turn is still running. Start a new chat anyway? The running turn is cancelled and kept in this chat.", ui.Dialog!.Text);
        ui.Close(null);
        await asked.WaitAsync(Wait);
        Assert.True(chat.Running);
        Assert.Single(chat.Turns);
        Assert.DoesNotContain(agent.Received, m => (string?)m["method"] == "session/cancel");

        // OK: the turn is cancelled (kept in the chat's file) and the new chat starts
        asked = panel.InvokeAsync(() => chats.Find("button.ov-new").ClickAsync(new MouseEventArgs()));
        panel.WaitForAssertion(() => Assert.NotNull(ui.Dialog), Wait);
        ui.Close("yes");
        await asked.WaitAsync(Wait);
        await turn.WaitAsync(Wait);
        Assert.Empty(chat.Turns);
        ChatSummary kept = Assert.Single(store.List(repo.Path));
        Assert.Contains(store.Load(repo.Path, kept.Id)!.Lines, l => l.Kind == "end" && (string?)l.Json["stopReason"] == "cancelled");

        // nothing running: no question
        await panel.InvokeAsync(() => chats.Find("button.ov-new").ClickAsync(new MouseEventArgs())).WaitAsync(Wait);
        Assert.Null(ui.Dialog);
    }

    [Fact(DisplayName = "New chat closes a stored chat shown in the panel; a project switch leaves it shown")]
    public async Task NewChatClosesTheStoredView()
    {
        using DemoRepo other = new();
        ChatStore store = new(new BoardStorageSettings(Path.Combine(Path.GetTempPath(), "rtm-c4-data-" + Guid.NewGuid().ToString("N")[..8]), StorageProviders.Builtin)) { Secrets = () => [] };
        await using (FakeAcpAgent older = new("reply"))
        await using (ChatSession done = new(older, store: store))
            await done.SendAsync("the other project's chat", other.Path).WaitAsync(Wait);
        StoredChat stored = store.Load(other.Path, Assert.Single(store.List(other.Path)).Id)!;
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await chat.SendAsync("the live prompt", repo.Path).WaitAsync(Wait);
        await using BunitContext ctx = NewContext();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(store);
        Workspace ws = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(ws.OpenTab(other.Path).Success);
        Assert.True(ws.OpenTab(repo.Path).Success);
        Assert.True(ws.Switch(repo.Path).Success);
        IReadOnlyList<ChatSession.Turn> turns;
        using (OpenSpecStoreApi.InRepo(other.Path)) turns = StoredTurns.From(stored, _ => false);
        chat.Finder.Load(stored, turns);   // a stored chat of the other project, shown in the panel
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();
        Assert.Contains("Stored chat", panel.Find(".chat-stored").TextContent);

        // a project switch: browsing is independent of the chat, the stored view stays
        Assert.True(ws.Switch(other.Path).Success);
        ws.Notify();
        await Task.Delay(300);
        Assert.Contains("Stored chat", panel.Find(".chat-stored").TextContent);
        Assert.Same(stored, chat.Finder.Stored);

        // New chat: the panel shows the new live chat
        IRenderedComponent<ChatList> chats = ctx.Render<ChatList>();
        await panel.InvokeAsync(() => chats.Find("button.ov-new").ClickAsync(new MouseEventArgs())).WaitAsync(Wait);
        panel.WaitForAssertion(() => Assert.Empty(panel.FindAll(".chat-stored")), Wait);
        Assert.Null(chat.Finder.Stored);
        Assert.Empty(chat.Turns);
    }

    [Fact(DisplayName = "A turn that needs Claude's login says so, with Log in beside Try again")]
    public async Task AuthRequiredShowsLogIn()
    {
        await using FakeAcpAgent agent = new("auth");
        await using ChatSession chat = new(agent);
        await chat.SendAsync("hello, are you working?", repo.Path).WaitAsync(Wait);
        await using BunitContext ctx = NewContext();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(new ChatStore(new BoardStorageSettings(Path.Combine(Path.GetTempPath(), "rtm-c4-data-" + Guid.NewGuid().ToString("N")[..8]), StorageProviders.Builtin)) { Secrets = () => [] });   // the panel's prompt overlay reads the stored chats
        string? loggedInTo = null;
        ctx.Services.AddSingleton<TaskManager.Agents.Sandbox.LoginTerminal>(r => loggedInTo = r);   // not a real terminal here
        Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);

        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();

        IElement line = panel.Find(".chat-turns .chat-error");
        Assert.Equal("alert", line.GetAttribute("role"));
        Assert.Contains("Log in to Claude in the sandbox, then try again.", line.TextContent);   // said in words
        Assert.DoesNotContain("Authentication required", line.TextContent);                      // not the adapter's raw text
        Assert.Equal(["Log in", "Try again"], line.QuerySelectorAll("button").Select(b => b.TextContent.Trim()));
        Assert.All(line.QuerySelectorAll("button"), b => Assert.False(b.HasAttribute("disabled")));   // real buttons: the keyboard reaches both

        await panel.InvokeAsync(() => panel.FindComponent<ChatStream>().FindAll(".chat-error button").First(b => b.TextContent.Trim() == "Log in").Click());   // found again, in the stream itself: the stream draws on its own, and the panel's markup (and its handler ids) is then stale

        Assert.Equal(repo.Path, loggedInTo);   // the login of this project's sandbox
        Assert.Single(chat.Turns);               // opening the terminal sent nothing

        // unsandboxed there is no sandbox to log in to: the same line, said for this computer, and no Log in button
        File.WriteAllText(settingsFile + ".chat", "{\"unsandboxed\": true}");
        await using FakeAcpAgent hostAgent = new("auth");
        await using ChatSession host = new(hostAgent) { SettingsPath = settingsFile + ".chat" };
        await host.SendAsync("hello", repo.Path).WaitAsync(Wait);
        IRenderedComponent<ChatStream> column = Column(ctx, host, repo.Path);
        IElement hostLine = column.Find(".chat-error");
        Assert.Contains("Log in to Claude on this computer (run claude auth login in a terminal), then try again.", hostLine.TextContent);
        Assert.Equal(["Try again"], hostLine.QuerySelectorAll("button").Select(b => b.TextContent.Trim()));
    }

    [Fact(DisplayName = "The side menu marks the project the board is on, also after a card of another project is opened; the chat names its own project, which a tab choice does not change")]
    public async Task MenuMarksTheChatsProject()
    {
        using DemoRepo other = new();
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent);
        await using BunitContext ctx = NewContext();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(new ChatStore(new BoardStorageSettings(Path.Combine(Path.GetTempPath(), "rtm-c4-data-" + Guid.NewGuid().ToString("N")[..8]), StorageProviders.Builtin)) { Secrets = () => [] });
        Workspace ws = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(ws.OpenTab(other.Path).Success);
        Assert.True(ws.OpenTab(repo.Path).Success);
        Assert.True(ws.Switch(repo.Path).Success);   // the owner's project: its tab chosen
        IRenderedComponent<TaskManager.Components.Layout.SideNav> nav = ctx.Render<TaskManager.Components.Layout.SideNav>();
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();
        await chat.SendAsync("hello", repo.Path).WaitAsync(Wait);

        Assert.True(ws.Open(other.Path).Success);   // a card of the other project opened (the board, the examine panel and the menu's new item do this)
        ws.Notify();

        Assert.Equal(repo.Path, ws.ViewRoot);
        await nav.InvokeAsync(() => nav.Find(".tabs-btn").ParentElement!.Click());   // the projects menu
        nav.WaitForAssertion(() => Assert.Equal(Path.GetFileName(repo.Path), Assert.Single(nav.FindAll("[role=menu] .cur .nm")).TextContent.Trim()), Wait);
        panel.WaitForAssertion(() => Assert.Equal(Path.GetFileName(repo.Path), panel.Find(".chat-project").TextContent.Trim()), Wait);
        Assert.Equal(repo.Path, panel.Find(".chat-project").GetAttribute("data-hint"));

        // choosing the other project's tab moves the board and its mark; the chat keeps its project and says so
        Assert.True(ws.Switch(other.Path).Success);
        ws.Notify();
        nav.WaitForAssertion(() => Assert.Equal(Path.GetFileName(other.Path), Assert.Single(nav.FindAll("[role=menu] .cur .nm")).TextContent.Trim()), Wait);
        await Task.Delay(300);
        Assert.Equal(Path.GetFileName(repo.Path), panel.Find(".chat-project").TextContent.Trim());
        Assert.Equal(repo.Path, chat.Project);
        Assert.Equal(["hello"], chat.Turns.Select(t => t.Prompt));
    }

    [Fact(DisplayName = "A stored chat shown in the panel is still shown when the panel is closed and opened again")]
    public async Task StoredChatSurvivesThePanel()
    {
        ChatStore store = new(new BoardStorageSettings(Path.Combine(Path.GetTempPath(), "rtm-c4-data-" + Guid.NewGuid().ToString("N")[..8]), StorageProviders.Builtin)) { Secrets = () => [] };
        await using (FakeAcpAgent older = new("reply"))
        await using (ChatSession done = new(older, store: store))
            await done.SendAsync("the older chat", repo.Path).WaitAsync(Wait);
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await chat.SendAsync("the live prompt", repo.Path).WaitAsync(Wait);
        await using BunitContext ctx = NewContext();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(store);
        Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();
        IRenderedComponent<ChatList> chats = ctx.Render<ChatList>();   // the side menu's Chats section (#wi255 n1001)
        await panel.InvokeAsync(() => chats.FindAll(".ov-chats .ov-chat").Single(c => c.TextContent.Contains("the older chat")).Click());
        Assert.Contains("Stored chat", panel.Find(".chat-stored").TextContent);

        await ctx.DisposeComponentsAsync();   // the panel closed (Ctrl+Shift+.) and opened again
        IRenderedComponent<ChatPanel> again = ctx.Render<ChatPanel>();

        Assert.Contains("Stored chat", again.Find(".chat-stored").TextContent);
        Assert.Equal(["the older chat"], again.FindAll(".chat-turns .chat-turn > .chat-prompt").Select(p => p.TextContent));
        Assert.Empty(again.FindAll(".chat-overlay"));   // the overlay itself opens closed
        await again.InvokeAsync(() => again.Find(".chat-stored button.chat-back").Click());
        Assert.Equal(["the live prompt"], again.FindAll(".chat-turns .chat-turn > .chat-prompt").Select(p => p.TextContent));
    }
}
