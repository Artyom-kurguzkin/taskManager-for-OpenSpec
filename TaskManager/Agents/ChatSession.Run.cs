using Microsoft.Extensions.Logging;

namespace TaskManager.Agents;

/// <summary>A command the owner is running from an item's feed (#wi280 I) as the feed shows it while it runs: its output so far, capped like a tool's, and its status.</summary>
public sealed record FeedRun(string Id, string Command, string Where, DateTime At, string Output = "", int? Exit = null, string Status = "running");

public sealed partial class ChatSession
{
    /// <summary>#wi280 E: what the owner typed in the feed's Ask and did not send: kept here, with the chat, so closing the input and opening it again finds it.</summary>
    public string Draft { get; set; } = "";

    private readonly List<FeedRun> runs = [];
    private readonly CancellationTokenSource runsEnd = new();

    /// <summary>The commands the owner runs from the item's feed now, oldest first (their rows stream into the feed; the chat file gets each one's line when it ends).</summary>
    public IReadOnlyList<FeedRun> LiveRuns { get { lock (runs) return [.. runs]; } }

    /// <summary>
    /// #wi280 I (Add entry, Run command): runs <paramref name="command"/> for the item whose feed this chat is in, where the chat's agent would run: its own sandbox (<see cref="IAgentLauncher.RunCommandAsync"/>), and keeps it as a <c>run</c> line
    /// of the chat's file, which the feed indexes, expires and converts like the chat's other rows. No agent and no harness are involved, so the harness's rules do not apply; the row says so. Completes when the command ended,
    /// whatever its outcome; never throws (a command that could not start ends as a failed row that says why).
    /// </summary>
    public async Task RunAsync(string command, string cwd)
    {
        command = command.Trim();
        if (command.Length == 0 || FeedItem is not int item || store is null || kind == ChatKind.ReadOnly) return;
        project ??= cwd;
        TakeSandbox(cwd);
        ChatLog file = Keyed(turnLog ?? (chat ??= StartChat(store, cwd, live: false)));
        FeedRun run = new(Guid.NewGuid().ToString("N")[..8], command, "", DateTime.Now);
        void Update(Func<FeedRun, FeedRun> change)
        {
            lock (runs) { int at = runs.FindIndex(r => r.Id == run.Id); if (at >= 0) runs[at] = run = change(runs[at]); }
            Raise();
        }
        lock (runs) runs.Add(run);
        Raise();
        int? exit = null;
        string? failure = null;
        try
        {
            exit = await launcher.RunCommandAsync(cwd, SandboxKey, SandboxItem(cwd), command,
                piece => Update(r => r with { Output = Capped(r.Output + piece) }),
                where => Update(r => r with { Where = where }), runsEnd.Token);
        }
        catch (Exception e) when (e is InvalidOperationException or OperationCanceledException or IOException or System.ComponentModel.Win32Exception)
        {
            log.LogWarning("A command run from the feed of #wi{Item} did not run: {Why}", item, e.Message);
            failure = e is OperationCanceledException ? "The command was stopped." : e.Message;
        }
        string output = failure is null ? run.Output : (run.Output.Length > 0 ? run.Output + "\n" : "") + failure;
        file.Run(run.Id, command, run.Where, exit, output, run.At);   // the line first (the index is told with it), then the live row goes: the feed never has neither
        lock (runs) runs.RemoveAll(r => r.Id == run.Id);
        ShowRun(new RunPart(run.Id, command, run.Where, exit, output) { At = run.At });   // #wi280 H: the chat pane draws it like a tool bubble
    }

    /// <summary>A command that ended, as a part of the chat's last turn (or, before any prompt, of a turn of commands alone).</summary>
    private void ShowRun(RunPart part)
    {
        Turn target;
        lock (turns)
        {
            if (turns.Count == 0) turns.Add(new Turn("") { RunsOnly = true, At = part.At });
            target = turns[^1];
        }
        Edit(target, parts => Add(parts, part));
    }

    private static string Capped(string output) => output.Length > ChatStore.ToolOutputLimit ? output[..ChatStore.ToolOutputLimit] + "…" : output;
}
