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
    /// <summary>Runs a short command to its end: its exit code and its output (stdout then stderr). Throws <see cref="Win32Exception"/> when the program is not installed.</summary>
    Task<(int Exit, string Output)> RunAsync(string file, IReadOnlyList<string> args, CancellationToken ct);

    /// <summary>Starts the agent process with its stdio piped and connects to it over ACP.</summary>
    IAgentConnection Start(string file, IReadOnlyList<string> args, string cwd);
}

/// <summary>Opens the login terminal of a project's sandbox (<see cref="SandboxLauncher.OpenLoginTerminal"/>): the app's one registered action; tests register a fake.</summary>
public delegate void LoginTerminal(string repo);

/// <summary>
/// Runs the chat's agent in the project's Docker sandbox (#wi247 C2, plan section 2.8): one long-lived sandbox per project (rtm-&lt;folder&gt;-&lt;hash&gt;),
/// created on the first chat from the app's template, with openspec/ and the attachments folder covered by an empty read-only folder (hidden) and .git
/// read-only; each chat is one `sbx exec -i &lt;sandbox&gt; &lt;command&gt;` process. When sbx or Docker cannot serve, it says so and starts nothing:
/// only <see cref="ChatSettings.Unsandboxed"/> runs the agent on this computer.
/// </summary>
public sealed class SandboxLauncher(ISandboxRunner runner, Func<ChatSettings> settings, string home, Func<string, string> attachmentsRoot) : IAgentLauncher
{
    private static readonly (string Name, string Text)[] TemplateFiles = [Resource("Dockerfile"), Resource("managed-settings.json")];

    /// <summary>rtm-claude:&lt;hash of the Dockerfile and managed settings&gt;: a change to either builds a new template.</summary>
    public static string TemplateTag { get; } = "rtm-claude:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(TemplateFiles.Select(f => f.Text)))))[..12];

    public static SandboxLauncher Create() => new(new SandboxProcesses(), () => ChatSettings.Load(ChatSettings.DefaultPath), Paths.Home, Notes.NotesApi.AttachmentsRoot);

    /// <summary>rtm-&lt;folder name&gt;-&lt;6 hex of the full path&gt;: one per repository, so two folders with one name never share a sandbox (and its mounts).</summary>
    public static string SandboxName(string repo)
    {
        string full = Path.GetFullPath(repo).TrimEnd('\\');
        string leaf = Regex.Replace(Path.GetFileName(full).ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full.ToLowerInvariant())))[..6];
        return $"rtm-{(leaf.Length > 0 ? leaf[..Math.Min(leaf.Length, 48)].TrimEnd('-') + "-" : "")}{hash}";
    }

    public async Task<IAgentConnection> StartAsync(string cwd, CancellationToken ct, Action<string>? progress = null)
    {
        ChatSettings s = settings();
        string[] command = ChatSettings.Words(s.AgentCommand);
        if (command.Length == 0) throw new InvalidOperationException("No agent command is set in the chat settings.");
        string repo = Path.GetFullPath(cwd).TrimEnd('\\');
        if (s.Unsandboxed) return runner.Start(command[0], command[1..], repo);
        progress?.Invoke(Starting);
        string name = await EnsureSandboxAsync(repo, ct, progress);
        return new SandboxConnection(runner.Start("sbx", ["exec", "-i", name, .. command], repo));   // exec starts a stopped sandbox; its working folder is the repository
    }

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
            return exit == 0 ? (true, $"Removed the sandbox {name}") : (false, $"sbx rm failed: {LastLine(output)}");
        }
        catch (InvalidOperationException e) { return (false, e.Message); }
    }

    /// <summary>Removes the project's sandbox and creates it again from the current template (building the image when it changed): a fresh sandbox, which needs a new login.</summary>
    public async Task<(bool Success, string Message)> RebuildAsync(string repo, CancellationToken ct)
    {
        (bool removed, string why) = await RemoveAsync(repo, ct);
        if (!removed) return (false, why);
        try { return (true, $"Rebuilt the sandbox {await EnsureSandboxAsync(Path.GetFullPath(repo).TrimEnd('\\'), ct, null)}"); }
        catch (InvalidOperationException e) { return (false, e.Message); }
    }

    /// <summary>What the turn's status line says while the sandbox starts, and while its image is built the first time (#wi247 C4).</summary>
    public const string Starting = "Starting the sandbox", Building = "Building the sandbox image (first time, a few minutes)";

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
        await Must(["create", "--name", name, "-t", template, "--pull", "never", "--static-mcp", "none", "claude", repo, .. mounts], ct);
        await Must(["policy", "allow", "network", "--sandbox", name, "claude.ai"], ct);   // the login host; the kit allows the rest of Anthropic's
        // git inside follows the host's line endings; the mount has no usable file modes (as agent-sandbox does)
        (int found, string crlf) = await runner.RunAsync("git", ["-C", repo, "config", "--get", "core.autocrlf"], ct);
        await Must(["exec", "-u", "root", name, "git", "config", "--system", "core.autocrlf", found == 0 && crlf.Trim().Length > 0 ? crlf.Trim() : "false"], ct);
        await Must(["exec", "-u", "root", name, "git", "config", "--system", "core.fileMode", "false"], ct);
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
        (int built, string log) = await runner.RunAsync("docker", ["build", "--provenance=false", "-t", TemplateTag, folder], ct);
        if (built != 0) throw NotAvailable($"the sandbox image did not build: {LastLine(log)}");
        (int saved, string save) = await runner.RunAsync("docker", ["save", "-o", tar, TemplateTag], ct);
        if (saved != 0) throw NotAvailable($"the sandbox image could not be saved: {LastLine(save)}");
        try { await Must(["template", "load", tar], ct); }
        finally { File.Delete(tar); }
        progress?.Invoke(Starting);
        return TemplateTag;
    }

    private Task<(int Exit, string Output)> Sbx(string[] args, CancellationToken ct) => Run("sbx", args, ct, "sbx is not installed.");

    private async Task Must(string[] args, CancellationToken ct)
    {
        (int exit, string output) = await Sbx(args, ct);
        if (exit != 0) throw NotAvailable($"sbx {args[0]} failed: {LastLine(output)}");
    }

    private async Task<(int, string)> Run(string file, string[] args, CancellationToken ct, string missing)
    {
        try { return await runner.RunAsync(file, args, ct); }
        catch (Win32Exception) { throw NotAvailable(missing); }
    }

    private static InvalidOperationException NotAvailable(string why) => new("The sandbox is not available: " + why);

    private static string LastLine(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "no output";

    /// <summary>The embedded template file, with LF line endings whatever the checkout did to them (the hash and the build see the same text).</summary>
    private static (string, string) Resource(string name)
    {
        using Stream stream = typeof(SandboxLauncher).Assembly.GetManifestResourceStream("Sandbox." + name) ?? throw new InvalidOperationException($"Sandbox.{name} is not embedded.");
        return (name, new StreamReader(stream).ReadToEnd().Replace("\r\n", "\n"));
    }

    /// <summary>The agent in the sandbox: the session's folder goes in as the inside path, and paths the agent sends come back as host paths.</summary>
    private sealed class SandboxConnection : IAgentConnection
    {
        private readonly IAgentConnection inner;

        public SandboxConnection(IAgentConnection inner)
        {
            this.inner = inner;
            inner.Updated += u => { SandboxPaths.ToHost(u.Raw); Updated?.Invoke(u); };
            inner.Ended += reason => Ended?.Invoke(reason);
        }

        public event Action<SessionUpdate>? Updated;
        public event Action<string>? Ended;
        public Func<PermissionRequest, Task<PermissionOutcome>> RequestPermission { set => inner.RequestPermission = r => { SandboxPaths.ToHost(r.Raw); return value(r); }; }
        public Func<McpRequest, Task<McpResponse>>? ServeMcp { set => inner.ServeMcp = value; }   // the board over the pipe (#wi247 C3): answered on the host, as the session's repository

        public Task<AgentInfo> InitializeAsync(CancellationToken ct) => inner.InitializeAsync(ct);
        public Task<SessionInfo> NewSessionAsync(string cwd, IReadOnlyList<McpServer> mcp, CancellationToken ct) => inner.NewSessionAsync(SandboxPaths.Inside(cwd), mcp, ct);
        public Task<SessionInfo?> LoadSessionAsync(string sessionId, string cwd, IReadOnlyList<McpServer> mcp, CancellationToken ct) => inner.LoadSessionAsync(sessionId, SandboxPaths.Inside(cwd), mcp, ct);
        /// <summary>A file the prompt links (resource_link) is named by the path the session sees: its inside form (#wi247 C7).</summary>
        public Task<StopReason> PromptAsync(string sessionId, IReadOnlyList<ContentBlock> content, CancellationToken ct) =>
            inner.PromptAsync(sessionId, [.. content.Select(c => c is { Type: "resource_link", Path: { } p } && !p.StartsWith('/') ? c with { Path = SandboxPaths.Inside(p) } : c)], ct);
        public Task CancelAsync(string sessionId) => inner.CancelAsync(sessionId);
        public Task<System.Text.Json.Nodes.JsonObject?> SetConfigOptionAsync(string sessionId, string configId, string value, CancellationToken ct) => inner.SetConfigOptionAsync(sessionId, configId, value, ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

/// <summary>The project's sandbox as sbx tells it: its name, whether it exists, whether the template image is built, or why sbx cannot say.</summary>
public sealed record SandboxState(string Name, bool Exists, bool ImageBuilt, string? Problem = null);

/// <summary>The real processes, UTF-8 without a BOM on every pipe and no window.</summary>
public sealed class SandboxProcesses : ISandboxRunner
{
    private static readonly UTF8Encoding Utf8 = new(false);

    public async Task<(int Exit, string Output)> RunAsync(string file, IReadOnlyList<string> args, CancellationToken ct)
    {
        using Process process = Process.Start(Info(file, args, null)) ?? throw new Win32Exception($"{file} did not start.");
        process.StandardInput.Close();   // nothing to answer: sbx never waits on a prompt
        Task<string> errors = process.StandardError.ReadToEndAsync(ct);
        string output = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return (process.ExitCode, output + await errors);
    }

    public IAgentConnection Start(string file, IReadOnlyList<string> args, string cwd)
    {
        Process process = Process.Start(Info(file, args, cwd)) ?? throw new InvalidOperationException($"The agent did not start: {file}");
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
