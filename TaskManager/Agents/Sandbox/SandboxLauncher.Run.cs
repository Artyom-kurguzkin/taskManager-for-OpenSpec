using System.ComponentModel;

namespace TaskManager.Agents.Sandbox;

public sealed partial class SandboxLauncher
{
    /// <summary>
    /// #wi280 I (decision #n1137): the owner's own command, run where the item's feed-chat's agent runs: that chat's sandbox (made when missing), in the item's worktree (sbx exec -w the worktree's inside path) when
    /// <paramref name="item"/> is given (the chat works in the worktree), else in the repository; with the project unsandboxed, PowerShell on this computer in the repository's folder (the worktree's, with an item). No harness runs it,
    /// so none of its rules apply; the sandbox's own do. The target is told through <paramref name="where"/> before it starts.
    /// </summary>
    public async Task<int> RunCommandAsync(string repo, string chat, int? item, string command, Action<string> output, Action<string> where, CancellationToken ct)
    {
        ChatSettings s = settings();
        string root = Key(repo);
        try
        {
            if (s.Unsandboxed)
            {
                string folder = item is int wi ? (await EnsureWorktreeAsync(root, wi, ct)).Worktree : root;
                where(item is int w ? $"PowerShell on this computer, in the worktree of #wi{w}" : "PowerShell on this computer, in the repository");
                return await runner.RunStreamAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", command], folder, output, ct);
            }
            if (!IsReady(SandboxName(root, chat), item)) await EnsureAsync(root, chat, item, null, ct);
            string inside = SandboxPaths.Inside(item is int wt ? WorktreePath(root, wt) : root);
            where(item is int n ? $"this chat's sandbox, in the worktree of #wi{n}" : "this chat's sandbox");
            return await runner.RunStreamAsync("sbx", ["exec", "-w", inside, SandboxName(root, chat), "bash", "-lc", command], null, output, ct);
        }
        catch (Win32Exception e) { throw new InvalidOperationException($"{(s.Unsandboxed ? "PowerShell" : "sbx")} is not installed: {e.Message}"); }
    }
}
