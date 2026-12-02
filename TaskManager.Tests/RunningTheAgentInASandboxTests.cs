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
        Assert.Equal(["exec", "-i", name, ChatSettings.DefaultCommand], args);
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

    /// <summary>Records every command line; answers sbx and docker like an installed, signed-in sbx; the agent it starts is the in-memory fake.</summary>
    private sealed class FakeSbx : ISandboxRunner
    {
        public bool Installed = true, Exists, TemplateBuilt = true, DockerRunning = true;
        /// <summary>The script and the permission kind of the agents it starts.</summary>
        public string Script = "reply", PermissionKind = "edit";
        /// <summary>The agent the last <see cref="Start"/> connected to.</summary>
        public FakeAcpAgent Agent { get; private set; } = new();
        public List<string[]> Commands { get; } = [];
        public IEnumerable<string> Calls => Commands.Select(c => string.Join(' ', c));
        public List<(string File, string[] Args)> Started { get; } = [];

        public Task<(int Exit, string Output)> RunAsync(string file, IReadOnlyList<string> args, CancellationToken ct)
        {
            if (file == "sbx" && !Installed) throw new Win32Exception(2, "The system cannot find the file specified.");
            lock (Commands) Commands.Add([file, .. args]);
            (int, string) answer = (file, args[0]) switch
            {
                ("sbx", "inspect") => Exists ? (0, "{}") : (1, "sandbox not found"),
                ("sbx", "template") => (0, TemplateBuilt ? $"docker.io/library/{SandboxLauncher.TemplateTag.Replace(':', ' ')}  abc  claude  1d" : "REPOSITORY TAG"),
                ("docker", "info") => DockerRunning ? (0, "29") : (1, "error during connect: the docker daemon is not running"),
                _ => (0, ""),
            };
            return Task.FromResult(answer);
        }

        public IAgentConnection Start(string file, IReadOnlyList<string> args, string cwd)
        {
            lock (Started) Started.Add((file, [.. args]));
            Agent = new FakeAcpAgent(Script) { PermissionKind = PermissionKind };   // one process per chat
            return Agent.Connect();
        }
    }
}
