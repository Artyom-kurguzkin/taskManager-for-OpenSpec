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
        Match rule = Regex.Match(css, @"\.(?:bubble|chat-entry)\." + Regex.Escape(bubbleClass) + @"\s*\{[^}]*--bub:\s*var\((--[a-z-]+)\)");
        Assert.True(rule.Success, $"chat.css has no --bub for .bubble.{bubbleClass}");
        return rule.Groups[1].Value;
    }

    [Fact(DisplayName = "Note, decision and other board events show yellow, red and grey")]
    public async Task EventsByColour()
    {
        int item = repo.CreateItem("Demo item for the column");
        await using FakeAcpAgent agent = new("all") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge());
        await ChatTurns.AnsweredAsync(chat, Prompt, repo.Path);
        await using BunitContext ctx = NewContext();

        IRenderedComponent<ChatStream> column = Column(ctx, chat, repo.Path);

        IElement note = column.Find(".bubble.ev-note"), decision = column.Find(".bubble.ev-decision"), other = column.Find(".bubble.ev-board");
        Assert.Empty(column.FindAll(".bubble.ev-created"));   // #wi248: an agent no longer creates items
        // the kind is said in words, not by colour alone
        Assert.Equal(["event", "event", "event"], new[] { note, decision, other }.Select(Tag));   // its kind named by its tag
        Assert.Contains("logged a note", note.TextContent);
        Assert.Contains(FakeAcpAgent.All.Note(Prompt), note.TextContent);
        Assert.Contains("logged a decision", decision.TextContent);
        Assert.Contains("changed the board", other.TextContent);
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
        await ChatTurns.AnsweredAsync(chat, Prompt, repo.Path);
        await using BunitContext ctx = NewContext();

        IRenderedComponent<ChatStream> column = Column(ctx, chat, repo.Path);

        IElement tool = Assert.Single(column.FindAll(".bubble.tool"));   // the three board calls show as their events, not as tool bubbles
        Assert.Equal("tool", Tag(tool));
        Assert.Contains("edit", tool.QuerySelector(".bubble-kind")!.TextContent);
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
        await ChatTurns.WaitingPermissionAsync(chat);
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
        ChatSession.Turn turn = await ChatTurns.AnsweredAsync(chat, Prompt, repo.Path);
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
        await ChatTurns.AnsweredAsync(chat, Prompt, repo.Path);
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
        Assert.DoesNotContain(ctx.JSInterop.Invocations, i => i.Identifier == "rtmChat.ignoresClick");   // nothing waits for a second click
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

        await panel.InvokeAsync(() => panel.FindComponent<ChatStream>().Find(".bubble.reply").DoubleClick());
        await panel.InvokeAsync(() => panel.FindAll(".chat-turns [role=menu] [role=menuitem]").Single(i => i.TextContent.Trim() == "New chat from this").Click());

        panel.WaitForAssertion(() => Assert.Empty(chat.Turns), Wait);   // a new chat, as New chat starts one (nothing running: no question)
        panel.WaitForAssertion(() => Assert.Equal(reply, panel.Find("textarea.chat-input").GetAttribute("value")), Wait);   // seeded, not sent
        Assert.Empty(panel.FindAll(".chat-turns .chat-turn"));
    }

    /// <summary>The kind tag of a chat entry: prompt, reply, event, tool, plan or permission.</summary>
    private static string? Tag(IElement entry) => entry.QuerySelector(".kind-tag")?.TextContent.Trim();

    private static IRenderedComponent<ChatBubble> Entry(BunitContext ctx, ChatPart part) => ctx.Render<ChatBubble>(p => p.Add(c => c.Part, part));

    /// <summary>The lines 1 to <paramref name="count"/> of a long block, as a tool or a reply would print them.</summary>
    private static string Lines(int count, string prefix = "line ") => string.Join("\n", Enumerable.Range(1, count).Select(i => prefix + i));

    /// <summary>The CSS rule (its declarations) of <paramref name="selector"/> in chat.css, exactly that selector list.</summary>
    private static string Rule(string css, string selector)
    {
        Match m = Regex.Match(css, @"(?:^|[}\n])\s*" + Regex.Escape(selector) + @"\s*\{([^}]*)\}", RegexOptions.Multiline);
        Assert.True(m.Success, $"chat.css has no rule {selector}");
        return m.Groups[1].Value;
    }

    [Fact(DisplayName = "A tool call shows its tool and status, its command wrapped and its long output collapsed to its first lines")]
    public async Task ToolCallIsCode()
    {
        await using BunitContext ctx = NewContext();
        string command = "(command -v tree >/dev/null && tree -L 2 -a -I '.git' --dirsfirst | head -300 || echo \"tree not installed\"); echo ---PARENT---; ls -la ..";
        string output = Lines(40, "├── dir");
        IRenderedComponent<ChatBubble> entry = Entry(ctx, new ToolPart("t1", command, "execute", "completed", [], [], output, "Bash"));

        IElement tool = entry.Find(".bubble.tool");
        Assert.Equal("tool", Tag(tool));
        IElement head = tool.QuerySelector(".bubble-kind")!;
        Assert.Contains("Bash", head.TextContent);   // which tool (its name, else its kind)
        Assert.Contains("completed", head.TextContent);
        Assert.Equal(command, tool.QuerySelector("pre.tool-cmd")!.TextContent);   // the whole command, apart from its output
        // the output is collapsed to its first six lines, with the way to show it all
        Assert.Equal(Lines(6, "├── dir"), tool.QuerySelector("pre.tool-out")!.TextContent);
        IElement toggle = tool.QuerySelector("button.fold-toggle")!;
        Assert.Equal("Show all 40 lines", toggle.TextContent.Trim());
        Assert.Equal("false", toggle.GetAttribute("aria-expanded"));

        await entry.InvokeAsync(() => entry.Find(".tool button.fold-toggle").Click());
        Assert.Equal(output, entry.Find("pre.tool-out").TextContent);   // expanded in place
        Assert.Equal("Collapse", entry.Find(".tool button.fold-toggle").TextContent.Trim());
        Assert.Equal("true", entry.Find(".tool button.fold-toggle").GetAttribute("aria-expanded"));
        Assert.Empty(entry.FindAll("[role=menu]"));   // the toggle opens no menu
        // a key or a double-click on the toggle stops there: the entry's menu never gets it
        await Assert.ThrowsAsync<MissingEventHandlerException>(() => entry.Find(".tool button.fold-toggle").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" }));
        await Assert.ThrowsAsync<MissingEventHandlerException>(() => entry.Find(".tool button.fold-toggle").DoubleClickAsync(new MouseEventArgs { Detail = 2 }));
        Assert.Empty(entry.FindAll("[role=menu]"));
        await entry.InvokeAsync(() => entry.Find(".tool button.fold-toggle").Click());
        Assert.Equal(Lines(6, "├── dir"), entry.Find("pre.tool-out").TextContent);

        // a short output shows whole, with no toggle
        IRenderedComponent<ChatBubble> small = Entry(ctx, new ToolPart("t2", "ls", "execute", "completed", [], [], Lines(3), "Bash"));
        Assert.Equal(Lines(3), small.Find("pre.tool-out").TextContent);
        Assert.Empty(small.FindAll("button.fold-toggle"));

        string css = ChatCss();
        foreach (string block in new[] { "tool-cmd", "tool-out" })
            Assert.Matches(@"\." + block + @"[^{]*\{[^}]*white-space:\s*pre-wrap", css);   // monospace blocks whose long lines wrap
    }

    [Fact(DisplayName = "In the chat column a command still pending when its turn ended shows as ended, and an output the agent fenced shows without its fence")]
    public async Task TheColumnSettlesCommandsAndUnfencesOutput()
    {
        await using FakeAcpAgent agent = new("tools");
        await using ChatSession chat = new(agent);
        await using BunitContext ctx = NewContext();
        await chat.SendAsync("run things", repo.Path).WaitAsync(Wait);

        IRenderedComponent<ChatStream> column = Column(ctx, chat, repo.Path);

        string[] statuses = [.. column.FindAll(".bubble.tool .tool-status").Select(e => e.TextContent.Trim())];
        Assert.Equal(3, statuses.Length);
        Assert.DoesNotContain(statuses, s => s.Contains("pending") || s.Contains("in_progress"));
        Assert.Equal(2, statuses.Count(s => s.Contains("ended")));
        Assert.Equal(["nothing to commit"], column.FindAll("pre.tool-out").Select(e => e.TextContent));
        await Task.CompletedTask;
    }

    [Fact(DisplayName = "A command whose line mentions a board tool shows as that command with its output, while a board call first shown as a terminal command leaves no row")]
    public async Task ACommandMentioningABoardToolIsShownAsACommand()
    {
        await using FakeAcpAgent agent = new("board-named");
        await using ChatSession chat = new(agent);
        await chat.SendAsync("look at the results", repo.Path).WaitAsync(Wait);

        ToolPart shown = Assert.Single(chat.Turns[^1].Parts.OfType<ToolPart>());   // the board call leaves no row; the command stays
        Assert.Equal("t-cat", shown.Id);
        Assert.Equal("cat /tmp/tool-results/mcp__repo-tasks__board_get-123.txt | head", shown.Title);
        Assert.Equal("completed", shown.Status);
        Assert.Equal("line one", shown.Output);
    }

    [Fact(DisplayName = "A long code block in a reply is collapsed to its first lines; a short one shows whole")]
    public async Task LongReplyCodeIsCollapsed()
    {
        await using BunitContext ctx = NewContext();
        string text = $"Here is the tree from the repo root:\n\n```\n{Lines(30, "|-- dir")}\n```\n\nAnd a short one:\n\n```\nls -la\n```\n\nThat is all.";
        IRenderedComponent<ChatBubble> entry = Entry(ctx, new ReplyPart(text));

        IElement reply = entry.Find(".bubble.reply");
        Assert.Equal("reply", Tag(reply));
        Assert.Contains("Here is the tree from the repo root:", reply.TextContent);
        Assert.Contains("That is all.", reply.TextContent);
        IElement fold = Assert.Single(reply.QuerySelectorAll(".fold"));   // only the long block folds
        Assert.Equal(Lines(6, "|-- dir"), fold.QuerySelector("pre")!.TextContent);
        Assert.Equal("Show all 30 lines", fold.QuerySelector("button.fold-toggle")!.TextContent.Trim());
        Assert.Contains(reply.QuerySelectorAll("pre"), p => p.TextContent.Trim() == "ls -la");   // the short block, whole

        await entry.InvokeAsync(() => entry.Find(".reply button.fold-toggle").Click());
        Assert.Equal(Lines(30, "|-- dir"), entry.Find(".reply .fold pre").TextContent);
        Assert.Empty(entry.FindAll("[role=menu]"));
    }

    [Fact(DisplayName = "No block inside the chat scrolls on its own")]
    public void NothingScrollsInsideTheChat()
    {
        string css = ChatCss();
        // only the column itself, the "/" completion over the box and the prompts browser's list scroll; no tool output, diff or code block in the column
        string[] scrolling = [.. Regex.Matches(css, @"([^{}]+)\{[^}]*overflow(?:-[xy])?:[^;}]*\b(?:auto|scroll)\b").Select(m => m.Groups[1].Value.Trim().Split('\n').Last().Trim())];
        Assert.Equal([".chat-slash", ".chat-turns", ".ov-sel .ov-prompts"], scrolling.Order());
        Assert.DoesNotMatch(@"\.(tool-out|tool-cmd|tool-diff pre|fold pre)[^{]*\{[^}]*max-height", css);
    }

    [Fact(DisplayName = "Chat entries are separated by straight lines, not bubbles, each kind named by a solid coloured tag")]
    public async Task EntriesAreDividedNotBubbled()
    {
        int item = repo.CreateItem("Demo item for the dividers");
        await using FakeAcpAgent agent = new("all") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge());
        await ChatTurns.AnsweredAsync(chat, Prompt, repo.Path);
        await using BunitContext ctx = NewContext();
        await using FakeAcpAgent asking = new("permission");
        await using ChatSession waiting = new(asking);
        Task send = waiting.SendAsync("edit the readme", repo.Path);
        await ChatTurns.WaitingPermissionAsync(waiting);

        IRenderedComponent<ChatStream> column = Column(ctx, chat, repo.Path);
        IRenderedComponent<ChatStream> second = Column(ctx, waiting, repo.Path);

        Assert.Equal("prompt", Tag(column.Find(".chat-turn .chat-entry.prompt")));
        Assert.Equal(Prompt, column.Find(".chat-turn .chat-prompt").TextContent);
        string?[] tags = [.. column.FindAll(".chat-turn .bubble").Select(Tag).Distinct()];
        Assert.Subset(new HashSet<string?> { "reply", "event", "tool", "plan", "permission" }, tags.ToHashSet());   // every entry is tagged with its kind
        Assert.Superset(new HashSet<string?> { "reply", "event", "tool" }, tags.ToHashSet());
        Assert.All(column.FindAll(".chat-turn .bubble"), b => Assert.Contains("chat-entry", b.ClassList));
        Assert.Equal("permission", Tag(second.Find(".bubble.perm")));

        string css = ChatCss();
        string entry = Rule(css, ".chat-entry");
        Assert.DoesNotMatch(@"border-radius:\s*[1-9]", entry);   // no rounded rectangle
        Assert.DoesNotMatch(@"border(-top|-left)?:\s*[1-9]", entry);   // no line or frame: free space apart (the owner, 14 Dec: no bubbles)
        Assert.Matches(@"background:\s*transparent", entry);   // plain text on the pane
        Assert.Matches(@"background:\s*var\(--bub\)", Rule(css, ".chat-entry::before"));   // the kind's mark on the left, solid
        string tag = Rule(css, ".kind-tag");
        Assert.Matches(@"background:\s*var\(--bub\)", tag);   // the tag is filled with the kind's colour
        Assert.DoesNotMatch(@"border:[^;]*(currentColor|var\(--bub\))", tag);   // not a coloured outline
        Assert.DoesNotMatch(@"border:[^;]*currentColor", Rule(css, ".tool-status"));
        Assert.Equal(("--peach", "--mint", "--lilac", "--lilac"), (ColourOf("prompt"), ColourOf("reply"), ColourOf("tool"), ColourOf("perm")));
    }

    // ── no bubbles, free space (#wi280 fix2, the owner's word) ──

    private static string AppCss()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "css", "app.css"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, "TaskManager", "wwwroot", "css", "app.css"));
    }

    [Fact(DisplayName = "Chat entries, in the chat pane and in the feed, are plain text with free space round them: no background, border, shadow or rounded card, and code is quiet monospace, not a box")]
    public void ChatEntriesAreNotBubblesNorBoxes()
    {
        string[] drawn = [@"\.chat-entry\b", @"\.bubble\b", @"\.wk-chat\b", @"\.wk-askbox\b", @"\.tool-cmd\b", @"\.tool-out\b", @"\.reply-code\b", @"\.tool-diff\b", @"\.thought-text\b", @"\.fold\b", @"\.chat-prompt\b"];
        string[] exempt = [".wk-rename-in", ".wk-run-in", ".chat-input", ".wk-mark", "::"];   // a field being typed in is a field; the kind's mark is a mark
        List<string> boxes = [];
        foreach (string css in new[] { ChatCss(), AppCss() }.Select(c => Regex.Replace(c, @"/\*.*?\*/", "", RegexOptions.Singleline)))
            foreach (Match rule in Regex.Matches(css, @"(?<sel>[^{}]+)\{(?<body>[^{}]*)\}"))
            {
                string selector = rule.Groups["sel"].Value.Trim();
                string[] mine = [.. selector.Split(',').Select(x => x.Trim()).Where(x => drawn.Any(d => Regex.IsMatch(x, d)) && !exempt.Any(x.Contains) && !x.Contains(":focus-visible"))];
                if (mine.Length == 0) continue;
                foreach (Match decl in Regex.Matches(rule.Groups["body"].Value, @"(?<name>[a-z-]+)\s*:\s*(?<value>[^;]+)"))
                {
                    string name = decl.Groups["name"].Value, value = Regex.Replace(decl.Groups["value"].Value, @"/\*.*?\*/", "").Trim();
                    bool box = name switch
                    {
                        "border" or "border-top" or "border-left" or "border-right" or "border-bottom" => !Regex.IsMatch(value, @"^(0|none|transparent)\b"),
                        "border-radius" => !Regex.IsMatch(value, @"^0"),
                        "box-shadow" => value != "none",
                        "background" or "background-color" => !Regex.IsMatch(value, @"^(transparent|none)\b"),
                        "--stroke" or "--fill" => value != "transparent",
                        _ => false,
                    };
                    if (box) boxes.Add($"{string.Join(", ", mine)} {{ {name}: {value} }}");
                }
            }
        Assert.True(boxes.Count == 0, "boxes: " + string.Join("; ", boxes));   // the kind is told by its mark and its small tag alone
    }

    [Fact(DisplayName = "Every chat entry shows its day and time")]
    public async Task EntriesShowTheirTime()
    {
        int item = repo.CreateItem("Demo item for the times");
        await using FakeAcpAgent agent = new("all") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge());
        ChatSession.Turn turn = await ChatTurns.AnsweredAsync(chat, Prompt, repo.Path);
        await using BunitContext ctx = NewContext();

        IRenderedComponent<ChatStream> column = Column(ctx, chat, repo.Path);

        Assert.Equal(PromptFinder.When(turn.At), column.Find(".chat-turn .chat-entry.prompt time.chat-when").TextContent);   // the prompt, "Fri 14:58" as the feed and the strip say it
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
        await Quiet.WritersAsync();   // what the board changes set going has run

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

    [Fact(DisplayName = "New chat closes an adopted chat shown in the panel; a project switch leaves it shown")]
    public async Task NewChatClosesTheAdoptedChat()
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
        await chat.AdoptAsync(stored, other.Path, turns);   // #wi263: a stored chat of the other project, adopted: it is the chat now
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();
        Assert.Equal(["the other project's chat"], panel.FindAll(".chat-turns .chat-turn .chat-prompt").Select(p => p.TextContent));
        Assert.Empty(panel.FindAll(".chat-stored"));   // no banner: it is not a view over the live chat
        Assert.Equal(Path.GetFileName(other.Path), panel.Find(".chat-project").TextContent.Trim());   // the chat names its project

        // a project switch: browsing is independent of the chat, the adopted chat stays
        Assert.True(ws.Switch(other.Path).Success);
        ws.Notify();
        await Quiet.WritersAsync();
        Assert.Equal(["the other project's chat"], panel.FindAll(".chat-turns .chat-turn .chat-prompt").Select(p => p.TextContent));
        Assert.Equal(stored.Summary.Id, chat.Id);

        // New chat: the panel shows the new live chat
        IRenderedComponent<ChatList> chats = ctx.Render<ChatList>();
        await panel.InvokeAsync(() => chats.Find("button.ov-new").ClickAsync(new MouseEventArgs())).WaitAsync(Wait);
        panel.WaitForAssertion(() => Assert.Empty(panel.FindAll(".chat-turns .chat-turn")), Wait);
        Assert.Equal(ChatKind.Live, chat.Kind);
        Assert.Empty(chat.Turns);
    }

    // ── #wi263 2.2: picking a stored chat makes it the chat ──

    private static ChatStore NewStore() => new(new BoardStorageSettings(Path.Combine(Path.GetTempPath(), "rtm-c4-data-" + Guid.NewGuid().ToString("N")[..8]), StorageProviders.Builtin)) { Secrets = () => [] };

    private static string[] PromptsShown(IRenderedComponent<ChatPanel> panel) => [.. panel.FindAll(".chat-turns .chat-turn .chat-prompt").Select(p => p.TextContent)];

    private static async Task Pick(IRenderedComponent<ChatList> chats, string firstPrompt)
    {
        // the list is read on the pool: the chat is there when that read has landed, not when the list is drawn
        chats.WaitForAssertion(() => Assert.Contains(chats.FindAll(".ov-chats .ov-chat"), c => c.GetAttribute("title")!.Contains(firstPrompt)), Wait);
        await chats.InvokeAsync(() => chats.FindAll(".ov-chats .ov-chat").Single(c => c.GetAttribute("title")!.Contains(firstPrompt)).ClickAsync(new MouseEventArgs()));
    }

    /// <summary>A chat file as another computer (or another agent) wrote it, synced here: one prompt and its reply.</summary>
    private static string OtherChatFile(ChatStore store, string root, string id, string computer, string agent, string prompt)
    {
        string folder = store.Folder(root);
        Directory.CreateDirectory(folder);
        File.WriteAllLines(Path.Combine(folder, id + ".jsonl"),
        [
            new JsonObject { ["k"] = "chat", ["id"] = id, ["repo"] = "demo", ["agent"] = agent, ["created"] = "2026-11-30T09:10:00.0000000+01:00", ["computer"] = computer, ["sessionId"] = "s-other" }.ToJsonString(),
            new JsonObject { ["k"] = "prompt", ["n"] = 1, ["at"] = "2026-11-30T09:10:01.0000000+01:00", ["text"] = prompt, ["att"] = new JsonArray() }.ToJsonString(),
            new JsonObject { ["k"] = "reply", ["n"] = 1, ["text"] = "Answered over there." }.ToJsonString(),
            new JsonObject { ["k"] = "end", ["n"] = 1, ["stopReason"] = "end_turn" }.ToJsonString(),
        ]);
        return id;
    }

    [Fact(DisplayName = "Picking a stored chat makes it the chat: no stored-chat banner, its turns stay, and the next message is appended to its file")]
    public async Task PickingAStoredChatMakesItTheChat()
    {
        ChatStore store = NewStore();
        await using (FakeAcpAgent older = new("reply"))
        await using (ChatSession done = new(older, store: store))
            await done.SendAsync("the older chat", repo.Path).WaitAsync(Wait);
        string olderId = Assert.Single(store.List(repo.Path)).Id;
        await using FakeAcpAgent agent = new("reply") { Resume = true };
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(store);
        Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();
        IRenderedComponent<ChatList> chats = ctx.Render<ChatList>();

        await Pick(chats, "the older chat");

        Assert.Equal(["the older chat"], PromptsShown(panel));
        Assert.Empty(panel.FindAll(".chat-stored"));
        Assert.Equal(olderId, chat.Id);
        IElement listed = Assert.Single(chats.FindAll(".ov-chats .ov-chat"));
        Assert.Equal("true", listed.GetAttribute("aria-current"));
        Assert.Contains("this chat", listed.TextContent);
        Assert.Contains(FakeAcpAgent.ReplyChunks("the older chat")[0], panel.Find(".chat-turns .bubble.reply").TextContent);

        // the next message goes on in it: appended to its file, drawn under its turns
        await panel.InvokeAsync(() => panel.FindComponent<ChatInput>().Find("textarea.chat-input").Input("the next prompt"));
        await panel.InvokeAsync(() => panel.FindComponent<ChatInput>().Find("textarea.chat-input").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" }));
        panel.WaitForAssertion(() => Assert.Equal(["the older chat", "the next prompt"], PromptsShown(panel)), Wait);
        panel.WaitForAssertion(() => Assert.False(chat.Running), Wait);
        ChatSummary kept = Assert.Single(store.List(repo.Path));
        Assert.Equal((olderId, 2), (kept.Id, kept.Prompts));
        Assert.Equal(ChatKind.Live, chat.Kind);
        Assert.Contains(agent.Received, m => (string?)m["method"] == "session/resume");
    }

    [Fact(DisplayName = "The line under the chat says whether the next message continues the session or starts a new one with the chat as context")]
    public async Task TheLineUnderTheChatSaysWhatTheNextMessageDoes()
    {
        ChatStore store = NewStore();
        await using (FakeAcpAgent older = new("reply"))
        await using (ChatSession done = new(older, store: store))
            await done.SendAsync("the older chat", repo.Path).WaitAsync(Wait);
        ChatLog noSession = store.Start(repo.Path, "claude-agent-acp", null, null);   // a chat whose agent was never reached: no session id
        noSession.Prompt("the chat that never got an answer");
        noSession.End("error", null, "The agent stopped: it broke");
        await using FakeAcpAgent agent = new("reply") { Resume = true };
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(store);
        Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();
        IRenderedComponent<ChatList> chats = ctx.Render<ChatList>();
        Assert.Empty(panel.FindAll(".chat-continue"));   // a new chat: no line

        await Pick(chats, "the older chat");
        IElement line = panel.Find(".chat-continue");
        Assert.Equal("status", line.GetAttribute("role"));
        Assert.Equal($"Stored chat of {PromptFinder.When(chat.Turns[0].At)}. Your next message continues its session fake-ses… (claude-agent-acp).", line.TextContent.Trim());

        await Pick(chats, "the chat that never got an answer");
        Assert.Equal($"Stored chat of {PromptFinder.When(chat.Turns[0].At)}. Your next message starts a new session with this chat as context.", panel.Find(".chat-continue").TextContent.Trim());

        await Pick(chats, "the older chat");
        await panel.InvokeAsync(() => panel.FindComponent<ChatInput>().Find("textarea.chat-input").Input("go on"));
        await panel.InvokeAsync(() => panel.FindComponent<ChatInput>().Find("textarea.chat-input").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" }));
        panel.WaitForAssertion(() => Assert.Equal(["the older chat", "go on"], PromptsShown(panel)), Wait);
        panel.WaitForAssertion(() => Assert.Empty(panel.FindAll(".chat-continue")), Wait);   // the session continued: nothing to say
    }

    [Fact(DisplayName = "A chat from another computer is read only, and Continue here starts a new chat on this computer that names it")]
    public async Task AChatFromAnotherComputerIsReadOnlyUntilContinueHere()
    {
        string data = Path.Combine(Path.GetTempPath(), "rtm-c4-data-" + Guid.NewGuid().ToString("N")[..8]);
        ItemsCache.UseIndex(Path.Combine(data, "index"));   // the context of the new chat is read from the chat index
        Caches.Install();
        ChatStore store = new(new BoardStorageSettings(Path.Combine(data, "data"), StorageProviders.Builtin)) { Secrets = () => [] };
        string otherId = OtherChatFile(store, repo.Path, "20261130-091000-beef", "beef0000", "claude-agent-acp", "a chat from the other computer");
        string otherAgent = OtherChatFile(store, repo.Path, "20261130-091500-" + store.Computer[..4], store.Computer, "Fake 1.0", "a chat another agent ran here");
        await using FakeAcpAgent agent = new("reply") { Resume = true };
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(store);
        Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);
        await BoardWriter.Idle().WaitAsync(Wait);   // the open's reconcile indexed the two files
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();
        IRenderedComponent<ChatList> chats = ctx.Render<ChatList>();

        await Pick(chats, "a chat another agent ran here");
        Assert.Equal(ChatKind.ReadOnly, chat.Kind);
        Assert.Equal("Read only: this chat ran with Fake 1.0; chats here use claude-agent-acp.", panel.Find(".chat-continue span").TextContent.Trim());

        await Pick(chats, "a chat from the other computer");
        Assert.Equal(ChatKind.ReadOnly, chat.Kind);
        Assert.Equal(["a chat from the other computer"], PromptsShown(panel));
        IElement line = panel.Find(".chat-continue");
        Assert.Equal("Read only: this chat ran on beef0000.", line.QuerySelector("span")!.TextContent.Trim());
        Assert.True(panel.Find("textarea.chat-input").HasAttribute("disabled"));
        await panel.InvokeAsync(() => panel.FindComponent<ChatStream>().Find(".bubble.reply").DoubleClick());
        Assert.Equal(["New chat from this", "Copy"], panel.FindAll(".chat-turns [role=menu] [role=menuitem]").Select(i => i.TextContent.Trim()));   // no Turn into note on a chat this computer did not write
        await panel.InvokeAsync(() => panel.Find(".chat-turns .menu-backdrop").Click());

        await panel.InvokeAsync(() => line.QuerySelector("button.chat-back")!.ClickAsync(new MouseEventArgs()));
        Assert.Equal(ChatKind.Stored, chat.Kind);
        Assert.False(panel.Find("textarea.chat-input").HasAttribute("disabled"));
        Assert.EndsWith("Your next message starts a new session with this chat as context.", panel.Find(".chat-continue").TextContent.Trim());
        await panel.InvokeAsync(() => panel.FindComponent<ChatInput>().Find("textarea.chat-input").Input("going on here"));
        await panel.InvokeAsync(() => panel.FindComponent<ChatInput>().Find("textarea.chat-input").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" }));
        panel.WaitForAssertion(() => Assert.Equal(["a chat from the other computer", "going on here"], PromptsShown(panel)), Wait);
        panel.WaitForAssertion(() => Assert.False(chat.Running), Wait);

        Assert.Equal($"A new chat on this computer, with 1 of 1 turns of the chat of {PromptFinder.When(chat.Turns[0].At)} as context.", panel.Find(".chat-continue").TextContent.Trim());
        Assert.Equal(["session/new", "session/prompt"], agent.Received.Select(m => (string?)m["method"]).Where(m => m is not null && m.StartsWith("session/", StringComparison.Ordinal)));   // another computer's session is not resumed
        JsonArray blocks = agent.Received.Single(m => (string?)m["method"] == "session/prompt")["params"]!["prompt"]!.AsArray();
        Assert.Contains("a chat from the other computer", (string?)blocks[0]!["text"]);
        ChatSummary made = store.List(repo.Path).Single(c => !c.ReadOnly && c.Id != otherAgent);   // the new file on this computer
        Assert.Equal(made.Id, chat.Id);
        Assert.NotEqual(otherId, made.Id);
        Assert.Equal(1, made.Prompts);
        JsonObject head = store.Load(repo.Path, made.Id)!.Lines.Last(l => l.Kind == "chat").Json;
        Assert.Equal(otherId, (string?)head["from"]);
        Assert.Equal(1, Assert.Single(store.List(repo.Path), c => c.Id == otherId).Prompts);   // the other computer's file is untouched
    }

    [Fact(DisplayName = "Picking a stored chat while a turn runs asks first, as New chat does")]
    public async Task PickingAStoredChatWhileATurnRunsAsksFirst()
    {
        ChatStore store = NewStore();
        await using (FakeAcpAgent older = new("reply"))
        await using (ChatSession done = new(older, store: store))
            await done.SendAsync("the older chat", repo.Path).WaitAsync(Wait);
        await using FakeAcpAgent agent = new("permission");   // the turn waits on a permission: it is running
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(store);
        Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();
        IRenderedComponent<ChatList> chats = ctx.Render<ChatList>();
        Task turn = chat.SendAsync("edit the readme", repo.Path);
        await agent.PermissionAsked.Task.WaitAsync(Wait);

        Task asked = Pick(chats, "the older chat");
        panel.WaitForAssertion(() => Assert.NotNull(ui.Dialog), Wait);
        Assert.Equal("A turn is still running. Open the stored chat anyway? The running turn is cancelled and kept in its chat.", ui.Dialog!.Text);
        ui.Close(null);
        await asked.WaitAsync(Wait);
        Assert.True(chat.Running);
        Assert.Equal(["edit the readme"], PromptsShown(panel));

        asked = Pick(chats, "the older chat");
        panel.WaitForAssertion(() => Assert.NotNull(ui.Dialog), Wait);
        ui.Close("yes");
        await asked.WaitAsync(Wait);
        await turn.WaitAsync(Wait);
        Assert.Equal(["the older chat"], PromptsShown(panel));
        Assert.Equal(ChatKind.Stored, chat.Kind);
        Assert.Equal(2, store.List(repo.Path).Count);
        Assert.Contains(store.Load(repo.Path, store.List(repo.Path).Single(c => c.FirstPrompt == "edit the readme").Id)!.Lines, l => l.Kind == "end" && (string?)l.Json["stopReason"] == "cancelled");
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
        ctx.Services.AddSingleton(new TaskManager.Agents.Sandbox.LoginTerminal((r, c) => loggedInTo = r + "|" + c));   // not a real terminal here
        Assert.True(ctx.Services.GetRequiredService<Workspace>().Open(repo.Path).Success);

        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();

        IElement line = panel.Find(".chat-turns .chat-error");
        Assert.Equal("alert", line.GetAttribute("role"));
        Assert.Contains("Log in to Claude in the sandbox, then try again.", line.TextContent);   // said in words
        Assert.DoesNotContain("Authentication required", line.TextContent);                      // not the adapter's raw text
        Assert.Equal(["Log in", "Try again"], line.QuerySelectorAll("button").Select(b => b.TextContent.Trim()));
        Assert.All(line.QuerySelectorAll("button"), b => Assert.False(b.HasAttribute("disabled")));   // real buttons: the keyboard reaches both

        await panel.InvokeAsync(() => panel.FindComponent<ChatStream>().FindAll(".chat-error button").First(b => b.TextContent.Trim() == "Log in").Click());   // found again, in the stream itself: the stream draws on its own, and the panel's markup (and its handler ids) is then stale

        Assert.Equal(repo.Path + "|" + chat.SandboxKey, loggedInTo);   // the login of this chat's sandbox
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
        await Quiet.WritersAsync();
        Assert.Equal(Path.GetFileName(repo.Path), panel.Find(".chat-project").TextContent.Trim());
        Assert.Equal(repo.Path, chat.Project);
        Assert.Equal(["hello"], chat.Turns.Select(t => t.Prompt));
    }

    [Fact(DisplayName = "An adopted chat shown in the panel is still shown when the panel is closed and opened again")]
    public async Task AdoptedChatSurvivesThePanel()
    {
        ChatStore store = NewStore();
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
        await Pick(chats, "the older chat");
        Assert.Equal(["the older chat"], PromptsShown(panel));

        await ctx.DisposeComponentsAsync();   // the panel closed (Ctrl+Shift+.) and opened again
        IRenderedComponent<ChatPanel> again = ctx.Render<ChatPanel>();

        Assert.Equal(["the older chat"], PromptsShown(again));
        Assert.Empty(again.FindAll(".chat-stored"));
        Assert.Empty(again.FindAll(".chat-overlay"));   // the overlay itself opens closed
        Assert.StartsWith("Stored chat of ", again.Find(".chat-continue").TextContent.Trim());
        IRenderedComponent<ChatList> list = ctx.Render<ChatList>();   // the chat left behind is in the list, with its turns, and comes back the same way
        await Pick(list, "the live prompt");
        Assert.Equal(["the live prompt"], PromptsShown(again));
    }
}
