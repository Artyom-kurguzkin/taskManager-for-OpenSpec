using TaskManager.Agents.Sandbox;

namespace TaskManager.Tests.Fakes;

/// <summary>An item's worktree and the sandbox of the chat that works in it, as the item's tests name them (#wi280: each chat has a sandbox of its own, so a test's chat key stands for the item here).</summary>
public sealed record ItemSandbox(string Name, string Worktree, string Branch);

public static class ItemSandboxes
{
    /// <summary>The key of the chat a test makes for item <paramref name="item"/>.</summary>
    public static string Key(int item) => "wi" + item;

    public static string Name(string repo, int item) => SandboxLauncher.SandboxName(repo, Key(item));

    /// <summary>Makes the sandbox of the item's chat (and the item's worktree) and waits for it; throws the reason when it cannot.</summary>
    public static async Task<ItemSandbox> EnsureItemAsync(this SandboxLauncher launcher, string repo, int item, CancellationToken ct, Action<string>? progress = null) =>
        new(await launcher.EnsureAsync(repo, Key(item), item, progress, ct), SandboxLauncher.WorktreePath(repo, item), SandboxLauncher.ItemBranch(item));
}
