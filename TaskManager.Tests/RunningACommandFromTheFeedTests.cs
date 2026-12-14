using System.Text.Json.Nodes;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using TaskManager.Agents;
using TaskManager.Agents.Acp;
using TaskManager.Agents.Sandbox;
using TaskManager.AppState;
using TaskManager.Components.Layout;
using TaskManager.Components.Pages;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi280 I: Add entry gains Run command (r): a one-line input where a new note opens; Enter runs the owner's command in the item's feed-chat's own sandbox, in the item's worktree when "Work in the item's worktree" is on, else in the repository, else
/// (unsandboxed) in PowerShell on this computer in the repository's folder. Its output streams into the feed as one row (a new chat line kind <c>run</c> in the item's feed-chat file), which is indexed, expires and converts like the
/// other chat rows and is in the Commands pill. No agent runs it, so the harness's rules do not apply, and the row says so. The sandbox runner is a fake that records its command lines and says the output it is told to.
/// </summary>
public sealed class RunningACommandFromTheFeedTests : FeedChatHarness
{
    private readonly SandboxWithRealGit sbx = new();

    public override void Dispose()
    {
        sbx.Dispose();
        base.Dispose();
    }

    /// <summary>The recording runner: the sandbox's own commands go to <see cref="SandboxWithRealGit"/>; a command run for the owner is streamed from what this says.</summary>
    private sealed class ScriptedRunner(SandboxWithRealGit inner) : ISandboxRunner
    {
        public List<(string File, string[] Args, string? Cwd)> Streams { get; } = [];
        public string[] Pieces { get; set; } = ["On branch main\n", "nothing to commit\n"];
        public int Exit { get; set; }
        public TaskCompletionSource? HoldAfterFirst { get; set; }
        public Exception? Fails { get; set; }

        public Task<(int Exit, string Output)> RunAsync(string file, IReadOnlyList<string> args, CancellationToken ct, TimeSpan? timeout = null) => inner.RunAsync(file, args, ct, timeout);
        public IAgentConnection Start(string file, IReadOnlyList<string> args, string cwd, IReadOnlyDictionary<string, string>? env = null) => inner.Start(file, args, cwd, env);

        public async Task<int> RunStreamAsync(string file, IReadOnlyList<string> args, string? cwd, Action<string> output, CancellationToken ct)
        {
            lock (Streams) Streams.Add((file, [.. args], cwd));
            if (Fails is { } fails) throw fails;
            for (int i = 0; i < Pieces.Length; i++)
            {
                output(Pieces[i]);
                if (i == 0 && HoldAfterFirst is { } hold) await hold.Task;
            }
            return Exit;
        }
    }

    private (ScriptedRunner Runner, SandboxLauncher Launcher) Launcher(bool unsandboxed = false, bool worktree = false, string? repoPath = null)
    {
        ChatSettings settings = new() { Unsandboxed = unsandboxed };
        settings.With(repoPath ?? repo.Path, new ProjectChatSettings { WorkInItemWorktree = worktree }).Save(sbx.SettingsFile);
        ScriptedRunner runner = new(sbx);
        return (runner, new SandboxLauncher(runner, () => ChatSettings.Load(sbx.SettingsFile), sbx.Home, r => Path.Combine(r, "local", "task-tracking")));
    }

    private (ChatSession Window, ChatSession Feed, FakeAcpAgent Agent, ChatSessions Sessions) Chats(IAgentLauncher launcher)
    {
        FakeAcpAgent agent = new("reply");
        ChatSession window = new(agent, store: store);
        ChatSession feed = new(launcher, store: store) { SettingsPath = sbx.SettingsFile };
        return (window, feed, agent, new ChatSessions(window, () => feed));
    }

    private static async Task RunLine(IRenderedComponent<Worklog> feed, string command)
    {
        await feed.InvokeAsync(() => feed.Find(".wk-runbox input.wk-run-in").Input(command));
        await feed.InvokeAsync(() => feed.Find(".wk-runbox input.wk-run-in").KeyDown(new KeyboardEventArgs { Key = "Enter" }));
    }

    private static string RunRowText(IRenderedComponent<Worklog> feed) => feed.Find("article.wk-chat[data-kind=run]").TextContent;

    // ── the menus and the line ──

    [Fact(DisplayName = "Add entry and the day menu both offer Run command with the letter r")]
    public async Task BothMenusOfferRunCommand()
    {
        int item = repo.CreateItem("Item");
        (_, SandboxLauncher launcher) = Launcher();
        (ChatSession window, ChatSession fed, FakeAcpAgent agent, ChatSessions sessions) = Chats(launcher);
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
        Assert.Equal(("a", "r"), (side["Ask"], side["Run command"]));

        await OpenDayMenu(feed);
        var day = feed.FindAll(".wk-day-menu [role=menuitem]").ToDictionary(i => i.TextContent.Trim(), i => i.GetAttribute("data-key"));
        Assert.Equal(("a", "r"), (day["Ask"], day["Run command"]));
        Assert.Equal(side["Ask"], day["Ask"]);   // the two menus carry the same letters for the entries they share
        Assert.Equal(side["Run command"], day["Run command"]);
    }

    [Fact(DisplayName = "Run command opens a one-line input at the top of today; Esc closes it, and so does leaving it empty")]
    public async Task RunCommandOpensAOneLineInput()
    {
        int item = repo.CreateItem("Item");
        (_, SandboxLauncher launcher) = Launcher();
        (ChatSession window, ChatSession fed, FakeAcpAgent agent, ChatSessions sessions) = Chats(launcher);
        await using ChatSession w = window; await using ChatSession f = fed; await using FakeAcpAgent a = agent;
        await using BunitContext ctx = NewContext(window, sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);

        await PickByLetter(feed, "r");
        feed.WaitForElement(".wk-runbox input.wk-run-in", Wait);
        Assert.True(feed.Find(".wk-day.today .wk-list").FirstElementChild!.ClassList.Contains("wk-runbox"));
        await feed.InvokeAsync(() => feed.Find(".wk-runbox input.wk-run-in").KeyDown(new KeyboardEventArgs { Key = "Escape" }));
        feed.WaitForAssertion(() => Assert.Empty(feed.FindAll(".wk-runbox")), Wait);

        await PickByLetter(feed, "r");
        feed.WaitForElement(".wk-runbox input.wk-run-in", Wait);
        await feed.InvokeAsync(() => feed.Find(".wk-runbox").FocusOut());   // nothing typed
        feed.WaitForAssertion(() => Assert.Empty(feed.FindAll(".wk-runbox")), Wait);
    }

    // ── running ──

    [Fact(DisplayName = "Enter runs the command in the chat's sandbox, and its output streams into the feed as one row that ends with its exit code")]
    public async Task EnterRunsInTheProjectsSandboxAndStreams()
    {
        int item = repo.CreateItem("Item");
        (ScriptedRunner runner, SandboxLauncher launcher) = Launcher();
        runner.HoldAfterFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        (ChatSession window, ChatSession fed, FakeAcpAgent agent, ChatSessions sessions) = Chats(launcher);
        await using ChatSession w = window; await using ChatSession f = fed; await using FakeAcpAgent a = agent;
        await using BunitContext ctx = NewContext(window, sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        await PickByLetter(feed, "r");
        feed.WaitForElement(".wk-runbox input.wk-run-in", Wait);

        await RunLine(feed, "git status");

        feed.WaitForAssertion(() =>
        {
            string row = RunRowText(feed);
            Assert.Contains("git status", row);
            Assert.Contains("On branch main", row);   // the output so far, while it runs
            Assert.Contains("running", row);
        }, Wait);
        Assert.Single(feed.FindAll("article.wk-chat[data-kind=run]"));
        Assert.Equal("", feed.Find(".wk-runbox input.wk-run-in").GetAttribute("value") ?? "");   // ready for the next one
        (string file, string[] args, string? cwd) = Assert.Single(runner.Streams);
        Assert.Equal(($"sbx exec -w {SandboxPaths.Inside(repo.Path)} {SandboxLauncher.SandboxName(repo.Path, fed.SandboxKey)} bash -lc git status", null), ($"{file} {string.Join(' ', args)}", cwd));

        runner.HoldAfterFirst.SetResult();
        feed.WaitForAssertion(() =>
        {
            string row = RunRowText(feed);
            Assert.Contains("exit 0", row);
            Assert.Contains("nothing to commit", row);
            Assert.DoesNotContain("running", row);
        }, Wait);
        Assert.Single(feed.FindAll("article.wk-chat[data-kind=run]"));   // the same one row, from the chat's file now
        Assert.Contains("no agent ran it", RunRowText(feed));   // the harness's rules did not apply: said in the row
        Assert.Contains("this chat's sandbox", RunRowText(feed));
        Assert.DoesNotContain(agent.Received, m => (string?)m["method"] == "session/prompt");
        Assert.All(fed.Turns, t => Assert.True(t.RunsOnly));   // no prompt, no agent: the command is a bubble of the chat pane's column (#wi280 H)
    }

    [Fact(DisplayName = "The command is a run line of the item's feed-chat file: command, where, exit code and its output capped like a tool's, so it is kept and indexed like the chat's other rows")]
    public async Task TheRowIsARunLineOfTheFeedChat()
    {
        int item = repo.CreateItem("Item");
        ItemsCache.UseIndex(Path.Combine(temp, "index"));
        (ScriptedRunner runner, SandboxLauncher launcher) = Launcher();
        runner.Pieces = [new string('x', 3000), "tail"];
        runner.Exit = 3;
        (ChatSession window, ChatSession fed, FakeAcpAgent agent, ChatSessions sessions) = Chats(launcher);
        await using ChatSession w = window; await using ChatSession f = fed; await using FakeAcpAgent a = agent;
        await using BunitContext ctx = NewContext(window, sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        await PickByLetter(feed, "r");
        feed.WaitForElement(".wk-runbox input.wk-run-in", Wait);

        await RunLine(feed, "make all");
        feed.WaitForAssertion(() => Assert.Contains("exit 3", RunRowText(feed)), Wait);

        ChatSummary chat = Assert.Single(store.List(repo.Path));
        Assert.Equal(item, chat.Item);
        JsonObject line = Assert.Single(File.ReadAllLines(Path.Combine(store.Folder(repo.Path), chat.Id + ".jsonl")).Select(l => (JsonObject)JsonNode.Parse(l)!), l => (string?)l["k"] == "run");
        Assert.Equal(("make all", 3), ((string?)line["cmd"], (int)line["exit"]!));
        Assert.Contains("sandbox", (string)line["where"]!);
        Assert.Equal(ChatStore.ToolOutputLimit + 1, ((string)line["out"]!).Length);   // capped, with the ellipsis
        Assert.EndsWith("…", (string)line["out"]!);

        // the chat index took it: the feed's row comes from there, and a search finds the command
        await BoardWriter.For(repo.Path).IndexChats([chat.Id]).WaitAsync(Wait);
        Assert.True(ChatIndex.Kept(repo.Path));
        ChatFeedRow row = Assert.Single(ChatFeed.Rows(repo.Path, store, item), r => r.Kind == ChatFeedRow.Run);
        Assert.Equal(("make all", 3, "failed", "commands"), (row.Text, row.Exit, row.Status, row.Group));
        Assert.True(row.ByOwner);
        Assert.StartsWith("xxxx", row.Output);
        Assert.Equal(ChatStore.ToolOutputLimit + 1, row.Output!.Length);
    }

    [Fact(DisplayName = "A command that cannot start ends as a failed row that says why, and the next command still runs")]
    public async Task ACommandThatCannotStartSaysWhy()
    {
        int item = repo.CreateItem("Item");
        (ScriptedRunner runner, SandboxLauncher launcher) = Launcher();
        runner.Fails = new System.ComponentModel.Win32Exception("sbx was not found");
        (ChatSession window, ChatSession fed, FakeAcpAgent agent, ChatSessions sessions) = Chats(launcher);
        await using ChatSession w = window; await using ChatSession f = fed; await using FakeAcpAgent a = agent;
        await using BunitContext ctx = NewContext(window, sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        await PickByLetter(feed, "r");
        feed.WaitForElement(".wk-runbox input.wk-run-in", Wait);

        await RunLine(feed, "ls");
        feed.WaitForAssertion(() => Assert.Contains("sbx is not installed", RunRowText(feed)), Wait);

        runner.Fails = null;
        await RunLine(feed, "pwd");
        feed.WaitForAssertion(() => Assert.Equal(2, feed.FindAll("article.wk-chat[data-kind=run]").Count), Wait);
        feed.WaitForAssertion(() => Assert.Contains("exit 0", feed.Find("article.wk-chat[data-kind=run]").TextContent), Wait);   // the newest, on top
    }

    // ── where it runs ──

    [Fact(DisplayName = "With Work in the item's worktree on it runs in the chat's sandbox at the worktree's inside path; else in the same chat's sandbox at the repository; unsandboxed, in PowerShell in the repository or the worktree")]
    public async Task ItRunsWhereTheItemsAgentWouldRun()
    {
        const int item = 5;
        string wt = SandboxLauncher.WorktreePath(sbx.Repo, item);
        async Task<(string File, string[] Args, string? Cwd, string Where)> Run(bool unsandboxed, bool worktree)
        {
            (ScriptedRunner runner, SandboxLauncher launcher) = Launcher(unsandboxed, worktree, sbx.Repo);
            string where = "";
            int exit = await launcher.RunCommandAsync(sbx.Repo, ItemSandboxes.Key(item), worktree ? item : null, "git status", _ => { }, w => where = w, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Equal(0, exit);
            return (runner.Streams.Last().File, runner.Streams.Last().Args, runner.Streams.Last().Cwd, where);
        }

        (string file, string[] args, string? cwd, string where) = await Run(unsandboxed: false, worktree: true);
        Assert.Equal(($"sbx exec -w {SandboxPaths.Inside(wt)} {ItemSandboxes.Name(sbx.Repo, item)} bash -lc git status", null), ($"{file} {string.Join(' ', args)}", cwd));
        Assert.Contains($"#wi{item}", where);
        Assert.True(Directory.Exists(wt));   // the worktree was made for it (EnsureItemAsync)

        (file, args, cwd, where) = await Run(unsandboxed: false, worktree: false);
        Assert.Equal(($"sbx exec -w {SandboxPaths.Inside(sbx.Repo)} {ItemSandboxes.Name(sbx.Repo, item)} bash -lc git status", null), ($"{file} {string.Join(' ', args)}", cwd));
        Assert.Contains("this chat's sandbox", where);
        Assert.DoesNotContain("worktree", where);

        (file, args, cwd, where) = await Run(unsandboxed: true, worktree: false);
        Assert.Equal(("powershell.exe -NoProfile -NonInteractive -Command git status", Path.GetFullPath(sbx.Repo).TrimEnd('\\')), ($"{file} {string.Join(' ', args)}", cwd));
        Assert.Contains("PowerShell on this computer", where);

        (file, args, cwd, where) = await Run(unsandboxed: true, worktree: true);
        Assert.Equal(("powershell.exe", wt), (file, cwd));
        Assert.Contains($"#wi{item}", where);
    }

    // ── the filters ──

    [Fact(DisplayName = "A run row is in the Commands pill and is the owner's: it shows under who: owner and goes with Commands off")]
    public async Task ARunRowIsInTheCommandsPill()
    {
        int item = repo.CreateItem("Item");
        (_, SandboxLauncher launcher) = Launcher();
        (ChatSession window, ChatSession fed, FakeAcpAgent agent, ChatSessions sessions) = Chats(launcher);
        await using ChatSession w = window; await using ChatSession f = fed; await using FakeAcpAgent a = agent;
        await using BunitContext ctx = NewContext(window, sessions);
        IRenderedComponent<Worklog> feed = await Feed(ctx, item);
        await PickByLetter(feed, "r");
        feed.WaitForElement(".wk-runbox input.wk-run-in", Wait);
        await RunLine(feed, "git log");
        feed.WaitForAssertion(() => Assert.Contains("exit 0", RunRowText(feed)), Wait);
        UiService ui = ctx.Services.GetRequiredService<UiService>();

        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = Me }));
        Assert.Equal(["run"], ChatKinds(feed));   // by the owner

        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter with { Who = "all", Commands = false }));
        Assert.Empty(ChatKinds(feed));

        await feed.InvokeAsync(() => ui.FilterWorklog(ui.WorklogFilter.ShowAllKinds().Click("Commands")));   // only Commands on
        Assert.Equal(["run"], ChatKinds(feed));
    }
}
