using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using TaskManager.Agents.Acp;
using TaskManager.Helpers;

namespace TaskManager.Agents.Sandbox;

/// <summary>The processes the launcher runs (sbx, docker, git and the agent); tests record them instead.</summary>
public interface ISandboxRunner
{
    /// <summary>
    /// Runs a command to its end: its exit code and its output (stdout then stderr). Throws <see cref="Win32Exception"/> when the program is not installed,
    /// and <see cref="TimeoutException"/> (the process killed) when it has not ended within <paramref name="timeout"/> (none: it may take as long as it takes).
    /// </summary>
    Task<(int Exit, string Output)> RunAsync(string file, IReadOnlyList<string> args, CancellationToken ct, TimeSpan? timeout = null);

    /// <summary>Starts the agent process with its stdio piped and connects to it over ACP; <paramref name="env"/> is added to its environment.</summary>
    IAgentConnection Start(string file, IReadOnlyList<string> args, string cwd, IReadOnlyDictionary<string, string>? env = null);
}

/// <summary>Opens the login terminal of a project's sandbox (<see cref="SandboxLauncher.OpenLoginTerminal"/>): the app's one registered action; tests register a fake.</summary>
public delegate void LoginTerminal(string repo);

/// <summary>
/// Runs the chat's agent in the project's Docker sandbox (#wi247 C2, plan section 2.8): one long-lived sandbox per project (rtm-&lt;folder&gt;-&lt;hash&gt;),
/// created on the first chat from the app's template, with openspec/ and the attachments folder covered by an empty read-only folder (hidden) and .git
/// read-only; each chat is one `sbx exec -i &lt;sandbox&gt; &lt;command&gt;` process. When sbx or Docker cannot serve, it says so and starts nothing:
/// only <see cref="ChatSettings.Unsandboxed"/> runs the agent on this computer.
/// </summary>
public sealed class SandboxLauncher(ISandboxRunner runner, Func<ChatSettings> settings, string home, Func<string, string> attachmentsRoot, TimeProvider? time = null) : IAgentLauncher
{
    private readonly ILogger log = AppLog.Logger("Chat");
    private readonly TimeProvider clock = time ?? TimeProvider.System;

    private static readonly (string Name, string Text)[] TemplateFiles = [Resource("Dockerfile"), Resource("managed-settings.json")];

    /// <summary>rtm-claude:&lt;hash of the Dockerfile and managed settings&gt;: a change to either builds a new template.</summary>
    public static string TemplateTag { get; } = "rtm-claude:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(TemplateFiles.Select(f => f.Text)))))[..12];

    private static SandboxLauncher? shared;

    /// <summary>The app's one launcher, whatever window asks: it keeps one sandbox ensure per project and its state, so a second window never starts a second create.</summary>
    public static SandboxLauncher Create() => shared ??= new(new SandboxProcesses(), () => ChatSettings.Load(ChatSettings.DefaultPath), Paths.Home, Notes.NotesApi.AttachmentsRoot);

    /// <summary>rtm-&lt;folder name&gt;-&lt;6 hex of the full path&gt;: one per repository, so two folders with one name never share a sandbox (and its mounts).</summary>
    public static string SandboxName(string repo)
    {
        string full = Path.GetFullPath(repo).TrimEnd('\\');
        string leaf = Regex.Replace(Path.GetFileName(full).ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full.ToLowerInvariant())))[..6];
        return $"rtm-{(leaf.Length > 0 ? leaf[..Math.Min(leaf.Length, 48)].TrimEnd('-') + "-" : "")}{hash}";
    }

    public Task<IAgentConnection> StartAsync(string cwd, CancellationToken ct, Action<string>? progress = null) => StartAsync(cwd, null, ct, progress);

    public async Task<IAgentConnection> StartAsync(string cwd, string? model, CancellationToken ct, Action<string>? progress = null)
    {
        ChatSettings s = settings();
        string[] command = ChatSettings.Words(s.AgentCommand);
        if (command.Length == 0) throw new InvalidOperationException("No agent command is set in the chat settings.");
        string repo = Path.GetFullPath(cwd).TrimEnd('\\');
        if (s.Unsandboxed)
        {
            try { return runner.Start(command[0], command[1..], repo, CommitIdentity(model)); }
            catch (Win32Exception) { throw new InvalidOperationException(CommandMissing(command[0], sandboxed: false)); }   // not .NET's "An error occurred trying to start process ..."
        }
        progress?.Invoke(Starting);
        string name = await EnsureJoinedAsync(repo, progress, ct);   // joins the ensure the app started when the project opened, if it is still running
        await SetCommitIdentityAsync(repo, model, ct);   // git config in the sandbox, not the environment: an env var would beat a later change of it
        return new SandboxConnection(runner.Start("sbx", ["exec", "-i", name, .. command], repo), command[0]) { Instructions = HiddenNote(repo) };   // exec starts a stopped sandbox; its working folder is the repository
    }

    /// <summary>
    /// #wi217: who the agent's commits are by: <c>agent [model]</c> (the chat's chosen model, else Claude) with a noreply address, as author and committer. Set in the agent's environment,
    /// they override every git config, so its commits are never the owner's.
    /// </summary>
    public static IReadOnlyDictionary<string, string> CommitIdentity(string? model)
    {
        string m = Regex.Replace(model ?? "", @"[<>\r\n\0]", "").Trim();
        string name = $"agent [{(m.Length > 0 ? m : "Claude")}]";
        const string email = "agent@noreply.invalid";
        return new Dictionary<string, string> { ["GIT_AUTHOR_NAME"] = name, ["GIT_AUTHOR_EMAIL"] = email, ["GIT_COMMITTER_NAME"] = name, ["GIT_COMMITTER_EMAIL"] = email };
    }

    /// <summary>
    /// #wi217 1.9, the one place the identity of a running agent changes: the sandbox's global git user.name and user.email (the agent's commits there are never the owner's; a failed
    /// config is logged, the agent still starts). On this computer the identity is the agent's environment, fixed at its start: false, the chat starts the agent again.
    /// </summary>
    public async Task<bool> SetCommitIdentityAsync(string cwd, string? model, CancellationToken ct)
    {
        if (settings().Unsandboxed) return false;
        string name = SandboxName(cwd);
        IReadOnlyDictionary<string, string> identity = CommitIdentity(model);
        foreach ((string key, string value) in new[] { ("user.name", identity["GIT_AUTHOR_NAME"]), ("user.email", identity["GIT_AUTHOR_EMAIL"]) })
        {
            try
            {
                (int exit, string output) = await runner.RunAsync("sbx", ["exec", name, "--", "git", "config", "--global", key, value], ct, TimeSpan.FromSeconds(30));
                if (exit != 0) log.LogWarning("The sandbox {Name}'s git {Key} was not set: {Output}", name, key, output.Trim());
            }
            catch (Exception e) when (e is Win32Exception or TimeoutException) { log.LogWarning("The sandbox {Name}'s git {Key} was not set: {Why}", name, key, e.Message); }
        }
        return true;
    }

    /// <summary>What the owner reads when the agent command does not exist where the agent runs (#wi247): the command, and where to change it.</summary>
    public static string CommandMissing(string command, bool sandboxed) =>
        $"The agent command '{command}' was not found {(sandboxed ? "in the project's sandbox" : "on this computer")}. Check Settings → Connection → Agent command.";

    /// <summary>sbx exec's last line when the command is not in the sandbox: "executable file `x` not found in $PATH: No such file or directory".</summary>
    private static readonly Regex NotInPath = new(@"executable file .* not found in \$PATH", RegexOptions.CultureInvariant);

    // ── the owner's actions from the chat's Settings (#wi247 C7): each on the project's own sandbox, by its name ──

    /// <summary>"Log in": a visible terminal running Claude's login inside the project's sandbox (the login lives there; the app never sees it). cmd /k keeps the window to read the outcome.</summary>
    public static (string File, string[] Args) LoginCommand(string repo) => ("cmd.exe", ["/k", "sbx", "exec", "-it", SandboxName(repo), "claude", "auth", "login"]);

    /// <summary>Opens <see cref="LoginCommand"/> in its own console window.</summary>
    public static void OpenLoginTerminal(string repo)
    {
        (string file, string[] args) = LoginCommand(repo);
        ProcessStartInfo start = new(file) { UseShellExecute = true };
        foreach (string a in args) start.ArgumentList.Add(a);
        Process.Start(start)?.Dispose();
    }

    /// <summary>
    /// Log in from the Settings or from a refused turn: the sandbox is created first when it is not there yet (there is nothing to exec into otherwise; the image is built the first time,
    /// <paramref name="progress"/> says so), then <paramref name="open"/> opens the terminal. Returns why nothing opened, or null.
    /// </summary>
    public async Task<string?> LogInAsync(string repo, LoginTerminal open, Action<string>? progress, CancellationToken ct)
    {
        progress?.Invoke(Starting);
        try { await EnsureJoinedAsync(repo, progress, ct); }
        catch (InvalidOperationException e) { return e.Message; }
        return Open(open, repo);
    }

    /// <summary>Runs the login terminal action; the reason when it did not open, else null.</summary>
    public static string? Open(LoginTerminal open, string repo)
    {
        try { open(repo); return null; }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { return $"The login terminal did not open: {e.Message}"; }
    }

    /// <summary>Whether the project's sandbox exists and the template image is built: read only (sbx inspect, sbx template ls); a problem (sbx missing, signed out) is said instead.</summary>
    public async Task<SandboxState> StateAsync(string repo, CancellationToken ct)
    {
        string name = SandboxName(repo);
        try
        {
            bool exists = (await Sbx(["inspect", name], ct)).Exit == 0;
            (_, string templates) = await Sbx(["template", "ls"], ct);
            string[] tag = TemplateTag.Split(':');
            return new SandboxState(name, exists, Regex.IsMatch(templates, $@"{tag[0]}\s+{tag[1]}"));
        }
        catch (InvalidOperationException e) { return new SandboxState(name, false, false, e.Message); }
    }

    /// <summary>Removes the project's sandbox (sbx rm --force): its Claude login goes with it. The next chat creates it again.</summary>
    public async Task<(bool Success, string Message)> RemoveAsync(string repo, CancellationToken ct)
    {
        string name = SandboxName(repo);
        try
        {
            (int exit, string output) = await Sbx(["rm", "--force", name], ct);
            if (exit == 0) Forget(repo);   // "Sandbox ready" is no longer true
            return exit == 0 ? (true, $"Removed the sandbox {name}") : (false, $"sbx rm failed: {LastLine(output)}");
        }
        catch (InvalidOperationException e) { return (false, e.Message); }
    }

    /// <summary>Removes the project's sandbox and creates it again from the current template (building the image when it changed): a fresh sandbox, which needs a new login.</summary>
    public async Task<(bool Success, string Message)> RebuildAsync(string repo, CancellationToken ct)
    {
        (bool removed, string why) = await RemoveAsync(repo, ct);
        if (!removed) return (false, why);
        try { return (true, $"Rebuilt the sandbox {await EnsureJoinedAsync(repo, null, ct)}"); }
        catch (InvalidOperationException e) { return (false, e.Message); }
    }

    /// <summary>What the turn's status line says while the sandbox starts, and while its image is built the first time (#wi247 C4).</summary>
    public const string Starting = "Starting the sandbox", Building = "Building the sandbox image (first time, a few minutes)";

    // ── the sandbox kept ready (#wi247): the app ensures the open project's sandbox in the background; one ensure per project at a time, whoever asks joins it ──

    private readonly object gate = new();
    private readonly Dictionary<string, Running> running = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SandboxStatus> statuses = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The state of a project's sandbox changed (said by <see cref="StatusOf"/>); raised on any thread.</summary>
    public event Action? StatusChanged;

    /// <summary>What the app last did to the project's sandbox: starting, ready, or why not. Null before it did anything (or unsandboxed).</summary>
    public SandboxStatus? StatusOf(string repo) { lock (gate) return statuses.GetValueOrDefault(Key(repo)); }

    /// <summary>
    /// Makes the project's sandbox ready in the background: created (the image built) when missing, started when stopped. Not when the project runs unsandboxed. Never blocks, never throws:
    /// a problem (sbx missing or signed out, Docker not running) is a warning in the log and a <see cref="SandboxStatus"/>; a second call for the project joins the running one.
    /// Returns the task only so a test can wait for it.
    /// </summary>
    public Task Keep(string repo) => Task.Run(async () =>
    {
        try
        {
            if (settings().Unsandboxed) return;
            await EnsureJoinedAsync(repo, null, CancellationToken.None);
        }
        catch (Exception e) { AppLog.Logger("Chat").LogWarning("The sandbox for {Repo} was not made ready: {Why}", repo, e.Message); }   // its status already says why; this is the one log line
    });

    private readonly Dictionary<string, DateTimeOffset> lastEnsure = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Looks at the project's sandbox again (the window got focus, the chat panel opened): sbx stops an idle sandbox, so "ready" goes stale. At most once a minute per project;
    /// it is <see cref="Keep"/>, so a stopped sandbox is started and a missing one made, and "ready" stays on screen until the answer.
    /// </summary>
    public void Recheck(string repo)
    {
        lock (gate) if (lastEnsure.TryGetValue(Key(repo), out DateTimeOffset at) && clock.GetUtcNow() - at < RecheckEvery) return;
        _ = Keep(repo);
    }

    private static string Key(string repo) => Path.GetFullPath(repo).TrimEnd('\\');

    private void Forget(string repo)
    {
        lock (gate) statuses.Remove(Key(repo));
        StatusChanged?.Invoke();
    }

    private sealed class Running { public Task<string> Task = null!; public Action<string>? Progress; public string? Last; }

    /// <summary>The ensure of the project's sandbox (created, then started): the running one when there is one, else a new one. <paramref name="progress"/> hears what it says from here on.</summary>
    private Task<string> EnsureJoinedAsync(string repo, Action<string>? progress, CancellationToken ct)
    {
        string key = Key(repo);
        Running run;
        string? last;
        lock (gate)
        {
            if (!running.TryGetValue(key, out run!))
            {
                running[key] = run = new Running();
                lastEnsure[key] = clock.GetUtcNow();
                Running mine = run;
                run.Task = Task.Run(() => RunEnsureAsync(key, mine));
            }
            if (progress is not null) run.Progress += progress;
            last = run.Last;
        }
        if (progress is not null && last is not null) progress(last);
        return run.Task.WaitAsync(ct);
    }

    private async Task<string> RunEnsureAsync(string repo, Running run)
    {
        void Set(SandboxPhase phase, string text)
        {
            Action<string>? to = null;
            lock (gate) { statuses[repo] = new SandboxStatus(phase, text); if (phase == SandboxPhase.Working) { run.Last = text; to = run.Progress; } }
            StatusChanged?.Invoke();
            to?.Invoke(text);
        }
        try
        {
            bool ready;
            lock (gate) ready = statuses.TryGetValue(repo, out SandboxStatus? now) && now.Phase == SandboxPhase.Ready;
            if (!ready) Set(SandboxPhase.Working, Starting);   // a recheck of a sandbox that was ready keeps saying so until it knows otherwise
            string name = await EnsureSandboxAsync(repo, CancellationToken.None, text => Set(SandboxPhase.Working, text));
            await Must(["exec", name, "true"], CancellationToken.None, Long);   // exec starts a stopped sandbox, and does nothing to a running one
            if (!ready) log.LogInformation("The sandbox {Name} is running", name);   // a recheck (every focus, at most once a minute) that finds it still running has nothing new to say
            Set(SandboxPhase.Ready, "Sandbox ready");
            return name;
        }
        catch (InvalidOperationException e) { Set(SandboxPhase.Problem, e.Message); throw; }
        finally { lock (gate) running.Remove(repo); }
    }

    private async Task<string> EnsureSandboxAsync(string repo, CancellationToken ct, Action<string>? progress)
    {
        (int signedIn, string ls) = await Sbx(["ls"], ct);
        if (signedIn != 0) throw NotAvailable($"sbx is not signed in or not running (sbx ls: {LastLine(ls)}). Run: sbx login");
        string name = SandboxName(repo);
        if ((await Sbx(["inspect", name], ct)).Exit == 0) return name;   // mounts are fixed at creation: Rebuild (C7) removes and creates again

        string template = await EnsureTemplateAsync(ct, progress);
        string inside = SandboxPaths.Inside(repo);
        string empty = Path.Combine(home, "sandbox", "empty");
        Directory.CreateDirectory(empty);
        List<string> mounts = [$"{empty}:{inside}/openspec:ro"];
        string attachments = Path.GetFullPath(attachmentsRoot(repo)).TrimEnd('\\');
        if (attachments.StartsWith(repo + "\\", StringComparison.OrdinalIgnoreCase)) mounts.Add($"{empty}:{SandboxPaths.Inside(attachments)}:ro");
        if (Directory.Exists(Path.Combine(repo, ".git"))) mounts.Add($"{Path.Combine(repo, ".git")}:ro");   // a worktree's .git is a file: git does not work inside then
        await Must(["create", "--name", name, "-t", template, "--pull", "never", "--static-mcp", "none", "claude", repo, .. mounts], ct, Long);
        log.LogInformation("Created the sandbox {Name}", name);
        try
        {
            await Must(["policy", "allow", "network", "--sandbox", name, "claude.ai"], ct);   // the login host; the kit allows the rest of Anthropic's
            // git inside follows the host's line endings; the mount has no usable file modes (as agent-sandbox does). From / : --system needs no repository, and in a git worktree
            // (.git is a file) git run in the project folder fails to find one.
            (int found, string crlf) = await Run("git", ["-C", repo, "config", "--get", "core.autocrlf"], ct, "git is not installed.");
            await Must(["exec", "-u", "root", "-w", "/", name, "git", "config", "--system", "core.autocrlf", found == 0 && crlf.Trim().Length > 0 ? crlf.Trim() : "false"], ct);
            await Must(["exec", "-u", "root", "-w", "/", name, "git", "config", "--system", "core.fileMode", "false"], ct);
        }
        catch (InvalidOperationException)
        {   // a sandbox that exists is taken as complete by the next ensure: do not leave a half-made one behind
            try { await Sbx(["rm", "--force", name], CancellationToken.None); }
            catch (InvalidOperationException) { }
            throw;
        }
        return name;
    }

    private async Task<string> EnsureTemplateAsync(CancellationToken ct, Action<string>? progress)
    {
        (_, string templates) = await Sbx(["template", "ls"], ct);
        string[] tag = TemplateTag.Split(':');
        if (Regex.IsMatch(templates, $@"{tag[0]}\s+{tag[1]}")) return TemplateTag;
        (int docker, string info) = await Run("docker", ["info"], ct, "Docker Desktop is not installed (it builds the sandbox image once).");
        if (docker != 0) throw NotAvailable($"Docker Desktop is not running (it builds the sandbox image once: {LastLine(info)}).");

        string folder = Path.Combine(home, "sandbox", "template");
        Directory.CreateDirectory(folder);
        foreach ((string file, string text) in TemplateFiles) File.WriteAllText(Path.Combine(folder, file), text);
        string tar = Path.Combine(home, "sandbox", TemplateTag.Replace(':', '-') + ".tar");
        AppLog.Logger("Chat").LogInformation("Building the sandbox image {Tag} (first time, a few minutes)", TemplateTag);
        progress?.Invoke(Building);
        (int built, string log) = await Run("docker", ["build", "--provenance=false", "-t", TemplateTag, folder], ct, "Docker Desktop is not installed.", Long);
        if (built != 0) throw NotAvailable($"the sandbox image did not build: {LastLine(log)}");
        (int saved, string save) = await Run("docker", ["save", "-o", tar, TemplateTag], ct, "Docker Desktop is not installed.", Long);
        if (saved != 0) throw NotAvailable($"the sandbox image could not be saved: {LastLine(save)}");
        try { await Must(["template", "load", tar], ct, Long); }
        finally { File.Delete(tar); }
        progress?.Invoke(Starting);
        return TemplateTag;
    }

    /// <summary>How long a status call (sbx ls, inspect, docker info) may take, and the calls that build or start things (create, template load, docker build and save, the first exec).</summary>
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(30), Long = TimeSpan.FromMinutes(15);

    private Task<(int Exit, string Output)> Sbx(string[] args, CancellationToken ct, TimeSpan? timeout = null) => Run("sbx", args, ct, "sbx is not installed.", timeout);

    private async Task Must(string[] args, CancellationToken ct, TimeSpan? timeout = null)
    {
        (int exit, string output) = await Sbx(args, ct, timeout);
        if (exit != 0) throw NotAvailable($"sbx {args[0]} failed: {LastLine(output)}");
    }

    private async Task<(int, string)> Run(string file, string[] args, CancellationToken ct, string missing, TimeSpan? timeout = null)
    {
        timeout ??= Short;
        try { return await runner.RunAsync(file, args, ct, timeout); }
        catch (Win32Exception) { throw NotAvailable(missing); }
        catch (TimeoutException) { throw NotAvailable($"{file} {args[0]} did not finish within {(timeout.Value.TotalMinutes >= 1 ? $"{timeout.Value.TotalMinutes:0} minutes" : $"{timeout.Value.TotalSeconds:0} seconds")}."); }
    }

    private static InvalidOperationException NotAvailable(string why) => new("The sandbox is not available: " + why);

    private static string LastLine(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "no output";

    /// <summary>The embedded template file, with LF line endings whatever the checkout did to them (the hash and the build see the same text).</summary>
    private static (string, string) Resource(string name)
    {
        using Stream stream = typeof(SandboxLauncher).Assembly.GetManifestResourceStream("Sandbox." + name) ?? throw new InvalidOperationException($"Sandbox.{name} is not embedded.");
        return (name, new StreamReader(stream).ReadToEnd().Replace("\r\n", "\n"));
    }

    /// <summary>
    /// What the agent is told on every session (appended to its system prompt): the folders mounted empty over the board read as deleted in git inside the sandbox;
    /// they are hidden on purpose, so the agent leaves them alone and reaches the board through its tools. The attachments folder is named when it is in the repository.
    /// </summary>
    private string HiddenNote(string repo)
    {
        string attachments = Path.GetFullPath(attachmentsRoot(repo)).TrimEnd('\\');
        string? inRepo = attachments.StartsWith(repo + "\\", StringComparison.OrdinalIgnoreCase) ? Path.GetRelativePath(repo, attachments).Replace('\\', '/') : null;
        string folders = inRepo is null ? "`openspec/` is" : $"`openspec/` and `{inRepo}/` are";
        return $"Repo Tasks hides parts of this repository from you on purpose: {folders} mounted as empty read-only folders in this sandbox, so git lists every file it tracks there as deleted. " +
               "Those deletions are not real and not a problem: leave them out when you report git status or the state of the work tree (at most say the hidden board folders are left out), " +
               "and never restore, stage or commit them. " +
               "The board (work items, specs and notes) is reached only through the repo-tasks board tools.";
    }

    /// <summary>The agent in the sandbox: the session's folder goes in as the inside path, and paths the agent sends come back as host paths.</summary>
    private sealed class SandboxConnection : IAgentConnection
    {
        private readonly IAgentConnection inner;
        private readonly string command;

        public SandboxConnection(IAgentConnection inner, string command)
        {
            this.inner = inner;
            this.command = command;
            inner.Updated += u => { SandboxPaths.ToHost(u.Raw); Updated?.Invoke(u); };
            inner.Ended += reason => Ended?.Invoke(reason);
        }

        public event Action<SessionUpdate>? Updated;
        public event Action<string>? Ended;
        public Func<PermissionRequest, Task<PermissionOutcome>> RequestPermission { set => inner.RequestPermission = r => { SandboxPaths.ToHost(r.Raw); return value(r); }; }
        public string? Instructions { set => inner.Instructions = value; }
        public Func<McpRequest, Task<McpResponse>>? ServeMcp { set => inner.ServeMcp = value; }   // the board over the pipe (#wi247 C3): answered on the host, as the session's repository

        /// <summary>An agent command the sandbox does not have ends the exec at once: said plainly, not as sbx's last line.</summary>
        public async Task<AgentInfo> InitializeAsync(CancellationToken ct)
        {
            try { return await inner.InitializeAsync(ct); }
            catch (AgentEndedException e) when (NotInPath.IsMatch(e.Message)) { throw new InvalidOperationException(CommandMissing(command, sandboxed: true)); }
        }
        public Task<SessionInfo> NewSessionAsync(string cwd, IReadOnlyList<McpServer> mcp, CancellationToken ct) => inner.NewSessionAsync(SandboxPaths.Inside(cwd), mcp, ct);
        public Task<SessionInfo?> LoadSessionAsync(string sessionId, string cwd, IReadOnlyList<McpServer> mcp, CancellationToken ct) => inner.LoadSessionAsync(sessionId, SandboxPaths.Inside(cwd), mcp, ct);
        public Task<SessionInfo?> ResumeSessionAsync(string sessionId, string cwd, IReadOnlyList<McpServer> mcp, CancellationToken ct) => inner.ResumeSessionAsync(sessionId, SandboxPaths.Inside(cwd), mcp, ct);
        /// <summary>A file the prompt links (resource_link) is named by the path the session sees: its inside form (#wi247 C7).</summary>
        public Task<StopReason> PromptAsync(string sessionId, IReadOnlyList<ContentBlock> content, CancellationToken ct) =>
            inner.PromptAsync(sessionId, [.. content.Select(c => c is { Type: "resource_link", Path: { } p } && !p.StartsWith('/') ? c with { Path = SandboxPaths.Inside(p) } : c)], ct);
        public Task CancelAsync(string sessionId) => inner.CancelAsync(sessionId);
        public Task<System.Text.Json.Nodes.JsonObject?> SetConfigOptionAsync(string sessionId, string configId, string value, CancellationToken ct) => inner.SetConfigOptionAsync(sessionId, configId, value, ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

/// <summary>Where the app's own care of a project's sandbox is: working on it (the text says what), ready, or a problem (the text says why).</summary>
public enum SandboxPhase { Working, Ready, Problem }

/// <summary>What <see cref="SandboxLauncher.StatusOf"/> says.</summary>
public sealed record SandboxStatus(SandboxPhase Phase, string Text)
{
    /// <summary>What the chat panel says: the progress with an ellipsis while it works, else the text.</summary>
    public string Line => Phase == SandboxPhase.Working ? Text + "…" : Text;
}

/// <summary>The project's sandbox as sbx tells it: its name, whether it exists, whether the template image is built, or why sbx cannot say.</summary>
public sealed record SandboxState(string Name, bool Exists, bool ImageBuilt, string? Problem = null);

/// <summary>The real processes, UTF-8 without a BOM on every pipe and no window.</summary>
public sealed class SandboxProcesses : ISandboxRunner
{
    private static readonly UTF8Encoding Utf8 = new(false);

    public async Task<(int Exit, string Output)> RunAsync(string file, IReadOnlyList<string> args, CancellationToken ct, TimeSpan? timeout = null)
    {
        using Process process = Process.Start(Info(file, args, null)) ?? throw new Win32Exception($"{file} did not start.");
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout is { } within) limit.CancelAfter(within);
        try
        {
            process.StandardInput.Close();   // nothing to answer: sbx never waits on a prompt
            Task<string> errors = process.StandardError.ReadToEndAsync(limit.Token);
            string output = await process.StandardOutput.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);
            return (process.ExitCode, output + await errors);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)   // the limit, not the caller
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception) { }   // it ended meanwhile
            throw new TimeoutException($"{file} did not end within {timeout}");
        }
    }

    public IAgentConnection Start(string file, IReadOnlyList<string> args, string cwd, IReadOnlyDictionary<string, string>? env = null)
    {
        ProcessStartInfo start = Info(file, args, cwd);
        foreach ((string key, string value) in env ?? new Dictionary<string, string>()) start.Environment[key] = value;
        Process process = Process.Start(start) ?? throw new InvalidOperationException($"The agent did not start: {file}");
        return new AcpClient(process.StandardOutput, process.StandardInput, process.StandardError, () =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception) { }   // it exited meanwhile
            process.Dispose();
        });
    }

    private static ProcessStartInfo Info(string file, IReadOnlyList<string> args, string? cwd)
    {
        ProcessStartInfo start = new(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
        };
        if (cwd is not null) start.WorkingDirectory = cwd;
        foreach (string a in args) start.ArgumentList.Add(a);
        return start;
    }
}
