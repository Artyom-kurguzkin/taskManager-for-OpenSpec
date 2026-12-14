using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TaskManager.Helpers;

namespace TaskManager.Agents;

/// <summary>
/// The chat panel's per-computer settings (#wi247), in their own chat-settings.json in the app folder (<see cref="Paths.Home"/>; RTM_HOME moves it for tests and checks).
/// Read on every agent start, so a change applies to the next chat. The chat's Settings page (#wi247 C7; #wi255 1.16 a page, no longer a popover) writes it; per project (by its full path) it keeps the board tools switched off
/// and auto-answer, the security settings that stay on this computer.
/// </summary>
public sealed record ChatSettings
{
    public const string DefaultCommand = "claude-agent-acp";
    /// <summary>Overrides <see cref="AgentCommand"/> when set (the hidden-app checks point it at tests/fake-acp-agent.ps1).</summary>
    public const string CommandVariable = "RTM_AGENT_COMMAND";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string DefaultPath => Path.Combine(Paths.Home, "chat-settings.json");

    /// <summary>The command that starts the agent: inside the sandbox (sbx exec -i), or on this computer when <see cref="Unsandboxed"/>.</summary>
    public string AgentCommand { get; init; } = DefaultCommand;

    /// <summary>"Run agents without a sandbox": off by default; the only way an agent runs on the host. Never turned on by a missing sandbox.</summary>
    public bool Unsandboxed { get; init; }

    /// <summary>The model the chat last ran (its name as the model list shows it; #wi217 1.9): the agent's commits are by <c>agent [model]</c> from its first one, before the new session says which model it runs.</summary>
    public string? Model { get; init; }

    /// <summary>The chat input's height in px as last dragged (null: the default).</summary>
    public int? InputHeight { get; init; }

    public const int DefaultRetentionDays = 90;

    /// <summary>Chats older than this many days move to the chats' trash (<see cref="ChatStore.Retention"/>).</summary>
    public int RetentionDays { get; init; } = DefaultRetentionDays;

    public const int DefaultContextBudget = 8000;

    /// <summary>#wi263: how much of a stored chat (in tokens, about 4 characters each) goes as context into the first prompt of a new session that continues it.</summary>
    public int ContextBudget { get; init; } = DefaultContextBudget;

    /// <summary><see cref="RetentionDays"/> as a span, kept between 1 day and 10 years whatever the file says.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public TimeSpan Retention => TimeSpan.FromDays(Math.Clamp(RetentionDays, 1, 3650));

    public const string DefaultGitHost = "github.com";

    /// <summary>
    /// #wi280 L: the git hosts the sandboxes may reach (fetch and clone work; the pushes are refused, see <see cref="AllowedGitHosts"/>). Applied when a sandbox is created: a change reaches
    /// the sandboxes made after it (Rebuild makes the project's again).
    /// </summary>
    public IReadOnlyList<string> GitHosts { get; init; } = [DefaultGitHost];

    /// <summary><see cref="GitHosts"/> as the sandbox policy takes them: lower case, no duplicates, only plain host names (a port, a wildcard, a path or a leading dash is left out, so port 22 is never allowed).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> AllowedGitHosts => [.. GitHosts.Select(h => h.Trim().TrimEnd('.').ToLowerInvariant()).Where(h => HostName.IsMatch(h)).Distinct()];

    private static readonly System.Text.RegularExpressions.Regex HostName = new(@"^(?=.{4,253}$)[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Each project's own settings, by <see cref="Key"/>.</summary>
    public Dictionary<string, ProjectChatSettings> Projects { get; init; } = [];

    /// <summary>The project's settings (the defaults when it has none).</summary>
    public ProjectChatSettings For(string repo) => Projects.TryGetValue(Key(repo), out ProjectChatSettings? p) ? p : new();

    /// <summary>These settings with the project's replaced.</summary>
    public ChatSettings With(string repo, ProjectChatSettings project) => this with { Projects = new(Projects) { [Key(repo)] = project } };

    /// <summary>A project's key: its full path, lower-cased, without a trailing separator.</summary>
    public static string Key(string repo) => Path.GetFullPath(repo).TrimEnd('\\', '/').ToLowerInvariant();

    /// <summary>The file's settings (defaults when it is missing or unreadable), with <see cref="CommandVariable"/> over the command.</summary>
    public static ChatSettings Load(string path)
    {
        ChatSettings s = LoadFile(path);
        return Environment.GetEnvironmentVariable(CommandVariable) is { Length: > 0 } command ? s with { AgentCommand = command } : s;
    }

    /// <summary>The file's settings as written (no <see cref="CommandVariable"/>): what the Settings page edits and saves back.</summary>
    public static ChatSettings LoadFile(string path)
    {
        try { if (File.Exists(path)) return JsonSerializer.Deserialize<ChatSettings>(File.ReadAllText(path), Json) ?? new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { AppLog.Logger("Chat").LogWarning(e, "The chat settings in {Path} cannot be read; using the defaults", path); }
        return new();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
        Saved?.Invoke(path);
    }

    /// <summary>#wi255 1.16: a settings file was saved (its path): the chats' bottom bars, in other panes than the Settings page, read the unsandboxed switch again.</summary>
    public static event Action<string>? Saved;

    /// <summary>A command line split into words; double quotes keep spaces in a word ("C:\x y\fake.ps1").</summary>
    public static string[] Words(string command)
    {
        List<string> words = [];
        StringBuilder word = new();
        bool quoted = false, any = false;
        foreach (char c in command)
        {
            if (c == '"') { quoted = !quoted; any = true; }
            else if (char.IsWhiteSpace(c) && !quoted) { if (any) words.Add(word.ToString()); word.Clear(); any = false; }
            else { word.Append(c); any = true; }
        }
        if (any) words.Add(word.ToString());
        return [.. words];
    }
}

/// <summary>
/// One project's chat settings on this computer (#wi247 C7, plan 2.8 and 2.3): the board tools switched off for its chats (every other <c>board_*</c> tool is on, so a tool added later is on),
/// and auto-answer ("allow file edits and commands without asking inside the sandbox"), off by default and never applied unsandboxed.
/// </summary>
public sealed record ProjectChatSettings
{
    public IReadOnlyList<string> BoardToolsOff { get; init; } = [];
    public bool AutoAnswer { get; init; }

    /// <summary>#wi280 K: "Work in the item's worktree": the item's chats run in a git worktree of their own (wi&lt;N&gt;/work) in a sandbox of their own, not on the project's main checkout. Off by default.</summary>
    public bool WorkInItemWorktree { get; init; }
}
