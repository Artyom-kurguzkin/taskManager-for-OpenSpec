using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using OpenSpecStore;
using Radzen;
using TaskManager.Agents;
using TaskManager.AppState;
using TaskManager.Components.Chat;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi247 C6: the prompt strip beside the chat's column and the prompts browser it opens over the column (select prompts); #wi255 n1001: the event-type filter, the search box and
/// the stored chats are the side menu's Chat filters and Chats sections (ChatFilters, ChatList), drawn here beside the panel as the menu draws them for the tracked chat pane.
/// Each test drives the real ChatPanel over a scripted fake agent on a temporary demo repository; the chats are kept in a temporary data folder.
/// </summary>
public sealed class FindingPromptsTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);
    private readonly DemoRepo repo = new();
    private readonly string temp = Directory.CreateTempSubdirectory("rtm-c6-").FullName;
    private readonly BoardStorageSettings storage;
    private readonly ChatStore store;

    public FindingPromptsTests()
    {
        storage = new BoardStorageSettings(Path.Combine(temp, "data"), StorageProviders.Builtin);
        store = new ChatStore(storage) { Secrets = () => [] };
    }

    public void Dispose()
    {
        repo.Dispose();
        try { Directory.Delete(temp, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private BunitContext NewContext(ChatSession chat)
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        ctx.Services.AddRadzenComponents();
        ctx.Services.AddSingleton(new SettingsStore(Path.Combine(temp, "settings.json")));
        ctx.Services.AddSingleton<Workspace>();
        ctx.Services.AddSingleton(chat);
        ctx.Services.AddSingleton(store);
        Workspace workspace = ctx.Services.GetRequiredService<Workspace>();
        Assert.True(workspace.Open(repo.Path).Success);
        Assert.True(workspace.Opened.Wait(TimeSpan.FromSeconds(20)), "opening did not finish on the pool");   // its landing redraws the panel: not in the middle of a click (#wi247 1.43)
        return ctx;
    }

    private static string[] PromptsShown(IRenderedComponent<ChatPanel> panel) => [.. panel.FindAll(".chat-turns .chat-turn .chat-prompt").Select(p => p.TextContent)];

    private static async Task OpenOverlay(IRenderedComponent<ChatPanel> panel)
    {
        await panel.InvokeAsync(() => panel.Find(".prompt-strip").Click());
        Assert.NotNull(panel.Find(".chat-overlay"));
    }

    private static IElement Kind(IRenderedComponent<ChatFilters> filters, string label) => filters.FindAll(".ov-kinds button").Single(b => b.TextContent.Trim() == label);

    private static IElement PromptItem(IRenderedComponent<ChatPanel> panel, string prompt) => panel.FindAll(".ov-prompts .ov-prompt").Single(b => b.TextContent.Contains(prompt));

    [Fact(DisplayName = "Each prompt has one dot and hovering shows its text")]
    public async Task EachPromptHasOneDot()
    {
        string longPrompt = "Explain the sync: " + string.Join(" ", Enumerable.Range(1, 80).Select(i => "word" + i));   // well past 200 characters
        string[] prompts = ["fix the sync bug", longPrompt, "why is it slow?"];
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent);
        foreach (string p in prompts) await chat.SendAsync(p, repo.Path).WaitAsync(Wait);
        await using BunitContext ctx = NewContext(chat);

        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();

        IReadOnlyList<IElement> dots = panel.FindAll(".prompt-strip .strip-dot");
        Assert.Equal(3, dots.Count);   // one per owner prompt
        for (int i = 0; i < 3; i++)
        {
            IElement dot = dots[i];
            Assert.Equal("button", dot.TagName.ToLowerInvariant());   // reachable by Tab, Enter jumps
            string hint = dot.GetAttribute("data-hint")!;   // #wi255 1.18: no tooltip; the window bar shows the hint on hover or focus
            string when = PromptFinder.When(chat.Turns[i].At);
            Assert.StartsWith(when, hint);
            Assert.Contains(prompts[i][..Math.Min(40, prompts[i].Length)], hint);
            Assert.True(hint.Length <= 100, hint);   // one line of the bar
            Assert.Contains(prompts[i][..Math.Min(200, prompts[i].Length)], dot.GetAttribute("aria-label"));   // the prompt is its accessible name
        }
        Assert.EndsWith("…", dots[1].GetAttribute("data-hint"));   // a long prompt is cut to fit
        Assert.Empty(panel.FindAll("[role=tooltip]"));
        // placed at its proportional position until chat.js measures the column
        Assert.Equal(["top:0%", "top:33.3%", "top:66.7%"], dots.Select(d => d.GetAttribute("style")!.Replace(" ", "").TrimEnd(';')));

        // a click scrolls the column to that prompt
        await panel.InvokeAsync(() => dots[2].Click());
        JSRuntimeInvocation jump = ctx.JSInterop.Invocations["rtmChat.jump"].Last();
        Assert.Equal(2, jump.Arguments[1]);

        // a waiting permission or a failed turn marks its dot, in words as well as by its look
        chat.Turns[0].Error = "The agent stopped: it broke";
        chat.Turns[1].Waiting = "The agent asks to: Edit README.md";
        IRenderedComponent<PromptStrip> strip = ctx.Render<PromptStrip>(p => p.Add(c => c.Turns, chat.Turns).Add(c => c.Finder, new PromptFinder()));
        IReadOnlyList<IElement> marked = strip.FindAll(".strip-dot");
        Assert.Contains("marked", marked[0].ClassList);
        Assert.Contains("failed", marked[0].GetAttribute("aria-label"));
        Assert.Contains("marked", marked[1].ClassList);
        Assert.Contains("waits for your answer", marked[1].GetAttribute("aria-label"));
        Assert.DoesNotContain("marked", marked[2].ClassList);
    }

    [Fact(DisplayName = "A click on the bubbles navigation opens the prompts browser over the chat; a click on a dot jumps to its prompt")]
    public async Task ClickOnTheStripOpensThePromptsBrowser()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent);
        await chat.SendAsync("fix the sync bug", repo.Path).WaitAsync(Wait);
        await chat.SendAsync("add a test for it", repo.Path).WaitAsync(Wait);
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();
        Assert.Empty(panel.FindAll(".chat-overlay"));
        Assert.Empty(panel.FindAll(".strip-open"));   // no three-dots button (#wi255 n1001)

        // a dot's click jumps to its prompt and opens nothing
        await panel.InvokeAsync(() => panel.FindAll(".prompt-strip .strip-dot")[1].Click());
        Assert.Equal(1, ctx.JSInterop.Invocations["rtmChat.jump"].Last().Arguments[1]);
        Assert.Empty(panel.FindAll(".chat-overlay"));

        // a click anywhere else in the strip opens the prompts browser over the column, and nothing but it
        await panel.InvokeAsync(() => panel.Find(".prompt-strip").Click());
        IElement overlay = panel.Find(".chat .chat-main .chat-overlay");
        Assert.Equal("dialog", overlay.GetAttribute("role"));
        Assert.Equal(["Prompts in this chat"], overlay.QuerySelectorAll(".ov-h").Select(h => h.TextContent.Trim()));
        Assert.Equal(["fix the sync bug", "add a test for it"], overlay.QuerySelectorAll(".ov-prompts .ov-prompt .ov-text").Select(e => e.TextContent));
        Assert.Empty(overlay.QuerySelectorAll(".ov-kinds, .ov-search, .ov-chats, .ov-new, [data-chat-split]"));

        // clicked again it stays open; its close button closes it
        await panel.InvokeAsync(() => panel.Find(".prompt-strip").Click());
        Assert.True(chat.Finder.Open);
        await panel.InvokeAsync(() => panel.Find(".chat-overlay .ov-close").Click());
        Assert.Empty(panel.FindAll(".chat-overlay"));
        Assert.False(chat.Finder.Open);
    }

    [Fact(DisplayName = "The prompts browser lists this chat's prompts in order, and a click on one jumps the chat to it and closes the browser")]
    public async Task APromptInTheBrowserJumpsToIt()
    {
        string[] prompts = ["list top-level directories you can see", "show me output of you running tree", "now look at cd .."];
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent);
        foreach (string p in prompts) await chat.SendAsync(p, repo.Path).WaitAsync(Wait);
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();
        await OpenOverlay(panel);

        IElement overlay = panel.Find(".chat-overlay");
        Assert.Equal(prompts, overlay.QuerySelectorAll(".ov-prompts .ov-prompt .ov-text").Select(e => e.TextContent));   // the owner's own messages, oldest first
        Assert.Equal(chat.Turns.Select(t => PromptFinder.When(t.At)), overlay.QuerySelectorAll(".ov-prompts .ov-prompt .ov-when").Select(e => e.TextContent));
        Assert.Empty(overlay.QuerySelectorAll(".ov-chat, .ov-chats, .ov-new"));   // nothing of the stored chats

        await panel.InvokeAsync(() => PromptItem(panel, prompts[1]).Click());

        Assert.Equal(1, ctx.JSInterop.Invocations["rtmChat.jump"].Last().Arguments[1]);   // the column scrolls to that prompt
        Assert.Empty(panel.FindAll(".chat-overlay"));   // and the browser closes
        Assert.False(chat.Finder.Open);
        Assert.Empty(chat.Finder.Selected);   // a click selects nothing
        Assert.Equal(prompts, PromptsShown(panel));

        // the rows are plain lines, not cards
        string css = ChatCss();
        string row = Regex.Match(css, @"(?m:^)\.ov-prompt\s*\{([^}]*)\}").Groups[1].Value;
        Assert.NotEmpty(row);
        Assert.DoesNotMatch(@"border-radius:\s*[1-9]", row);
        Assert.Matches(@"border:\s*0", row);
        Assert.Matches(@"border-bottom:\s*1px solid var\(--line-soft\)", row);
    }

    [Fact(DisplayName = "The prompt strip sits at the very right edge of the chat pane")]
    public void TheStripSitsAtTheRightEdge()
    {
        string css = ChatCss();
        Match pane = Regex.Match(css, @"(?m:^)\.chat-pane\s*\{[^}]*padding:\s*(\d+)px\s+(\d+)px");
        Assert.True(pane.Success, "the chat pane has no padding rule");
        string side = pane.Groups[2].Value;
        // the column and its strip reach past the pane's right padding, so nothing is left to the right of the strip
        Assert.Matches(@"(?m:^)\.chat-pane \.chat-main\s*\{[^}]*margin-right:\s*-" + side + @"px", css);
        string strip = Regex.Match(css, @"(?m:^)\.prompt-strip\s*\{([^}]*)\}").Groups[1].Value;
        Assert.NotEmpty(strip);
        Assert.DoesNotMatch(@"margin(-right)?:", strip);
        Assert.Matches(@"padding:\s*\d+px 0(;|\s)", strip);
    }

    [Fact(DisplayName = "The chat column's scrollbar is a thin thumb on the prompt strip, not a bar of its own")]
    public async Task TheScrollbarIsPartOfTheStrip()
    {
        // #wi255 n1018: the column hides its own scrollbar (the strip's thumb says where it is scrolled to, drawn by chat.js among the dots)
        string css = ChatCss();
        string column = Regex.Match(css, @"(?m:^)\.chat-main > \.chat-turns\s*\{([^}]*)\}").Groups[1].Value;
        Assert.Matches(@"scrollbar-width:\s*none", column);
        string thumb = Regex.Match(css, @"(?m:^)\.strip-thumb\s*\{([^}]*)\}").Groups[1].Value;
        Assert.Matches(@"pointer-events:\s*none", thumb);   // a click on it is a click on the strip: the prompts browser opens
        Assert.Matches(@"var\(--ink-2\)", thumb);   // the strip's colours

        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent);
        await chat.SendAsync("fix the sync bug", repo.Path).WaitAsync(Wait);
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();

        IElement el = panel.Find(".prompt-strip .strip-track .strip-thumb");   // in the dots' column, behind them
        Assert.Equal("true", el.GetAttribute("aria-hidden"));
        Assert.Single(panel.FindAll(".strip-dot"));
    }

    private static string ChatCss()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "TaskManager", "wwwroot", "css", "chat.css"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, "TaskManager", "wwwroot", "css", "chat.css"));
    }

    [Fact(DisplayName = "With no prompt selected the filter searches all of them")]
    public async Task NothingSelectedSearchesAll()
    {
        string[] prompts = ["fix the sync bug", "add a test for it", "why is sync slow?"];
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent);
        foreach (string p in prompts) await chat.SendAsync(p, repo.Path).WaitAsync(Wait);
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();
        IRenderedComponent<ChatFilters> filters = ctx.Render<ChatFilters>();
        await OpenOverlay(panel);

        Assert.Equal(prompts, panel.FindAll(".ov-prompts .ov-prompt .ov-text").Select(e => e.TextContent));   // this chat's prompts, with their times
        Assert.All(panel.FindAll(".ov-prompts .ov-prompt"), b => Assert.Equal("false", b.GetAttribute("aria-pressed")));

        IElement search = filters.Find("input.ov-search");
        Assert.Equal("Search words in prompts and replies", search.GetAttribute("aria-label"));   // the full text as its name; a placeholder that fits 280 px
        Assert.Equal("search", search.GetAttribute("placeholder"));
        await panel.InvokeAsync(() => search.Input("SYNC"));

        Assert.Equal([prompts[0], prompts[2]], PromptsShown(panel));   // every prompt searched, case aside
        Assert.Equal("Nothing selected: every prompt is searched.", filters.Find(".ov-hint").TextContent);
        await panel.InvokeAsync(() => Kind(filters, "replies").Click());
        Assert.Equal("true", Kind(filters, "replies").GetAttribute("aria-pressed"));
        Assert.Equal(2, panel.FindAll(".chat-turns .bubble").Count);
        Assert.All(panel.FindAll(".chat-turns .bubble"), b => Assert.Contains("reply", b.ClassList));

        // a selection narrows the search to it; clearing it searches all again
        await panel.InvokeAsync(() => PromptItem(panel, prompts[1]).Click(new MouseEventArgs { ShiftKey = true }));
        Assert.Empty(PromptsShown(panel));
        filters.WaitForAssertion(() => Assert.Equal("1 selected.", filters.Find(".ov-hint").TextContent), Wait);
        await panel.InvokeAsync(() => PromptItem(panel, prompts[1]).Click(new MouseEventArgs { ShiftKey = true }));
        Assert.Equal([prompts[0], prompts[2]], PromptsShown(panel));
    }

    [Fact(DisplayName = "The event-type filter shows only matching bubbles of the selected prompts")]
    public async Task KindFilterOnSelectedPrompts()
    {
        int item = repo.CreateItem("Demo item for the filter");
        string[] prompts = ["first look", "second look", "third look"];
        await using FakeAcpAgent agent = new("all") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge());
        foreach (string p in prompts) await ChatTurns.AnsweredAsync(chat, p, repo.Path);
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();
        IRenderedComponent<ChatFilters> filters = ctx.Render<ChatFilters>();
        Assert.Equal(3, panel.FindAll(".chat-turns .bubble.ev-note").Count);
        await OpenOverlay(panel);

        await panel.InvokeAsync(() => PromptItem(panel, prompts[0]).Click(new MouseEventArgs { ShiftKey = true }));
        await panel.InvokeAsync(() => PromptItem(panel, prompts[2]).Click(new MouseEventArgs { ShiftKey = true }));
        await panel.InvokeAsync(() => Kind(filters, "logged a note").Click());

        Assert.Equal("true", PromptItem(panel, prompts[0]).GetAttribute("aria-pressed"));
        Assert.Equal("false", PromptItem(panel, prompts[1]).GetAttribute("aria-pressed"));
        Assert.Equal([prompts[0], prompts[2]], PromptsShown(panel));
        IReadOnlyList<IElement> bubbles = panel.FindAll(".chat-turns .bubble");
        Assert.Equal(2, bubbles.Count);
        Assert.All(bubbles, b => Assert.Contains("ev-note", b.ClassList));
        Assert.Contains(FakeAcpAgent.All.Note(prompts[0]), bubbles[0].TextContent);
        Assert.Contains(FakeAcpAgent.All.Note(prompts[2]), bubbles[1].TextContent);

        // two kinds at once
        await panel.InvokeAsync(() => Kind(filters, "edited a file or used a tool").Click());
        Assert.Equal(4, panel.FindAll(".chat-turns .bubble").Count);
        Assert.Equal(2, panel.FindAll(".chat-turns .bubble.tool").Count);

        // the filter choice is kept on this computer: a new chat's menu section opens with it
        Assert.Equal(["note", "tool"], ctx.Services.GetRequiredService<SettingsStore>().Current.ChatKinds);
        await using FakeAcpAgent another = new("reply");
        await using ChatSession next = new(another);
        IRenderedComponent<ChatFilters> again = ctx.Render<ChatFilters>(p => p.AddCascadingValue(next));
        Assert.Equal("true", Kind(again, "logged a note").GetAttribute("aria-pressed"));
        Assert.Equal("false", Kind(again, "logged a decision").GetAttribute("aria-pressed"));
        Assert.Equal(["note", "tool"], next.Finder.Shown.Order());
    }

    [Fact(DisplayName = "Picking a chat from the list loads it")]
    public async Task PickingAChatLoadsIt()
    {
        int item = repo.CreateItem("Demo item for a stored chat");
        await using (FakeAcpAgent older = new("all") { BoardItem = item })
        await using (ChatSession done = new(older, new BoardBridge(), store))
            await ChatTurns.AnsweredAsync(done, "the older chat about the readme", repo.Path);
        // a chat another computer ran, with an event that has not reached this one
        string chats = storage.ChatsFolder(repo.Path);
        string otherId = "20261130-091000-beef";
        File.WriteAllLines(Path.Combine(chats, otherId + ".jsonl"),
        [
            new JsonObject { ["k"] = "chat", ["id"] = otherId, ["repo"] = "demo", ["agent"] = "Fake", ["created"] = "2026-11-30T09:10:00.0000000+01:00", ["computer"] = "beef0000", ["sessionId"] = "s" }.ToJsonString(),
            new JsonObject { ["k"] = "prompt", ["n"] = 1, ["at"] = "2026-11-30T09:10:01.0000000+01:00", ["text"] = "a chat from the other computer", ["att"] = new JsonArray() }.ToJsonString(),
            new JsonObject { ["k"] = "event", ["n"] = 1, ["item"] = item, ["eventId"] = "elsewhere-0000000000", ["kind"] = "note-added", ["say"] = "n99: the copy kept in the chat" }.ToJsonString(),
            new JsonObject { ["k"] = "reply", ["n"] = 1, ["text"] = "Logged it over there." }.ToJsonString(),
            new JsonObject { ["k"] = "end", ["n"] = 1, ["stopReason"] = "end_turn" }.ToJsonString(),
        ]);
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await chat.SendAsync("the live prompt", repo.Path).WaitAsync(Wait);
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();
        IRenderedComponent<ChatList> list = ctx.Render<ChatList>();
        Assert.NotNull(list.Find("button.ov-new"));   // New chat heads the list

        // newest activity first (the chat file's last write: the other computer's chat was written after the older one), each with its first prompt, its day and time, and its item chips
        IReadOnlyList<IElement> listed = list.FindAll(".ov-chats .ov-chat");
        Assert.Equal(3, listed.Count);
        Assert.Contains("the live prompt", listed[0].GetAttribute("title"));   // #wi280 B: the row shows the chat's number and name; the first prompt is its hover hint
        Assert.Contains("this chat", listed[0].TextContent);
        Assert.Contains("the older chat about the readme", listed[2].GetAttribute("title"));
        Assert.Contains($"#wi{item}", listed[2].QuerySelector(".ov-chips")!.TextContent);
        Assert.Contains(PromptFinder.When(store.List(repo.Path)[1].Created), listed[2].TextContent);
        Assert.Contains("a chat from the other computer", listed[1].GetAttribute("title"));
        Assert.Contains("read only", listed[1].TextContent);

        await list.InvokeAsync(() => list.FindAll(".ov-chats .ov-chat")[2].ClickAsync(new MouseEventArgs()));

        Assert.Equal(["the older chat about the readme"], PromptsShown(panel));
        Assert.Single(panel.FindAll(".chat-turns .bubble.ev-board"));   // the subtask it added (#wi248: an agent no longer creates items)
        Assert.Contains(FakeAcpAgent.All.Note("the older chat about the readme"), panel.Find(".chat-turns .bubble.ev-note").TextContent);
        panel.WaitForAssertion(() => Assert.Single(panel.FindAll(".chat-turns .bubble.ev-decision")), Wait);   // the note is looked up: a decision (once the notes index has the note written just before)
        IElement tool = Assert.Single(panel.FindAll(".chat-turns .bubble.tool"));   // written twice, shown once
        Assert.Contains("completed", tool.TextContent);
        Assert.Contains("Answered: Allow once", panel.Find(".chat-turns .bubble.perm").TextContent);
        Assert.Empty(panel.FindAll(".chat-turns .bubble.perm button"));
        Assert.Empty(panel.FindAll(".chat-stored"));   // #wi263: the picked chat is the chat, not a view over the live one: no banner
        Assert.Single(panel.FindAll(".strip-dot"));   // the strip follows the column

        Assert.Equal("true", list.FindAll(".ov-chats .ov-chat")[2].GetAttribute("aria-current"));   // the list marks the chat shown
        Assert.Contains("this chat", list.FindAll(".ov-chats .ov-chat")[2].TextContent);

        // the other computer's chat: read only, and its event greyed with its copy
        await list.InvokeAsync(() => list.FindAll(".ov-chats .ov-chat")[1].ClickAsync(new MouseEventArgs()));
        Assert.Contains("Read only: this chat ran on beef0000.", panel.Find(".chat-continue").TextContent);
        IElement missing = panel.Find(".chat-turns .bubble.ev");
        Assert.Contains("not-synced", missing.ClassList);
        Assert.Contains("not on this computer yet", missing.TextContent);
        Assert.Contains("the copy kept in the chat", missing.TextContent);

        // and back to the chat that was live: it is in the list like any other, and picking it brings it back
        await list.InvokeAsync(() => list.FindAll(".ov-chats .ov-chat").Single(c => c.GetAttribute("title")!.Contains("the live prompt")).ClickAsync(new MouseEventArgs()));
        Assert.Empty(panel.FindAll(".chat-continue .chat-back"));
        Assert.Equal(["the live prompt"], PromptsShown(panel));
    }

    private static async Task Pick(IRenderedComponent<ChatList> chats, string firstPrompt) =>
        await chats.InvokeAsync(() => chats.FindAll(".ov-chats .ov-chat").Single(c => c.GetAttribute("title")!.Contains(firstPrompt)).ClickAsync(new MouseEventArgs()));

    private static string[] MenuItems(IRenderedComponent<ChatPanel> panel) => [.. panel.FindAll(".chat-turns [role=menu] [role=menuitem]").Select(i => i.TextContent.Trim())];

    [Fact(DisplayName = "An adopted chat's replies can be turned into notes; a read-only chat's cannot, and its Try again does nothing")]
    public async Task AdoptedChatAndTheInput()
    {
        int item = repo.CreateItem("Demo item for the input over an adopted chat");
        await using (FakeAcpAgent older = new("reply"))
        await using (ChatSession done = new(older, store: store))
            await done.SendAsync("the older chat", repo.Path, [PromptAttachment.FromBytes("pasted.png", [0x89, 0x50, 0x4E, 0x47])]).WaitAsync(Wait);
        string chats = storage.ChatsFolder(repo.Path);
        string otherId = "20261130-091000-beef";   // a chat another computer ran, whose turn failed there
        File.WriteAllLines(Path.Combine(chats, otherId + ".jsonl"),
        [
            new JsonObject { ["k"] = "chat", ["id"] = otherId, ["repo"] = "demo", ["agent"] = "claude-agent-acp", ["created"] = "2026-11-30T09:10:00.0000000+01:00", ["computer"] = "beef0000", ["sessionId"] = "s" }.ToJsonString(),
            new JsonObject { ["k"] = "prompt", ["n"] = 1, ["at"] = "2026-11-30T09:10:01.0000000+01:00", ["text"] = "the prompt that failed over there", ["att"] = new JsonArray() }.ToJsonString(),
            new JsonObject { ["k"] = "reply", ["n"] = 1, ["text"] = "Half an answer." }.ToJsonString(),
            new JsonObject { ["k"] = "end", ["n"] = 1, ["stopReason"] = "error", ["error"] = "The agent stopped: it broke" }.ToJsonString(),
        ]);
        await using FakeAcpAgent agent = new("all") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge(), store);
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();
        IRenderedComponent<ChatList> list = ctx.Render<ChatList>();

        // the read-only chat: its Try again sends nothing (the input is disabled), and its reply offers New chat from this and Copy only
        await Pick(list, "the prompt that failed");
        Assert.Equal(["the prompt that failed over there"], PromptsShown(panel));
        Assert.True(panel.Find("textarea.chat-input").HasAttribute("disabled"));
        await panel.InvokeAsync(() => panel.FindComponent<ChatStream>().Find(".chat-retry").ClickAsync(new MouseEventArgs()));   // the handler has ended when this returns: a send would be running by now
        Assert.False(chat.Running);
        Assert.Equal(["the prompt that failed over there"], PromptsShown(panel));
        Assert.DoesNotContain(agent.Received, m => (string?)m["method"] == "session/prompt");
        await panel.InvokeAsync(() => panel.FindComponent<ChatStream>().Find(".bubble.reply").DoubleClick());
        Assert.Equal(["New chat from this", "Copy"], MenuItems(panel));
        await panel.InvokeAsync(() => panel.Find(".chat-turns .menu-backdrop").Click());   // closed, as a click outside does

        // the own chat, adopted: the prompt keeps its attachment, and its reply offers Turn into note (the file is this computer's: the note line lands in it)
        await Pick(list, "the older chat");
        Assert.Contains("pasted.png", panel.Find(".chat-turns .chat-prompt-att").TextContent);
        await panel.InvokeAsync(() => panel.FindComponent<ChatStream>().Find(".bubble.reply").DoubleClick());
        Assert.Equal(["Turn into note", "Turn into decision", "New chat from this", "Copy"], MenuItems(panel));
        await panel.InvokeAsync(() => panel.Find(".chat-turns .menu-backdrop").Click());

        // Enter in the input sends the next turn of the adopted chat
        await panel.InvokeAsync(() => panel.FindComponent<ChatInput>().Find("textarea.chat-input").Input("the next prompt"));
        Task sent = panel.InvokeAsync(() => panel.FindComponent<ChatInput>().Find("textarea.chat-input").KeyDownAsync(new KeyboardEventArgs { Key = "Enter" }));
        PermissionPart next = await ChatTurns.WaitingPermissionAsync(chat);
        panel.WaitForAssertion(() => Assert.Equal(["the older chat", "the next prompt"], PromptsShown(panel)), Wait);
        Assert.Empty(panel.FindAll(".chat-stored"));
        await chat.AnswerAsync(next, "allow").WaitAsync(Wait);
        await sent.WaitAsync(Wait);
        Assert.Equal(2, store.List(repo.Path).Single(c => c.FirstPrompt == "the older chat").Prompts);   // appended to its file
    }

    [Fact(DisplayName = "A bubble in a filtered column acts on the real turn")]
    public async Task FilteredBubblesActOnTheRealTurn()
    {
        int item = repo.CreateItem("Demo item for a filtered column");
        await using FakeAcpAgent agent = new("all") { BoardItem = item };
        await using ChatSession chat = new(agent, new BoardBridge());
        await ChatTurns.AnsweredAsync(chat, "first look", repo.Path);
        await using BunitContext ctx = NewContext(chat);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        ui.Panes.Navigate(ui.Panes.Active, $"item/{item}");
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();
        IRenderedComponent<ChatFilters> filters = ctx.Render<ChatFilters>();
        await panel.InvokeAsync(() => Kind(filters, "replies").Click());
        Assert.All(panel.FindAll(".chat-turns .bubble"), b => Assert.Contains("reply", b.ClassList));

        // Turn into note on a reply the filter copied: the real turn's reply gets the note, and the filtered bubble shows its link
        await panel.InvokeAsync(() => panel.FindAll(".chat-turns .bubble.reply")[0].DoubleClick());
        await panel.InvokeAsync(() => panel.FindAll(".chat-turns [role=menu] [role=menuitem]").Single(i => i.TextContent.Trim() == "Turn into note").Click());
        await BoardWriter.Idle();   // the note is written by the project's board writer, on the pool (#wi254 C3): its queue is empty once the note is on the reply
        int note = Assert.IsType<int>(chat.Turns[0].Parts.OfType<ReplyPart>().First().Note);
        panel.WaitForAssertion(() => Assert.Equal($"→ #n{note}", panel.Find(".chat-turns .bubble-note").TextContent.Trim()), Wait);

        // a permission the next turn waits on shows through the filter, and its button answers the real turn
        Task second = chat.SendAsync("second look", repo.Path);
        await ChatTurns.WaitingPermissionAsync(chat);
        panel.WaitForAssertion(() => Assert.NotEmpty(panel.FindAll(".chat-turns .bubble.perm button.perm-option")), Wait);
        await panel.InvokeAsync(() => panel.FindAll(".chat-turns .bubble.perm button.perm-option").Single(b => b.GetAttribute("data-option") == "allow").ClickAsync(new MouseEventArgs()));
        await second.WaitAsync(Wait);
        Assert.Equal("Allow once", Assert.Single(chat.Turns[1].Parts.OfType<PermissionPart>()).Options.Single(o => o.OptionId == chat.Turns[1].Parts.OfType<PermissionPart>().Single().Answer).Name);

        // Try again on a failed turn the filter copied sends its prompt again
        chat.Turns[0].Error = "The agent stopped: it broke";
        panel.Render();
        Task again = panel.InvokeAsync(() => panel.FindComponent<ChatStream>().Find(".chat-retry").ClickAsync(new MouseEventArgs()));
        PermissionPart third = await ChatTurns.WaitingPermissionAsync(chat);
        Assert.Equal(3, chat.Turns.Count);
        Assert.Equal("first look", chat.Turns[2].Prompt);
        await chat.AnswerAsync(third, "allow").WaitAsync(Wait);
        await again.WaitAsync(Wait);
    }

    [Fact(DisplayName = "The chat panel opens in a narrow window too")]
    public async Task PanelOpensInANarrowWindow()
    {
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent);
        await using BunitContext ctx = NewContext(chat);
        ctx.JSInterop.Setup<bool>("rtm.watchNarrow", _ => true).SetResult(true);   // the window is under 1400 CSS px (a 1920 px window on a scaled display, 1280 CSS px)
        IRenderedComponent<TaskManager.Components.Layout.MainLayout> layout = ctx.Render<TaskManager.Components.Layout.MainLayout>(p => p.Add(c => c.Body, b => b.AddContent(0, "page")));
        layout.WaitForAssertion(() => Assert.True(ctx.Services.GetRequiredService<UiService>().NarrowWindow), Wait);   // the layout was told: the test is in the narrow case

        await layout.InvokeAsync(() => layout.Instance.OpenPalette());   // Alt+\, Chat (#wi255 1.2: the chat is a pane beside the tracked one; 1.16: Ctrl+Shift+> is the right menu's)
        await layout.InvokeAsync(() => layout.FindAll(".palette [role=option]").Single(o => o.TextContent.Contains("Chat")).Click());

        Assert.NotNull(layout.Find("main.panes > section.pane.active .chat"));   // the pane is built and tracked, not hidden by the CSS or left out
        await layout.InvokeAsync(() => layout.Instance.ClosePane());   // Ctrl+W on the tracked chat pane: it closes
        Assert.Empty(layout.FindAll(".chat"));
    }

    // ── #wi263 2.1: the chats list and the words filter read the chat index ──

    /// <summary>The app's index kept under the test's temp folder: the chats are indexed by the board writer once a turn ends.</summary>
    private void UseIndex()
    {
        ItemsCache.UseIndex(Path.Combine(temp, "index"));
        Caches.Install();
    }

    [Fact(DisplayName = "The chats list comes from the index and opens no chat file")]
    public async Task TheChatsListComesFromTheIndex()
    {
        UseIndex();
        int item = repo.CreateItem("Demo item for the indexed list");
        await using (FakeAcpAgent older = new("all") { BoardItem = item })
        await using (ChatSession done = new(older, new BoardBridge(), store))
            await ChatTurns.AnsweredAsync(done, "the indexed chat about the readme", repo.Path);
        await BoardWriter.Idle().WaitAsync(Wait);
        string file = Assert.Single(Directory.GetFiles(storage.ChatsFolder(repo.Path), "*.jsonl"));
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);   // a new, empty chat: nothing of its own to list
        await using BunitContext ctx = NewContext(chat);
        await BoardWriter.Idle().WaitAsync(Wait);

        using FileStream held = new(file, FileMode.Open, FileAccess.Read, FileShare.None);   // held by another program: opening it would fail, and the list does not try
        IRenderedComponent<ChatList> list = ctx.Render<ChatList>();

        IElement listed = Assert.Single(list.FindAll(".ov-chats .ov-chat"));
        Assert.Contains("the indexed chat about the readme", listed.GetAttribute("title"));
        Assert.Contains($"#wi{item}", listed.QuerySelector(".ov-chips")!.TextContent);
        Assert.DoesNotContain("read only", listed.TextContent);
        Assert.Empty(store.List(repo.Path));   // the files cannot be read now: the list came from the index
    }

    [Fact(DisplayName = "Words in the chat filters find a stored chat's turns by a word of a reply, a tool call or an event, stemmed")]
    public async Task WordsFindAStoredChatsTurnsThroughTheIndex()
    {
        UseIndex();
        int item = repo.CreateItem("Demo item for the indexed search");
        await using (FakeAcpAgent older = new("all") { BoardItem = item })
        await using (ChatSession done = new(older, new BoardBridge(), store))
        {
            await ChatTurns.AnsweredAsync(done, "first: log it and edit the readme", repo.Path);   // a reply "I will log what I find", the tool "Edit README.md", a subtask-added event
            older.Script = "reply";
            await done.SendAsync("second: plain talk", repo.Path).WaitAsync(Wait);
        }
        await BoardWriter.Idle().WaitAsync(Wait);
        await using FakeAcpAgent agent = new("reply");
        await using ChatSession chat = new(agent, store: store);
        await using BunitContext ctx = NewContext(chat);
        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>();
        IRenderedComponent<ChatList> chats = ctx.Render<ChatList>();
        IRenderedComponent<ChatFilters> filters = ctx.Render<ChatFilters>();
        await Pick(chats, "first: log it");
        Assert.Equal(["first: log it and edit the readme", "second: plain talk"], PromptsShown(panel));

        foreach ((string words, string by) in new[] { ("editing", "the tool call's title, stemmed"), ("subtasks", "the board event, stemmed"), ("finding", "a word of the reply, stemmed") })
        {
            await filters.InvokeAsync(() => filters.Find("input.ov-search").Input(words));
            panel.WaitForAssertion(() => Assert.Equal(["first: log it and edit the readme"], PromptsShown(panel)), Wait);   // found through the index: none of these words is in the prompt or its replies as typed
            Assert.True(by.Length > 0);
        }
        await filters.InvokeAsync(() => filters.Find("input.ov-search").Input("plain"));   // a word of a prompt: as before, in memory
        panel.WaitForAssertion(() => Assert.Equal(["second: plain talk"], PromptsShown(panel)), Wait);
        await filters.InvokeAsync(() => filters.Find("input.ov-search").Input(""));
        panel.WaitForAssertion(() => Assert.Equal(["first: log it and edit the readme", "second: plain talk"], PromptsShown(panel)), Wait);
    }
}
