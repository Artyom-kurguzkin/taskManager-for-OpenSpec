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

    /// <summary>The sandbox key of a chat the test made up for the launcher alone.</summary>
    private const string K = "k1";

    private SandboxLauncher Launcher() => new(sbx, () => ChatSettings.Load(settingsFile), home, r => Path.Combine(r, "local", "task-tracking"));

    // #wi217 1.9: the identity is git config in the sandbox (env vars would beat a later config), set from the model the chat settings saved, corrected when the session shows another.
    [Fact(DisplayName = "The sandbox's git identity at start is the model saved in the chat settings, set by git config and not by the environment")]
    public async Task IdentityFromTheSavedModel()
    {
        new ChatSettings { Model = "Opus 5.5" }.Save(settingsFile);
        await using ChatSession chat = new(Launcher()) { SettingsPath = settingsFile };

        await chat.OpenAsync(repo).WaitAsync(Wait);

        string name = SandboxLauncher.SandboxName(repo, chat.SandboxKey);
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

        string user = $"sbx exec {SandboxLauncher.SandboxName(repo, chat.SandboxKey)} -- git config --global user.name ";
        IReadOnlyList<string> calls = sbx.Calls;
        int first = calls.ToList().IndexOf(user + "agent [Claude]"), then = calls.ToList().IndexOf(user + "agent [Opus]");
        Assert.True(first >= 0 && then > first, string.Join(" | ", calls));
        Assert.Contains(calls, c => c == user.Replace("user.name", "user.email") + "agent@noreply.invalid");
        Assert.Equal("Opus", ChatSettings.LoadFile(settingsFile).Model);   // the next start has it from the first commit
        Assert.Single(sbx.Started);   // in the sandbox the config is enough: no restart
    }

    [Fact(DisplayName = "The agent starts with sbx exec -i in the chat's own sandbox")]
    public async Task StartsWithSbxExec()
    {
        await using ChatSession chat = new(Launcher());

        await chat.SendAsync("hello", repo).WaitAsync(Wait);

        ChatSession.Turn turn = Assert.Single(chat.Turns);
        Assert.Null(turn.Error);
        Assert.Equal(string.Concat(FakeAcpAgent.ReplyChunks("hello")), turn.Reply);   // the reply came through the exec'd process
        string name = SandboxLauncher.SandboxName(repo, chat.SandboxKey);
        Assert.StartsWith("rtm-my-repo-", name);
        Assert.EndsWith("-c" + chat.SandboxKey, name);
        Assert.NotEqual(name, SandboxLauncher.SandboxName(Path.Combine(root, "other", "My Repo"), chat.SandboxKey));   // two repositories with one folder name never share a sandbox
        (string file, string[] args) = Assert.Single(sbx.Started);
        Assert.Equal("sbx", file);
        Assert.Equal(["exec", "-i", name, ChatSettings.DefaultCommand], WithoutEnv(args));
        Assert.Single(sbx.Calls, c => c.StartsWith($"sbx create --name {name} "));   // created on the first chat

        await using ChatSession again = new(Launcher());   // another chat: a sandbox of its own, never the first one's
        await again.SendAsync("again", repo).WaitAsync(Wait);
        Assert.NotEqual(chat.SandboxKey, again.SandboxKey);
        Assert.Single(sbx.Calls, c => c.StartsWith($"sbx create --name {SandboxLauncher.SandboxName(repo, again.SandboxKey)} "));
        Assert.Equal(2, sbx.Started.Count);
    }

    [Fact(DisplayName = "openspec and the attachments folder are mounted empty and .git read-only")]
    public async Task BoardFoldersHidden()
    {
        await using IAgentConnection agent = await Launcher().StartAsync(repo, K, null, null, CancellationToken.None).WaitAsync(Wait);

        string[] create = Assert.Single(sbx.Commands, c => c[0] == "sbx" && c[1] == "create")[1..];
        string empty = Path.Combine(home, "sandbox", "empty");
        string inside = "/" + char.ToLowerInvariant(repo[0]) + repo[2..].Replace('\\', '/');
        Assert.Equal(["create", "--name", SandboxLauncher.SandboxName(repo, K), "-t", SandboxLauncher.TemplateTag, "--pull", "never", "--static-mcp", "none", "--memory", "4g", "claude", repo,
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
            await ChatTurns.WaitingPermissionAsync(chat);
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
            await ChatTurns.WaitingPermissionAsync(chat);
            Assert.Equal("fake", sbx.Started[^1].File);   // it did start on the host
            Assert.False(sbx.Agent.PermissionAnswer.Task.IsCompleted);
            await chat.CancelAsync();
            await send.WaitAsync(Wait);
        }
        // and it is off by default
        Assert.False(new ChatSettings().For(repo).AutoAnswer);
    }

    [Fact(DisplayName = "A turn the agent refuses for login asks to log in to Claude in the chat's sandbox")]
    public async Task AuthRequiredAsksForTheLogin()
    {
        sbx.Exists = true;
        sbx.Script = "auth";   // the adapter's authRequired (code -32000) answer to the prompt
        await using ChatSession chat = new(Launcher()) { SettingsPath = settingsFile };

        await chat.SendAsync("hello, are you working?", repo).WaitAsync(Wait);

        ChatSession.Turn turn = Assert.Single(chat.Turns);
        Assert.Equal("Log in to Claude in the sandbox, then try again.", turn.Error);
        Assert.True(turn.CanLogIn);
        // the Log in button runs the same terminal as the Settings one: in this chat's own sandbox
        Assert.Equal(("cmd.exe", "/k sbx exec -it " + SandboxLauncher.SandboxName(repo, chat.SandboxKey) + " claude auth login"), (SandboxLauncher.LoginCommand(repo, chat.SandboxKey).File, string.Join(' ', SandboxLauncher.LoginCommand(repo, chat.SandboxKey).Args)));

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

    [Fact(DisplayName = "Log in acts on the chat's own sandbox, and Remove and Rebuild on every sandbox of the project and no other project's")]
    public async Task OwnerActionsOnTheProjectsSandboxes()
    {
        string other = Path.Combine(root, "Other Repo");
        string mine1 = SandboxLauncher.SandboxName(repo, "a1"), mine2 = SandboxLauncher.SandboxName(repo, "b2"), old = SandboxLauncher.SandboxName(repo) + "-wi280", oldProject = SandboxLauncher.SandboxName(repo);
        string theirs = SandboxLauncher.SandboxName(other, "a1");
        sbx.Listed.AddRange([mine1, mine2, old, oldProject, theirs]);
        sbx.Exists = true;
        SandboxLauncher launcher = Launcher();

        // the state readout only reads, and says the chat's sandbox
        SandboxState state = await launcher.StateAsync(repo, "a1", CancellationToken.None).WaitAsync(Wait);
        Assert.Equal((mine1, true, true), (state.Name, state.Exists, state.ImageBuilt));
        Assert.All(sbx.Calls, c => Assert.Matches(@"^sbx (inspect|template ls)", c));

        // Log in: a visible terminal running the login inside this chat's sandbox
        (string file, string[] args) = SandboxLauncher.LoginCommand(repo, "a1");
        Assert.Equal(("cmd.exe", "/k sbx exec -it " + mine1 + " claude auth login"), (file, string.Join(' ', args)));

        sbx.Commands.Clear();
        Assert.True((await launcher.RemoveAsync(repo, CancellationToken.None).WaitAsync(Wait)).Success);
        Assert.Equal([mine1, mine2, old, oldProject], sbx.Calls.Where(c => c.StartsWith("sbx rm ")).Select(c => c["sbx rm --force ".Length..]));   // this project's, the old ones too
        Assert.DoesNotContain(sbx.Calls, c => c.Contains(theirs));
        Assert.Equal([theirs], sbx.Listed);

        sbx.Listed.AddRange([mine1, mine2]);
        sbx.Commands.Clear();
        sbx.TemplateBuilt = false;   // a rebuild makes the image again; the chats make their sandboxes when next used
        Assert.True((await launcher.RebuildAsync(repo, CancellationToken.None).WaitAsync(Wait)).Success);
        Assert.Equal([mine1, mine2], sbx.Calls.Where(c => c.StartsWith("sbx rm ")).Select(c => c["sbx rm --force ".Length..]));
        Assert.Contains(sbx.Calls, c => c.StartsWith("docker build "));
        Assert.DoesNotContain(sbx.Calls, c => c.StartsWith("sbx create "));
        Assert.Equal([theirs], sbx.Listed);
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

    [Fact(DisplayName = "Log in creates the chat's sandbox first when there is none, then opens the terminal")]
    public async Task LogInCreatesTheSandboxFirst()
    {
        List<string> opened = [];
        string[] callsWhenOpened = [];
        LoginTerminal terminal = (r, c) => { opened.Add(r + "|" + c); callsWhenOpened = [.. sbx.Calls]; };
        sbx.Exists = false;
        sbx.TemplateBuilt = false;
        await using BunitContext ctx = SettingsContext(Launcher(), terminal);
        ChatSession session = ctx.Services.GetRequiredService<ChatSession>();
        string key = session.SandboxKeyFor(repo), name = SandboxLauncher.SandboxName(repo, key);
        IRenderedComponent<ChatSettingsForm> popover = ctx.Render<ChatSettingsForm>(p => p.Add(c => c.Root, repo));
        await popover.InvokeAsync(() => popover.FindAll("button.chat-set-btn").First(b => b.TextContent.Trim() == "Check").Click());
        Assert.Contains("There is no sandbox", popover.Find("[role=status]").TextContent);

        await popover.InvokeAsync(() => popover.FindAll("button.chat-set-btn").First(b => b.TextContent.Trim() == "Log in").Click());

        popover.WaitForAssertion(() => Assert.Equal([repo + "|" + key], opened), Wait);   // the terminal of this chat's sandbox, opened once (the create runs in the background first)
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
        await using BunitContext ctx = SettingsContext(Launcher(), (_, _) => opened++);
        IRenderedComponent<ChatSettingsForm> popover = ctx.Render<ChatSettingsForm>(p => p.Add(c => c.Root, repo));

        await popover.InvokeAsync(() => popover.FindAll("button.chat-set-btn").First(b => b.TextContent.Trim() == "Log in").Click());

        popover.WaitForAssertion(() => Assert.StartsWith("The sandbox is not available: Docker Desktop is not running", popover.Find("[role=status]").TextContent), Wait);   // in the status line
        Assert.Equal(0, opened);
        Assert.DoesNotContain(sbx.Calls, c => c.StartsWith("sbx create"));
        popover.WaitForAssertion(() => Assert.All(popover.FindAll("button.chat-set-btn"), b => Assert.False(b.HasAttribute("disabled"))), Wait);   // the buttons come back once the action has ended (drawn after the status line)

        // the refused turn's own Log in button goes the same way
        string? why = await Launcher().LogInAsync(repo, K, null, (_, _) => opened++, null, CancellationToken.None).WaitAsync(Wait);
        Assert.StartsWith("The sandbox is not available: Docker Desktop is not running", why);
        Assert.Equal(0, opened);
    }


    [Fact(DisplayName = "A chat's sandbox is created once in the background, and the send joins that one")]
    public async Task AChatsSandboxIsCreatedOnce()
    {
        SandboxLauncher launcher = Launcher();
        await using ChatSession chat = new(launcher);
        string key = chat.SandboxKeyFor(repo);   // a new chat looks at the project's spare
        string name = SandboxLauncher.SandboxName(repo, key);
        Assert.Null(launcher.StatusOf(repo, key));   // nothing yet
        sbx.Hold = new TaskCompletionSource();   // the create waits, as a build does
        int Creates() => sbx.Calls.Count(c => c.StartsWith($"sbx create --name {name} "));

        Task first = launcher.Keep(repo, key);
        await sbx.Until(() => Creates() == 1);
        Assert.Equal(new SandboxStatus(SandboxPhase.Working, SandboxLauncher.Starting), launcher.StatusOf(repo, key));
        Task second = launcher.Keep(repo, key);   // the same chat again (a second window, a second change): it joins
        Task sent = chat.SendAsync("hello", repo);   // the send takes that spare and joins too
        Assert.Equal(1, Creates());   // (a second create would be seen at the end too: every call is recorded, the held one included)

        sbx.Hold.SetResult();
        await Task.WhenAll(first, second, sent).WaitAsync(Wait);

        Assert.Equal(1, Creates());   // one create in all
        Assert.Equal(key, chat.SandboxKey);
        Assert.Equal(new SandboxStatus(SandboxPhase.Ready, "Sandbox ready"), launcher.StatusOf(repo, key));
        Assert.Null(chat.Turns.Single().Error);
        Assert.Equal(["exec", "-i", name, ChatSettings.DefaultCommand], WithoutEnv(sbx.Started.Single().Args));
    }

    [Fact(DisplayName = "Two chats of one project get two sandboxes, and each chat's status is its own")]
    public async Task TwoChatsTwoSandboxes()
    {
        SandboxLauncher launcher = Launcher();
        await using ChatSession one = new(launcher), two = new(launcher);
        await one.SendAsync("one", repo).WaitAsync(Wait);   // takes the spare

        Assert.Equal(SandboxPhase.Ready, launcher.StatusOf(repo, one.SandboxKey)!.Phase);
        Assert.NotEqual(one.SandboxKey, two.SandboxKeyFor(repo));   // the other chat looks at the next spare, never the first chat's sandbox
        await using BunitContext ctx = SettingsContext(launcher, (_, _) => { });
        IRenderedComponent<ChatBottomBar> first = ctx.Render<ChatBottomBar>(p => p.AddCascadingValue(one).Add(c => c.Root, repo));
        Assert.Equal("Sandbox ready", first.Find(".chat-sandbox").TextContent.Trim());

        await two.SendAsync("two", repo).WaitAsync(Wait);
        Assert.NotEqual(one.SandboxKey, two.SandboxKey);   // never two chats in one sandbox
        string[] named = [.. sbx.Calls.Where(c => c.StartsWith("sbx create ")).Select(c => c.Split(' ')[3])];
        Assert.Contains(SandboxLauncher.SandboxName(repo, one.SandboxKey), named);
        Assert.Contains(SandboxLauncher.SandboxName(repo, two.SandboxKey), named);
        Assert.Equal(named.Length, named.Distinct().Count());
    }

    [Fact(DisplayName = "Opening a project makes the image ready and builds the spare sandbox in the background, and nothing else")]
    public async Task OpeningAProjectBuildsTheSpare()
    {
        sbx.TemplateBuilt = false;
        SandboxLauncher launcher = Launcher();

        await launcher.Prepare(repo).WaitAsync(Wait);

        Assert.Contains(sbx.Calls, c => c.StartsWith("docker build "));   // the first chat's send has no image to build
        string spare = SandboxLauncher.SandboxName(repo, launcher.SpareKey(repo)!);
        Assert.Single(sbx.Calls, c => c.StartsWith("sbx create "));   // exactly the spare
        Assert.Contains(sbx.Calls, c => c.StartsWith($"sbx create --name {spare} "));
        Assert.Equal(SandboxPhase.Ready, launcher.StatusOf(repo, launcher.SpareKey(repo)!)!.Phase);
        Assert.Empty(sbx.Started);   // no agent
    }

    private int Creates(string name) => sbx.Calls.Count(c => c.StartsWith($"sbx create --name {name} "));

    [Fact(DisplayName = "A new chat takes the spare sandbox at its first send, the chat file names it, and a new spare is built in the background")]
    public async Task ANewChatTakesTheSpare()
    {
        ChatStore store = new(new BoardStorageSettings(Path.Combine(root, "data"), StorageProviders.Builtin)) { Secrets = () => [] };
        SandboxLauncher launcher = Launcher();
        await launcher.Prepare(repo).WaitAsync(Wait);   // the project opened
        string spare = launcher.SpareKey(repo)!, name = SandboxLauncher.SandboxName(repo, spare);
        Assert.Equal(1, Creates(name));
        await using ChatSession chat = new(launcher, store: store);
        Assert.Equal(spare, chat.SandboxKeyFor(repo));   // a new chat that has sent nothing looks at the spare; it owns nothing yet
        Assert.Equal(spare, launcher.SpareKey(repo));
        sbx.Commands.Clear();

        await chat.SendAsync("hello", repo).WaitAsync(Wait);

        Assert.Equal(spare, chat.SandboxKey);
        Assert.Equal(spare, store.List(repo).Single().Sandbox);   // the chat's file names it
        Assert.Equal(["exec", "-i", name, ChatSettings.DefaultCommand], WithoutEnv(Assert.Single(sbx.Started).Args));
        Assert.Equal(0, Creates(name));   // the spare was ready: the first send runs no sbx create for it
        string next = launcher.SpareKey(repo)!;
        Assert.NotEqual(spare, next);   // the next spare
        await sbx.Until(() => Creates(SandboxLauncher.SandboxName(repo, next)) == 1);
        Assert.Equal(1, Creates(SandboxLauncher.SandboxName(repo, next)));
    }

    [Fact(DisplayName = "A restart reuses the sandbox marked as the spare: the same key, and no new sbx create")]
    public async Task ARestartReusesTheMarkedSpare()
    {
        SandboxLauncher before = Launcher();
        await before.Prepare(repo).WaitAsync(Wait);
        string spare = before.SpareKey(repo)!;
        Assert.Equal(1, Creates(SandboxLauncher.SandboxName(repo, spare)));
        sbx.Commands.Clear();

        SandboxLauncher after = Launcher();   // the app started again: nothing in memory, the marker file under home/sandbox
        Assert.Equal(spare, after.SpareKey(repo));
        await after.Prepare(repo).WaitAsync(Wait);

        Assert.DoesNotContain(sbx.Calls, c => c.StartsWith("sbx create "));
        Assert.Contains($"sbx exec {SandboxLauncher.SandboxName(repo, spare)} true", sbx.Calls);   // started, not made again
        Assert.Equal(SandboxPhase.Ready, after.StatusOf(repo, spare)!.Phase);
    }

    [Fact(DisplayName = "Two chats that send at once never share a sandbox: one takes the spare, the other the next one")]
    public async Task TwoChatsNeverShareASandbox()
    {
        SandboxLauncher launcher = Launcher();
        await launcher.Prepare(repo).WaitAsync(Wait);
        string spare = launcher.SpareKey(repo)!;
        await using ChatSession one = new(launcher), two = new(launcher);
        one.SandboxKeyFor(repo);
        two.SandboxKeyFor(repo);   // both look at the same spare

        await Task.WhenAll(one.SendAsync("one", repo), two.SendAsync("two", repo)).WaitAsync(Wait);

        Assert.NotEqual(one.SandboxKey, two.SandboxKey);
        Assert.Contains(spare, new[] { one.SandboxKey, two.SandboxKey });
        Assert.All(new[] { one, two }, c => Assert.Null(c.Turns.Single().Error));
        Assert.Equal(2, sbx.Started.Count);
        Assert.Equal(2, sbx.Started.Select(a => WithoutEnv(a.Args)[2]).Distinct().Count());   // two agents, two sandboxes
        Assert.DoesNotContain(one.SandboxKey, new[] { launcher.SpareKey(repo) });   // and neither is the spare now
        Assert.DoesNotContain(two.SandboxKey, new[] { launcher.SpareKey(repo) });
    }

    [Fact(DisplayName = "A chat that runs unsandboxed has no spare, and a project that runs unsandboxed builds none")]
    public async Task UnsandboxedHasNoSpare()
    {
        Directory.CreateDirectory(home);
        File.WriteAllText(settingsFile, "{\"unsandboxed\": true}");
        SandboxLauncher launcher = Launcher();

        await launcher.Prepare(repo).WaitAsync(Wait);

        Assert.Null(launcher.SpareKey(repo));
        Assert.Null(launcher.TakeSpare(repo));
        Assert.Empty(sbx.Calls);
    }

    [Fact(DisplayName = "Sandboxes of chats idle for seven days or more are removed, never the spare, a chat's that is in use, or a younger chat's, and the look is made once a day")]
    public async Task IdleSandboxesAreRemoved()
    {
        ManualTime time = new();
        SandboxLauncher launcher = new(sbx, () => ChatSettings.Load(settingsFile), home, r => Path.Combine(r, "local", "task-tracking"), time);
        string spare = launcher.SpareKey(repo)!;
        string Name(string key) => SandboxLauncher.SandboxName(repo, key);
        string[] keys = ["old001", "old002", "new001", "live01"];
        sbx.Listed.AddRange(new[] { spare }.Concat(keys).Select(Name));
        await launcher.Keep(repo, "live01").WaitAsync(Wait);   // this run of the app uses it: a live chat's
        DateTime now = time.Now.UtcDateTime;
        (string, DateTime)[] chats = [("old001", now.AddDays(-8)), ("old002", now.AddDays(-7)), ("new001", now.AddDays(-6)), ("live01", now.AddDays(-30)), (spare, now.AddDays(-30))];
        sbx.Commands.Clear();

        await launcher.RemoveIdle(repo, () => chats).WaitAsync(Wait);

        Assert.Equal([Name("old001"), Name("old002")], sbx.Calls.Where(c => c.StartsWith("sbx rm ")).Select(c => c.Split(' ')[^1]).Order(StringComparer.Ordinal));
        Assert.Equal(new[] { Name(spare), Name("new001"), Name("live01") }.Order(StringComparer.Ordinal), sbx.Listed.Order(StringComparer.Ordinal));
        sbx.Commands.Clear();
        await launcher.RemoveIdle(repo, () => chats).WaitAsync(Wait);   // the same day: not looked at again
        Assert.Empty(sbx.Calls);
        time.Now += TimeSpan.FromDays(1.1);
        await launcher.RemoveIdle(repo, () => chats).WaitAsync(Wait);   // the next day: looked at
        Assert.Contains("sbx ls -q", sbx.Calls);
    }

    [Fact(DisplayName = "A sandbox that exists is started when its chat's input opens, and not created again")]
    public async Task OpeningAChatStartsAStoppedSandbox()
    {
        string name = SandboxLauncher.SandboxName(repo, K);
        sbx.Exists = true;   // stopped: sbx exec starts it

        await Launcher().Keep(repo, K).WaitAsync(Wait);

        Assert.Contains($"sbx exec {name} true", sbx.Calls);
        Assert.DoesNotContain(sbx.Calls, c => c.StartsWith("sbx create ") || c.StartsWith("docker "));
        Assert.Empty(sbx.Started);   // no agent: only the sandbox is made ready
    }

    [Fact(DisplayName = "A chat of a project that runs unsandboxed gets no sandbox")]
    public async Task UnsandboxedProjectRunsNothing()
    {
        Directory.CreateDirectory(home);
        File.WriteAllText(settingsFile, "{\"unsandboxed\": true}");
        SandboxLauncher launcher = Launcher();

        await launcher.Keep(repo, K).WaitAsync(Wait);

        Assert.Empty(sbx.Calls);
        Assert.Null(launcher.StatusOf(repo, K));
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

        await launcher.Keep(repo, K).WaitAsync(Wait);   // returns normally

        SandboxStatus status = launcher.StatusOf(repo, K)!;
        Assert.Equal(SandboxPhase.Problem, status.Phase);
        Assert.StartsWith("The sandbox is not available: Docker Desktop is not running", status.Text);
        Assert.StartsWith("The sandbox is not available: Docker Desktop is not running", status.Line);
        Assert.True(changes >= 2);   // starting, then the problem
        Assert.Single(warnings);
        Assert.DoesNotContain(sbx.Calls, c => c.StartsWith("sbx create"));

        // a later ask tries again: the problem is not kept for good
        sbx.DockerRunning = true;
        await launcher.Keep(repo, K).WaitAsync(Wait);
        Assert.Equal(SandboxPhase.Ready, launcher.StatusOf(repo, K)!.Phase);
    }

    [Fact(DisplayName = "The git setup after create runs from / and a setup that failed leaves no half-made sandbox")]
    public async Task SetupRunsFromRootAndAFailedOneIsRemoved()
    {
        string name = SandboxLauncher.SandboxName(repo, K);
        SandboxLauncher launcher = Launcher();
        sbx.FailSetup = true;

        await launcher.Keep(repo, K).WaitAsync(Wait);

        Assert.Equal(SandboxPhase.Problem, launcher.StatusOf(repo, K)!.Phase);
        Assert.StartsWith("The sandbox is not available: sbx exec failed: fatal: not a git repository", launcher.StatusOf(repo, K)!.Text);
        Assert.Contains($"sbx rm --force {name}", sbx.Calls);   // not left behind for the next ensure to take as complete
        Assert.False(sbx.Exists);
        Assert.All(sbx.Calls.Where(c => c.Contains("config --system")), c => Assert.StartsWith($"sbx exec -u root -w / {name} git config --system", c));   // no repository needed

        sbx.FailSetup = false;   // the next ensure makes it whole
        sbx.Commands.Clear();
        await launcher.Keep(repo, K).WaitAsync(Wait);
        Assert.Equal(SandboxPhase.Ready, launcher.StatusOf(repo, K)!.Phase);
        Assert.Single(sbx.Calls, c => c.StartsWith("sbx create "));
        Assert.Equal(2, sbx.Calls.Count(c => c.Contains("config --system")));
    }

    [Fact(DisplayName = "A call to sbx that does not end is said as the sandbox not being available")]
    public async Task ATimedOutCallIsSaidInTheSameWords()
    {
        sbx.TimeOutLs = true;
        SandboxLauncher launcher = Launcher();

        await launcher.Keep(repo, K).WaitAsync(Wait);

        Assert.Equal(new SandboxStatus(SandboxPhase.Problem, "The sandbox is not available: sbx ls did not finish within 30 seconds."), launcher.StatusOf(repo, K));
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
        Assert.Contains(warnings, l => l.Contains($"The sandbox {SandboxLauncher.SandboxName(repo, chat.SandboxKey)} is running"));
        Assert.DoesNotContain(warnings, l => l.Contains("secret"));
    }

    [Fact(DisplayName = "A sandbox that was ready is looked at again when its chat's input opens, at most once a minute")]
    public async Task ReadyDoesNotGoStale()
    {
        string name = SandboxLauncher.SandboxName(repo, K);
        ManualTime time = new();
        SandboxLauncher launcher = new(sbx, () => ChatSettings.Load(settingsFile), home, r => Path.Combine(r, "local", "task-tracking"), time);
        await launcher.Keep(repo, K).WaitAsync(Wait);
        Assert.Equal(SandboxPhase.Ready, launcher.StatusOf(repo, K)!.Phase);
        sbx.Commands.Clear();

        await launcher.Recheck(repo, K);   // a few seconds later: nothing asked (the task is done as it is given back)
        Assert.Empty(sbx.Calls);

        List<SandboxPhase> seen = [];   // every state the launcher says from here on
        launcher.StatusChanged += () => { lock (seen) seen.Add(launcher.StatusOf(repo, K)!.Phase); };
        time.Now += TimeSpan.FromSeconds(61);   // sbx stopped the idle sandbox meanwhile: exec starts it again
        await launcher.Recheck(repo, K);
        Assert.Contains($"sbx exec {name} true", sbx.Calls);
        Assert.Equal(SandboxPhase.Ready, launcher.StatusOf(repo, K)!.Phase);
        lock (seen) Assert.DoesNotContain(SandboxPhase.Working, seen);   // never flickers to "starting" for a recheck
        await launcher.Recheck(repo, K);
        Assert.Single(sbx.Calls, c => c == $"sbx exec {name} true");   // once a minute

        time.Now += TimeSpan.FromSeconds(61);   // sbx went away: "ready" is not left standing
        sbx.Installed = false;
        await launcher.Recheck(repo, K);
        Assert.Equal(SandboxPhase.Problem, launcher.StatusOf(repo, K)!.Phase);
        Assert.Equal("The sandbox is not available: sbx is not installed.", launcher.StatusOf(repo, K)!.Text);
    }

    [Fact(DisplayName = "A recheck that finds the sandbox as it was says nothing in the log; a change is logged once, and the window never waits for it")]
    public async Task ARecheckLogsOnlyAChange()
    {
        string name = SandboxLauncher.SandboxName(repo, K);
        using LoggerFactory factory = new([new CaptureLog(warnings, LogLevel.Information)]);
        AppLog.Use(factory);
        ManualTime time = new();
        SandboxLauncher launcher = new(sbx, () => ChatSettings.Load(settingsFile), home, r => Path.Combine(r, "local", "task-tracking"), time);
        int Running() => warnings.Count(l => l.Contains($"The sandbox {name} is running"));
        await launcher.Keep(repo, K).WaitAsync(Wait);
        Assert.Equal(1, Running());

        for (int minute = 0; minute < 3; minute++)   // the window gets focus every minute (08:37, 08:39, 08:46 … in the owner's log)
        {
            sbx.Commands.Clear();
            time.Now += TimeSpan.FromSeconds(61);
            sbx.Hold = new TaskCompletionSource();   // sbx is slow to answer
            System.Diagnostics.Stopwatch took = System.Diagnostics.Stopwatch.StartNew();
            Task look = launcher.Recheck(repo, K);
            Assert.True(took.ElapsedMilliseconds < 100, $"Recheck held its caller for {took.ElapsedMilliseconds} ms");
            sbx.Hold.SetResult();
            await look;
            Assert.Contains($"sbx exec {name} true", sbx.Calls);
            Assert.Equal(SandboxPhase.Ready, launcher.StatusOf(repo, K)!.Phase);
        }
        Assert.Equal(1, Running());   // still running: nothing new to say

        time.Now += TimeSpan.FromSeconds(61);
        sbx.Installed = false;
        await launcher.Recheck(repo, K);
        Assert.Equal(SandboxPhase.Problem, launcher.StatusOf(repo, K)!.Phase);
        sbx.Installed = true;
        time.Now += TimeSpan.FromSeconds(61);
        await launcher.Recheck(repo, K);
        Assert.Equal(SandboxPhase.Ready, launcher.StatusOf(repo, K)!.Phase);
        Assert.Equal(2, Running());   // back after a problem: said once
    }

    [Fact(DisplayName = "With the status ready a send goes straight to the agent: no sbx create, no look at the sandbox")]
    public async Task AReadySandboxIsNotAskedAgain()
    {
        SandboxLauncher launcher = Launcher();
        await using ChatSession chat = new(launcher);
        string key = chat.SandboxKeyFor(repo);
        await launcher.Keep(repo, key).WaitAsync(Wait);   // the chat's input opened
        Assert.Equal(SandboxPhase.Ready, launcher.StatusOf(repo, key)!.Phase);
        sbx.Commands.Clear();

        await chat.SendAsync("hello", repo).WaitAsync(Wait);

        Assert.Null(chat.Turns.Single().Error);
        Assert.Equal(key, chat.SandboxKey);   // the spare it looked at is the one it took
        string name = SandboxLauncher.SandboxName(repo, key);
        Assert.DoesNotContain(sbx.Calls, c => c.Contains(name) && (c.StartsWith("sbx create ") || c.StartsWith("sbx inspect ")));   // no create, no look at the ready sandbox
        Assert.Equal(["exec", "-i", name, ChatSettings.DefaultCommand], WithoutEnv(Assert.Single(sbx.Started).Args));
        string next = SandboxLauncher.SandboxName(repo, launcher.SpareKey(repo)!);
        await sbx.Until(() => sbx.Calls.Any(c => c.StartsWith($"sbx create --name {next} ")));   // the one create there is: the next spare, made in the background
    }

    [Fact(DisplayName = "A chat continued after a restart uses the sandbox named in its file's head, and a chat of before gets a new one that its file keeps")]
    public async Task AnAdoptedChatKeepsItsSandbox()
    {
        ChatStore store = new(new BoardStorageSettings(Path.Combine(root, "data"), StorageProviders.Builtin)) { Secrets = () => [] };
        ChatLog kept = store.Start(repo, "claude-agent-acp", null, null, sandbox: "feed01");
        kept.Prompt("first");
        kept.End("end_turn", null);
        ChatLog before = store.Start(repo, "claude-agent-acp", null, null);   // made before sandboxes were the chat's: no key in its head
        before.Prompt("long ago");
        before.End("end_turn", null);
        Assert.Equal("feed01", store.Load(repo, kept.Id)!.Summary.Sandbox);
        Assert.Null(store.Load(repo, before.Id)!.Summary.Sandbox);

        await using ChatSession one = new(Launcher(), store: store);
        await one.AdoptAsync(store.Load(repo, kept.Id)!, repo, [], lazy: true);
        Assert.Equal("feed01", one.SandboxKey);
        await one.SendAsync("second", repo).WaitAsync(Wait);
        Assert.Equal(["exec", "-i", SandboxLauncher.SandboxName(repo, "feed01"), ChatSettings.DefaultCommand], WithoutEnv(Assert.Single(sbx.Started).Args));
        Assert.Equal("feed01", store.Load(repo, kept.Id)!.Summary.Sandbox);

        await using ChatSession two = new(Launcher(), store: store);
        await two.AdoptAsync(store.Load(repo, before.Id)!, repo, [], lazy: true);
        Assert.NotEqual("feed01", two.SandboxKey);   // its own, new
        await two.SendAsync("again", repo).WaitAsync(Wait);
        Assert.Equal(["exec", "-i", SandboxLauncher.SandboxName(repo, two.SandboxKey), ChatSettings.DefaultCommand], WithoutEnv(sbx.Started[1].Args));
        Assert.Equal(two.SandboxKey, store.Load(repo, before.Id)!.Summary.Sandbox);   // kept in its file: the next restart finds it
    }

    [Fact(DisplayName = "A chat that is removed from the chats takes its sandbox with it, and no other chat's")]
    public async Task APrunedChatRemovesItsSandbox()
    {
        ChatStore store = new(new BoardStorageSettings(Path.Combine(root, "data"), StorageProviders.Builtin)) { Secrets = () => [], Now = () => DateTime.Now.AddDays(200), ItemIsOpen = (_, _) => false };
        SandboxLauncher launcher = Launcher();
        Task? removal = null;
        store.SandboxUnused += (r, c) => removal = launcher.RemoveChat(r, c);   // the app's wiring (Program)
        await using ChatSession old = new(launcher, store: store);
        await old.SendAsync("long ago", repo).WaitAsync(Wait);
        string name = SandboxLauncher.SandboxName(repo, old.SandboxKey), other = SandboxLauncher.SandboxName(repo, "live01");
        sbx.Listed.Add(other);   // another chat's sandbox

        Assert.Equal(1, store.Prune(repo));   // older than the retention: moved to the trash

        Assert.NotNull(removal);
        await removal!.WaitAsync(Wait);
        Assert.Contains($"sbx rm --force {name}", sbx.Calls);
        Assert.DoesNotContain(sbx.Calls, c => c.Contains(other) && c.StartsWith("sbx rm"));
        Assert.DoesNotContain(old.SandboxKey, sbx.Listed.Select(n => n[^6..]));
        Assert.Contains(other, sbx.Listed);
        Assert.Null(launcher.StatusOf(repo, old.SandboxKey));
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
        await using BunitContext ctx = SettingsContext(launcher, (_, _) => { });
        string key = ctx.Services.GetRequiredService<ChatSession>().SandboxKeyFor(repo);   // a new chat looks at the project's spare
        IRenderedComponent<ChatBottomBar> bar = ctx.Render<ChatBottomBar>(p => p.Add(c => c.Root, repo));
        Assert.Empty(bar.FindAll(".chat-sandbox"));   // nothing started yet

        Task kept = launcher.Keep(repo, "another1");   // another chat's sandbox: not this chat's line
        await sbx.Until(() => sbx.Calls.Any(c => c.StartsWith("sbx create ")));
        Assert.Empty(bar.FindAll(".chat-sandbox"));
        sbx.Hold.SetResult();
        await kept.WaitAsync(Wait);
        Assert.Empty(bar.FindAll(".chat-sandbox"));
        sbx.Hold = new TaskCompletionSource();
        sbx.Exists = false;
        sbx.Commands.Clear();

        kept = launcher.Keep(repo, key);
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
        await launcher.Keep(repo, key).WaitAsync(Wait);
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
        await first.WhenClosed();   // the unused session's agent ended
        Assert.True(first.Closed);
        Assert.Equal(2, sbx.Started.Count);
        Assert.Equal(["exec", "-i", SandboxLauncher.SandboxName(other, chat.SandboxKey), ChatSettings.DefaultCommand], WithoutEnv(sbx.Started[1].Args));
        FakeAcpAgent second = sbx.Agent;

        await chat.SendAsync("hello", other).WaitAsync(Wait);   // the first prompt uses it: no third agent
        Assert.Null(chat.Turns[0].Error);
        Assert.Equal(2, sbx.Started.Count);
        Assert.Single(second.Received, m => (string?)m["method"] == "session/new");
        Assert.Equal(other, chat.Project);

        // back to the first project: the chat belongs to Other, so My Repo gets a new, empty chat on its own session; Other's agent ends
        Assert.False(chat.BelongsTo(repo));
        await chat.OpenAsync(repo).WaitAsync(Wait);
        await second.WhenClosed();
        Assert.True(second.Closed);
        Assert.Empty(chat.Turns);
        Assert.Equal(repo, chat.Project);
        FakeAcpAgent third = sbx.Agent;
        Assert.Equal(3, sbx.Started.Count);
        Assert.Equal(SandboxPaths.Inside(repo), (string?)third.Received.Single(m => (string?)m["method"] == "session/new")["params"]!["cwd"]);

        // a prompt for a project the chat is not about never reaches the chat's session: it starts that project's chat
        await chat.SendAsync("for other", other).WaitAsync(Wait);
        await third.WhenClosed();
        Assert.True(third.Closed);
        Assert.DoesNotContain(third.Received, m => (string?)m["method"] == "session/prompt");
        Assert.Equal(["for other"], chat.Turns.Select(t => t.Prompt));
        Assert.Equal(SandboxPaths.Inside(other), (string?)sbx.Agent.Received.Single(m => (string?)m["method"] == "session/new")["params"]!["cwd"]);

        FakeAcpAgent last = sbx.Agent;
        await chat.DisposeAsync();   // the app closes: the agent process ends
        await last.WhenClosed();
        Assert.True(last.Closed);
    }

    [Fact(DisplayName = "A turn running when the owner starts a new chat is cancelled and kept in its own project's chat file")]
    public async Task NewChatCancelsTheRunningTurn()
    {
        string other = Path.Combine(root, "Other");
        Directory.CreateDirectory(other);
        sbx.Script = "permission";   // the turn waits on a permission: it is still running when the project changes
        ChatStore store = new(new BoardStorageSettings(Path.Combine(root, "data"), StorageProviders.Builtin)) { Secrets = () => [] };
        await using ChatSession chat = new(Launcher(), store: store) { Clock = new FakeClock() };   // the 10 s a cancelled turn is given to end never pass: the test waits for the turn's end, not for time

        Task turn = chat.SendAsync("edit the readme", repo);
        await sbx.Until(() => sbx.Started.Count == 1);   // the agent is the one this turn started
        await sbx.Agent.PermissionAsked.Task.WaitAsync(Wait);
        TaskCompletionSource shown = new(TaskCreationOptions.RunContinuationsAsynchronously);   // the question is on the turn: a cancel before that has nothing to settle
        void Seen() { if (chat.Turns.Count > 0 && chat.Turns[0].Parts.OfType<PermissionPart>().Any()) shown.TrySetResult(); }
        chat.Changed += Seen;
        Seen();
        await shown.Task.WaitAsync(Wait);
        FakeAcpAgent first = sbx.Agent;
        Assert.True(chat.Running);

        await chat.NewChatAsync().WaitAsync(Wait);   // the owner's New chat (the overlay), then another project chosen

        await turn.WaitAsync(Wait);
        Assert.Contains(first.Received, m => (string?)m["method"] == "session/cancel");   // cancelled cleanly, not cut off
        await first.WhenClosed();
        Assert.True(first.Closed);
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
            string expected = $"The agent command 'no-such-agent' was not found {(unsandboxed ? "on this computer" : "in the chat's sandbox")}. Check Settings → Connection → Agent command.";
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
        public bool Installed = true, TemplateBuilt = true, DockerRunning = true;
        private bool everything;
        /// <summary>The sandboxes sbx lists: the ones <c>sbx create</c> made and the ones a test adds.</summary>
        public List<string> Listed { get; } = [];
        /// <summary>Every sandbox exists (set), or none does (unset); a create adds its own name.</summary>
        public bool Exists { get { lock (Listed) return everything || Listed.Count > 0; } set { lock (Listed) { everything = value; if (!value) Listed.Clear(); } } }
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

        /// <summary>A command line was recorded or an agent was started.</summary>
        public event Action? Changed;

        /// <summary>Ends when <paramref name="done"/> holds: looked at now and at each <see cref="Changed"/>, never on a timer.</summary>
        public async Task Until(Func<bool> done)
        {
            TaskCompletionSource met = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void Check() { if (done()) met.TrySetResult(); }
            Changed += Check;
            try { Check(); await met.Task; }
            finally { Changed -= Check; }
        }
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
            Changed?.Invoke();
            if (file == "sbx" && args[0] == "ls" && TimeOutLs) throw new TimeoutException("sbx did not end");
            (int, string) answer = (file, args[0]) switch
            {
                ("sbx", "exec") when FailSetup && args.Contains("config") => (1, "fatal: not a git repository: .git/worktrees/x"),
                ("sbx", "rm") => Remove(args[^1]),
                ("sbx", "ls") => (0, string.Join('\n', ListedNames())),
                ("sbx", "inspect") => Has(args[^1]) ? (0, "{}") : (1, "sandbox not found"),
                ("sbx", "template") => (0, TemplateBuilt ? $"docker.io/library/{SandboxLauncher.TemplateTag.Replace(':', ' ')}  abc  claude  1d" : "REPOSITORY TAG"),
                ("docker", "info") => DockerRunning ? (0, "29") : (1, "error during connect: the docker daemon is not running"),
                _ => (0, ""),
            };
            if (file == "sbx" && args[0] == "create")
            {
                if (Hold is { } hold) await hold.Task;
                lock (Listed) Listed.Add(args[2]);
            }
            return answer;
        }

        private bool Has(string name) { lock (Listed) return everything || Listed.Contains(name); }
        private string[] ListedNames() { lock (Listed) return [.. Listed]; }
        private (int, string) Remove(string name) { lock (Listed) { Listed.Remove(name); everything = false; } return (0, ""); }

        public IAgentConnection Start(string file, IReadOnlyList<string> args, string cwd, IReadOnlyDictionary<string, string>? env = null)
        {
            if (Missing.Contains(file)) throw new Win32Exception(2, "An error occurred trying to start process '" + file + "'. The system cannot find the file specified.");   // as Process.Start says it
            lock (Started) Started.Add((file, [.. args]));
            Agent = new FakeAcpAgent(Script) { PermissionKind = PermissionKind, SystemPrompt = SystemPrompt, Model = ModelAtStart };   // one process per chat
            Changed?.Invoke();
            if (file == "sbx" && WithoutEnv([.. args]) is { Length: > 3 } exec && Missing.Contains(exec[3])) Agent.DiesWith = $"executable file `{exec[3]}` not found in $PATH: No such file or directory";   // as sbx exec says it
            return Agent.Connect();
        }
    }
}
