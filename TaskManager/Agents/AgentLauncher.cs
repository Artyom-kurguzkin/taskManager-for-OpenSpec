using TaskManager.Agents.Acp;

namespace TaskManager.Agents;

/// <summary>
/// Starts one agent process for a chat and connects to it. The app's is <see cref="Sandbox.SandboxLauncher"/> (#wi247 C2): in the chat's own sandbox, or on this
/// computer only when <see cref="ChatSettings.Unsandboxed"/> is on.
/// </summary>
public interface IAgentLauncher
{
    /// <param name="progress">Told what the start is doing while it takes long ("Building the sandbox image (first time, a few minutes)", "Starting the sandbox"): the turn's status line.</param>
    Task<IAgentConnection> StartAsync(string cwd, CancellationToken ct, Action<string>? progress = null);

    /// <param name="model">The chat's chosen model when it knows one: the agent commits as <c>agent [model]</c> (#wi217).</param>
    Task<IAgentConnection> StartAsync(string cwd, string? model, CancellationToken ct, Action<string>? progress = null) => StartAsync(cwd, ct, progress);

    /// <summary>
    /// #wi217: the session shows another model than the agent was started for: its commits are by <c>agent [model]</c> from now on. True when that is done (or nothing to do),
    /// false when only a new agent process can take it (the identity is its environment): the chat starts one.
    /// </summary>
    Task<bool> SetCommitIdentityAsync(string cwd, string? model, CancellationToken ct) => Task.FromResult(true);

    /// <summary>
    /// #wi280: the agent for chat <paramref name="chat"/> (its sandbox key, stable from the moment the chat exists and kept in its file) in the sandbox that chat has of its own. <paramref name="item"/>: the chat works in that work item's
    /// worktree (the session's folder is its worktree); null: in the repository. A launcher with no sandboxes starts the project's agent.
    /// </summary>
    Task<IAgentConnection> StartAsync(string repo, string chat, int? item, string? model, CancellationToken ct, Action<string>? progress = null) => StartAsync(repo, model, ct, progress);

    /// <summary>#wi280: the key of the project's spare sandbox (built ahead; a new chat's first send takes it), without taking it. Null: this launcher has none (a chat then makes a key of its own).</summary>
    string? SpareKey(string repo) => null;

    /// <summary>#wi280: a new chat takes the project's spare sandbox at its first send (the next spare is built then): its key; null when there is none.</summary>
    string? TakeSpare(string repo) => null;

    /// <summary>#wi280: the chat's sandbox is not needed (its input closed with nothing sent): removed in the background.</summary>
    Task RemoveChat(string repo, string chat) => Task.CompletedTask;

    /// <summary>#wi280: <see cref="SetCommitIdentityAsync(string, string?, CancellationToken)"/> for the chat's own sandbox.</summary>
    Task<bool> SetCommitIdentityAsync(string repo, string chat, string? model, CancellationToken ct) => SetCommitIdentityAsync(repo, model, ct);

    /// <summary>
    /// #wi280 I: runs the owner's one-line command (Add entry, Run command) where the chat's agent would run: in the chat's sandbox, in the item's worktree when <paramref name="item"/> is given (the chat works in it), else in the repository;
    /// unsandboxed, in PowerShell on this computer in the repository's folder (the worktree's). <paramref name="output"/> hears each piece of output as it comes; <paramref name="where"/> is told where it runs before it starts.
    /// Answers the exit code. Throws <see cref="InvalidOperationException"/> with the reason when it could not start.
    /// </summary>
    Task<int> RunCommandAsync(string repo, string chat, int? item, string command, Action<string> output, Action<string> where, CancellationToken ct) =>
        throw new InvalidOperationException("This launcher cannot run a command.");
}
