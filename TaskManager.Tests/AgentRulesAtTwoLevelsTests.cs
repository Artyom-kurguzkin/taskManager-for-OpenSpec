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

    /// <summary>The allow and the two push-deny rules of a host, as sbx is given them.</summary>
    private static string[] Rules(string sandbox, string host) =>
    [
        $"sbx policy allow network --sandbox {sandbox} {host}",
        $"sbx policy deny network --sandbox {sandbox} {host} --method ANY --path /**/git-receive-pack",
        $"sbx policy deny network --sandbox {sandbox} {host} --method ANY --path /**/info/refs --query service=git-receive-pack",
    ];

    private string[] PolicyCalls() => [.. sbx.Calls.Where(c => c.StartsWith("sbx policy"))];

    [Fact(DisplayName = "A new project sandbox gets the git host allowed and its two push-deny rules right after it is created")]
    public async Task ProjectSandboxGetsThePushDenyRules()
    {
        string name = SandboxLauncher.SandboxName(sbx.Repo, "k1");

        await sbx.Launcher().Keep(sbx.Repo, "k1").WaitAsync(Wait);

        Assert.Equal([$"sbx policy allow network --sandbox {name} claude.ai", .. Rules(name, "github.com")], PolicyCalls());
        int created = sbx.Calls.ToList().FindIndex(c => c.StartsWith("sbx create "));
        Assert.True(created >= 0 && sbx.Calls.ToList().FindIndex(c => c.StartsWith("sbx policy deny")) > created);   // sandbox-scoped rules need the sandbox
        Assert.DoesNotContain(PolicyCalls(), c => !c.Contains($"--sandbox {name} "));   // never account-wide
    }

    [Fact(DisplayName = "A new item sandbox gets the same git host rules as the project's")]
    public async Task ItemSandboxGetsThePushDenyRules()
    {
        string name = ItemSandboxes.Name(sbx.Repo, 5);

        await sbx.Launcher().EnsureItemAsync(sbx.Repo, 5, CancellationToken.None).WaitAsync(Wait);

        Assert.Equal([$"sbx policy allow network --sandbox {name} claude.ai", .. Rules(name, "github.com")], PolicyCalls());
    }

    [Fact(DisplayName = "Each git host the owner allows gets its own allow and two push-deny rules, and a port or an ssh address is never allowed")]
    public async Task EveryHostGetsItsRulesAndPort22IsNeverAllowed()
    {
        new ChatSettings { GitHosts = ["GitLab.com", "github.com", "gitlab.com", " dev.azure.com ", "git.example.org:22", "ssh://github.com", "git@github.com", "-x", "*.corp.com", "localhost", ""] }.Save(sbx.SettingsFile);
        string name = SandboxLauncher.SandboxName(sbx.Repo, "k1");

        await sbx.Launcher().Keep(sbx.Repo, "k1").WaitAsync(Wait);

        Assert.Equal([$"sbx policy allow network --sandbox {name} claude.ai", .. Rules(name, "gitlab.com"), .. Rules(name, "github.com"), .. Rules(name, "dev.azure.com")], PolicyCalls());
        Assert.DoesNotContain(sbx.Calls, c => c.Contains(":22") || c.Contains("ssh"));
    }

    [Fact(DisplayName = "With no git host allowed no git rule is made and only the login host is allowed")]
    public async Task NoHostNoGitRules()
    {
        new ChatSettings { GitHosts = [] }.Save(sbx.SettingsFile);
        string name = SandboxLauncher.SandboxName(sbx.Repo, "k1");

        await sbx.Launcher().Keep(sbx.Repo, "k1").WaitAsync(Wait);

        Assert.Equal([$"sbx policy allow network --sandbox {name} claude.ai"], PolicyCalls());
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

    [Fact(DisplayName = "A sandbox that exists is not given the rules again, they went with the one they were made for")]
    public async Task AnExistingSandboxIsLeftAlone()
    {
        SandboxLauncher launcher = sbx.Launcher();
        await launcher.Keep(sbx.Repo, "k1").WaitAsync(Wait);
        int before = PolicyCalls().Length;

        await launcher.Keep(sbx.Repo, "k1").WaitAsync(Wait);

        Assert.Equal(4, before);
        Assert.Equal(before, PolicyCalls().Length);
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

    [Fact(DisplayName = "The settings show a Sandbox block with the git hosts allowed, github.com by default, each refused for pushes, and an edit is saved")]
    public async Task TheSandboxBlockHasTheGitHosts()
    {
        await using BunitContext ctx = FormContext(out ChatSession chat);
        await using ChatSession _ = chat;
        IRenderedComponent<ChatSettingsForm> form = ctx.Render<ChatSettingsForm>(p => p.Add(c => c.Root, sbx.Repo));
        IElement block = form.Find("section.chat-set-sandbox");

        Assert.Equal("Sandbox", block.QuerySelector("h3")!.TextContent.Trim());
        Assert.Equal("github.com", form.Find("input.chat-set-githosts").GetAttribute("value"));
        Assert.Contains("git-receive-pack", block.TextContent);   // the rule the owner can read: pushes are refused
        Assert.Contains("22", block.QuerySelector(".chat-set-note")!.TextContent + block.TextContent);   // port 22 is said to be never allowed
        Assert.Contains("never", block.TextContent);

        await form.InvokeAsync(() => form.Find("input.chat-set-githosts").Change("github.com, gitlab.com git.example.org:22"));

        Assert.Equal(["github.com", "gitlab.com"], ChatSettings.LoadFile(sbx.SettingsFile).GitHosts);   // the address with a port is not a host: left out
        Assert.Equal("github.com gitlab.com", form.Find("input.chat-set-githosts").GetAttribute("value"));
    }
}
