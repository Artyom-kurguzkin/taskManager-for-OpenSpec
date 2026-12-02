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
}
