using TaskManager.Agents;
using TaskManager.Agents.Acp;
using TaskManager.Agents.Sandbox;

namespace TaskManager.Tests.Fakes;

/// <summary>
/// #wi280 K and L: a fake sbx that records every command line, with git run for real (a throwaway repository under the temp folder: the worktree, the branch and
/// the skip-worktree flags are git's own work, not ours to fake). sbx answers like an installed, signed-in one; docker is never asked (the template is built).
/// </summary>
public sealed class SandboxWithRealGit : ISandboxRunner, IDisposable
{
    private readonly SandboxProcesses real = new();
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "rtm-wt-tests-" + Guid.NewGuid().ToString("N")[..8]);
    public string Repo { get; }
    public string Home { get; }
    public string SettingsFile { get; }

    /// <summary>Names of the sandboxes sbx has now.</summary>
    public HashSet<string> Sandboxes { get; } = [];
    public List<string[]> Commands { get; } = [];
    /// <summary>Command lines (sbx policy ...) that answer with an error: any whose text contains this.</summary>
    public string? FailWhenContains;

    public SandboxWithRealGit(string repoName = "My Repo")
    {
        Repo = Path.Combine(Root, repoName);
        Home = Path.Combine(Root, "home");
        SettingsFile = Path.Combine(Home, "chat-settings.json");
        Directory.CreateDirectory(Path.Combine(Repo, "openspec", "changes", "wi5"));
        Directory.CreateDirectory(Path.Combine(Repo, "src"));
        File.WriteAllText(Path.Combine(Repo, "openspec", "config.yaml"), "schema: spec-driven\n");
        File.WriteAllText(Path.Combine(Repo, "openspec", "changes", "wi5", "proposal.md"), "## Why\nx\n");
        File.WriteAllText(Path.Combine(Repo, "src", "a.txt"), "a\n");
        Git(Repo, "init", "-b", "main");
        Git(Repo, "add", "-A");
        Git(Repo, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-m", "init");
    }

    /// <summary>The launcher under test (the attachments folder is local/task-tracking in the repository, as the app has it).</summary>
    public SandboxLauncher Launcher() => new(this, () => ChatSettings.Load(SettingsFile), Home, r => Path.Combine(r, "local", "task-tracking"));

    /// <summary>A git command run for real in <paramref name="folder"/>; its output. Fails the test when git does.</summary>
    public string Git(string folder, params string[] args)
    {
        (int exit, string output) = real.RunAsync("git", ["-C", folder, .. args], CancellationToken.None, TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
        Assert.True(exit == 0, $"git {string.Join(' ', args)} failed: {output}");
        return output.Trim();
    }

    /// <summary>The command lines so far, as one string each.</summary>
    public IReadOnlyList<string> Calls { get { lock (Commands) return [.. Commands.Select(c => string.Join(' ', c))]; } }

    /// <summary>The one <c>sbx create</c> line's arguments (after "sbx create").</summary>
    public string[] Create(string name)
    {
        lock (Commands) return Commands.Single(c => c[0] == "sbx" && c[1] == "create" && c[3] == name)[2..];
    }

    public async Task<(int Exit, string Output)> RunAsync(string file, IReadOnlyList<string> args, CancellationToken ct, TimeSpan? timeout = null)
    {
        lock (Commands) Commands.Add([file, .. args]);
        if (file == "git") return await real.RunAsync(file, args, ct, timeout);
        string line = string.Join(' ', args);
        if (FailWhenContains is { } fail && line.Contains(fail)) return (1, "policy refused");
        (int, string) answer = (file, args[0]) switch
        {
            ("sbx", "rm") => Remove(args[^1]),
            ("sbx", "inspect") => Sandboxes.Contains(args[1]) ? (0, "{}") : (1, "sandbox not found"),
            ("sbx", "template") => (0, $"docker.io/library/{SandboxLauncher.TemplateTag.Replace(':', ' ')}  abc  claude  1d"),
            _ => (0, ""),
        };
        if (file == "sbx" && args[0] == "create") Sandboxes.Add(args[2]);
        await Task.Yield();
        return answer;
    }

    private (int, string) Remove(string name) { Sandboxes.Remove(name); return (0, ""); }

    public IAgentConnection Start(string file, IReadOnlyList<string> args, string cwd, IReadOnlyDictionary<string, string>? env = null) =>
        throw new NotSupportedException("These tests make sandboxes, they start no agent.");

    public void Dispose()
    {
        try
        {
            foreach (string f in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);   // git's objects are read-only
            Directory.Delete(Root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>A test that needs the real sbx and Docker: skipped unless <c>RTM_REAL_SBX=1</c> (the chunk's black-box check, run by hand).</summary>
public sealed class RealSbxFactAttribute : FactAttribute
{
    public RealSbxFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("RTM_REAL_SBX") != "1") Skip = "Needs the real sbx and Docker Desktop: set RTM_REAL_SBX=1 to run it.";
    }
}
