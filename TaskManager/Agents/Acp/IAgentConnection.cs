using System.Text.Json.Nodes;

namespace TaskManager.Agents.Acp;

/// <summary>
/// One running agent spoken to over ACP v1 (#wi247): the only thing the rest of the app sees of the protocol.
/// <see cref="AcpClient"/> is the implementation; a launcher (<see cref="IAgentLauncher"/>) makes one per chat.
/// </summary>
public interface IAgentConnection : IAsyncDisposable
{
    /// <summary>initialize: protocol version 1, no file access and no terminal offered; the agent's capabilities come back.</summary>
    Task<AgentInfo> InitializeAsync(CancellationToken ct);

    Task<SessionInfo> NewSessionAsync(string cwd, IReadOnlyList<McpServer> mcp, CancellationToken ct);

    /// <summary>session/load; null when the agent does not advertise loadSession.</summary>
    Task<SessionInfo?> LoadSessionAsync(string sessionId, string cwd, IReadOnlyList<McpServer> mcp, CancellationToken ct);

    /// <summary>#wi263: session/resume (nothing replayed); null when the agent does not advertise <c>sessionCapabilities.resume</c>.</summary>
    Task<SessionInfo?> ResumeSessionAsync(string sessionId, string cwd, IReadOnlyList<McpServer> mcp, CancellationToken ct);

    /// <summary>session/prompt: completes when the turn ends. Throws <see cref="AgentEndedException"/> when the agent dies first, <see cref="AgentErrorException"/> on a JSON-RPC error.</summary>
    Task<StopReason> PromptAsync(string sessionId, IReadOnlyList<ContentBlock> content, CancellationToken ct);

    /// <summary>session/cancel (a notification); a permission request still waiting in that session is answered cancelled.</summary>
    Task CancelAsync(string sessionId);

    /// <summary>session/set_config_option (model, mode, #wi247 C7): answers the agent's response, whose <c>configOptions</c> are the options after the change.</summary>
    Task<JsonObject?> SetConfigOptionAsync(string sessionId, string configId, string value, CancellationToken ct);

    /// <summary>session/update, in the order the agent sent them, raised before the prompt's answer that follows them.</summary>
    event Action<SessionUpdate> Updated;

    /// <summary>session/request_permission. Unset, every request is answered cancelled (never approval).</summary>
    Func<PermissionRequest, Task<PermissionOutcome>> RequestPermission { set; }

    /// <summary>mcp/message: the agent's MCP requests to a server declared with <see cref="McpServer.OverAcp"/>, answered in this process. Unset, they are refused as server unavailable.</summary>
    Func<McpRequest, Task<McpResponse>>? ServeMcp { set; }

    /// <summary>Text appended to the agent's system prompt on session/new and session/load (ACP systemPrompt, append), when the agent advertises it; the sandbox sets it (#wi247).</summary>
    string? Instructions { set { } }

    /// <summary>The process exited or the pipe broke, with the reason (the agent's last stderr line when it wrote one).</summary>
    event Action<string> Ended;
}
