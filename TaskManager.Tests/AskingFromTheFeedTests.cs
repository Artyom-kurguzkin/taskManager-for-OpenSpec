using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using TaskManager.Agents;
using TaskManager.Agents.Acp;
using TaskManager.Agents.Sandbox;
using TaskManager.AppState;
using TaskManager.Components.Chat;
using TaskManager.Components.Layout;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi280 E: Add entry gains Ask (a). It opens, where a new note opens at the top of today, the chat's input with its bottom bar (resizable by its drag line); sending starts or continues the item's one feed-chat, whose
/// rows come back through the feed's chat rows; a permission waiting is answered from the feed; Esc, or a blur with nothing typed, closes the input without sending, and a text typed and not sent is kept. With the project's
/// "Work in the item's worktree" on the chat starts through the item's launcher, in its worktree. Everything in temporary folders, against the scripted fake agent.
/// </summary>
public sealed class AskingFromTheFeedTests : FeedChatHarness
{
    private (ChatSession Window, ChatSession Feed, FakeAcpAgent Agent, ChatSessions Sessions) Chats(string script = "reply", string? settingsPath = null, IAgentLauncher? launcher = null, FakeAcpAgent? agent = null)
    {
        agent ??= new FakeAcpAgent(script);
        FakeAcpAgent unused = new("reply");
        ChatSession window = new(unused, store: store);
        ChatSession feed = new(launcher ?? agent, store: store) { SettingsPath = settingsPath };
        return (window, feed, agent, new ChatSessions(window, () => feed));
    }

    private static async Task Type(IRenderedComponent<Worklog> feed, string text)
    {
        await feed.InvokeAsync(() => feed.FindComponent<ChatInput>().Find("textarea.chat-input").Input(text));
    }

    private static async Task Enter(IRenderedComponent<Worklog> feed) =>
        await feed.InvokeAsync(() => feed.FindComponent<ChatInput>().Find("textarea.chat-input").KeyDown(new KeyboardEventArgs { Key = "Enter" }));

    // ── the menus ──

    [Fact(DisplayName = "Add entry and the day menu both offer Ask with the letter a")]
    public async Task BothMenusOfferAsk()
    {
        int item = repo.CreateItem("Item");
        (ChatSession window, ChatSession fed, FakeAcpAgent agent, ChatSessions sessions) = Chats();
        await using ChatSession w = window; await using ChatSession f = fed; await using FakeAcpAgent a = agent;
        await using BunitContext ctx = NewContext(window, sessions);
        ctx.Services.GetRequiredService<NavigationManager>().NavigateTo($"item/{item}");
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        ctx.Services.GetRequiredService<UiService>().SetMenuExpanded(true);
        IRenderedComponent<SideNav> nav = ctx.Render<SideNav>();

        nav.WaitForElement("button.nav-add", Wait);
        await nav.InvokeAsync(() => nav.Find("button.nav-add").Click());
        nav.WaitForElement(".nav-add-menu [role=menuitem]", Wait);
        var side = nav.FindAll(".nav-add-menu [role=menuitem]").ToDictionary(i => i.TextContent.Trim(), i => i.GetAttribute("data-key"));
        Assert.Equal("a", side["Ask"]);

        await OpenDayMenu(feed);
        var day = feed.FindAll(".wk-day-menu [role=menuitem]").ToDictionary(i => i.TextContent.Trim(), i => i.GetAttribute("data-key"));
        Assert.Equal("a", day["Ask"]);
    }

    // ── the input ──

    [Fact(DisplayName = "Ask opens the chat's input at the top of today with its bottom bar and a drag line to size it")]
    public async Task AskOpensTheChatsInputAtTheTopOfToday()
    {
        int item = repo.CreateItem("Item");
        (ChatSession window, ChatSession fed, FakeAcpAgent agent, ChatSessions sessions) = Chats();
        await using ChatSession w = window; await using ChatSession f = fed; await using FakeAcpAgent a = agent;
        await using BunitContext ctx = NewContext(window, sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        Assert.Empty(feed.FindAll(".wk-askbox"));

        await PickByLetter(feed, "a");

        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        IElement list = feed.Find(".wk-day.today .wk-list");
        Assert.True(list.FirstElementChild!.ClassList.Contains("wk-askbox"), "the input is the first thing in today's list, where a new note opens");
        IElement box = feed.Find(".wk-askbox");
        Assert.NotNull(box.QuerySelector(".chat-split[data-split='chat-input']"));   // resizable by dragging, as in the chat pane
        Assert.NotNull(box.QuerySelector(".chat-bar-dock"));                          // the chat's bar
        // by what each button is, not by what it says: the model and mode buttons change their words when the agent, opened ahead, answers
        Assert.Equal(["chat-attach", "chat-model", "chat-mode", "chat-worktree"], box.QuerySelectorAll(".chat-bar .chat-bar-btn").Select(b => b.ClassList.First(c => c is "chat-attach" or "chat-model" or "chat-mode" or "chat-worktree")).Distinct().Take(4));
        Assert.Equal("Settings", box.QuerySelector(".chat-settings-btn")!.TextContent.Trim());
        Assert.Same(fed, sessions.ForFeed(item));   // the item's one feed-chat
        Assert.Equal(item, fed.FeedItem);
        Assert.Equal(item, fed.Feed!.Item);   // the hint's source of truth is the chat's Feed
    }

    [Fact(DisplayName = "The feed's drag line sits under the Ask box and grows it downward; the chat pane's stays above its box and grows it upward")]
    public async Task TheDragLineFollowsThePointerInTheFeed()
    {
        int item = repo.CreateItem("Item");
        (ChatSession window, ChatSession fed, FakeAcpAgent agent, ChatSessions sessions) = Chats();
        await using ChatSession w = window; await using ChatSession f = fed; await using FakeAcpAgent a = agent;
        await using BunitContext ctx = NewContext(window, sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        await PickByLetter(feed, "a");
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);

        // the box hangs from the top of the feed: its line is its bottom edge, inside the box's compose area (a drag does not blur it away), and a drag down makes it taller
        IElement line = feed.Find(".wk-askbox .chat-split[data-split='chat-input']");
        Assert.Equal("down", line.GetAttribute("data-grow"));
        Assert.True(line.ParentElement!.ClassList.Contains("chat-compose") && line.NextElementSibling is null, "the line is the last thing of the box");

        // the chat pane's input sits at the bottom: its line stays above the box and a drag up makes it taller
        IRenderedComponent<ChatInput> pane = ctx.Render<ChatInput>(p => p.Add(c => c.Root, repo.Path));
        IElement paneLine = pane.Find(".chat-split[data-split='chat-input']");
        Assert.Null(paneLine.GetAttribute("data-grow"));
        Assert.True(paneLine.NextElementSibling!.ClassList.Contains("chat-compose"), "the chat pane's line is above its box");
    }

    [Fact(DisplayName = "Opening Ask under who: the app's user shows everyone, so the agent's reply is not hidden")]
    public async Task AskShowsEveryoneSoTheReplyAppears()
    {
        int item = repo.CreateItem("Item");
        (ChatSession window, ChatSession fed, FakeAcpAgent agent, ChatSessions sessions) = Chats();
        await using ChatSession w = window; await using ChatSession f = fed; await using FakeAcpAgent a = agent;
        await using BunitContext ctx = NewContext(window, sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        UiService ui = ctx.Services.GetRequiredService<UiService>();
        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = Me }));

        await PickByLetter(feed, "a");

        feed.WaitForElement(".wk-askbox", Wait);
        Assert.Equal("all", ui.WorklogFilter.Who);
    }

    // ── sending ──

    [Fact(DisplayName = "Sending starts the item's feed-chat: its head names the item, the hint goes before the prompt, and the ask and reply appear in the feed")]
    public async Task SendingStartsTheItemsFeedChat()
    {
        int item = repo.CreateItem("Item");
        (ChatSession window, ChatSession fed, FakeAcpAgent agent, ChatSessions sessions) = Chats();
        await using ChatSession w = window; await using ChatSession f = fed; await using FakeAcpAgent a = agent;
        await using BunitContext ctx = NewContext(window, sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        await PickByLetter(feed, "a");
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);

        await Type(feed, "what is left?");
        await Enter(feed);

        feed.WaitForAssertion(() =>
        {
            Assert.Contains("what is left?", feed.Find("article.wk-chat[data-kind=ask]").TextContent);
            Assert.Contains(FakeAcpAgent.ReplyChunks("what is left?")[0].Trim(), feed.Find("article.wk-chat[data-kind=reply]").TextContent);
        }, Wait);
        Assert.Equal(item, ctx.Services.GetRequiredService<ChatStore>().List(repo.Path).Single().Item);   // the chat file's head names the item
        JsonObject prompt = Assert.Single(agent.Received, m => (string?)m["method"] == "session/prompt");
        string[] blocks = [.. prompt["params"]!["prompt"]!.AsArray().Select(b => (string)b!["text"]!)];
        Assert.Equal(2, blocks.Length);
        Assert.Contains($"#wi{item}", blocks[0]);   // the hint, before the prompt
        Assert.Equal("what is left?", blocks[1]);
        Assert.NotEmpty(feed.FindAll(".wk-askbox"));   // the input stays for the next question
        Assert.Equal("", feed.Find(".wk-askbox textarea.chat-input").GetAttribute("value") ?? "");
    }

    [Fact(DisplayName = "The line the app injects shows once in the feed and once in the chat pane's column, and a second ask continues the same chat")]
    public async Task TheInjectedLineShowsOnceInTheFeedAndOnceInThePane()
    {
        int item = repo.CreateItem("Item");
        (ChatSession window, ChatSession fed, FakeAcpAgent agent, ChatSessions sessions) = Chats();
        await using ChatSession w = window; await using ChatSession f = fed; await using FakeAcpAgent a = agent;
        await using BunitContext ctx = NewContext(window, sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        await PickByLetter(feed, "a");
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);

        await Type(feed, "first");
        await Enter(feed);
        feed.WaitForAssertion(() => Assert.NotEmpty(feed.FindAll("article.wk-chat[data-kind=reply]")), Wait);
        feed.WaitForAssertion(() => Assert.False(fed.Running), Wait);

        // the turn ended: the feed reads the stored lines (no more live rows) and the hint is one row there
        feed.WaitForAssertion(() =>
        {
            Assert.Single(feed.FindAll("article.wk-chat[data-kind=injected]"));
            Assert.Single(feed.FindAll("article.wk-chat[data-kind=ask]"));
            Assert.Single(feed.FindAll("article.wk-chat[data-kind=reply]"));
        }, Wait);
        Assert.Contains($"#wi{item}", feed.Find("article.wk-chat[data-kind=injected]").TextContent);

        IRenderedComponent<ChatStream> column = ctx.Render<ChatStream>(p => p.Add(c => c.Turns, fed.Turns).Add(c => c.Root, repo.Path));
        Assert.Single(column.FindAll(".chat-entry.prompt.injected"));
        Assert.Single(column.FindAll(".chat-entry.prompt:not(.injected)"));

        await Type(feed, "second");
        await Enter(feed);
        feed.WaitForAssertion(() => Assert.Equal(2, feed.FindAll("article.wk-chat[data-kind=ask]").Count), Wait);
        feed.WaitForAssertion(() => Assert.False(fed.Running), Wait);
        Assert.Single(store.List(repo.Path));   // the one feed-chat of the item
        Assert.Equal(2, fed.Turns.Count);
    }

    [Fact(DisplayName = "A permission waiting shows in the feed with Allow and Reject, and each answers the agent")]
    public async Task AllowAndRejectAnswerFromTheFeed()
    {
        foreach (string option in new[] { "allow", "reject" })
        {
            int item = repo.CreateItem("Item " + option);
            (ChatSession window, ChatSession fed, FakeAcpAgent agent, ChatSessions sessions) = Chats("permission");
            await using ChatSession w = window; await using ChatSession f = fed; await using FakeAcpAgent a = agent;
            await using BunitContext ctx = NewContext(window, sessions);
            IRenderedComponent<Worklog> feed = await Feed(ctx, item);
            await PickByLetter(feed, "a");
            feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
            await Type(feed, "edit the readme");
            await Enter(feed);

            feed.WaitForAssertion(() => Assert.Equal(["Allow once", "Reject"], feed.FindAll("article.wk-chat[data-kind=permission] .perm-option").Select(b => b.TextContent.Trim())), Wait);
            await feed.InvokeAsync(() => feed.Find($"article.wk-chat[data-kind=permission] .perm-option[data-option={option}]").Click());

            JsonObject answer = await agent.PermissionAnswer.Task.WaitAsync(Wait);
            Assert.Equal(option, (string?)answer["result"]?["outcome"]?["optionId"]);   // the agent was told
            feed.WaitForAssertion(() => Assert.False(fed.Running), Wait);
            feed.WaitForAssertion(() => Assert.Empty(feed.FindAll("article.wk-chat[data-kind=permission]")), Wait);
        }
    }

    // ── closing ──

    [Fact(DisplayName = "Esc closes the input without sending, and what was typed is there when it is opened again")]
    public async Task EscClosesAndTheTextIsKept()
    {
        int item = repo.CreateItem("Item");
        (ChatSession window, ChatSession fed, FakeAcpAgent agent, ChatSessions sessions) = Chats();
        await using ChatSession w = window; await using ChatSession f = fed; await using FakeAcpAgent a = agent;
        await using BunitContext ctx = NewContext(window, sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        await PickByLetter(feed, "a");
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        await Type(feed, "half a thought");

        await feed.InvokeAsync(() => feed.FindComponent<ChatInput>().Find("textarea.chat-input").KeyDown(new KeyboardEventArgs { Key = "Escape" }));

        feed.WaitForAssertion(() => Assert.Empty(feed.FindAll(".wk-askbox")), Wait);
        Assert.Empty(fed.Turns);
        Assert.DoesNotContain(agent.Received, m => (string?)m["method"] == "session/prompt");   // nothing was sent
        Assert.Empty(store.List(repo.Path));

        await PickByLetter(feed, "a");
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        Assert.Equal("half a thought", feed.Find(".wk-askbox textarea.chat-input").GetAttribute("value"));
    }

    [Fact(DisplayName = "Leaving the input empty closes it, and leaving it with text does not")]
    public async Task AnEmptyBlurClosesIt()
    {
        int item = repo.CreateItem("Item");
        (ChatSession window, ChatSession fed, FakeAcpAgent agent, ChatSessions sessions) = Chats();
        await using ChatSession w = window; await using ChatSession f = fed; await using FakeAcpAgent a = agent;
        await using BunitContext ctx = NewContext(window, sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        await PickByLetter(feed, "a");
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        await Type(feed, "still thinking");

        await feed.InvokeAsync(() => feed.FindComponent<ChatInput>().Find(".chat-compose").FocusOut());
        Assert.NotEmpty(feed.FindAll(".wk-askbox"));   // text typed: it stays

        await Type(feed, "");
        await feed.InvokeAsync(() => feed.FindComponent<ChatInput>().Find(".chat-compose").FocusOut());
        feed.WaitForAssertion(() => Assert.Empty(feed.FindAll(".wk-askbox")), Wait);
        Assert.Empty(fed.Turns);
    }

    [Fact(DisplayName = "Using the bar of the empty Ask box (a model or a mode picked, attaching, the worktree switch, Settings) leaves the box open with the focus back in its input; a later blur still closes it")]
    public async Task UsingTheBarKeepsTheEmptyBoxOpen()
    {
        int item = repo.CreateItem("Item");
        (ChatSession window, ChatSession fed, FakeAcpAgent agent, ChatSessions sessions) = Chats(settingsPath: Settings(false));
        await using ChatSession w = window; await using ChatSession f = fed; await using FakeAcpAgent a = agent;
        await using BunitContext ctx = NewContext(window, sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        await PickByLetter(feed, "a");
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        feed.WaitForAssertion(() => Assert.False(feed.Find(".wk-askbox button.chat-model").HasAttribute("disabled")), Wait);
        int Focuses() => ctx.JSInterop.Invocations.Count(i => i.Identifier == "Blazor._internal.domWrapper.focus");
        // the focus leaves the box as the browser says it: the clicked entry went with its menu, so it is nowhere
        async Task Left() => await feed.InvokeAsync(() => feed.FindComponent<ChatInput>().Find(".chat-compose").FocusOut());

        foreach (string option in new[] { "model", "mode" })
        {
            await feed.InvokeAsync(() => feed.Find($".wk-askbox button.chat-{option}").Click());
            int before = Focuses();
            await feed.InvokeAsync(() => feed.FindAll(".wk-askbox .menu-pop [role=menuitem]")[1].Click());
            await Left();
            Assert.NotEmpty(feed.FindAll(".wk-askbox"));
            Assert.True(Focuses() > before, $"the focus went back to the input after the {option} pick");
        }
        foreach (string button in new[] { ".chat-worktree", ".chat-attach", ".chat-settings-btn" })
        {
            int before = Focuses();
            await feed.InvokeAsync(() => feed.Find($".wk-askbox button{button}").Click());
            await Left();
            Assert.NotEmpty(feed.FindAll(".wk-askbox"));
            Assert.True(Focuses() > before, $"the focus went back to the input after {button}");
        }

        // the focus is in the input again; leaving it empty from there closes the box as before
        await feed.InvokeAsync(() => feed.Find(".wk-askbox textarea.chat-input").TriggerEventAsync("onfocusin", new Microsoft.AspNetCore.Components.Web.FocusEventArgs()));
        await Left();
        feed.WaitForAssertion(() => Assert.Empty(feed.FindAll(".wk-askbox")), Wait);
    }

    // ── the item's worktree ──

    private sealed class ItemLauncher(FakeAcpAgent inner) : IAgentLauncher
    {
        public List<string> Starts { get; } = [];
        public List<string> Identities { get; } = [];
        public Task<IAgentConnection> StartAsync(string cwd, CancellationToken ct, Action<string>? progress = null) { Starts.Add("project " + cwd); return inner.StartAsync(cwd, ct, progress); }
        public Task<IAgentConnection> StartAsync(string repo, string chat, int? item, string? model, CancellationToken ct, Action<string>? progress = null)
        {
            Starts.Add(item is int wi ? $"item {wi} {repo}" : "project " + repo);
            return inner.StartAsync(repo, ct, progress);
        }
        public Task<bool> SetCommitIdentityAsync(string repo, string chat, string? model, CancellationToken ct) { Identities.Add(chat); return Task.FromResult(true); }
    }

    private string Settings(bool worktree)
    {
        string path = Path.Combine(temp, $"chat-settings-{worktree}.json");
        new ChatSettings().With(repo.Path, new ProjectChatSettings { WorkInItemWorktree = worktree }).Save(path);
        return path;
    }

    [Fact(DisplayName = "With Work in the item's worktree on, the feed-chat's agent starts for the item's worktree and its session works there; off, in the repository")]
    public async Task TheWorktreeSettingDecidesHowTheChatStarts()
    {
        foreach (bool worktree in new[] { true, false })
        {
            int item = repo.CreateItem("Item " + worktree);
            FakeAcpAgent agent = new("reply");
            ItemLauncher launcher = new(agent);
            (ChatSession window, ChatSession fed, _, ChatSessions sessions) = Chats(launcher: launcher, settingsPath: Settings(worktree), agent: agent);
            await using ChatSession w = window; await using ChatSession f = fed; await using FakeAcpAgent a = agent;
            await using BunitContext ctx = NewContext(window, sessions);
            IRenderedComponent<Worklog> feed = await Feed(ctx, item);
            await PickByLetter(feed, "a");
            feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
            await Type(feed, "work on it");
            await Enter(feed);
            feed.WaitForAssertion(() => Assert.NotEmpty(feed.FindAll("article.wk-chat[data-kind=reply]")), Wait);
            feed.WaitForAssertion(() => Assert.False(fed.Running), Wait);

            string session = (string)agent.Received.Last(m => (string?)m["method"] == "session/new")["params"]!["cwd"]!;
            if (worktree)
            {
                Assert.Equal([$"item {item} {repo.Path}"], launcher.Starts);
                Assert.Equal(SandboxLauncher.WorktreePath(repo.Path, item), session);
                Assert.Equal(repo.Path, fed.Project);   // the chat is still the project's: its board, its files
            }
            else
            {
                Assert.Equal([$"project {repo.Path}"], launcher.Starts);
                Assert.Equal(repo.Path, session);
            }
        }
    }
}
