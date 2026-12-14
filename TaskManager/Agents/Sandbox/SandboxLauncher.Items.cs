using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using TaskManager.Agents.Acp;

namespace TaskManager.Agents.Sandbox;

/// <summary>An item's worktree on the host, its admin folder in the repository's .git, and the .git file a chat's sandbox sees in its place (#wi280 K).</summary>
internal sealed record ItemFolders(string Worktree, string Admin, string GitFile);

/// <summary>
/// #wi280 K, shaped by the spike (#n1141): one git worktree per work item, mounted into the sandboxes of the item's chats (each chat has a sandbox of its own, two chats of one item share the worktree). sbx has no --branch,
/// so the app makes the worktree itself on the host and mounts it, with only the parts of the main .git the agent needs to commit on the item's branch writable. Nothing here ever deletes a worktree or a branch: the owner does (a chat's sandbox goes with the chat, RemoveChat).
/// </summary>
public sealed partial class SandboxLauncher
{
    /// <summary>The item's branch: wi&lt;N&gt;/work (a folder wi&lt;N&gt; of branches, since a mount needs a directory; the agent may make wi&lt;N&gt;/thread-2 and the like).</summary>
    public static string ItemBranch(int item) => $"wi{item}/work";

    /// <summary>&lt;repository&gt;.worktrees\wi&lt;N&gt;: beside the repository, never inside it (a sandbox that mounts the repository writable could rewrite the worktree's .git file).</summary>
    public static string WorktreePath(string repo, int item) => Path.Combine(Key(repo) + ".worktrees", $"wi{item}");

    /// <summary>
    /// The item's worktree (made on the host when missing, from the current HEAD, refused with nothing made when the repository has <c>extensions.worktreeConfig</c> on) and the .git file its sandbox sees:
    /// Linux form, outside the repository and the worktree, read-only (the host's own, in the host's form, stays as git wrote it). Throws <see cref="InvalidOperationException"/> with the reason.
    /// </summary>
    private async Task<ItemFolders> PrepareItemAsync(string name, string repo, int item, CancellationToken ct)
    {
        (string worktree, string admin) = await EnsureWorktreeAsync(repo, item, ct);
        string gitFile = Path.Combine(home, "sandbox", "items", name, "gitfile");
        Directory.CreateDirectory(Path.GetDirectoryName(gitFile)!);
        string linux = $"gitdir: {SandboxPaths.Inside(Path.Combine(repo, ".git"))}/worktrees/{Path.GetFileName(admin)}\n";
        if (!File.Exists(gitFile) || File.ReadAllText(gitFile) != linux) File.WriteAllText(gitFile, linux);
        return new ItemFolders(worktree, admin, gitFile);
    }

    /// <summary>The mounts of a chat's sandbox that works in the item's worktree (the careful ones of the spike: the agent can commit on the item's branch and nowhere else).</summary>
    private List<string> ItemMounts(string repo, int item, ItemFolders folders, string empty)
    {
        string gitDir = Path.Combine(repo, ".git");
        string gitInside = SandboxPaths.Inside(gitDir);
        string wtInside = SandboxPaths.Inside(folders.Worktree);
        string adminInside = $"{gitInside}/worktrees/{Path.GetFileName(folders.Admin)}";
        // the branch's own folders must exist to be mounted (git makes them with the branch, but a branch kept only in packed-refs has none)
        string heads = Path.Combine(gitDir, "refs", "heads", $"wi{item}"), logs = Path.Combine(gitDir, "logs", "refs", "heads", $"wi{item}");
        Directory.CreateDirectory(heads);
        Directory.CreateDirectory(logs);
        List<string> mounts = [$"{empty}:{wtInside}/openspec:ro"];
        string attachments = Path.GetFullPath(attachmentsRoot(repo)).TrimEnd('\\');
        if (attachments.StartsWith(repo + "\\", StringComparison.OrdinalIgnoreCase)) mounts.Add($"{empty}:{wtInside}/{Path.GetRelativePath(repo, attachments).Replace('\\', '/')}:ro");
        mounts.AddRange(
        [
            $"{folders.GitFile}:{wtInside}/.git:ro",
            $"{gitDir}:ro",                                                                            // everything of .git read-only (config, hooks, tags, other branches) except:
            $"{folders.Admin}:{adminInside}",                                                          // the worktree's own HEAD, index and logs
            $"{Path.Combine(folders.Admin, "commondir")}:{adminInside}/commondir:ro",                  // single read-only files over the writable folder: a writable commondir or gitdir
            $"{Path.Combine(folders.Admin, "gitdir")}:{adminInside}/gitdir:ro",                        // points the host's git at a config of the agent's and runs its code (spike #n1141)
            $"{Path.Combine(gitDir, "objects")}:{gitInside}/objects",
            $"{heads}:{gitInside}/refs/heads/wi{item}",
            $"{logs}:{gitInside}/logs/refs/heads/wi{item}",
        ]);
        return mounts;
    }

    private async Task RefuseUnsafeRepositoryAsync(string repo, CancellationToken ct)
    {
        if (!Directory.Exists(Path.Combine(repo, ".git"))) throw Refused("this folder is not the main checkout of a git repository (its .git is not a folder).");
        foreach ((string key, string why) in new[]
        {
            ("extensions.worktreeConfig", "git then reads a config.worktree in the worktree's folder of .git, which the agent can write, and runs what it names on this computer. Turn it off (git config --unset extensions.worktreeConfig) or work on the main checkout."),
            ("extensions.relativeWorktrees", "the sandbox's git cannot read worktrees with relative paths. Turn it off, or work on the main checkout."),
        })
        {
            (int found, string value) = await Run("git", ["-C", repo, "config", "--type=bool", "--get", key], ct, "git is not installed.");
            if (found == 0 && value.Trim() == "true") throw Refused($"{key} is on in this repository: {why}");
        }
    }

    /// <summary>
    /// #wi280 L: the harness level of the agent's rules, as the managed settings in the image say them (read only here: they ship with the app and change the image): the mode, and each
    /// allowed, asking and denied rule, in the file's order. A push is denied here and, independently, by the sandbox's network policy.
    /// </summary>
    public static IReadOnlyList<(string Kind, string Rule)> HarnessRules()
    {
        JsonNode? settings = JsonNode.Parse(TemplateFiles.First(f => f.Name == "managed-settings.json").Text)?["permissions"];
        List<(string, string)> rules = [];
        if ((string?)settings?["defaultMode"] is { } mode) rules.Add(("Mode", mode));
        foreach ((string key, string kind) in new[] { ("allow", "Allowed"), ("ask", "Asks first"), ("deny", "Denied") })
            foreach (JsonNode? rule in settings?[key]?.AsArray() ?? []) if ((string?)rule is { } text) rules.Add((kind, text));
        return rules;
    }

    private static InvalidOperationException Refused(string why) => new("No worktree was made: " + why);

    /// <summary>The item's worktree on the host (made when missing) with its admin folder in the repository's .git, and the board's tracked files marked skip-worktree in it.</summary>
    private async Task<(string Worktree, string Admin)> EnsureWorktreeAsync(string repo, int item, CancellationToken ct)
    {
        await RefuseUnsafeRepositoryAsync(repo, ct);
        string worktree = WorktreePath(repo, item), branch = ItemBranch(item);
        if (!Directory.Exists(worktree))
        {
            // not --relative-paths and never worktree.useRelativePaths: the sandbox's git 2.47 rejects extensions.relativeWorktrees
            string[] start = ["-c", "worktree.useRelativePaths=false", "-C", repo, "worktree", "add"];
            bool exists = (await Run("git", ["-C", repo, "rev-parse", "--verify", "--quiet", "refs/heads/" + branch], ct, "git is not installed.")).Item1 == 0;
            (int exit, string output) = await Run("git", [.. start, .. exists ? new[] { worktree, branch } : new[] { "-b", branch, worktree }], ct, "git is not installed.", Long);
            if (exit != 0) throw Refused($"git worktree add failed: {LastLine(output)}");
            log.LogInformation("Made the worktree {Worktree} on {Branch}", worktree, branch);
        }
        string gitFile = Path.Combine(worktree, ".git");
        if (!File.Exists(gitFile)) throw Refused($"{worktree} exists and is not a git worktree.");
        string text = File.ReadAllText(gitFile).Trim();
        string admin = Path.GetFullPath(Regex.Replace(text, "^gitdir:\\s*", "").Replace('/', '\\'));
        if (!admin.StartsWith(Path.Combine(repo, ".git", "worktrees") + "\\", StringComparison.OrdinalIgnoreCase)) throw Refused($"{gitFile} does not point into this repository's .git/worktrees: {text}");

        // the sandbox's empty folder over openspec/ reads as every board file deleted: with skip-worktree git add -A leaves them out
        List<string> board = ["openspec"];
        string attachments = Path.GetFullPath(attachmentsRoot(repo)).TrimEnd('\\');
        if (attachments.StartsWith(repo + "\\", StringComparison.OrdinalIgnoreCase)) board.Add(Path.GetRelativePath(repo, attachments).Replace('\\', '/'));
        (int listed, string files) = await Run("git", ["-C", worktree, "ls-files", "-z", "--", .. board], ct, "git is not installed.", Long);
        if (listed != 0) throw Refused($"git ls-files failed: {LastLine(files)}");
        string[] tracked = files.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (int from = 0; from < tracked.Length;)
        {   // a command line has its limit
            int length = 0, count = 0;
            while (from + count < tracked.Length && (count == 0 || length + tracked[from + count].Length < 20_000)) length += tracked[from + count++].Length + 1;
            (int set, string said) = await Run("git", ["-C", worktree, "update-index", "--skip-worktree", "--", .. tracked[from..(from + count)]], ct, "git is not installed.", Long);
            if (set != 0) throw Refused($"git update-index failed: {LastLine(said)}");
            from += count;
        }
        return (worktree, admin);
    }
}
