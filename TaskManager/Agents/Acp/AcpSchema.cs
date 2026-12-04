using System.Text.Json.Nodes;

namespace TaskManager.Agents.Acp;

// The parts of the ACP v1 schema the app uses so far (#wi247 C1). Anything not modelled yet stays reachable through Raw.

/// <summary>The agent's answer to initialize.</summary>
public sealed record AgentInfo(int ProtocolVersion, bool LoadSession, JsonObject Raw);

/// <summary>The agent's answer to session/new (or session/load): the session's id, and the whole answer (its <c>configOptions</c>, #wi247 C7) in <paramref name="Raw"/>.</summary>
public sealed record SessionInfo(string SessionId, JsonObject? Raw = null);

/// <summary>An MCP server handed to session/new: the stdio form, or with <paramref name="AcpId"/> the client's own server served over this connection (<c>{"type":"acp","name","serverId"}</c>, MCP-over-ACP, #wi247 C3).</summary>
public sealed record McpServer(string Name, string Command, IReadOnlyList<string> Args, string? AcpId = null)
{
    /// <summary>A server the client answers itself over <c>mcp/message</c>; <paramref name="serverId"/> is unique on the connection.</summary>
    public static McpServer OverAcp(string name, string serverId) => new(name, "", [], serverId);
}

/// <summary>
/// One agent-to-client <c>mcp/message</c> request (MCP-over-ACP, unstable in ACP v1; shape from @agentclientprotocol/sdk 2.12.0, the pinned adapter's): the inner MCP request
/// <paramref name="Method"/> with <paramref name="Params"/> for the server <paramref name="ServerId"/>. <paramref name="SessionId"/> and <paramref name="ToolCallId"/> name the work it is for, when the agent knows.
/// </summary>
public sealed record McpRequest(string ServerId, string RequestId, string Method, JsonObject? Params, string? SessionId = null, string? ToolCallId = null);

/// <summary>The inner MCP outcome of an <c>mcp/message</c>: a result (sent even when null), or an MCP error.</summary>
public sealed record McpResponse(JsonNode? Result, McpError? Error = null)
{
    public static McpResponse Fail(int code, string message) => new(null, new McpError(code, message));
}

public sealed record McpError(int Code, string Message);

/// <summary>
/// A prompt content block (#wi247 C7, ACP v1): <c>text</c>; <c>image</c> (<paramref name="Data"/> base64 and <paramref name="MimeType"/>, only to an agent with promptCapabilities.image);
/// <c>resource_link</c> (a file the agent can read itself: <paramref name="Path"/> as the session sees it, its <paramref name="Name"/>, type and size); <c>resource</c> (a file embedded:
/// <paramref name="Text"/>, or <paramref name="Data"/> base64 for bytes, only with promptCapabilities.embeddedContext). The wire form is <see cref="AcpClient"/>'s.
/// </summary>
public sealed record ContentBlock(string Type, string? Text, string? Data = null, string? MimeType = null, string? Path = null, string? Name = null, long? Size = null)
{
    public static ContentBlock FromText(string text) => new("text", text);
    public static ContentBlock Image(string data, string mimeType) => new("image", null, data, mimeType);
    public static ContentBlock Link(string path, string name, string mimeType, long size) => new("resource_link", null, null, mimeType, path, name, size);
    public static ContentBlock Embedded(string name, string mimeType, string? path, string? text, string? data) => new("resource", text, data, mimeType, path, name);
}

/// <summary>Why a turn ended (session/prompt's stopReason).</summary>
public enum StopReason { EndTurn, MaxTokens, MaxTurnRequests, Refusal, Cancelled }

/// <summary>One session/update: <paramref name="Kind"/> is its sessionUpdate field; <paramref name="Text"/> the content's text when it has one.</summary>
public sealed record SessionUpdate(string SessionId, string Kind, string? Text, JsonObject Raw);

public sealed record PermissionOption(string OptionId, string Name, string Kind);

public sealed record PermissionRequest(string SessionId, string? Title, IReadOnlyList<PermissionOption> Options, JsonObject Raw);

/// <summary>The answer to a permission request: an option, or null for cancelled.</summary>
public sealed record PermissionOutcome(string? OptionId)
{
    public static readonly PermissionOutcome Cancelled = new((string?)null);
}

/// <summary>The agent's process ended or its pipe broke; the message is the reason.</summary>
public sealed class AgentEndedException(string reason) : Exception(reason);

/// <summary>The agent answered a request with a JSON-RPC error.</summary>
public sealed class AgentErrorException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;

    /// <summary>ACP's authRequired code: the agent is not signed in (the SDK's <c>RequestError.authRequired</c>; the adapter answers session/prompt, or session/new, with it).</summary>
    public const int AuthRequired = -32000;
    /// <summary>ACP's resource not found: a session the agent no longer has (session/load, session/resume; #wi263).</summary>
    public const int NotFound = -32002;
}
