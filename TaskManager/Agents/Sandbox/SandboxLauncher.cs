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

    /// <summary>
    /// #wi280 I: runs a command to its end in <paramref name="cwd"/> (null: the app's), telling <paramref name="output"/> each piece of its output (stdout and stderr, as they come); answers the exit code. Throws
    /// <see cref="Win32Exception"/> when the program is not installed. The default runs it by <see cref="RunAsync"/> and tells the output once it ended.
    /// </summary>
    async Task<int> RunStreamAsync(string file, IReadOnlyList<string> args, string? cwd, Action<string> output, CancellationToken ct)
    {
        (int exit, string text) = await RunAsync(file, args, ct);
        if (text.Length > 0) output(text);
        return exit;
    }

    /// <summary>Starts the agent process with its stdio piped and connects to it over ACP; <paramref name="env"/> is added to its environment.</summary>
    IAgentConnection Start(string file, IReadOnlyList<string> args, string cwd, IReadOnlyDictionary<string, string>? env = null);
}

/// <summary>Opens the login terminal of a chat's sandbox (<see cref="SandboxLauncher.OpenLoginTerminal"/>): the app's one registered action; tests register a fake.</summary>
public delegate void LoginTerminal(string repo, string chat);

/// <summary>
/// Runs the chat's agent in a Docker sandbox of its own (#wi247 C2, plan section 2.8; #wi280: a sandbox is at the level of an agent's context, one per chat): rtm-&lt;folder&gt;-&lt;hash&gt;-c&lt;chat key&gt;,
/// created from the app's template when the chat's input opens (or at its first send), with openspec/ and the attachments folder covered by an empty read-only folder (hidden) and .git
/// read-only, or with the item's worktree mounted (the item's worktree mounts); each chat is one `sbx exec -i &lt;sandbox&gt; &lt;command&gt;` process. A chat that is continued uses the sandbox it has.
/// When sbx or Docker cannot serve, it says so and starts nothing: only <see cref="ChatSettings.Unsandboxed"/> runs the agent on this computer.
/// </summary>
public sealed partial class SandboxLauncher(ISandboxRunner runner, Func<ChatSettings> settings, string home, Func<string, string> attachmentsRoot, TimeProvider? time = null) : IAgentLauncher
{
    private readonly ILogger log = AppLog.Logger("Chat");
    private readonly TimeProvider clock = time ?? TimeProvider.System;

    private static readonly (string Name, string Text)[] TemplateFiles = [Resource("Dockerfile"), Resource("managed-settings.json")];

    /// <summary>rtm-claude:&lt;hash of the Dockerfile and managed settings&gt;: a change to either builds a new template.</summary>
    public static string TemplateTag { get; } = "rtm-claude:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(TemplateFiles.Select(f => f.Text)))))[..12];

    private static SandboxLauncher? shared;

    /// <summary>The app's one launcher, whatever window asks: it keeps one sandbox ensure per sandbox and its state, so a second window never starts a second create.</summary>
    public static SandboxLauncher Create() => shared ??= new(new SandboxProcesses(), () => ChatSettings.Load(ChatSettings.DefaultPath), Paths.Home, Notes.NotesApi.AttachmentsRoot);

    /// <summary>
    /// rtm-&lt;folder name&gt;-&lt;6 hex of the full path&gt;: the name every sandbox of a repository starts with, so two folders with one name never share a sandbox (and its mounts). The folder name is cut at 44
    /// characters: with the chat's <c>-c&lt;key&gt;</c> the name stays within 63, the longest a host name may be.
    /// </summary>
    public static string SandboxName(string repo)
    {
        string full = Path.GetFullPath(repo).TrimEnd('\\');
        string leaf = Regex.Replace(Path.GetFileName(full).ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full.ToLowerInvariant())))[..6];
        return $"rtm-{(leaf.Length > 0 ? leaf[..Math.Min(leaf.Length, 44)].TrimEnd('-') + "-" : "")}{hash}";
    }

    /// <summary>A new chat's sandbox key: 6 lowercase hex, which an sbx name allows. Kept in the chat file's head, so a chat continued after a restart finds its sandbox.</summary>
    public static string NewChatKey() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3));

    /// <summary>Whether <paramref name="key"/> can be a chat's sandbox key (lowercase letters and digits, as sbx names are): a key read from a file is checked before it names anything.</summary>
    public static bool IsChatKey(string? key) => key is { Length: > 0 and <= 16 } && key.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9'));

    /// <summary>&lt;repository's name&gt;-c&lt;key&gt;: the sandbox of one chat.</summary>
    public static string SandboxName(string repo, string chat) => $"{SandboxName(repo)}-c{chat}";

    /// <summary>The agent of a chat nobody keyed (the interface's own entry): a sandbox of its own, project mounts. The app's chats come through the overload with their key.</summary>
    public Task<IAgentConnection> StartAsync(string cwd, CancellationToken ct, Action<string>? progress = null) => StartAsync(cwd, NewChatKey(), null, null, ct, progress);

    /// <summary>
    /// The agent for chat <paramref name="chat"/> in its own sandbox. <paramref name="item"/>: the chat works in that work item's worktree (the sandbox mounts it, and the session's folder is <see cref="WorktreePath"/>);
    /// null: the repository. A sandbox the chat's input made ready (<see cref="Keep"/>) is used as it is; else it is made now. Unsandboxed, only the worktree is made and the agent runs on this computer.
    /// </summary>
    public async Task<IAgentConnection> StartAsync(string repo, string chat, int? item, string? model, CancellationToken ct, Action<string>? progress = null)
    {
        ChatSettings s = settings();
        string[] command = ChatSettings.Words(s.AgentCommand);
        if (command.Length == 0) throw new InvalidOperationException("No agent command is set in the chat settings.");
        repo = Key(repo);
        if (s.Unsandboxed)
        {
            string folder = item is int wi ? (await EnsureWorktreeAsync(repo, wi, ct)).Worktree : repo;
            try { return runner.Start(command[0], command[1..], folder, CommitIdentity(model)); }
            catch (Win32Exception) { throw new InvalidOperationException(CommandMissing(command[0], sandboxed: false)); }   // not .NET's "An error occurred trying to start process ..."
        }
        string name = SandboxName(repo, chat);
        if (!IsReady(name, item))
        {   // not made ready ahead (or the worktree switch changed since): joins the ensure that is running, else makes it now
            progress?.Invoke(Starting);
            await EnsureAsync(repo, chat, item, progress, ct);
        }
        await SetCommitIdentityInAsync(name, model, ct);   // git config in the sandbox, not the environment: an env var would beat a later change of it
        string start = item is int w ? WorktreePath(repo, w) : repo;
        return new SandboxConnection(runner.Start("sbx", ["exec", "-i", name, .. command], start), command[0]) { Instructions = HiddenNote(repo) };   // exec starts a stopped sandbox; its working folder is the repository (or the item's worktree)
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
    public async Task<bool> SetCommitIdentityAsync(string repo, string chat, string? model, CancellationToken ct)
    {
        if (settings().Unsandboxed) return false;
        await SetCommitIdentityInAsync(SandboxName(repo, chat), model, ct);
        return true;
    }

    private async Task SetCommitIdentityInAsync(string name, string? model, CancellationToken ct)
    {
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
    }

    /// <summary>What the owner reads when the agent command does not exist where the agent runs (#wi247): the command, and where to change it.</summary>
    public static string CommandMissing(string command, bool sandboxed) =>
        $"The agent command '{command}' was not found {(sandboxed ? "in the chat's sandbox" : "on this computer")}. Check Settings → Connection → Agent command.";

    /// <summary>sbx exec's last line when the command is not in the sandbox: "executable file `x` not found in $PATH: No such file or directory".</summary>
    private static readonly Regex NotInPath = new(@"executable file .* not found in \$PATH", RegexOptions.CultureInvariant);

    // ── the owner's actions from the chat's Settings (#wi247 C7): Log in on the current chat's sandbox, Remove and Rebuild on every sandbox of the project ──

    /// <summary>"Log in": a visible terminal running Claude's login inside the chat's sandbox (sbx keeps the login for every sandbox, as a global secret; the app never sees it). cmd /k keeps the window to read the outcome.</summary>
    public static (string File, string[] Args) LoginCommand(string repo, string chat) => ("cmd.exe", ["/k", "sbx", "exec", "-it", SandboxName(repo, chat), "claude", "auth", "login"]);

    /// <summary>Opens <see cref="LoginCommand"/> in its own console window.</summary>
    public static void OpenLoginTerminal(string repo, string chat)
    {
        (string file, string[] args) = LoginCommand(repo, chat);
        ProcessStartInfo start = new(file) { UseShellExecute = true };
        foreach (string a in args) start.ArgumentList.Add(a);
        Process.Start(start)?.Dispose();
    }

    /// <summary>
    /// Log in from the Settings or from a refused turn: the chat's sandbox is created first when it is not there yet (there is nothing to exec into otherwise; the image is built the first time,
    /// <paramref name="progress"/> says so), then <paramref name="open"/> opens the terminal. Returns why nothing opened, or null.
    /// </summary>
    public async Task<string?> LogInAsync(string repo, string chat, int? item, LoginTerminal open, Action<string>? progress, CancellationToken ct)
    {
        progress?.Invoke(Starting);
        try { await EnsureAsync(repo, chat, item, progress, ct); }
        catch (InvalidOperationException e) { return e.Message; }
        return Open(open, repo, chat);
    }

    /// <summary>Runs the login terminal action; the reason when it did not open, else null.</summary>
    public static string? Open(LoginTerminal open, string repo, string chat)
    {
        try { open(repo, chat); return null; }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { return $"The login terminal did not open: {e.Message}"; }
    }

    /// <summary>Whether the chat's sandbox exists and the template image is built: read only (sbx inspect, sbx template ls); a problem (sbx missing, signed out) is said instead.</summary>
    public async Task<SandboxState> StateAsync(string repo, string chat, CancellationToken ct)
    {
        string name = SandboxName(repo, chat);
        try
        {
            bool exists = (await Sbx(["inspect", name], ct)).Exit == 0;
            (_, string templates) = await Sbx(["template", "ls"], ct);
            string[] tag = TemplateTag.Split(':');
            return new SandboxState(name, exists, Regex.IsMatch(templates, $@"{tag[0]}\s+{tag[1]}"));
        }
        catch (InvalidOperationException e) { return new SandboxState(name, false, false, e.Message); }
    }

    /// <summary>
    /// Removes every sandbox of the project: sbx rm --force on each one sbx lists under <see cref="SandboxName(string)"/> (the chats' sandboxes, and the project's and items' of before this change). The chats make theirs again when next used.
    /// </summary>
    public async Task<(bool Success, string Message)> RemoveAsync(string repo, CancellationToken ct)
    {
        string prefix = SandboxName(repo);
        try
        {
            await RequireSbxAsync(ct);
            (_, string listed) = await Sbx(["ls", "-q"], ct);
            string[] names = [.. listed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(n => n == prefix || n.StartsWith(prefix + "-", StringComparison.Ordinal))];
            List<string> failed = [];
            foreach (string name in names)
            {
                (int exit, string output) = await Sbx(["rm", "--force", name], ct);
                if (exit == 0) Forget(name);   // "Sandbox ready" is no longer true
                else failed.Add($"{name}: {LastLine(output)}");
            }
            return failed.Count > 0 ? (false, $"sbx rm failed: {string.Join("; ", failed)}")
                : (true, names.Length == 0 ? "This project has no sandbox" : names.Length == 1 ? $"Removed the sandbox {names[0]}" : $"Removed {names.Length} sandboxes");
        }
        catch (InvalidOperationException e) { return (false, e.Message); }
    }

    /// <summary>Removes the project's sandboxes and builds the template image when it changed: each chat makes a fresh sandbox of its own when it is next used.</summary>
    public async Task<(bool Success, string Message)> RebuildAsync(string repo, CancellationToken ct)
    {
        (bool removed, string said) = await RemoveAsync(repo, ct);
        if (!removed) return (false, said);
        try { await EnsureTemplateAsync(ct, null); return (true, $"{said}; the image is ready, and each chat makes its sandbox when next used"); }
        catch (InvalidOperationException e) { return (false, e.Message); }
    }

    /// <summary>
    /// A chat's sandbox is not needed: its file was removed (pruned to the trash), or its input closed with nothing sent (sbx rm --force). In the background; a failure is logged, never raised. Returns the task only so a test can wait for it.
    /// </summary>
    public Task RemoveChat(string repo, string chat)
    {
        string name = SandboxName(Key(repo), chat);
        Forget(name);   // "ready" is no longer true, whoever asks meanwhile
        return Task.Run(async () =>
        {
            try
            {
                if (settings().Unsandboxed) return;
                (int exit, string output) = await Sbx(["rm", "--force", name], CancellationToken.None);
                if (exit == 0) Forget(name);
                else log.LogInformation("The sandbox {Name} of a removed chat was not removed: {Why}", name, LastLine(output));
            }
            catch (InvalidOperationException e) { log.LogInformation("The sandbox {Name} of a removed chat was not removed: {Why}", name, e.Message); }
        });
    }

    /// <summary>
    /// When a project opens, in the background: the template image made ready, then the project's spare sandbox (<see cref="SpareKey"/>) built ahead, so a new chat's first send finds a sandbox ready. Never blocks, never throws;
    /// a problem is one log line (and the spare's status). Returns the task only so a test can wait for it.
    /// </summary>
    public Task Prepare(string repo) => Task.Run(async () =>
    {
        try
        {
            if (settings().Unsandboxed) return;
            await RequireSbxAsync(CancellationToken.None);
            await EnsureTemplateAsync(CancellationToken.None, null);
        }
        catch (InvalidOperationException e) { log.LogWarning("The sandbox image was not made ready: {Why}", e.Message); return; }
        if (SpareKey(repo) is { } spare) await Keep(repo, spare);
    });

    // ── the spare (#wi280): a sandbox built ahead with the plain project mounts, which the next new chat takes at its first send ──

    private readonly Dictionary<string, string> spares = new(StringComparer.OrdinalIgnoreCase);   // per project name: the key of its spare

    private string SpareFile(string repo) => Path.Combine(home, "sandbox", "spare", SandboxName(Key(repo)));

    /// <summary>The key of the project's spare sandbox: the one kept in its marker file (so a restart reuses the sandbox), else a new one. Null when the project runs unsandboxed. Looking does not take it.</summary>
    public string? SpareKey(string repo)
    {
        if (settings().Unsandboxed) return null;
        lock (gate) return SpareLocked(repo);
    }

    private string SpareLocked(string repo)
    {
        string name = SandboxName(Key(repo));
        if (spares.TryGetValue(name, out string? key)) return key;
        try { if (File.ReadAllText(SpareFile(repo)).Trim() is { } kept && IsChatKey(kept)) return spares[name] = kept; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return NewSpare(repo);
    }

    private string NewSpare(string repo)
    {
        string key = NewChatKey();
        spares[SandboxName(Key(repo))] = key;
        try { Directory.CreateDirectory(Path.GetDirectoryName(SpareFile(repo))!); File.WriteAllText(SpareFile(repo), key); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // not remembered across a restart: the next start makes another spare
        return key;
    }

    /// <summary>
    /// A new chat sends its first prompt: it takes the spare (its key is the chat's from now on) and the next spare is built in the background. Null when unsandboxed. Two chats at once never get the same key: the swap is under the lock.
    /// </summary>
    public string? TakeSpare(string repo)
    {
        if (settings().Unsandboxed) return null;
        string taken, next;
        lock (gate) { taken = SpareLocked(repo); next = NewSpare(repo); }
        _ = Keep(repo, next);
        return taken;
    }

    /// <summary>How long a chat's sandbox may stay unused before the app removes it.</summary>
    public static readonly TimeSpan IdleFor = TimeSpan.FromDays(7);

    /// <summary>
    /// Removes the sandboxes of chats whose last activity (<paramref name="chats"/>: the chat's sandbox key and when its file was last written) is <see cref="IdleFor"/> ago or more: at most once a day per project, in the background.
    /// Never the spare, never a sandbox this run of the app has used (a live chat's, or a turn's). A chat whose sandbox is gone makes a new one when it is next used and its session continues from its stored turns (#wi263).
    /// Returns the task only so a test can wait for it.
    /// </summary>
    public Task RemoveIdle(string repo, Func<IEnumerable<(string Chat, DateTime LastActive)>> chats) => Task.Run(async () =>
    {
        try
        {
            if (settings().Unsandboxed) return;
            string stamp = Path.Combine(home, "sandbox", "idle", SandboxName(Key(repo)));
            DateTimeOffset now = clock.GetUtcNow();
            try { if (DateTimeOffset.TryParse(File.ReadAllText(stamp), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out DateTimeOffset at) && now - at < TimeSpan.FromDays(1)) return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            await RequireSbxAsync(CancellationToken.None);
            (_, string listed) = await Sbx(["ls", "-q"], CancellationToken.None);
            HashSet<string> present = [.. listed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
            string? spare = SpareKey(repo);
            foreach (var chat in chats().Where(c => IsChatKey(c.Chat) && c.Chat != spare).GroupBy(c => c.Chat, c => c.LastActive))
            {
                string name = SandboxName(Key(repo), chat.Key);
                bool used;
                lock (gate) used = statuses.ContainsKey(name) || running.ContainsKey(name);
                if (used || !present.Contains(name) || now - new DateTimeOffset(chat.Max().ToUniversalTime()) < IdleFor) continue;
                (int exit, string output) = await Sbx(["rm", "--force", name], CancellationToken.None);
                if (exit == 0) { Forget(name); log.LogInformation("The sandbox {Name} was removed: its chat was not used for {Days} days", name, IdleFor.Days); }
                else log.LogInformation("The idle sandbox {Name} was not removed: {Why}", name, LastLine(output));
            }
            Directory.CreateDirectory(Path.GetDirectoryName(stamp)!);
            File.WriteAllText(stamp, now.ToString("o", System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { log.LogInformation("Idle sandboxes were not looked at: {Why}", e.Message); }
    });

    /// <summary>What the turn's status line says while the sandbox starts, and while its image is built the first time (#wi247 C4).</summary>
    public const string Starting = "Starting the sandbox", Building = "Building the sandbox image (first time, a few minutes)";

    // ── a chat's sandbox kept ready (#wi247): the chat's input starts it in the background, so it is ready when the owner sends; one ensure per sandbox at a time, whoever asks joins it ──

    private readonly object gate = new();
    private readonly Dictionary<string, Running> running = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SandboxStatus> statuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> readyAs = new(StringComparer.OrdinalIgnoreCase);   // what a sandbox that is ready was mounted for (MountsOf)

    /// <summary>The state of a chat's sandbox changed (said by <see cref="StatusOf"/>); raised on any thread.</summary>
    public event Action? StatusChanged;

    /// <summary>What the app last did to the chat's own sandbox: starting, ready, or why not. Null before it did anything to that one (or unsandboxed): never another chat's.</summary>
    public SandboxStatus? StatusOf(string repo, string chat) { lock (gate) return statuses.GetValueOrDefault(SandboxName(Key(repo), chat)); }

    /// <summary>
    /// Makes the chat's sandbox ready in the background: created (the image built, the item's worktree made) when missing, started when stopped. Not when the project runs unsandboxed. Never blocks, never throws:
    /// a problem (sbx missing or signed out, Docker not running) is a warning in the log and a <see cref="SandboxStatus"/>; a second call for the sandbox joins the running one.
    /// <paramref name="item"/>: the chat works in that work item's worktree. Returns the task only so a test can wait for it.
    /// </summary>
    public Task Keep(string repo, string chat, int? item = null) => Task.Run(async () =>
    {
        try
        {
            if (settings().Unsandboxed) return;
            await EnsureAsync(repo, chat, item, null, CancellationToken.None);
        }
        catch (Exception e) { AppLog.Logger("Chat").LogWarning("The sandbox for a chat of {Repo} was not made ready: {Why}", repo, e.Message); }   // its status already says why; this is the one log line
    });

    private readonly Dictionary<string, DateTimeOffset> lastEnsure = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Looks at the chat's sandbox again (its input opened): sbx stops an idle sandbox, so "ready" goes stale. At most once a minute per sandbox; the first time it is the ensure itself, so a chat whose input opens has
    /// its sandbox made. It is <see cref="Keep"/>, so a stopped sandbox is started and a missing one made, and "ready" stays on screen until the answer. Returns at once; the task (like <see cref="Keep"/>'s, only for a test
    /// to wait for) ends with the look, and is already done when nothing was to be asked.
    /// </summary>
    public Task Recheck(string repo, string chat, int? item = null)
    {
        lock (gate) if (lastEnsure.TryGetValue(SandboxName(Key(repo), chat), out DateTimeOffset at) && clock.GetUtcNow() - at < RecheckEvery) return Task.CompletedTask;
        return Keep(repo, chat, item);
    }

    private static string Key(string repo) => Path.GetFullPath(repo).TrimEnd('\\');

    /// <summary>The sandbox <paramref name="name"/> was removed: its status and what is remembered of its mounts go.</summary>
    private void Forget(string name)
    {
        lock (gate)
        {
            statuses.Remove(name);
            readyAs.Remove(name);
            lastEnsure.Remove(name);
        }
        try { File.Delete(MountsFile(name)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        StatusChanged?.Invoke();
    }

    private sealed class Running { public Task<string> Task = null!; public Action<string>? Progress; public string? Last; public string Mounts = ""; }

    /// <summary>Whether the sandbox was found ready for <paramref name="item"/>'s mounts and no ensure runs: a send then goes straight to the agent.</summary>
    private bool IsReady(string name, int? item)
    {
        lock (gate) return !running.ContainsKey(name) && statuses.GetValueOrDefault(name) is { Phase: SandboxPhase.Ready } && readyAs.GetValueOrDefault(name) == MountsOf(item);
    }

    /// <summary>What a sandbox is mounted for: the repository, or work item N's worktree.</summary>
    private static string MountsOf(int? item) => item is int wi ? "wi" + wi : "project";

    /// <summary>The file that remembers what a sandbox was created with (mounts are fixed at creation): a chat whose worktree switch changed before its first prompt gets its sandbox made again.</summary>
    private string MountsFile(string name) => Path.Combine(home, "sandbox", "chats", name);

    /// <summary>
    /// The ensure of the chat's sandbox (created, then started): the running one when there is one for these mounts, else a new one. <paramref name="progress"/> hears what it says from here on. Answers the sandbox's name;
    /// throws <see cref="InvalidOperationException"/> with the reason when it cannot be made (<see cref="Keep"/> is the same without the throw).
    /// </summary>
    public async Task<string> EnsureAsync(string repo, string chat, int? item, Action<string>? progress, CancellationToken ct)
    {
        string root = Key(repo), name = SandboxName(root, chat), mounts = MountsOf(item);
        while (true)
        {
            Running? other = null;
            Running? run;
            string? last = null;
            lock (gate)
            {
                running.TryGetValue(name, out run);
                if (run is not null && run.Mounts != mounts) other = run;   // the worktree switch changed while one runs: that one ends first, then this one looks again
                else
                {
                    if (run is null)
                    {
                        running[name] = run = new Running { Mounts = mounts };
                        lastEnsure[name] = clock.GetUtcNow();
                        Running mine = run;
                        run.Task = Task.Run(() => RunEnsureAsync(root, name, item, mine));
                    }
                    if (progress is not null) run.Progress += progress;
                    last = run.Last;
                }
            }
            if (other is not null)
            {
                try { await other.Task.WaitAsync(ct); }
                catch (InvalidOperationException) { }   // its own callers hear why
                continue;
            }
            if (progress is not null && last is not null) progress(last);
            return await run!.Task.WaitAsync(ct);
        }
    }

    private async Task<string> RunEnsureAsync(string repo, string name, int? item, Running run)
    {
        void Set(SandboxPhase phase, string text)
        {
            Action<string>? to = null;
            lock (gate)
            {
                statuses[name] = new SandboxStatus(phase, text);
                if (phase == SandboxPhase.Ready) readyAs[name] = MountsOf(item);
                if (phase == SandboxPhase.Working) { run.Last = text; to = run.Progress; }
            }
            StatusChanged?.Invoke();
            to?.Invoke(text);
        }
        try
        {
            bool ready;
            lock (gate) ready = statuses.TryGetValue(name, out SandboxStatus? now) && now.Phase == SandboxPhase.Ready && readyAs.GetValueOrDefault(name) == MountsOf(item);
            if (!ready) Set(SandboxPhase.Working, Starting);   // a recheck of a sandbox that was ready keeps saying so until it knows otherwise
            await EnsureSandboxAsync(name, repo, item, CancellationToken.None, text => Set(SandboxPhase.Working, text));
            await Must(["exec", name, "true"], CancellationToken.None, Long);   // exec starts a stopped sandbox, and does nothing to a running one
            if (!ready) log.LogInformation("The sandbox {Name} is running", name);   // a recheck that finds it still running has nothing new to say
            Set(SandboxPhase.Ready, "Sandbox ready");
            return name;
        }
        catch (InvalidOperationException e) { Set(SandboxPhase.Problem, e.Message); throw; }
        finally { lock (gate) running.Remove(name); }
    }

    /// <summary>
    /// The chat's sandbox exists with the mounts <paramref name="item"/> says (the repository, or the item's worktree: made on the host when missing, with the careful mounts of the spike #n1141), made when missing,
    /// and made again when it was created for the other mounts.
    /// </summary>
    private async Task EnsureSandboxAsync(string name, string repo, int? item, CancellationToken ct, Action<string>? progress)
    {
        await RequireSbxAsync(ct);
        ItemFolders? folders = item is int wi ? await PrepareItemAsync(name, repo, wi, ct) : null;
        string want = MountsOf(item);
        if ((await Sbx(["inspect", name], ct)).Exit == 0)
        {
            string file = MountsFile(name);
            string? have = File.Exists(file) ? File.ReadAllText(file).Trim() : null;   // none: made before it was remembered, taken as right
            if (have is null || have == want)   // mounts are fixed at creation
            {
                await ApplyNetworkRulesAsync(name, ct);   // #wi280 L: a sandbox made before the current rules gets them without a Rebuild
                return;
            }
            log.LogInformation("The sandbox {Name} is made again: it was created for {Have}, the chat works in {Want} now", name, have, want);
            await Must(["rm", "--force", name], ct);
        }

        string template = await EnsureTemplateAsync(ct, progress);
        string inside = SandboxPaths.Inside(repo);
        string empty = EmptyFolder();
        if (folders is { } f) await CreateSandboxAsync(name, repo, template, f.Worktree, ItemMounts(repo, item!.Value, f, empty), ct);
        else
        {
            List<string> mounts = [$"{empty}:{inside}/openspec:ro"];
            string attachments = Path.GetFullPath(attachmentsRoot(repo)).TrimEnd('\\');
            if (attachments.StartsWith(repo + "\\", StringComparison.OrdinalIgnoreCase)) mounts.Add($"{empty}:{SandboxPaths.Inside(attachments)}:ro");
            if (Directory.Exists(Path.Combine(repo, ".git"))) mounts.Add($"{Path.Combine(repo, ".git")}:ro");   // a worktree's .git is a file: git does not work inside then
            await CreateSandboxAsync(name, repo, template, repo, mounts, ct);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(MountsFile(name))!);
        File.WriteAllText(MountsFile(name), want);
    }

    private async Task RequireSbxAsync(CancellationToken ct)
    {
        (int signedIn, string ls) = await Sbx(["ls"], ct);
        if (signedIn != 0) throw NotAvailable($"sbx is not signed in or not running (sbx ls: {LastLine(ls)}). Run: sbx login");
    }

    private string EmptyFolder()
    {
        string empty = Path.Combine(home, "sandbox", "empty");
        Directory.CreateDirectory(empty);
        return empty;
    }

    /// <summary>
    /// sbx create, then what every sandbox gets (#wi280 L: at each create, because the rules go with the sandbox): the network rules, and git's line endings.
    /// A step that fails removes the half-made sandbox, so the next ensure does not take it as complete.
    /// </summary>
    private async Task CreateSandboxAsync(string name, string repo, string template, string workspace, IReadOnlyList<string> mounts, CancellationToken ct)
    {
        await Must(["create", "--name", name, "-t", template, "--pull", "never", "--static-mcp", "none", "--memory", ChatMemory, "claude", workspace, .. mounts], ct, Long);
        log.LogInformation("Created the sandbox {Name}", name);
        try
        {
            await ApplyNetworkRulesAsync(name, ct);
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
    }

    /// <summary>
    /// #wi280 L (decisions #n1141, #n1167): nothing stops the agent's work, so the sandbox may reach every host ("**"), and its git pushes are refused by the network policy itself, whatever Claude Code does:
    /// the smart-HTTP receive-pack (any method) and the advertisement a push starts with, on any host, and port 22 (ssh). Deny beats allow. Run at each create and each ensure of an existing sandbox;
    /// sbx answers "already covered" (exit 0) to a rule it holds, so it is idempotent.
    /// </summary>
    private async Task ApplyNetworkRulesAsync(string name, CancellationToken ct)
    {
        await Must(["policy", "allow", "network", "--sandbox", name, "**"], ct);
        await Must(["policy", "deny", "network", "--sandbox", name, "**", "--method", "ANY", "--path", "/**/git-receive-pack"], ct);
        await Must(["policy", "deny", "network", "--sandbox", name, "**", "--method", "ANY", "--path", "/**/info/refs", "--query", "service=git-receive-pack"], ct);
        await Must(["policy", "deny", "network", "--sandbox", name, "**:22"], ct);
    }

    /// <summary>The memory a chat's sandbox may use (sbx's default is half of the computer's, for every sandbox at once).</summary>
    public const string ChatMemory = "4g";

    private readonly SemaphoreSlim building = new(1, 1);   // the image is built once at a time: the background build when a project opens, and a chat's create that arrives meanwhile, wait for one another

    private async Task<string> EnsureTemplateAsync(CancellationToken ct, Action<string>? progress)
    {
        await building.WaitAsync(ct);
        try { return await BuildTemplateAsync(ct, progress); }
        finally { building.Release(); }
    }

    private async Task<string> BuildTemplateAsync(CancellationToken ct, Action<string>? progress)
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

/// <summary>Where the app's own care of a chat's sandbox is: working on it (the text says what), ready, or a problem (the text says why).</summary>
public enum SandboxPhase { Working, Ready, Problem }

/// <summary>What <see cref="SandboxLauncher.StatusOf"/> says.</summary>
public sealed record SandboxStatus(SandboxPhase Phase, string Text)
{
    /// <summary>What the chat panel says: the progress with an ellipsis while it works, else the text.</summary>
    public string Line => Phase == SandboxPhase.Working ? Text + "…" : Text;
}

/// <summary>A chat's sandbox as sbx tells it: its name, whether it exists, whether the template image is built, or why sbx cannot say.</summary>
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

    public async Task<int> RunStreamAsync(string file, IReadOnlyList<string> args, string? cwd, Action<string> output, CancellationToken ct)
    {
        using Process process = Process.Start(Info(file, args, cwd)) ?? throw new Win32Exception($"{file} did not start.");
        object gate = new();
        async Task Pump(StreamReader from)
        {
            char[] buffer = new char[1024];
            for (int read; (read = await from.ReadAsync(buffer.AsMemory(), CancellationToken.None)) > 0;)
                lock (gate) output(new string(buffer, 0, read));
        }
        try
        {
            process.StandardInput.Close();
            Task both = Task.WhenAll(Pump(process.StandardOutput), Pump(process.StandardError));
            await process.WaitForExitAsync(ct);
            await both;
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception) { }   // it ended meanwhile
            throw;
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
