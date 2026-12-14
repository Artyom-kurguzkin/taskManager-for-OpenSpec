using Bunit;
using Microsoft.AspNetCore.Components.Web;
using TaskManager.Agents;
using TaskManager.Agents.Acp;
using TaskManager.Agents.Sandbox;
using TaskManager.Components.Chat;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi280: a sandbox is at the level of an agent's context, one per chat. The chat's input builds its own sandbox the moment it opens (the feed's Ask, a new chat in the chat pane), in the background, so it is ready when the
/// owner sends; the status line is that chat's own; a send that finds it ready goes straight to the agent. sbx is a fake that records its command lines, git runs for real, the agents are the scripted fake.
/// </summary>
public sealed class OneSandboxPerChatTests : FeedChatHarness
{
    /// <summary>sbx and git as <see cref="SandboxWithRealGit"/> answers them; an agent that is started is the scripted fake one.</summary>
    private sealed class StartingRunner(SandboxWithRealGit inner) : ISandboxRunner
    {
        public List<(string File, string[] Args, string Cwd)> Started { get; } = [];
        public Task<(int Exit, string Output)> RunAsync(string file, IReadOnlyList<string> args, CancellationToken ct, TimeSpan? timeout = null) => inner.RunAsync(file, args, ct, timeout);
        public IAgentConnection Start(string file, IReadOnlyList<string> args, string cwd, IReadOnlyDictionary<string, string>? env = null)
        {
            lock (Started) Started.Add((file, [.. args], cwd));
            return new FakeAcpAgent("reply").Connect();
        }
        public int Count { get { lock (Started) return Started.Count; } }
    }

    private bool gitMade;

    /// <summary>The demo repository as a git repository with one commit (the item's worktree is made from it).</summary>
    private void MakeGit(SandboxWithRealGit sbx)
    {
        if (gitMade) return;
        gitMade = true;
        sbx.Git(repo.Path, "init", "-b", "main");
        sbx.Git(repo.Path, "add", "-A");
        sbx.Git(repo.Path, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-m", "init");
    }

    private static async Task Type(IRenderedComponent<Worklog> feed, string text) =>
        await feed.InvokeAsync(() => feed.FindComponent<ChatInput>().Find("textarea.chat-input").Input(text));

    private static async Task Enter(IRenderedComponent<Worklog> feed) =>
        await feed.InvokeAsync(() => feed.FindComponent<ChatInput>().Find("textarea.chat-input").KeyDown(new KeyboardEventArgs { Key = "Enter" }));

    [Fact(DisplayName = "Opening the feed's Ask builds the chat's own sandbox before anything is sent, with the worktree switch on or off, and the send joins it: sbx create runs once")]
    public async Task AskBuildsTheSandboxWhenTheBoxOpens()
    {
        foreach (bool worktree in new[] { false, true })
        {
            int item = repo.CreateItem("Item " + worktree);
            using SandboxWithRealGit sbx = new();
            MakeGit(sbx);
            new ChatSettings().With(repo.Path, new ProjectChatSettings { WorkInItemWorktree = worktree }).Save(sbx.SettingsFile);
            StartingRunner runner = new(sbx);
            SandboxLauncher launcher = new(runner, () => ChatSettings.Load(sbx.SettingsFile), sbx.Home, r => Path.Combine(r, "local", "task-tracking"));
            await using FakeAcpAgent unused = new("reply");
            await using ChatSession window = new(unused, store: store);
            await using ChatSession fed = new(launcher, store: store) { SettingsPath = sbx.SettingsFile };
            await using BunitContext ctx = NewContext(window, new ChatSessions(window, () => fed), launcher);
            IRenderedComponent<Worklog> feed = await Feed(ctx, item);

            await PickByLetter(feed, "a");
            feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);

            // nothing is sent: the box opening is what builds the sandbox, and then the agent's session is opened in it
            string name = SandboxLauncher.SandboxName(repo.Path, fed.SandboxKey);
            feed.WaitForAssertion(() => Assert.Equal(SandboxPhase.Ready, launcher.StatusOf(repo.Path, fed.SandboxKey)?.Phase), Wait);
            feed.WaitForAssertion(() => Assert.Equal(1, runner.Count), Wait);
            Assert.Empty(fed.Turns);
            Assert.Single(sbx.Calls, c => c.StartsWith($"sbx create --name {name} "));
            Assert.Equal(worktree ? 1 : 0, sbx.Calls.Count(c => c.Contains("worktree add")));
            Assert.Equal(worktree, Directory.Exists(SandboxLauncher.WorktreePath(repo.Path, item)));
            feed.WaitForAssertion(() => Assert.Equal("Sandbox ready", feed.Find(".wk-askbox .chat-sandbox").TextContent.Trim()), Wait);   // the bar says that chat's own state

            await Type(feed, "work on it");
            await Enter(feed);
            feed.WaitForAssertion(() => Assert.NotEmpty(feed.FindAll("article.wk-chat[data-kind=reply]")), Wait);

            // the send found it ready: no second create for it, no second worktree, no second agent (a new chat that took the spare makes the next spare)
            Assert.Single(sbx.Calls, c => c.StartsWith($"sbx create --name {name} "));
            Assert.Equal(worktree ? 1 : 0, sbx.Calls.Count(c => c.Contains("worktree add")));
            Assert.Equal(1, runner.Count);
            Assert.Equal(name, runner.Started[0].Args[2]);
            Assert.Equal(worktree ? SandboxLauncher.WorktreePath(repo.Path, item) : repo.Path, runner.Started[0].Cwd);
        }
    }

    [Fact(DisplayName = "A new chat in the chat pane builds its own sandbox when the panel opens, and its status line is its own")]
    public async Task APaneChatBuildsItsSandboxWhenItOpens()
    {
        using SandboxWithRealGit sbx = new();
        StartingRunner runner = new(sbx);
        SandboxLauncher launcher = new(runner, () => ChatSettings.Load(sbx.SettingsFile), sbx.Home, r => Path.Combine(r, "local", "task-tracking"));
        await using FakeAcpAgent unused = new("reply");
        await using ChatSession window = new(unused, store: store);
        await using ChatSession pane = new(launcher, store: store) { SettingsPath = sbx.SettingsFile };
        await using ChatSession elsewhere = new(launcher, store: store) { SettingsPath = sbx.SettingsFile };
        await using BunitContext ctx = NewContext(window, new ChatSessions(window, () => pane), launcher);

        IRenderedComponent<ChatPanel> panel = ctx.Render<ChatPanel>(p => p.Add(c => c.Session, pane));

        panel.WaitForAssertion(() => Assert.Equal(SandboxPhase.Ready, launcher.StatusOf(repo.Path, pane.SandboxKey)?.Phase), Wait);
        panel.WaitForAssertion(() => Assert.Equal(1, runner.Count), Wait);   // the session is open ahead: the model and the mode are listed
        string name = SandboxLauncher.SandboxName(repo.Path, pane.SandboxKey);
        Assert.Single(sbx.Calls, c => c.StartsWith("sbx create "));
        Assert.Null(launcher.StatusOf(repo.Path, elsewhere.SandboxKey));   // another chat has nothing yet
        panel.WaitForAssertion(() => Assert.Equal("Sandbox ready", panel.Find(".chat-sandbox").TextContent.Trim()), Wait);   // once the agent is connected the bar says the sandbox's own line

        await pane.SendAsync("hello", repo.Path).WaitAsync(Wait);   // the send takes the spare it looked at and joins the session that is open: nothing left to create or start
        Assert.Single(sbx.Calls, c => c.StartsWith($"sbx create --name {name} "));
        Assert.Equal(1, runner.Count);
    }

    private async Task Esc(IRenderedComponent<Worklog> feed) =>
        await feed.InvokeAsync(() => feed.FindComponent<ChatInput>().Find("textarea.chat-input").KeyDown(new KeyboardEventArgs { Key = "Escape" }));

    [Fact(DisplayName = "Opening an Ask and closing it without sending leaves the spare as the spare with the worktree switch off, and removes the item's own sandbox with it on")]
    public async Task ClosingAnAskWithNothingSentLeavesNothingBehind()
    {
        foreach (bool worktree in new[] { false, true })
        {
            int item = repo.CreateItem("Item " + worktree);
            using SandboxWithRealGit sbx = new();
            MakeGit(sbx);
            new ChatSettings().With(repo.Path, new ProjectChatSettings { WorkInItemWorktree = worktree }).Save(sbx.SettingsFile);
            StartingRunner runner = new(sbx);
            SandboxLauncher launcher = new(runner, () => ChatSettings.Load(sbx.SettingsFile), sbx.Home, r => Path.Combine(r, "local", "task-tracking"));
            string spare = launcher.SpareKey(repo.Path)!;
            await using FakeAcpAgent unused = new("reply");
            await using ChatSession window = new(unused, store: store);
            await using ChatSession fed = new(launcher, store: store) { SettingsPath = sbx.SettingsFile };
            await using BunitContext ctx = NewContext(window, new ChatSessions(window, () => fed), launcher);
            IRenderedComponent<Worklog> feed = await Feed(ctx, item);

            await PickByLetter(feed, "a");
            feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
            string key = fed.SandboxKey;
            string name = SandboxLauncher.SandboxName(repo.Path, key);
            feed.WaitForAssertion(() => Assert.Equal(SandboxPhase.Ready, launcher.StatusOf(repo.Path, key)?.Phase), Wait);
            feed.WaitForAssertion(() => Assert.Equal(1, runner.Count), Wait);
            Assert.Equal(worktree ? key != spare : key == spare, true);   // switch off: the bar's status is the spare's; on: the item's own sandbox

            await Esc(feed);   // closed with nothing sent
            feed.WaitForAssertion(() => Assert.Empty(feed.FindAll(".wk-askbox textarea.chat-input")), Wait);

            if (worktree) feed.WaitForAssertion(() => Assert.Contains($"sbx rm --force {name}", sbx.Calls), Wait);
            await Task.Delay(100);   // whatever would still come has come
            Assert.Equal(worktree ? 1 : 0, sbx.Calls.Count(c => c.StartsWith("sbx rm ")));
            Assert.Single(sbx.Calls, c => c.StartsWith("sbx create "));   // only the one the box built
            Assert.Equal(spare, launcher.SpareKey(repo.Path));   // the spare is still the spare
            if (!worktree) Assert.Equal(key, spare);
            Assert.Empty(fed.Turns);
        }
    }

    [Fact(DisplayName = "A chat's worktree switch is shown disabled with its reason once its first prompt is sent, and applies again to a new chat")]
    public async Task TheSwitchIsFixedAfterTheFirstPrompt()
    {
        int item = repo.CreateItem("Item");
        using SandboxWithRealGit sbx = new();
        MakeGit(sbx);
        new ChatSettings().With(repo.Path, new ProjectChatSettings { WorkInItemWorktree = true }).Save(sbx.SettingsFile);
        SandboxLauncher launcher = new(new StartingRunner(sbx), () => ChatSettings.Load(sbx.SettingsFile), sbx.Home, r => Path.Combine(r, "local", "task-tracking"));
        await using FakeAcpAgent unused = new("reply");
        await using ChatSession window = new(unused, store: store);
        await using ChatSession fed = new(launcher, store: store) { SettingsPath = sbx.SettingsFile };
        await using BunitContext ctx = NewContext(window, new ChatSessions(window, () => fed), launcher);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        await PickByLetter(feed, "a");
        feed.WaitForElement(".wk-askbox textarea.chat-input", Wait);
        AngleSharp.Dom.IElement Switch() => feed.Find(".wk-askbox .chat-worktree");
        Assert.False(Switch().HasAttribute("disabled"));   // before the first prompt it works as before
        Assert.Null(fed.FixedWorktree);

        await Type(feed, "work on it");
        await Enter(feed);
        feed.WaitForAssertion(() => Assert.NotEmpty(feed.FindAll("article.wk-chat[data-kind=reply]")), Wait);

        Assert.True(fed.FixedWorktree);
        feed.WaitForAssertion(() => Assert.True(Switch().HasAttribute("disabled")), Wait);
        Assert.Contains("Fixed for this chat", Switch().GetAttribute("data-hint"));
        Assert.Contains("runs in the item's worktree", Switch().GetAttribute("data-hint"));
        Assert.Contains("new chats", Switch().GetAttribute("data-hint"));
        await feed.InvokeAsync(() => Switch().Click());
        Assert.True(ChatSettings.LoadFile(sbx.SettingsFile).For(repo.Path).WorkInItemWorktree);   // a click on it changes nothing
        Assert.True(store.List(repo.Path).Single(c => c.Sandbox == fed.SandboxKey).Worktree);   // the chat's file remembers where it ran, for a restart
    }
}
