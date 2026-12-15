using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using TaskManager.Agents;
using TaskManager.Agents.Sandbox;
using TaskManager.AppState;
using TaskManager.Components.Chat;
using TaskManager.Tests.Fakes;

namespace TaskManager.Tests;

/// <summary>
/// #wi280 chunk L: the agent's rules at two levels, the harness (Claude Code's managed settings) and the sandbox (its network policy): a push to a git host is refused at both.
/// The sbx commands are recorded by a fake (SandboxWithRealGit); the real policy check is the chunk's black-box step.
/// </summary>
public sealed class AgentRulesAtTwoLevelsTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);
    private readonly SandboxWithRealGit sbx = new();

    public void Dispose() => sbx.Dispose();

    /// <summary>The network rules every sandbox gets (#n1167): every host allowed, and git pushes denied on any host (HTTPS receive-pack, its advertisement, ssh port 22).</summary>
    private static string[] Rules(string sandbox) =>
    [
        $"sbx policy allow network --sandbox {sandbox} **",
        $"sbx policy deny network --sandbox {sandbox} ** --method ANY --path /**/git-receive-pack",
        $"sbx policy deny network --sandbox {sandbox} ** --method ANY --path /**/info/refs --query service=git-receive-pack",
        $"sbx policy deny network --sandbox {sandbox} **:22",
    ];

    private string[] PolicyCalls() => [.. sbx.Calls.Where(c => c.StartsWith("sbx policy"))];

    [Fact(DisplayName = "A new project sandbox gets every host allowed and the git push denies right after it is created")]
    public async Task ProjectSandboxGetsThePushDenyRules()
    {
        string name = SandboxLauncher.SandboxName(sbx.Repo, "k1");

        await sbx.Launcher().Keep(sbx.Repo, "k1").WaitAsync(Wait);

        Assert.Equal(Rules(name), PolicyCalls());
        int created = sbx.Calls.ToList().FindIndex(c => c.StartsWith("sbx create "));
        Assert.True(created >= 0 && sbx.Calls.ToList().FindIndex(c => c.StartsWith("sbx policy deny")) > created);   // sandbox-scoped rules need the sandbox
        Assert.DoesNotContain(PolicyCalls(), c => !c.Contains($"--sandbox {name} "));   // never account-wide
    }

    [Fact(DisplayName = "A new item sandbox gets the same network rules as the project's")]
    public async Task ItemSandboxGetsThePushDenyRules()
    {
        string name = ItemSandboxes.Name(sbx.Repo, 5);

        await sbx.Launcher().EnsureItemAsync(sbx.Repo, 5, CancellationToken.None).WaitAsync(Wait);

        Assert.Equal(Rules(name), PolicyCalls());
    }

    [Fact(DisplayName = "A policy command that fails removes the half-made sandbox, project or item")]
    public async Task AFailedPolicyRemovesTheSandbox()
    {
        sbx.FailWhenContains = "policy deny";
        SandboxLauncher launcher = sbx.Launcher();
        string project = SandboxLauncher.SandboxName(sbx.Repo, "k1"), item = ItemSandboxes.Name(sbx.Repo, 5);

        await launcher.Keep(sbx.Repo, "k1").WaitAsync(Wait);
        InvalidOperationException failed = await Assert.ThrowsAsync<InvalidOperationException>(() => launcher.EnsureItemAsync(sbx.Repo, 5, CancellationToken.None).WaitAsync(Wait));

        Assert.StartsWith("The sandbox is not available: sbx policy failed", launcher.StatusOf(sbx.Repo, "k1")!.Text);
        Assert.StartsWith("The sandbox is not available: sbx policy failed", failed.Message);
        Assert.Contains($"sbx rm --force {project}", sbx.Calls);
        Assert.Contains($"sbx rm --force {item}", sbx.Calls);
        Assert.Empty(sbx.Sandboxes);   // not left for the next ensure to take as complete, and refusing no push
    }

    [Fact(DisplayName = "A sandbox that exists gets the same rules again when it is ensured, so one made before them is fixed without a Rebuild")]
    public async Task AnExistingSandboxGetsTheRulesOnEnsure()
    {
        SandboxLauncher launcher = sbx.Launcher();
        string name = SandboxLauncher.SandboxName(sbx.Repo, "k1");
        await launcher.Keep(sbx.Repo, "k1").WaitAsync(Wait);
        int before = sbx.Calls.Count(c => c.StartsWith("sbx create "));

        await launcher.Keep(sbx.Repo, "k1").WaitAsync(Wait);

        Assert.Equal(1, before);
        Assert.Equal(1, sbx.Calls.Count(c => c.StartsWith("sbx create ")));   // not made again
        Assert.Equal([.. Rules(name), .. Rules(name)], PolicyCalls());
    }

    // ── the settings page: two blocks ──

    private BunitContext FormContext(out ChatSession chat)
    {
        BunitContext ctx = new();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddSingleton(new UiService { ToastLifetime = Timeout.InfiniteTimeSpan });
        chat = new ChatSession(sbx.Launcher()) { SettingsPath = sbx.SettingsFile };
        ctx.Services.AddSingleton(chat);
        return ctx;
    }

    [Fact(DisplayName = "The settings show a Harness (Claude Code) block with the managed-settings rules read-only, the push deny among them")]
    public async Task TheHarnessBlockListsTheManagedRules()
    {
        await using BunitContext ctx = FormContext(out ChatSession chat);
        await using ChatSession _ = chat;
        IRenderedComponent<ChatSettingsForm> form = ctx.Render<ChatSettingsForm>(p => p.Add(c => c.Root, sbx.Repo));

        IElement harness = form.Find("section.chat-set-harness");

        Assert.Equal("Harness (Claude Code)", harness.QuerySelector("h3")!.TextContent.Trim());
        Assert.Empty(harness.QuerySelectorAll("input, button, select, textarea"));   // read-only: the rules ship with the image
        string[] rules = [.. harness.QuerySelectorAll("li").Select(i => i.TextContent.Trim())];
        Assert.Contains(rules, r => r.Contains("Denied") && r.Contains("Bash(git push *)"));
        Assert.Contains(rules, r => r.Contains("Denied") && r.Contains("PowerShell(git * push *)"));
        Assert.Contains(rules, r => r.Contains("Allowed") && r.Contains("Bash"));
        Assert.Contains(rules, r => r.Contains("Asks first") && r.Contains("WebFetch"));
        IReadOnlyList<(string Kind, string Rule)> shipped = SandboxLauncher.HarnessRules();
        Assert.Equal(shipped.Count(r => r.Kind == "Denied"), rules.Count(r => r.Contains("Denied")));
        Assert.Equal(["Bash(git push *)", "Bash(git * push *)", "PowerShell(git push *)", "PowerShell(git * push *)"], shipped.Where(r => r.Kind == "Denied").Select(r => r.Rule));
    }

    [Fact(DisplayName = "The settings show a Sandbox block with one line: any host may be reached, git pushes are refused, and an old settings file with git hosts still loads")]
    public async Task TheSandboxBlockSaysAnyHostAndNoPushes()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(sbx.SettingsFile)!);
        File.WriteAllText(sbx.SettingsFile, "{ \"gitHosts\": [\"gitlab.com\"], \"retentionDays\": 30 }");
        await using BunitContext ctx = FormContext(out ChatSession chat);
        await using ChatSession _ = chat;
        IRenderedComponent<ChatSettingsForm> form = ctx.Render<ChatSettingsForm>(p => p.Add(c => c.Root, sbx.Repo));
        IElement block = form.Find("section.chat-set-sandbox");

        Assert.Equal("Sandbox", block.QuerySelector("h3")!.TextContent.Trim());
        Assert.Equal("Sandboxes may reach any host. Git pushes are refused (HTTPS receive-pack and ssh port 22), whatever the agent does.", block.QuerySelector("p")!.TextContent.Trim());
        Assert.Empty(block.QuerySelectorAll("input, button, select, textarea"));
        Assert.Equal(30, ChatSettings.LoadFile(sbx.SettingsFile).RetentionDays);   // the unknown key did not break the file
    }
}
