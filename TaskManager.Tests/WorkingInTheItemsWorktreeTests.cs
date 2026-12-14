using Bunit;
using Microsoft.Extensions.DependencyInjection;
using TaskManager.Agents;
using TaskManager.Agents.Sandbox;
using TaskManager.AppState;
using TaskManager.Components.Chat;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi280 chunk K: a git worktree and a sandbox for each work item (decision #n1141). git runs for real on a throwaway repository, sbx is a fake that records its command lines:
/// the real sbx check is the chunk's black-box step.
/// </summary>
public sealed class WorkingInTheItemsWorktreeTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);
    private readonly SandboxWithRealGit sbx = new();

    public void Dispose() => sbx.Dispose();

    private string Wt(int item) => Path.Combine(sbx.Root, "My Repo.worktrees", $"wi{item}");
    private string GitDir => Path.Combine(sbx.Repo, ".git");
    private string Admin(int item) => Path.Combine(GitDir, "worktrees", $"wi{item}");

    [Fact(DisplayName = "An item's worktree is made on the host on the branch wi5/work from the current commit, in a folder beside the repository and without relative paths")]
    public async Task TheWorktreeIsMadeOnTheHost()
    {
        ItemSandbox item = await sbx.Launcher().EnsureItemAsync(sbx.Repo, 5, CancellationToken.None).WaitAsync(Wait);

        Assert.Equal(Wt(5), item.Worktree);
        Assert.Equal("wi5/work", item.Branch);
        Assert.False(Wt(5).StartsWith(sbx.Repo + "\\", StringComparison.OrdinalIgnoreCase));   // outside the repository the project's sandbox mounts
        Assert.True(File.Exists(Path.Combine(Wt(5), ".git")));
        Assert.Equal(sbx.Git(sbx.Repo, "rev-parse", "main"), sbx.Git(Wt(5), "rev-parse", "HEAD"));
        Assert.Equal("wi5/work", sbx.Git(Wt(5), "branch", "--show-current"));
        Assert.Contains(sbx.Calls, c => c == $"git -c worktree.useRelativePaths=false -C {sbx.Repo} worktree add -b wi5/work {Wt(5)}");
        Assert.DoesNotContain(sbx.Calls, c => c.Contains("--relative-paths"));
        Assert.DoesNotContain("relativeWorktrees", File.ReadAllText(Path.Combine(GitDir, "config")));   // the sandbox's git 2.47 cannot use it
        Assert.StartsWith("gitdir: ", File.ReadAllText(Path.Combine(Wt(5), ".git")));
    }

    [Fact(DisplayName = "The item's sandbox gets exactly the spike's mounts and a memory limit")]
    public async Task TheSandboxMountsAreTheSpikes()
    {
        string name = ItemSandboxes.Name(sbx.Repo, 5);
        ItemSandbox item = await sbx.Launcher().EnsureItemAsync(sbx.Repo, 5, CancellationToken.None).WaitAsync(Wait);

        Assert.Equal(name, item.Name);
        Assert.Equal(name, ItemSandboxes.Name(sbx.Repo, 5));
        string empty = Path.Combine(sbx.Home, "sandbox", "empty");
        string gitFile = Path.Combine(sbx.Home, "sandbox", "items", name, "gitfile");
        string wt = SandboxPaths.Inside(Wt(5)), git = SandboxPaths.Inside(GitDir), admin = $"{git}/worktrees/wi5";
        Assert.Equal(["--name", name, "-t", SandboxLauncher.TemplateTag, "--pull", "never", "--static-mcp", "none", "--memory", "4g", "claude", Wt(5),
            $"{empty}:{wt}/openspec:ro",
            $"{empty}:{wt}/local/task-tracking:ro",
            $"{gitFile}:{wt}/.git:ro",
            $"{GitDir}:ro",
            $"{Admin(5)}:{admin}",
            $"{Path.Combine(Admin(5), "commondir")}:{admin}/commondir:ro",
            $"{Path.Combine(Admin(5), "gitdir")}:{admin}/gitdir:ro",
            $"{Path.Combine(GitDir, "objects")}:{git}/objects",
            $"{Path.Combine(GitDir, "refs", "heads", "wi5")}:{git}/refs/heads/wi5",
            $"{Path.Combine(GitDir, "logs", "refs", "heads", "wi5")}:{git}/logs/refs/heads/wi5"], sbx.Create(name));
        Assert.True(Directory.Exists(empty));
        Assert.Empty(Directory.EnumerateFileSystemEntries(empty));   // what the agent sees in openspec/
    }

    [Fact(DisplayName = "The worktree's commondir and gitdir are always mounted as single read-only files, and nothing else of .git is writable beyond the item's own parts")]
    public async Task CommondirAndGitdirAreAlwaysReadOnlyFiles()
    {
        // a writable commondir lets the agent point the host's git at a config of its own and run code on the host at the next git status (spike #n1141)
        foreach (int number in new[] { 7, 12, 1080 })
        {
            string name = ItemSandboxes.Name(sbx.Repo, number);
            await sbx.Launcher().EnsureItemAsync(sbx.Repo, number, CancellationToken.None).WaitAsync(Wait);
            string[] mounts = [.. sbx.Create(name)[(Array.IndexOf(sbx.Create(name), "claude") + 2)..]];
            string admin = $"{SandboxPaths.Inside(GitDir)}/worktrees/wi{number}";

            Assert.Contains($"{Path.Combine(Admin(number), "commondir")}:{admin}/commondir:ro", mounts);
            Assert.Contains($"{Path.Combine(Admin(number), "gitdir")}:{admin}/gitdir:ro", mounts);
            // they come after the writable admin folder they sit in: a later mount covers an earlier one
            int folder = Array.IndexOf(mounts, $"{Admin(number)}:{admin}");
            Assert.True(folder >= 0 && folder < Array.IndexOf(mounts, $"{Path.Combine(Admin(number), "commondir")}:{admin}/commondir:ro")
                && folder < Array.IndexOf(mounts, $"{Path.Combine(Admin(number), "gitdir")}:{admin}/gitdir:ro"));
            // the only writable parts of the repository's .git: the item's admin folder, the objects, and the item's own branch folders (refs/heads/wi<N>, its reflog)
            Assert.Equal(
                [$"{Admin(number)}:{admin}", $"{Path.Combine(GitDir, "objects")}:{SandboxPaths.Inside(GitDir)}/objects",
                 $"{Path.Combine(GitDir, "refs", "heads", $"wi{number}")}:{SandboxPaths.Inside(GitDir)}/refs/heads/wi{number}",
                 $"{Path.Combine(GitDir, "logs", "refs", "heads", $"wi{number}")}:{SandboxPaths.Inside(GitDir)}/logs/refs/heads/wi{number}"],
                mounts.Where(m => !m.EndsWith(":ro")));
            Assert.Contains($"{GitDir}:ro", mounts);   // the rest of .git (config, hooks, tags, other branches) is read-only
        }
    }

    [Fact(DisplayName = "The sandbox's .git file for the worktree is in the Linux form and mounted read-only over the worktree's own")]
    public async Task TheGitFileIsInTheLinuxForm()
    {
        string name = ItemSandboxes.Name(sbx.Repo, 5);
        await sbx.Launcher().EnsureItemAsync(sbx.Repo, 5, CancellationToken.None).WaitAsync(Wait);

        string gitFile = Path.Combine(sbx.Home, "sandbox", "items", name, "gitfile");
        Assert.Equal($"gitdir: {SandboxPaths.Inside(GitDir)}/worktrees/wi5\n", File.ReadAllText(gitFile));   // outside the repository and the worktree
        Assert.Contains($"{gitFile}:{SandboxPaths.Inside(Wt(5))}/.git:ro", sbx.Create(name));
        Assert.StartsWith("gitdir: ", File.ReadAllText(Path.Combine(Wt(5), ".git")));   // the host's own file is untouched, in the host's form
        Assert.DoesNotContain("/c/", File.ReadAllText(Path.Combine(Wt(5), ".git")));
    }

    [Fact(DisplayName = "The tracked openspec files of the worktree are marked skip-worktree on the host so the board is never committed as deleted")]
    public async Task OpenspecIsSkipWorktree()
    {
        await sbx.Launcher().EnsureItemAsync(sbx.Repo, 5, CancellationToken.None).WaitAsync(Wait);

        string[] flags = sbx.Git(Wt(5), "ls-files", "-v").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["S openspec/changes/wi5/proposal.md", "S openspec/config.yaml"], flags.Where(f => f.Contains("openspec/")).Order());
        Assert.Contains("H src/a.txt", flags);   // only the board
        // the sandbox's empty mount over openspec/ reads as every board file deleted: git add -A stages none of it
        Directory.Delete(Path.Combine(Wt(5), "openspec"), recursive: true);
        Directory.CreateDirectory(Path.Combine(Wt(5), "openspec"));
        sbx.Git(Wt(5), "add", "-A");
        Assert.Equal("", sbx.Git(Wt(5), "status", "--short"));
    }

    [Fact(DisplayName = "A repository with extensions.worktreeConfig on gets no worktree and no sandbox, and is told why")]
    public async Task WorktreeConfigRefusesEverything()
    {
        sbx.Git(sbx.Repo, "config", "extensions.worktreeConfig", "true");

        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => sbx.Launcher().EnsureItemAsync(sbx.Repo, 5, CancellationToken.None).WaitAsync(Wait));

        Assert.Contains("extensions.worktreeConfig", refused.Message);
        Assert.Contains("worktree", refused.Message);
        Assert.False(Directory.Exists(Path.GetDirectoryName(Wt(5))));   // nothing made
        Assert.Equal("", sbx.Git(sbx.Repo, "branch", "--list", "wi5/*"));
        Assert.DoesNotContain(sbx.Calls, c => c.StartsWith("sbx create") || c.Contains("worktree add"));
        Assert.Empty(sbx.Sandboxes);

        // off again: it is made
        sbx.Git(sbx.Repo, "config", "extensions.worktreeConfig", "false");
        await sbx.Launcher().EnsureItemAsync(sbx.Repo, 5, CancellationToken.None).WaitAsync(Wait);
        Assert.True(Directory.Exists(Wt(5)));
    }

    [Fact(DisplayName = "Two chats of one item have two sandboxes over the item's one worktree, and another item gets a worktree of its own")]
    public async Task OneWorktreePerItemAndOneSandboxPerChat()
    {
        SandboxLauncher launcher = sbx.Launcher();
        await launcher.EnsureAsync(sbx.Repo, "a1", 5, null, CancellationToken.None).WaitAsync(Wait);
        await Task.WhenAll(launcher.EnsureAsync(sbx.Repo, "a1", 5, null, CancellationToken.None), launcher.EnsureAsync(sbx.Repo, "a1", 5, null, CancellationToken.None)).WaitAsync(Wait);   // the same chat again: nothing twice

        Assert.Single(sbx.Calls, c => c.StartsWith("sbx create "));
        Assert.Single(sbx.Calls, c => c.Contains("worktree add"));

        await launcher.EnsureAsync(sbx.Repo, "b2", 5, null, CancellationToken.None).WaitAsync(Wait);   // another chat of the item: a sandbox of its own over the same worktree

        Assert.Equal(2, sbx.Calls.Count(c => c.StartsWith("sbx create ")));
        Assert.Single(sbx.Calls, c => c.Contains("worktree add"));
        foreach (string chat in new[] { "a1", "b2" })
        {
            string[] create = sbx.Create(SandboxLauncher.SandboxName(sbx.Repo, chat));
            Assert.Equal(Wt(5), create[Array.IndexOf(create, "claude") + 1]);   // both mount the item's worktree
        }

        ItemSandbox other = await launcher.EnsureItemAsync(sbx.Repo, 6, CancellationToken.None).WaitAsync(Wait);

        Assert.NotEqual(ItemSandboxes.Name(sbx.Repo, 5), other.Name);
        Assert.Equal(3, sbx.Calls.Count(c => c.StartsWith("sbx create ")));
        Assert.True(Directory.Exists(Wt(6)));
        Assert.Equal(["wi5/work", "wi6/work"], sbx.Git(sbx.Repo, "branch", "--list", "wi*/work", "--format=%(refname:short)").Split('\n', StringSplitOptions.TrimEntries).Order());
        Assert.StartsWith(SandboxLauncher.SandboxName(sbx.Repo) + "-c", other.Name);
        Assert.DoesNotContain(sbx.Calls, c => c.StartsWith($"sbx create --name {SandboxLauncher.SandboxName(sbx.Repo)} "));   // no sandbox of the project's own any more
    }

    [Fact(DisplayName = "A chat whose worktree switch changed before its first prompt gets its sandbox made again with the other mounts")]
    public async Task AFlippedSwitchMakesTheSandboxAgain()
    {
        SandboxLauncher launcher = sbx.Launcher();
        string name = SandboxLauncher.SandboxName(sbx.Repo, "a1");
        await launcher.EnsureAsync(sbx.Repo, "a1", null, null, CancellationToken.None).WaitAsync(Wait);   // the input opened with the switch off
        Assert.DoesNotContain(sbx.Create(name), a => a.Contains("worktrees"));
        Assert.Equal(sbx.Repo, sbx.Create(name)[sbx.Create(name).ToList().IndexOf("claude") + 1]);
        Assert.False(Directory.Exists(Wt(5)));

        await launcher.EnsureAsync(sbx.Repo, "a1", 5, null, CancellationToken.None).WaitAsync(Wait);   // flipped on before the first prompt

        Assert.Equal(1, sbx.Calls.Count(c => c == $"sbx rm --force {name}"));
        Assert.Equal(2, sbx.Calls.Count(c => c.StartsWith($"sbx create --name {name} ")));
        string[] again = sbx.Commands.Last(c => c[0] == "sbx" && c[1] == "create" && c[3] == name);
        Assert.Equal(Wt(5), again[Array.IndexOf(again, "claude") + 1]);
        Assert.True(Directory.Exists(Wt(5)));
        Assert.True(await launcher.EnsureAsync(sbx.Repo, "a1", 5, null, CancellationToken.None).WaitAsync(Wait) == name);
        Assert.Equal(2, sbx.Calls.Count(c => c.StartsWith($"sbx create --name {name} ")));   // as it is now: left alone
    }

    [Fact(DisplayName = "A worktree folder that was removed is made again on the item's branch with its commits")]
    public async Task ABranchSurvivesItsRemovedWorktree()
    {
        SandboxLauncher launcher = sbx.Launcher();
        await launcher.EnsureItemAsync(sbx.Repo, 5, CancellationToken.None).WaitAsync(Wait);
        File.WriteAllText(Path.Combine(Wt(5), "src", "b.txt"), "b\n");
        sbx.Git(Wt(5), "add", "src/b.txt");
        sbx.Git(Wt(5), "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-m", "work");
        string commit = sbx.Git(Wt(5), "rev-parse", "HEAD");
        sbx.Git(sbx.Repo, "worktree", "remove", "--force", Wt(5));   // the owner's own doing: the app never removes one

        await launcher.EnsureItemAsync(sbx.Repo, 5, CancellationToken.None).WaitAsync(Wait);

        Assert.Equal(commit, sbx.Git(Wt(5), "rev-parse", "HEAD"));
        Assert.Contains(sbx.Calls, c => c == $"git -c worktree.useRelativePaths=false -C {sbx.Repo} worktree add {Wt(5)} wi5/work");
        Assert.Single(sbx.Calls, c => c.StartsWith("sbx create "));   // the sandbox was there, with its mounts
    }

    [Fact(DisplayName = "A sandbox that cannot be set up is removed but its worktree and branch stay, and nothing is deleted by the app")]
    public async Task AFailedSetupKeepsTheWorktreeAndTheBranch()
    {
        sbx.FailWhenContains = "policy";

        InvalidOperationException failed = await Assert.ThrowsAsync<InvalidOperationException>(() => sbx.Launcher().EnsureItemAsync(sbx.Repo, 5, CancellationToken.None).WaitAsync(Wait));

        Assert.StartsWith("The sandbox is not available: sbx policy failed", failed.Message);
        Assert.Contains($"sbx rm --force {ItemSandboxes.Name(sbx.Repo, 5)}", sbx.Calls);
        Assert.Empty(sbx.Sandboxes);
        Assert.True(File.Exists(Path.Combine(Wt(5), ".git")));
        Assert.Equal("wi5/work", sbx.Git(sbx.Repo, "branch", "--list", "wi5/work", "--format=%(refname:short)"));
        Assert.DoesNotContain(sbx.Calls, c => c.Contains("worktree remove") || c.Contains("branch -D") || c.Contains("branch -d"));

        sbx.FailWhenContains = null;   // the next ask makes the sandbox whole, on the same worktree
        await sbx.Launcher().EnsureItemAsync(sbx.Repo, 5, CancellationToken.None).WaitAsync(Wait);
        Assert.Single(sbx.Sandboxes);
        Assert.Single(sbx.Calls, c => c.Contains("worktree add"));
    }

    // ── the setting ──

    private BunitContext SettingsContext(out ChatSession chat)
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(new UiService { ToastLifetime = Timeout.InfiniteTimeSpan });
        chat = new ChatSession(sbx.Launcher()) { SettingsPath = sbx.SettingsFile };
        ctx.Services.AddSingleton(chat);
        return ctx;
    }

    [Fact(DisplayName = "Work in the item's worktree is a setting of each project, off until it is turned on")]
    public void TheSettingIsPerProjectAndOffByDefault()
    {
        Assert.False(new ChatSettings().For(sbx.Repo).WorkInItemWorktree);
        new ChatSettings().With(sbx.Repo, new ProjectChatSettings { WorkInItemWorktree = true }).Save(sbx.SettingsFile);

        ChatSettings read = ChatSettings.LoadFile(sbx.SettingsFile);

        Assert.True(read.For(sbx.Repo).WorkInItemWorktree);
        Assert.False(read.For(Path.Combine(sbx.Root, "Other")).WorkInItemWorktree);
    }

    [Fact(DisplayName = "The chat's tray offers Work in the item's worktree, shows whether it is on, and a click saves it for the project")]
    public async Task TheTrayOffersIt()
    {
        await using BunitContext ctx = SettingsContext(out ChatSession chat);
        await using ChatSession _ = chat;
        IRenderedComponent<ChatBottomBar> bar = ctx.Render<ChatBottomBar>(p => p.Add(c => c.Root, sbx.Repo));

        Assert.Equal("false", bar.Find("button.chat-worktree").GetAttribute("aria-pressed"));
        Assert.Contains("worktree", bar.Find("button.chat-worktree").TextContent);
        Assert.Contains("Work in the item's worktree", bar.Find("button.chat-worktree").GetAttribute("data-hint"));

        await bar.InvokeAsync(() => bar.Find("button.chat-worktree").Click());

        Assert.True(ChatSettings.LoadFile(sbx.SettingsFile).For(sbx.Repo).WorkInItemWorktree);
        bar.WaitForAssertion(() => Assert.Equal("true", bar.Find("button.chat-worktree").GetAttribute("aria-pressed")), Wait);
        Assert.False(ChatSettings.LoadFile(sbx.SettingsFile).For(Path.Combine(sbx.Root, "Other")).WorkInItemWorktree);

        await bar.InvokeAsync(() => bar.Find("button.chat-worktree").Click());   // and off again
        Assert.False(ChatSettings.LoadFile(sbx.SettingsFile).For(sbx.Repo).WorkInItemWorktree);
    }

    [Fact(DisplayName = "The settings page has the same Work in the item's worktree choice, and it changes the same setting")]
    public async Task TheSettingsFormOffersIt()
    {
        await using BunitContext ctx = SettingsContext(out ChatSession chat);
        await using ChatSession _ = chat;
        IRenderedComponent<ChatSettingsForm> form = ctx.Render<ChatSettingsForm>(p => p.Add(c => c.Root, sbx.Repo));
        Assert.Contains("Work in the item's worktree", form.Find(".chat-set-worktree").ParentElement!.TextContent);
        Assert.False(form.Find("input.chat-set-worktree").HasAttribute("checked"));

        await form.InvokeAsync(() => form.Find("input.chat-set-worktree").Change(true));

        Assert.True(ChatSettings.LoadFile(sbx.SettingsFile).For(sbx.Repo).WorkInItemWorktree);
        Assert.True(form.Find("input.chat-set-worktree").HasAttribute("checked"));
    }
}
