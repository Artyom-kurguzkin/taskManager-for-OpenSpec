using TaskManager.Agents.Acp;

namespace TaskManager.Agents;

/// <summary>
/// Starts one agent process for a chat and connects to it. The app's is <see cref="Sandbox.SandboxLauncher"/> (#wi247 C2): in the project's sandbox, or on this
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
}
