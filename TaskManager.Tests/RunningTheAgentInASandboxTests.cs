using System.ComponentModel;
using System.Text.Json.Nodes;
using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using TaskManager.AppState;
using TaskManager.Components.Chat;
using TaskManager.Agents;
using TaskManager.Agents.Acp;
using TaskManager.Agents.Sandbox;
using Microsoft.Extensions.Logging;
using TaskManager.Helpers;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>#wi247 C2: the sandbox launcher, against a fake sbx that records each command line (no Docker here; the real sbx check is the chunk's black-box step).</summary>
public class RunningTheAgentInASandboxTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly string root = Path.Combine(Path.GetTempPath(), "rtm-sandbox-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string repo, home, settingsFile;
    private readonly FakeSbx sbx = new();

    public RunningTheAgentInASandboxTests()
    {
        repo = Path.Combine(root, "My Repo");
        home = Path.Combine(root, "home");
        settingsFile = Path.Combine(home, "chat-settings.json");
        Directory.CreateDirectory(Path.Combine(repo, "openspec"));
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        File.WriteAllText(Path.Combine(repo, "openspec", "config.yaml"), "schema: spec-driven\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }

    private SandboxLauncher Launcher() => new(sbx, () => ChatSettings.Load(settingsFile), home, r => Path.Combine(r, "local", "task-tracking"));

    // #wi217 1.9: the identity is git config in the sandbox (env vars would beat a later config), set from the model the chat settings saved, corrected when the session shows another.
    [Fact(DisplayName = "The sandbox's git identity at start is the model saved in the chat settings, set by git config and not by the environment")]
    public async Task IdentityFromTheSavedModel()
    {
        new ChatSettings { Model = "Opus 5.5" }.Save(settingsFile);
        await using ChatSession chat = new(Launcher()) { SettingsPath = settingsFile };

        await chat.OpenAsync(repo).WaitAsync(Wait);

        string name = SandboxLauncher.SandboxName(repo);
        Assert.Contains($"sbx exec {name} -- git config --global user.name agent [Opus 5.5]", sbx.Calls);
        Assert.Contains($"sbx exec {name} -- git config --global user.email agent@noreply.invalid", sbx.Calls);
        Assert.DoesNotContain(sbx.Calls, c => c.Contains("agent [Claude]"));
        Assert.DoesNotContain("-e", Assert.Single(sbx.Started).Args);   // an env var would beat the config
    }

    [Fact(DisplayName = "A session that starts with another model than the chat knew sets the sandbox's git identity before the first prompt, and keeps the model")]
    public async Task IdentityFollowsTheSessionsModel()
    {
        sbx.ModelAtStart = "opus";   // the agent's choice is named "Opus"; the chat settings have no model yet
        await using ChatSession chat = new(Launcher()) { SettingsPath = settingsFile };

        await chat.OpenAsync(repo).WaitAsync(Wait);   // no prompt yet

        string user = $"sbx exec {SandboxLauncher.SandboxName(repo)} -- git config --global user.name ";
        IReadOnlyList<string> calls = sbx.Calls;
        int first = calls.ToList().IndexOf(user + "agent [Claude]"), then = calls.ToList().IndexOf(user + "agent [Opus]");
        Assert.True(first >= 0 && then > first, string.Join(" | ", calls));
        Assert.Contains(calls, c => c == user.Replace("user.name", "user.email") + "agent@noreply.invalid");
        Assert.Equal("Opus", ChatSettings.LoadFile(settingsFile).Model);   // the next start has it from the first commit
        Assert.Single(sbx.Started);   // in the sandbox the config is enough: no restart
    }

    [Fact(DisplayName = "The agent starts with sbx exec -i in the project's sandbox")]
    public async Task StartsWithSbxExec()
    {
        await using ChatSession chat = new(Launcher());

        await chat.SendAsync("hello", repo).WaitAsync(Wait);

        ChatSession.Turn turn = Assert.Single(chat.Turns);
        Assert.Null(turn.Error);
        Assert.Equal(string.Concat(FakeAcpAgent.ReplyChunks("hello")), turn.Reply);   // the reply came through the exec'd process
        string name = SandboxLauncher.SandboxName(repo);
        Assert.StartsWith("rtm-my-repo-", name);
        Assert.NotEqual(name, SandboxLauncher.SandboxName(Path.Combine(root, "other", "My Repo")));   // two repositories with one folder name never share a sandbox
        (string file, string[] args) = Assert.Single(sbx.Started);
        Assert.Equal("sbx", file);
        Assert.Equal(["exec", "-i", name, ChatSettings.DefaultCommand], WithoutEnv(args));
        Assert.Single(sbx.Calls, c => c.StartsWith($"sbx create --name {name} "));   // created on the first chat

        sbx.Exists = true;   // kept: the next chat only execs in it
        await using ChatSession again = new(Launcher());
        await again.SendAsync("again", repo).WaitAsync(Wait);
        Assert.Single(sbx.Calls, c => c.StartsWith("sbx create "));
        Assert.Equal(2, sbx.Started.Count);
    }

    [Fact(DisplayName = "openspec and the attachments folder are mounted empty and .git read-only")]
    public async Task BoardFoldersHidden()
    {
        await using IAgentConnection agent = await Launcher().StartAsync(repo, CancellationToken.None).WaitAsync(Wait);

        string[] create = Assert.Single(sbx.Commands, c => c[0] == "sbx" && c[1] == "create")[1..];
        string empty = Path.Combine(home, "sandbox", "empty");
        string inside = "/" + char.ToLowerInvariant(repo[0]) + repo[2..].Replace('\\', '/');
        Assert.Equal(["create", "--name", SandboxLauncher.SandboxName(repo), "-t", SandboxLauncher.TemplateTag, "--pull", "never", "--static-mcp", "none", "claude", repo,
            $"{empty}:{inside}/openspec:ro", $"{empty}:{inside}/local/task-tracking:ro", $"{Path.Combine(repo, ".git")}:ro"], create);
        Assert.True(Directory.Exists(empty));
        Assert.Empty(Directory.EnumerateFileSystemEntries(empty));   // what the agent sees in openspec/ and the attachments
        Assert.DoesNotContain(create, a => a.StartsWith(Path.Combine(repo, "openspec")));   // the board itself is never mounted a second time
    }

    [Fact(DisplayName = "Host paths map to /c/ inside and back")]
    public async Task PathsMap()
    {
        Assert.Equal("/c/Users/a/My Repo", SandboxPaths.Inside(@"C:\Users\a\My Repo\"));
        Assert.Equal("/d", SandboxPaths.Inside(@"D:\"));
        Assert.Equal(@"C:\Users\a\My Repo\src\x.cs", SandboxPaths.Host("/c/Users/a/My Repo/src/x.cs"));
        Assert.Equal("/home/agent/.claude", SandboxPaths.Host("/home/agent/.claude"));   // not a host path: left as it is
        Assert.Equal(@"C:\a\b", SandboxPaths.Host(SandboxPaths.Inside(@"C:\a\b")));

        // through the launcher: the session's cwd goes in as the inside path, tool calls come back with host paths
        await using IAgentConnection agent = await Launcher().StartAsync(repo, CancellationToken.None).WaitAsync(Wait);
        await agent.InitializeAsync(CancellationToken.None).WaitAsync(Wait);
        await agent.NewSessionAsync(repo, [], CancellationToken.None).WaitAsync(Wait);
        JsonObject newSession = sbx.Agent.Received.Single(m => (string?)m["method"] == "session/new");
        Assert.Equal(SandboxPaths.Inside(repo), (string?)newSession["params"]!["cwd"]);

        JsonObject toolCall = JsonNode.Parse("""
            {"sessionUpdate":"tool_call","toolCallId":"c1","title":"Edit","kind":"edit",
             "locations":[{"path":"/c/Users/a/r/src/x.cs","line":3}],
             "content":[{"type":"diff","path":"/c/Users/a/r/src/x.cs","oldText":"a","newText":"/c/ stays in text"}]}
            """)!.AsObject();
        SandboxPaths.ToHost(toolCall);
        Assert.Equal(@"C:\Users\a\r\src\x.cs", (string?)toolCall["locations"]![0]!["path"]);
        Assert.Equal(@"C:\Users\a\r\src\x.cs", (string?)toolCall["content"]![0]!["path"]);
        Assert.Equal("/c/ stays in text", (string?)toolCall["content"]![0]!["newText"]);
    }

    [Fact(DisplayName = "Without Docker the panel says so and nothing starts unsandboxed")]
    public async Task NoDockerNoFallback()
    {
        sbx.TemplateBuilt = false;
        sbx.DockerRunning = false;
        await using ChatSession chat = new(Launcher());

        await chat.SendAsync("hello", repo).WaitAsync(Wait);

        ChatSession.Turn turn = Assert.Single(chat.Turns);
        Assert.StartsWith("The sandbox is not available: Docker Desktop is not running", turn.Error);
        Assert.Empty(sbx.Started);   // no agent process at all: not in a sandbox, not on the host
        Assert.DoesNotContain(sbx.Calls, c => c.StartsWith("sbx create") || c.StartsWith("docker build"));

        // sbx missing says so too
        FakeSbx none = new() { Installed = false };
        await using ChatSession chat2 = new(new SandboxLauncher(none, () => ChatSettings.Load(settingsFile), home, r => Path.Combine(r, "local", "task-tracking")));
        await chat2.SendAsync("hello", repo).WaitAsync(Wait);
        Assert.Equal("The sandbox is not available: sbx is not installed.", chat2.Turns[0].Error);
        Assert.Empty(none.Started);

        // only the per-computer switch runs the agent on the host, and it is off by default
        Assert.False(ChatSettings.Load(settingsFile).Unsandboxed);
        new ChatSettings { AgentCommand = "pwsh -NoProfile -File \"C:\\x y\\fake.ps1\"", Unsandboxed = true }.Save(settingsFile);
        await using ChatSession chat3 = new(Launcher());
        await chat3.SendAsync("hello", repo).WaitAsync(Wait);
        Assert.Null(chat3.Turns[0].Error);
        (string file, string[] args) = Assert.Single(sbx.Started);
        Assert.Equal("pwsh", file);
        Assert.Equal(["-NoProfile", "-File", @"C:\x y\fake.ps1"], args);
    }

    [Fact(DisplayName = "The first chat says it is building the sandbox image, then starting the sandbox")]
    public async Task FirstChatSaysWhatItDoes()
    {
        sbx.TemplateBuilt = false;
        await using ChatSession chat = new(Launcher());
        List<string> said = [];
        chat.Changed += () =>
        {
            lock (said) if (chat.Turns.Count > 0 && chat.Turns[^1].Status is { } status && (said.Count == 0 || said[^1] != status)) said.Add(status);
        };

        await chat.SendAsync("hello", repo).WaitAsync(Wait);

        Assert.Equal(["Starting the sandbox", "Building the sandbox image (first time, a few minutes)", "Starting the sandbox"], said);
        Assert.Contains(sbx.Calls, c => c.StartsWith("docker build "));
        ChatSession.Turn turn = Assert.Single(chat.Turns);
        Assert.Null(turn.Status);   // the status line goes once the turn ends
        Assert.Null(turn.Error);
    }

    [Fact(DisplayName = "A start that failed says why, and Try again sends the same prompt")]
    public async Task TryAgainAfterFailedStart()
    {
        sbx.TemplateBuilt = false;
        sbx.DockerRunning = false;
        await using ChatSession chat = new(Launcher());
        await chat.SendAsync("hello sandbox", repo).WaitAsync(Wait);
        await using BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton<UiService>();
        Task? retried = null;
        IRenderedComponent<ChatStream> stream = ctx.Render<ChatStream>(p => p
            .Add(c => c.Turns, chat.Turns)
            .Add(c => c.OnRetry, EventCallback.Factory.Create<ChatSession.Turn>(this, t => { retried = chat.SendAsync(t.Prompt, repo); })));

        IElement error = stream.Find(".chat-error");
        Assert.Contains("Docker Desktop is not running", error.TextContent);
        sbx.DockerRunning = true;   // the owner starts Docker, then tries again
        await stream.InvokeAsync(() => error.QuerySelector("button")!.Click());

        Assert.NotNull(retried);
        await retried!.WaitAsync(Wait);
        Assert.Equal(["hello sandbox", "hello sandbox"], chat.Turns.Select(t => t.Prompt));
        Assert.Null(chat.Turns[1].Error);
        Assert.Equal(string.Concat(FakeAcpAgent.ReplyChunks("hello sandbox")), chat.Turns[1].Reply);
    }

    [Fact(DisplayName = "Auto-answer allows only file edits and commands inside the sandbox, never unsandboxed")]
    public async Task AutoAnswerOnlyInsideTheSandbox()
    {
        new ChatSettings().With(repo, new ProjectChatSettings { AutoAnswer = true }).Save(settingsFile);
        sbx.Exists = true;
        sbx.Script = "permission";
        foreach (string kind in new[] { "edit", "execute" })
        {   // inside the sandbox an edit or a command is allowed once, without asking
            sbx.PermissionKind = kind;
            await using ChatSession chat = new(Launcher()) { SettingsPath = settingsFile };
            await chat.SendAsync("go", repo).WaitAsync(Wait);
            JsonObject answer = await sbx.Agent.PermissionAnswer.Task.WaitAsync(Wait);
            Assert.Equal("allow", (string?)answer["result"]!["outcome"]!["optionId"]);   // the allow_once option
            PermissionPart shown = Assert.Single(chat.Turns[0].Parts.OfType<PermissionPart>());
            Assert.Equal("allow", shown.Answer);
            Assert.Equal(StopReason.EndTurn, chat.Turns[0].StopReason);
        }
        foreach (string? kind in new[] { "fetch", "delete", "other", null })
        {   // any other kind, or none, still asks
            sbx.PermissionKind = kind!;
            await using ChatSession chat = new(Launcher()) { SettingsPath = settingsFile };
            Task send = chat.SendAsync("go", repo);
            await ChatTurns.WaitingPermissionAsync(chat, Wait);
            Assert.False(sbx.Agent.PermissionAnswer.Task.IsCompleted);
            await chat.CancelAsync();
            await send.WaitAsync(Wait);
        }
        // unsandboxed it never applies, even with the setting on
        new ChatSettings { AgentCommand = "fake", Unsandboxed = true }.With(repo, new ProjectChatSettings { AutoAnswer = true }).Save(settingsFile);
        sbx.PermissionKind = "edit";
        await using (ChatSession chat = new(Launcher()) { SettingsPath = settingsFile })
        {
            Task send = chat.SendAsync("go", repo);
            await ChatTurns.WaitingPermissionAsync(chat, Wait);
            Assert.Equal("fake", sbx.Started[^1].File);   // it did start on the host
            Assert.False(sbx.Agent.PermissionAnswer.Task.IsCompleted);
            await chat.CancelAsync();
            await send.WaitAsync(Wait);
        }
        // and it is off by default
        Assert.False(new ChatSettings().For(repo).AutoAnswer);
    }

    [Fact(DisplayName = "A turn the agent refuses for login asks to log in to Claude in the project's sandbox")]
    public async Task AuthRequiredAsksForTheLogin()
    {
        sbx.Exists = true;
        sbx.Script = "auth";   // the adapter's authRequired (code -32000) answer to the prompt
        await using ChatSession chat = new(Launcher()) { SettingsPath = settingsFile };

        await chat.SendAsync("hello, are you working?", repo).WaitAsync(Wait);

        ChatSession.Turn turn = Assert.Single(chat.Turns);
        Assert.Equal("Log in to Claude in the sandbox, then try again.", turn.Error);
        Assert.True(turn.CanLogIn);
        // the Log in button runs the same terminal as the Settings one: the login of this project's own sandbox
        Assert.Equal(("cmd.exe", "/k sbx exec -it " + SandboxLauncher.SandboxName(repo) + " claude auth login"), (SandboxLauncher.LoginCommand(repo).File, string.Join(' ', SandboxLauncher.LoginCommand(repo).Args)));

        // any other failure keeps its own line and no login
        sbx.Script = "die";
        await using ChatSession other = new(Launcher()) { SettingsPath = settingsFile };
        await other.SendAsync("hello", repo).WaitAsync(Wait);
        Assert.StartsWith("The agent stopped:", other.Turns[0].Error);
        Assert.False(other.Turns[0].CanLogIn);
    }

    [Fact(DisplayName = "Unsandboxed, a refused login says to log in on this computer and offers no button")]
    public async Task AuthRequiredUnsandboxed()
    {
        new ChatSettings { AgentCommand = "fake", Unsandboxed = true }.Save(settingsFile);
        sbx.Script = "auth";
        await using ChatSession chat = new(Launcher()) { SettingsPath = settingsFile };

        await chat.SendAsync("hello", repo).WaitAsync(Wait);

        ChatSession.Turn turn = Assert.Single(chat.Turns);
        Assert.Equal("fake", sbx.Started[^1].File);   // it ran on the host: there is no sandbox to log in to
        Assert.Equal("Log in to Claude on this computer (run claude auth login in a terminal), then try again.", turn.Error);
        Assert.False(turn.CanLogIn);
    }

    [Fact(DisplayName = "A repository file is linked by the path the sandbox sees")]
    public async Task LinkedFileByInsidePath()
    {
        sbx.Exists = true;
        string file = Path.Combine(repo, "src", "x.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "class X { }");
        await using ChatSession chat = new(Launcher());

        await chat.SendAsync("read this", repo, [PromptAttachment.FromFile(file)]).WaitAsync(Wait);

        Assert.Null(chat.Turns[0].Error);
        JsonNode link = sbx.Agent.Received.Single(m => (string?)m["method"] == "session/prompt")["params"]!["prompt"]![1]!;
        Assert.Equal("resource_link", (string?)link["type"]);
        Assert.Equal("file://" + SandboxPaths.Inside(file).Replace(" ", "%20"), (string?)link["uri"]);
        Assert.StartsWith("file:///c/", (string?)link["uri"]);
    }

    [Fact(DisplayName = "Log in, Remove and Rebuild act on the project's own sandbox only")]
    public async Task OwnerActionsOnTheProjectsSandbox()
    {
        string name = SandboxLauncher.SandboxName(repo);
        SandboxLauncher launcher = Launcher();
        sbx.Exists = true;

        // the state readout only reads
        SandboxState state = await launcher.StateAsync(repo, CancellationToken.None).WaitAsync(Wait);
        Assert.Equal((name, true, true), (state.Name, state.Exists, state.ImageBuilt));
        Assert.All(sbx.Calls, c => Assert.Matches(@"^sbx (inspect|template ls)", c));

        // Log in: a visible terminal running the login inside this project's sandbox
        (string file, string[] args) = SandboxLauncher.LoginCommand(repo);
        Assert.Equal(("cmd.exe", "/k sbx exec -it " + name + " claude auth login"), (file, string.Join(' ', args)));

        sbx.Commands.Clear();
        Assert.True((await launcher.RemoveAsync(repo, CancellationToken.None).WaitAsync(Wait)).Success);
        Assert.Equal([$"sbx rm --force {name}"], sbx.Calls);

        sbx.Commands.Clear();
        sbx.Exists = false;   // removed: a rebuild makes it again from the template
        Assert.True((await launcher.RebuildAsync(repo, CancellationToken.None).WaitAsync(Wait)).Success);
        Assert.Equal($"sbx rm --force {name}", sbx.Calls.First());
        Assert.Contains(sbx.Calls, c => c.StartsWith($"sbx create --name {name} "));
        Assert.All(sbx.Calls.Where(c => c.StartsWith("sbx rm") || c.StartsWith("sbx create") || c.StartsWith("sbx exec")), c => Assert.Contains(name, c));
    }

    private BunitContext SettingsContext(SandboxLauncher launcher, LoginTerminal terminal)
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(new UiService { ToastLifetime = Timeout.InfiniteTimeSpan });
        ctx.Services.AddSingleton(new ChatSession(launcher) { SettingsPath = settingsFile });
        ctx.Services.AddSingleton<IAgentLauncher>(launcher);
        ctx.Services.AddSingleton(terminal);
        return ctx;
    }

    [Fact(DisplayName = "Log in creates the project's sandbox first when there is none, then opens the terminal")]
    public async Task LogInCreatesTheSandboxFirst()
    {
        string name = SandboxLauncher.SandboxName(repo);
        List<string> opened = [];
        string[] callsWhenOpened = [];
        LoginTerminal terminal = r => { opened.Add(r); callsWhenOpened = [.. sbx.Calls]; };
        sbx.Exists = false;
        sbx.TemplateBuilt = false;
        await using BunitContext ctx = SettingsContext(Launcher(), terminal);
        IRenderedComponent<ChatSettingsForm> popover = ctx.Render<ChatSettingsForm>(p => p.Add(c => c.Root, repo));
        await popover.InvokeAsync(() => popover.FindAll("button.chat-set-btn").First(b => b.TextContent.Trim() == "Check").Click());
        Assert.Contains("There is no sandbox", popover.Find("[role=status]").TextContent);

        await popover.InvokeAsync(() => popover.FindAll("button.chat-set-btn").First(b => b.TextContent.Trim() == "Log in").Click());

        popover.WaitForAssertion(() => Assert.Equal([repo], opened), Wait);   // the terminal of this project, opened once (the create runs in the background first)
        Assert.Contains(callsWhenOpened, c => c.StartsWith($"sbx create --name {name} "));   // the sandbox existed by then
        Assert.Contains(callsWhenOpened, c => c.StartsWith("docker build"));                  // the image too: nothing was left for the terminal to wait on
        Assert.DoesNotContain(callsWhenOpened, c => c.StartsWith("sbx exec -it"));            // the login itself is the terminal's, not run by the app
        Assert.Equal(1, callsWhenOpened.Count(c => c.StartsWith("sbx create ")));
        popover.WaitForAssertion(() => Assert.All(popover.FindAll("button.chat-set-btn"), b => Assert.False(b.HasAttribute("disabled"))), Wait);   // the buttons are back

        // a sandbox that is already there is not made again
        sbx.Exists = true;
        sbx.Commands.Clear();
        await popover.InvokeAsync(() => popover.FindAll("button.chat-set-btn").First(b => b.TextContent.Trim() == "Log in").Click());
        popover.WaitForAssertion(() => Assert.Equal(2, opened.Count), Wait);
        Assert.DoesNotContain(sbx.Calls, c => c.StartsWith("sbx create ") || c.StartsWith("docker build"));
    }

    [Fact(DisplayName = "Log in opens nothing and says why when the sandbox cannot be made")]
    public async Task LogInThatCannotCreateOpensNothing()
    {
        int opened = 0;
        sbx.TemplateBuilt = false;
        sbx.DockerRunning = false;
        await using BunitContext ctx = SettingsContext(Launcher(), _ => opened++);
        IRenderedComponent<ChatSettingsForm> popover = ctx.Render<ChatSettingsForm>(p => p.Add(c => c.Root, repo));

        await popover.InvokeAsync(() => popover.FindAll("button.chat-set-btn").First(b => b.TextContent.Trim() == "Log in").Click());

        popover.WaitForAssertion(() => Assert.StartsWith("The sandbox is not available: Docker Desktop is not running", popover.Find("[role=status]").TextContent), Wait);   // in the status line
        Assert.Equal(0, opened);
        Assert.DoesNotContain(sbx.Calls, c => c.StartsWith("sbx create"));
        popover.WaitForAssertion(() => Assert.All(popover.FindAll("button.chat-set-btn"), b => Assert.False(b.HasAttribute("disabled"))), Wait);   // the buttons come back once the action has ended (drawn after the status line)

        // the refused turn's own Log in button goes the same way
        string? why = await Launcher().LogInAsync(repo, _ => opened++, null, CancellationToken.None).WaitAsync(Wait);
        Assert.StartsWith("The sandbox is not available: Docker Desktop is not running", why);
        Assert.Equal(0, opened);
    }

    private async Task WaitFor(Func<bool> done) { for (int i = 0; i < 200 && !done(); i++) await Task.Delay(25); Assert.True(done()); }

    [Fact(DisplayName = "A project that opens gets its sandbox created once in the background, and joiners wait for that one")]
    public async Task OpeningAProjectCreatesItsSandboxOnce()
    {
        string name = SandboxLauncher.SandboxName(repo);
        SandboxLauncher launcher = Launcher();
        Assert.Null(launcher.StatusOf(repo));   // nothing yet
        sbx.Hold = new TaskCompletionSource();   // the create waits, as a build does

        Task first = launcher.Keep(repo);
        await WaitFor(() => sbx.Calls.Any(c => c.StartsWith("sbx create ")));
        Assert.Equal(new SandboxStatus(SandboxPhase.Working, SandboxLauncher.Starting), launcher.StatusOf(repo));
        Task second = launcher.Keep(repo);   // the same project again (a second window, a second change): it joins
        await using ChatSession chat = new(launcher);
        Task sent = chat.SendAsync("hello", repo);   // the first chat joins too
        await Task.Delay(300);
        Assert.Single(sbx.Calls, c => c.StartsWith("sbx create "));

        sbx.Hold.SetResult();
        await Task.WhenAll(first, second, sent).WaitAsync(Wait);

        Assert.Single(sbx.Calls, c => c.StartsWith("sbx create "));   // one create in all
        Assert.Equal(new SandboxStatus(SandboxPhase.Ready, "Sandbox ready"), launcher.StatusOf(repo));
        Assert.Null(chat.Turns.Single().Error);
        Assert.Equal(["exec", "-i", name, ChatSettings.DefaultCommand], WithoutEnv(sbx.Started.Single().Args));
    }

    [Fact(DisplayName = "A sandbox that exists is started when the project opens, and not created again")]
    public async Task OpeningAProjectStartsAStoppedSandbox()
    {
        string name = SandboxLauncher.SandboxName(repo);
        sbx.Exists = true;   // stopped: sbx exec starts it

        await Launcher().Keep(repo).WaitAsync(Wait);

        Assert.Contains($"sbx exec {name} true", sbx.Calls);
        Assert.DoesNotContain(sbx.Calls, c => c.StartsWith("sbx create ") || c.StartsWith("docker "));
        Assert.Empty(sbx.Started);   // no agent: only the sandbox is made ready
    }

    [Fact(DisplayName = "A project that runs unsandboxed gets no sandbox")]
    public async Task UnsandboxedProjectRunsNothing()
    {
        Directory.CreateDirectory(home);
        File.WriteAllText(settingsFile, "{\"unsandboxed\": true}");
        SandboxLauncher launcher = Launcher();

        await launcher.Keep(repo).WaitAsync(Wait);

        Assert.Empty(sbx.Calls);
        Assert.Null(launcher.StatusOf(repo));
    }

    [Fact(DisplayName = "A sandbox that cannot be made is a status and one warning, never an exception")]
    public async Task FailedEnsureIsAStatusAndAWarning()
    {
        sbx.TemplateBuilt = false;
        sbx.DockerRunning = false;
        SandboxLauncher launcher = Launcher();
        using LoggerFactory factory = new([new CaptureLog(warnings)]);
        AppLog.Use(factory);
        int changes = 0;
        launcher.StatusChanged += () => changes++;

        await launcher.Keep(repo).WaitAsync(Wait);   // returns normally

        SandboxStatus status = launcher.StatusOf(repo)!;
        Assert.Equal(SandboxPhase.Problem, status.Phase);
        Assert.StartsWith("The sandbox is not available: Docker Desktop is not running", status.Text);
        Assert.StartsWith("The sandbox is not available: Docker Desktop is not running", status.Line);
        Assert.True(changes >= 2);   // starting, then the problem
        Assert.Single(warnings);
        Assert.DoesNotContain(sbx.Calls, c => c.StartsWith("sbx create"));

        // a later ask tries again: the problem is not kept for good
        sbx.DockerRunning = true;
        await launcher.Keep(repo).WaitAsync(Wait);
        Assert.Equal(SandboxPhase.Ready, launcher.StatusOf(repo)!.Phase);
    }

    [Fact(DisplayName = "The git setup after create runs from / and a setup that failed leaves no half-made sandbox")]
    public async Task SetupRunsFromRootAndAFailedOneIsRemoved()
    {
        string name = SandboxLauncher.SandboxName(repo);
        SandboxLauncher launcher = Launcher();
        sbx.FailSetup = true;

        await launcher.Keep(repo).WaitAsync(Wait);

        Assert.Equal(SandboxPhase.Problem, launcher.StatusOf(repo)!.Phase);
        Assert.StartsWith("The sandbox is not available: sbx exec failed: fatal: not a git repository", launcher.StatusOf(repo)!.Text);
        Assert.Contains($"sbx rm --force {name}", sbx.Calls);   // not left behind for the next ensure to take as complete
        Assert.False(sbx.Exists);
        Assert.All(sbx.Calls.Where(c => c.Contains("config --system")), c => Assert.StartsWith($"sbx exec -u root -w / {name} git config --system", c));   // no repository needed

        sbx.FailSetup = false;   // the next ensure makes it whole
        sbx.Commands.Clear();
        await launcher.Keep(repo).WaitAsync(Wait);
        Assert.Equal(SandboxPhase.Ready, launcher.StatusOf(repo)!.Phase);
        Assert.Single(sbx.Calls, c => c.StartsWith("sbx create "));
        Assert.Equal(2, sbx.Calls.Count(c => c.Contains("config --system")));
    }

    [Fact(DisplayName = "A call to sbx that does not end is said as the sandbox not being available")]
    public async Task ATimedOutCallIsSaidInTheSameWords()
    {
        sbx.TimeOutLs = true;
        SandboxLauncher launcher = Launcher();

        await launcher.Keep(repo).WaitAsync(Wait);

        Assert.Equal(new SandboxStatus(SandboxPhase.Problem, "The sandbox is not available: sbx ls did not finish within 30 seconds."), launcher.StatusOf(repo));
    }

    [Fact(DisplayName = "A message sent is logged with its size and project, not its text")]
    public async Task SendingIsLoggedWithoutTheText()
    {
        sbx.Exists = true;
        using LoggerFactory factory = new([new CaptureLog(warnings, LogLevel.Information)]);
        AppLog.Use(factory);
        await using ChatSession chat = new(Launcher());

        await chat.SendAsync("a secret prompt", repo).WaitAsync(Wait);

        Assert.Contains(warnings, l => l.StartsWith("Sending a message (15 characters, 0 attachments)") && l.EndsWith(repo));
        Assert.Contains(warnings, l => l.Contains($"The sandbox {SandboxLauncher.SandboxName(repo)} is running"));
        Assert.DoesNotContain(warnings, l => l.Contains("secret"));
    }

    [Fact(DisplayName = "A sandbox that was ready is looked at again when the window or the panel wakes, at most once a minute")]
    public async Task ReadyDoesNotGoStale()
    {
        string name = SandboxLauncher.SandboxName(repo);
        ManualTime time = new();
        SandboxLauncher launcher = new(sbx, () => ChatSettings.Load(settingsFile), home, r => Path.Combine(r, "local", "task-tracking"), time);
        await launcher.Keep(repo).WaitAsync(Wait);
        Assert.Equal(SandboxPhase.Ready, launcher.StatusOf(repo)!.Phase);
        sbx.Commands.Clear();

        launcher.Recheck(repo);   // a few seconds later: nothing asked
        await Task.Delay(200);
        Assert.Empty(sbx.Calls);

        time.Now += TimeSpan.FromSeconds(61);   // sbx stopped the idle sandbox meanwhile: exec starts it again
        launcher.Recheck(repo);
        await WaitFor(() => sbx.Calls.Contains($"sbx exec {name} true"));
        Assert.Equal(SandboxPhase.Ready, launcher.StatusOf(repo)!.Phase);   // never flickers to "starting" for a recheck
        launcher.Recheck(repo);
        await Task.Delay(200);
        Assert.Single(sbx.Calls, c => c == $"sbx exec {name} true");   // once a minute

        time.Now += TimeSpan.FromSeconds(61);   // sbx went away: "ready" is not left standing
        sbx.Installed = false;
        launcher.Recheck(repo);
        await WaitFor(() => launcher.StatusOf(repo)!.Phase == SandboxPhase.Problem);
        Assert.Equal("The sandbox is not available: sbx is not installed.", launcher.StatusOf(repo)!.Text);
    }

    [Fact(DisplayName = "A recheck that finds the sandbox as it was says nothing in the log; a change is logged once, and the window never waits for it")]
    public async Task ARecheckLogsOnlyAChange()
    {
        string name = SandboxLauncher.SandboxName(repo);
        using LoggerFactory factory = new([new CaptureLog(warnings, LogLevel.Information)]);
        AppLog.Use(factory);
        ManualTime time = new();
        SandboxLauncher launcher = new(sbx, () => ChatSettings.Load(settingsFile), home, r => Path.Combine(r, "local", "task-tracking"), time);
        int Running() => warnings.Count(l => l.Contains($"The sandbox {name} is running"));
        await launcher.Keep(repo).WaitAsync(Wait);
        Assert.Equal(1, Running());

        for (int minute = 0; minute < 3; minute++)   // the window gets focus every minute (08:37, 08:39, 08:46 … in the owner's log)
        {
            sbx.Commands.Clear();
            time.Now += TimeSpan.FromSeconds(61);
            sbx.Hold = new TaskCompletionSource();   // sbx is slow to answer
            System.Diagnostics.Stopwatch took = System.Diagnostics.Stopwatch.StartNew();
            launcher.Recheck(repo);
            Assert.True(took.ElapsedMilliseconds < 100, $"Recheck held its caller for {took.ElapsedMilliseconds} ms");
            sbx.Hold.SetResult();
            await WaitFor(() => sbx.Calls.Contains($"sbx exec {name} true"));
            await WaitFor(() => launcher.StatusOf(repo)!.Phase == SandboxPhase.Ready);
        }
        await Task.Delay(100);
        Assert.Equal(1, Running());   // still running: nothing new to say

        time.Now += TimeSpan.FromSeconds(61);
        sbx.Installed = false;
        launcher.Recheck(repo);
        await WaitFor(() => launcher.StatusOf(repo)!.Phase == SandboxPhase.Problem);
        sbx.Installed = true;
        time.Now += TimeSpan.FromSeconds(61);
        launcher.Recheck(repo);
        await WaitFor(() => launcher.StatusOf(repo)!.Phase == SandboxPhase.Ready);
        await WaitFor(() => Running() == 2);   // back after a problem: said once
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly List<string> warnings = [];

    private sealed class CaptureLog(List<string> into, LogLevel least = LogLevel.Warning) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string category) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) { if (level >= least) into.Add(format(state, error)); }
        public void Dispose() { }
    }

    [Fact(DisplayName = "The chat panel says where the sandbox is: starting, ready, or why not")]
    public async Task ThePanelSaysWhereTheSandboxIs()
    {
        SandboxLauncher launcher = Launcher();
        sbx.Hold = new TaskCompletionSource();
        await using BunitContext ctx = SettingsContext(launcher, _ => { });
        IRenderedComponent<ChatBottomBar> bar = ctx.Render<ChatBottomBar>(p => p.Add(c => c.Root, repo));
        Assert.Empty(bar.FindAll(".chat-sandbox"));   // nothing started yet

        Task kept = launcher.Keep(repo);
        bar.WaitForAssertion(() => Assert.Equal(SandboxLauncher.Starting + "…", bar.Find(".chat-sandbox").TextContent.Trim()), Wait);
        sbx.Hold.SetResult();
        await kept.WaitAsync(Wait);
        bar.WaitForAssertion(() => Assert.Equal("Sandbox ready", bar.Find(".chat-sandbox").TextContent.Trim()), Wait);

        // Settings' status line is the same state
        IRenderedComponent<ChatSettingsForm> settings = ctx.Render<ChatSettingsForm>(p => p.Add(c => c.Root, repo));   // #wi255 1.16: the Settings page's form
        Assert.Equal("Sandbox ready", settings.Find(".chat-settings [role=status]").TextContent.Trim());

        // a sandbox that cannot be made says why, in the alert style
        sbx.DockerRunning = false;
        sbx.TemplateBuilt = false;
        sbx.Exists = false;
        await launcher.Keep(repo).WaitAsync(Wait);
        bar.WaitForAssertion(() => Assert.StartsWith("The sandbox is not available: Docker Desktop is not running", bar.Find(".chat-sandbox.problem").TextContent), Wait);
    }

    [Fact(DisplayName = "Switching project closes the session opened ahead and starts that project's own chat; closing the chat ends its agent")]
    public async Task SwitchingProjectClosesTheUnusedSession()
    {
        string other = Path.Combine(root, "Other");
        Directory.CreateDirectory(other);
        await using ChatSession chat = new(Launcher());

        await chat.OpenAsync(repo).WaitAsync(Wait);
        FakeAcpAgent first = sbx.Agent;
        Assert.Single(sbx.Started);
        Assert.NotEmpty(chat.ConfigOptions);
        await chat.OpenAsync(repo).WaitAsync(Wait);   // the same project again: nothing more
        Assert.Single(sbx.Started);

        await chat.OpenAsync(other).WaitAsync(Wait);   // another project became the active one
        await WaitFor(() => first.Closed);   // the unused session's agent ended
        Assert.Equal(2, sbx.Started.Count);
        Assert.Equal(["exec", "-i", SandboxLauncher.SandboxName(other), ChatSettings.DefaultCommand], WithoutEnv(sbx.Started[1].Args));
        FakeAcpAgent second = sbx.Agent;

        await chat.SendAsync("hello", other).WaitAsync(Wait);   // the first prompt uses it: no third agent
        Assert.Null(chat.Turns[0].Error);
        Assert.Equal(2, sbx.Started.Count);
        Assert.Single(second.Received, m => (string?)m["method"] == "session/new");
        Assert.Equal(other, chat.Project);

        // back to the first project: the chat belongs to Other, so My Repo gets a new, empty chat on its own session; Other's agent ends
        Assert.False(chat.BelongsTo(repo));
        await chat.OpenAsync(repo).WaitAsync(Wait);
        await WaitFor(() => second.Closed);
        Assert.Empty(chat.Turns);
        Assert.Equal(repo, chat.Project);
        FakeAcpAgent third = sbx.Agent;
        Assert.Equal(3, sbx.Started.Count);
        Assert.Equal(SandboxPaths.Inside(repo), (string?)third.Received.Single(m => (string?)m["method"] == "session/new")["params"]!["cwd"]);

        // a prompt for a project the chat is not about never reaches the chat's session: it starts that project's chat
        await chat.SendAsync("for other", other).WaitAsync(Wait);
        await WaitFor(() => third.Closed);
        Assert.DoesNotContain(third.Received, m => (string?)m["method"] == "session/prompt");
        Assert.Equal(["for other"], chat.Turns.Select(t => t.Prompt));
        Assert.Equal(SandboxPaths.Inside(other), (string?)sbx.Agent.Received.Single(m => (string?)m["method"] == "session/new")["params"]!["cwd"]);

        FakeAcpAgent last = sbx.Agent;
        await chat.DisposeAsync();   // the app closes: the agent process ends
        await WaitFor(() => last.Closed);
    }

    [Fact(DisplayName = "A turn running when the owner starts a new chat is cancelled and kept in its own project's chat file")]
    public async Task NewChatCancelsTheRunningTurn()
    {
        string other = Path.Combine(root, "Other");
        Directory.CreateDirectory(other);
        sbx.Script = "permission";   // the turn waits on a permission: it is still running when the project changes
        ChatStore store = new(new BoardStorageSettings(Path.Combine(root, "data"), StorageProviders.Builtin)) { Secrets = () => [] };
        await using ChatSession chat = new(Launcher(), store: store);

        Task turn = chat.SendAsync("edit the readme", repo);
        await WaitFor(() => sbx.Started.Count == 1);   // the agent is the one this turn started
        await sbx.Agent.PermissionAsked.Task.WaitAsync(Wait);
        FakeAcpAgent first = sbx.Agent;
        Assert.True(chat.Running);

        await chat.NewChatAsync().WaitAsync(Wait);   // the owner's New chat (the overlay), then another project chosen

        await turn.WaitAsync(Wait);
        Assert.Contains(first.Received, m => (string?)m["method"] == "session/cancel");   // cancelled cleanly, not cut off
        await WaitFor(() => first.Closed);
        Assert.Empty(chat.Turns);
        Assert.Null(chat.Project);
        ChatSummary kept = Assert.Single(store.List(repo));   // the old project's record: its prompt and how it ended
        Assert.Equal("edit the readme", kept.FirstPrompt);
        Assert.Contains(store.Load(repo, kept.Id)!.Lines, l => l.Kind == "end" && (string?)l.Json["stopReason"] == "cancelled");

        sbx.Script = "reply";
        await chat.OpenAsync(other).WaitAsync(Wait);   // the new project's session, opened ahead
        Assert.Equal(other, chat.Project);
        await chat.SendAsync("hello", other).WaitAsync(Wait);
        Assert.Null(chat.Turns.Single().Error);
        Assert.DoesNotContain(store.List(repo), c => c.Id != kept.Id);   // nothing of the new chat went to the old project's file
        Assert.Single(store.List(other));
    }

    [Fact(DisplayName = "A missing agent command is said plainly with where to change it, in the bar's line and in a failed turn")]
    public async Task MissingAgentCommandSaidPlainly()
    {
        sbx.Missing.Add("no-such-agent");
        foreach (bool unsandboxed in new[] { false, true })
        {
            new ChatSettings { AgentCommand = "no-such-agent --flag", Unsandboxed = unsandboxed }.Save(settingsFile);
            string expected = $"The agent command 'no-such-agent' was not found {(unsandboxed ? "on this computer" : "in the project's sandbox")}. Check Settings → Connection → Agent command.";
            await using ChatSession chat = new(Launcher()) { SettingsPath = settingsFile };

            await chat.OpenAsync(repo).WaitAsync(Wait);
            Assert.True(chat.AgentFailed);
            Assert.Equal(expected, chat.AgentLine);

            await chat.SendAsync("hello", repo).WaitAsync(Wait);
            Assert.Equal(expected, chat.Turns[0].Error);
            Assert.DoesNotContain("An error occurred", chat.Turns[0].Error);
        }
    }

    [Fact(DisplayName = "The sandboxed agent is told the hidden folders show as deleted in git and to leave them to the board tools")]
    public async Task HiddenFoldersExplained()
    {
        static async Task<JsonObject> Session(SandboxLauncher launcher, string repo, FakeSbx sbx, bool load = false)
        {
            IAgentConnection agent = await launcher.StartAsync(repo, CancellationToken.None).WaitAsync(Wait);
            sbx.Agent.LoadSession = load;
            sbx.Agent.KnownSessions.Add("s1");   // #wi263: the fake answers -32002 for a session it does not have
            await agent.InitializeAsync(CancellationToken.None).WaitAsync(Wait);
            if (load) await agent.LoadSessionAsync("s1", repo, [], CancellationToken.None).WaitAsync(Wait);
            else await agent.NewSessionAsync(repo, [], CancellationToken.None).WaitAsync(Wait);
            JsonObject sent = sbx.Agent.Received.Single(m => (string?)m["method"] == (load ? "session/load" : "session/new"))["params"]!.AsObject();
            await agent.DisposeAsync();
            return sent;
        }

        // new and loaded sessions alike: an append to the agent's system prompt naming this project's hidden folders
        foreach (bool load in new[] { false, true })
        {
            JsonNode prompt = (await Session(Launcher(), repo, sbx, load))["systemPrompt"]!;
            Assert.Equal("append", (string?)prompt["mode"]);
            string text = (string)prompt["content"]![0]!["text"]!;
            Assert.Equal("text", (string?)prompt["content"]![0]!["type"]);
            Assert.Contains("`openspec/` and `local/task-tracking/`", text);
            Assert.Contains("deleted", text);
            Assert.Contains("not real", text);
            Assert.Contains("never restore, stage or commit them", text);
            Assert.Contains("repo-tasks", text);   // the board's tools
        }

        // an attachments folder outside the repository is not in the work tree: only openspec/ is named
        SandboxLauncher outside = new(sbx, () => ChatSettings.Load(settingsFile), home, _ => Path.Combine(root, "attachments"));
        string only = (string)(await Session(outside, repo, sbx))["systemPrompt"]!["content"]![0]!["text"]!;
        Assert.Contains("`openspec/` ", only);
        Assert.DoesNotContain("task-tracking", only);
        Assert.DoesNotContain("attachments", only);

        // an agent that does not advertise sessionCapabilities.systemPrompt gets no such field
        sbx.SystemPrompt = false;
        Assert.False((await Session(Launcher(), repo, sbx)).ContainsKey("systemPrompt"));
        sbx.SystemPrompt = true;

        // unsandboxed, the agent sees the real folders: nothing to explain
        new ChatSettings { AgentCommand = "fake", Unsandboxed = true }.Save(settingsFile);
        Assert.False((await Session(Launcher(), repo, sbx)).ContainsKey("systemPrompt"));
    }

    /// <summary>An sbx exec command line without its -e flags (#wi217: the agent's commit identity, checked in AgentsWorkInsideItemsTests).</summary>
    private static string[] WithoutEnv(string[] args) => [.. args.Where((a, i) => a != "-e" && (i == 0 || args[i - 1] != "-e"))];

    /// <summary>Records every command line; answers sbx and docker like an installed, signed-in sbx; the agent it starts is the in-memory fake.</summary>
    private sealed class FakeSbx : ISandboxRunner
    {
        public bool Installed = true, Exists, TemplateBuilt = true, DockerRunning = true;
        /// <summary>While set, <c>sbx create</c> waits for it (a slow create or image build).</summary>
        public TaskCompletionSource? Hold;
        /// <summary>The script and the permission kind of the agents it starts.</summary>
        public string Script = "reply", PermissionKind = "edit";
        /// <summary>Whether the agents it starts advertise sessionCapabilities.systemPrompt, as the pinned claude-agent-acp does.</summary>
        public bool SystemPrompt = true;
        /// <summary>The model choice the agents it starts begin with (the fake's own default: "default").</summary>
        public string ModelAtStart = "default";
        /// <summary>The agent the last <see cref="Start"/> connected to.</summary>
        public FakeAcpAgent Agent { get; private set; } = new();
        public List<string[]> Commands { get; } = [];
        /// <summary>The command lines so far, read under the lock the runner writes them with (a sandbox ensure may be running in the background).</summary>
        public IReadOnlyList<string> Calls { get { lock (Commands) return [.. Commands.Select(c => string.Join(' ', c))]; } }
        public List<(string File, string[] Args)> Started { get; } = [];

        /// <summary>The post-create git setup fails (a worktree's git); a call that never ends (its timeout).</summary>
        public bool FailSetup, TimeOutLs;
        /// <summary>Agent commands that do not exist: on the host Start throws as Process.Start does; in the sandbox the exec'd process ends with sbx's line.</summary>
        public HashSet<string> Missing { get; } = [];

        public async Task<(int Exit, string Output)> RunAsync(string file, IReadOnlyList<string> args, CancellationToken ct, TimeSpan? timeout = null)
        {
            if (file == "sbx" && !Installed) throw new Win32Exception(2, "The system cannot find the file specified.");
            lock (Commands) Commands.Add([file, .. args]);
            if (file == "sbx" && args[0] == "ls" && TimeOutLs) throw new TimeoutException("sbx did not end");
            (int, string) answer = (file, args[0]) switch
            {
                ("sbx", "exec") when FailSetup && args.Contains("config") => (1, "fatal: not a git repository: .git/worktrees/x"),
                ("sbx", "rm") => Remove(),
                ("sbx", "inspect") => Exists ? (0, "{}") : (1, "sandbox not found"),
                ("sbx", "template") => (0, TemplateBuilt ? $"docker.io/library/{SandboxLauncher.TemplateTag.Replace(':', ' ')}  abc  claude  1d" : "REPOSITORY TAG"),
                ("docker", "info") => DockerRunning ? (0, "29") : (1, "error during connect: the docker daemon is not running"),
                _ => (0, ""),
            };
            if (file == "sbx" && args[0] == "create")
            {
                if (Hold is { } hold) await hold.Task;
                Exists = true;
            }
            return answer;
        }

        private (int, string) Remove() { Exists = false; return (0, ""); }

        public IAgentConnection Start(string file, IReadOnlyList<string> args, string cwd, IReadOnlyDictionary<string, string>? env = null)
        {
            if (Missing.Contains(file)) throw new Win32Exception(2, "An error occurred trying to start process '" + file + "'. The system cannot find the file specified.");   // as Process.Start says it
            lock (Started) Started.Add((file, [.. args]));
            Agent = new FakeAcpAgent(Script) { PermissionKind = PermissionKind, SystemPrompt = SystemPrompt, Model = ModelAtStart };   // one process per chat
            if (file == "sbx" && WithoutEnv([.. args]) is { Length: > 3 } exec && Missing.Contains(exec[3])) Agent.DiesWith = $"executable file `{exec[3]}` not found in $PATH: No such file or directory";   // as sbx exec says it
            return Agent.Connect();
        }
    }
}
