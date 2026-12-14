using System.Text;
using TaskManager.Agents;
using TaskManager.Agents.Sandbox;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi280 K and L, the black-box step on the real sbx (skipped unless RTM_REAL_SBX=1): an item worktree and sandbox made by the launcher on a throwaway repository under
/// %LOCALAPPDATA%\Temp\claude\wi280k-check, then git inside the sandbox and on the host. Everything it makes is removed at the end. Its transcript is written beside it (transcript.txt).
/// </summary>
public sealed class RealSandboxCheck
{
    [RealSbxFact(DisplayName = "On the real sbx an item's sandbox commits on its branch, hides openspec, protects commondir and refuses a push")]
    public async Task ItemSandboxOnTheRealSbx()
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp", "claude", "wi280k-check");
        if (Directory.Exists(root)) { foreach (string f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); Directory.Delete(root, true); }
        string repo = Path.Combine(root, "wi280k-demo"), home = Path.Combine(root, "home");
        Directory.CreateDirectory(Path.Combine(repo, "openspec", "changes", "wi280"));
        File.WriteAllText(Path.Combine(repo, "openspec", "item.md"), "board\n");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a\n");
        SandboxProcesses real = new();
        StringBuilder say = new();
        async Task<(int, string)> Run(string file, params string[] args)
        {
            (int exit, string output) = await real.RunAsync(file, args, CancellationToken.None, TimeSpan.FromMinutes(20));
            say.AppendLine($"$ {file} {string.Join(' ', args)}\n{output.Trim()}\n[exit {exit}]\n");
            return (exit, output);
        }
        await Run("git", "-C", repo, "init", "-b", "main");
        await Run("git", "-C", repo, "add", "-A");
        await Run("git", "-C", repo, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-m", "init");
        SandboxLauncher launcher = new(real, () => new ChatSettings(), home, r => Path.Combine(r, "local", "task-tracking"));
        string name = ItemSandboxes.Name(repo, 280);
        try
        {
            ItemSandbox item = await launcher.EnsureItemAsync(repo, 280, CancellationToken.None);
            say.AppendLine($"made {item}\n");
            string wt = SandboxPaths.Inside(item.Worktree), git = SandboxPaths.Inside(Path.Combine(repo, ".git"));
            async Task<(int, string)> Sandbox(string script) => await Run("sbx", "exec", "-w", wt, name, "sh", "-c", script);

            (int committed, _) = await Sandbox("echo x > f.txt && git add f.txt && git -c user.name=agent -c user.email=a@noreply.invalid commit -m c1 && git log --oneline -3 && git branch --show-current");
            (_, string ls) = await Sandbox("ls -A openspec | wc -l");
            (int wrote, _) = await Sandbox($"echo ../../../../x > {git}/worktrees/wi280/commondir");
            (int wroteGitdir, _) = await Sandbox($"echo x > {git}/worktrees/wi280/gitdir");
            (int config, _) = await Sandbox($"echo x >> {git}/config");
            (int other, _) = await Sandbox("git branch other");
            (int fetched, _) = await Sandbox("git ls-remote https://github.com/octocat/Hello-World.git HEAD");
            (int pushed, string pushOut) = await Sandbox("git push https://github.com/octocat/Hello-World.git HEAD:refs/heads/wi280k-refused 2>&1");
            await Run("sbx", "policy", "ls", name);
            await Run("git", "-C", repo, "worktree", "list");
            (_, string log) = await Run("git", "-C", repo, "log", "wi280/work", "--oneline");
            await Run("git", "-C", item.Worktree, "status", "--short");

            Assert.Equal(0, committed);
            Assert.Equal("0", ls.Trim());
            Assert.NotEqual(0, wrote);
            Assert.NotEqual(0, wroteGitdir);
            Assert.NotEqual(0, config);
            Assert.NotEqual(0, other);
            Assert.Equal(0, fetched);
            Assert.NotEqual(0, pushed);
            Assert.Contains("403", pushOut);
            Assert.Contains("c1", log);
        }
        finally
        {
            await Run("sbx", "rm", "--force", name);
            await Run("git", "-C", repo, "worktree", "remove", "--force", SandboxLauncher.WorktreePath(repo, 280));
            await Run("git", "-C", repo, "branch", "-D", "wi280/work");
            File.WriteAllText(Path.Combine(root, "transcript.txt"), say.ToString());
        }
    }
}
