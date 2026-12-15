using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using TaskManager.Helpers;

namespace TaskManager.Agents.Acp;

/// <summary>
/// The app's own ACP v1 client (#wi247, note #n948: no library): newline-delimited UTF-8 JSON-RPC 2.0 on the agent's stdin and stdout, one message
/// per line; stderr is only read for the reason the agent died. A request table of id to TaskCompletionSource and one reader loop.
/// Requests never time out: a turn ends by its answer, by cancel, or by the agent dying.
/// It never advertises fs or terminal, and refuses those methods if the agent asks anyway: the agent's reads and writes stay where it runs.
/// </summary>
public sealed class AcpClient : IAgentConnection
{
    private readonly TextReader fromAgent;
    private readonly TextWriter toAgent;
    private readonly Action? kill;
    private readonly SemaphoreSlim writeLock = new(1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> pending = new();
    private readonly ConcurrentDictionary<string, (string SessionId, TaskCompletionSource<PermissionOutcome> Answer)> permissions = new();
    private readonly Task reading, errorsRead;
    private readonly ILogger log = AppLog.Logger("Acp");
    private long nextId;
    private bool canLoad;   // initialize's agentCapabilities.loadSession
    private bool takesSystemPrompt;   // initialize's agentCapabilities.sessionCapabilities.systemPrompt
    private bool canResume;   // initialize's agentCapabilities.sessionCapabilities.resume (#wi263)
    private string? lastError;
    private string? endedWith;   // set once: the reason the connection ended
    private Func<PermissionRequest, Task<PermissionOutcome>>? askPermission;
    private Func<McpRequest, Task<McpResponse>>? serveMcp;

    /// <summary>#wi255 1.36: RTM_ACP_TRACE names a file every line to and from the agent (and its stderr) is appended to, for capturing what a real adapter sends. Off when unset.</summary>
    private static readonly string? TraceFile = Environment.GetEnvironmentVariable("RTM_ACP_TRACE") is { Length: > 0 } t ? t : null;
    private static readonly object traceGate = new();

    private static void Trace(string direction, string line)
    {
        if (TraceFile is null) return;
        try { lock (traceGate) File.AppendAllText(TraceFile, $"{DateTime.Now:HH:mm:ss.fff} {direction} {line}{Environment.NewLine}"); }
        catch (IOException) { }
    }

    /// <param name="fromAgent">The agent's stdout.</param>
    /// <param name="toAgent">The agent's stdin.</param>
    /// <param name="errors">The agent's stderr: drained, its last line kept as the reason it died.</param>
    /// <param name="kill">Ends the process, called on dispose once stdin is closed and the agent had 3 s to exit.</param>
    public AcpClient(TextReader fromAgent, TextWriter toAgent, TextReader? errors = null, Action? kill = null)
    {
        this.fromAgent = fromAgent;
        this.toAgent = toAgent;
        this.kill = kill;
        errorsRead = errors is null ? Task.CompletedTask : Task.Run(() => DrainErrorsAsync(errors));
        reading = Task.Run(ReadAsync);
    }

    public event Action<SessionUpdate>? Updated;
    public event Action<string>? Ended;
    public Func<PermissionRequest, Task<PermissionOutcome>> RequestPermission { set => askPermission = value; }
    public Func<McpRequest, Task<McpResponse>>? ServeMcp { set => serveMcp = value; }
    public string? Instructions { private get; set; }

    public async Task<AgentInfo> InitializeAsync(CancellationToken ct)
    {
        JsonNode? r = await RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = 1,
            ["clientCapabilities"] = new JsonObject
            {
                ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false },
                ["terminal"] = false,
            },
            ["clientInfo"] = new JsonObject { ["name"] = "repo-tasks", ["version"] = Paths.Version },
        }, ct);
        JsonObject o = r as JsonObject ?? [];
        canLoad = o["agentCapabilities"]?["loadSession"]?.GetValue<bool>() ?? false;
        takesSystemPrompt = o["agentCapabilities"]?["sessionCapabilities"]?["systemPrompt"] is JsonObject;
        canResume = o["agentCapabilities"]?["sessionCapabilities"]?["resume"] is JsonObject;
        return new AgentInfo(o["protocolVersion"]?.GetValue<int>() ?? 0, canLoad, o);
    }

    public async Task<SessionInfo> NewSessionAsync(string cwd, IReadOnlyList<McpServer> mcp, CancellationToken ct)
    {
        JsonNode? r = await RequestAsync("session/new", WithInstructions(new JsonObject { ["cwd"] = cwd, ["mcpServers"] = Servers(mcp) }), ct);
        return new SessionInfo(r?["sessionId"]?.GetValue<string>() ?? throw new AgentErrorException(-32603, "The agent made a session without an id."), r as JsonObject);
    }

    public async Task<SessionInfo?> LoadSessionAsync(string sessionId, string cwd, IReadOnlyList<McpServer> mcp, CancellationToken ct)
    {
        if (!canLoad) return null;
        JsonNode? r = await RequestAsync("session/load", WithInstructions(new JsonObject { ["sessionId"] = sessionId, ["cwd"] = cwd, ["mcpServers"] = Servers(mcp) }), ct);
        return new SessionInfo(sessionId, r as JsonObject);
    }

    public async Task<SessionInfo?> ResumeSessionAsync(string sessionId, string cwd, IReadOnlyList<McpServer> mcp, CancellationToken ct)
    {
        if (!canResume) return null;
        JsonNode? r = await RequestAsync("session/resume", WithInstructions(new JsonObject { ["sessionId"] = sessionId, ["cwd"] = cwd, ["mcpServers"] = Servers(mcp) }), ct);
        return new SessionInfo(sessionId, r as JsonObject);
    }

    /// <summary>ACP's systemPrompt in append mode (claude-agent-acp appends it to the Claude Code preset), only to an agent that advertises it.</summary>
    private JsonObject WithInstructions(JsonObject request)
    {
        if (takesSystemPrompt && Instructions is { Length: > 0 } text)
            request["systemPrompt"] = new JsonObject { ["mode"] = "append", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) };
        return request;
    }

    public async Task<StopReason> PromptAsync(string sessionId, IReadOnlyList<ContentBlock> content, CancellationToken ct)
    {
        JsonArray prompt = [.. content.Select(c => (JsonNode)Block(c))];
        JsonNode? r = await RequestAsync("session/prompt", new JsonObject { ["sessionId"] = sessionId, ["prompt"] = prompt }, ct);
        return r?["stopReason"]?.GetValue<string>() switch
        {
            "end_turn" => StopReason.EndTurn,
            "max_tokens" => StopReason.MaxTokens,
            "max_turn_requests" => StopReason.MaxTurnRequests,
            "refusal" => StopReason.Refusal,
            "cancelled" => StopReason.Cancelled,
            var other => throw new AgentErrorException(-32603, $"The agent ended the turn with an unknown reason: {other ?? "none"}."),
        };
    }

    public async Task CancelAsync(string sessionId)
    {
        await NotifyAsync("session/cancel", new JsonObject { ["sessionId"] = sessionId });
        foreach (var (_, p) in permissions)   // the protocol: a permission still waiting is answered cancelled
            if (p.SessionId == sessionId) p.Answer.TrySetResult(PermissionOutcome.Cancelled);
    }

    public async Task<JsonObject?> SetConfigOptionAsync(string sessionId, string configId, string value, CancellationToken ct) =>
        await RequestAsync("session/set_config_option", new JsonObject { ["sessionId"] = sessionId, ["configId"] = configId, ["value"] = value }, ct) as JsonObject;

    /// <summary>A content block as ACP v1 spells it (#wi247 C7). A file's uri is a file: URI of its path (an inside path in the sandbox stays /c/...).</summary>
    private static JsonObject Block(ContentBlock c) => c.Type switch
    {
        "image" => new() { ["type"] = "image", ["mimeType"] = c.MimeType, ["data"] = c.Data },
        "resource_link" => new() { ["type"] = "resource_link", ["uri"] = FileUri(c.Path!), ["name"] = c.Name, ["mimeType"] = c.MimeType, ["size"] = c.Size },
        "resource" => new()
        {
            ["type"] = "resource",
            ["resource"] = c.Text is not null
                ? new JsonObject { ["uri"] = c.Path is { } p ? FileUri(p) : "attachment:///" + Uri.EscapeDataString(c.Name ?? "file"), ["mimeType"] = c.MimeType, ["text"] = c.Text }
                : new JsonObject { ["uri"] = c.Path is { } q ? FileUri(q) : "attachment:///" + Uri.EscapeDataString(c.Name ?? "file"), ["mimeType"] = c.MimeType, ["blob"] = c.Data },
        },
        _ => new() { ["type"] = c.Type, ["text"] = c.Text },
    };

    /// <summary>file:///C:/a/b%20c for a host path, file:///c/a/b%20c for a path inside the sandbox.</summary>
    internal static string FileUri(string path) =>
        path.StartsWith('/') ? "file://" + string.Join('/', path.Split('/').Select(Uri.EscapeDataString)) : new Uri(path).AbsoluteUri;

    private static JsonArray Servers(IReadOnlyList<McpServer> mcp) =>
        [.. mcp.Select(s => (JsonNode)(s.AcpId is { } serverId
            ? new JsonObject { ["type"] = "acp", ["name"] = s.Name, ["serverId"] = serverId }
            : new JsonObject { ["name"] = s.Name, ["command"] = s.Command, ["args"] = new JsonArray([.. s.Args.Select(a => (JsonNode)a)]), ["env"] = new JsonArray() }))];

    // ── the wire ──

    private async Task<JsonNode?> RequestAsync(string method, JsonObject @params, CancellationToken ct)
    {
        long id = Interlocked.Increment(ref nextId);
        TaskCompletionSource<JsonNode?> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = answer;
        if (endedWith is { } reason) { pending.TryRemove(id, out _); throw new AgentEndedException(reason); }
        using CancellationTokenRegistration stop = ct.Register(() => { if (pending.TryRemove(id, out var a)) a.TrySetCanceled(ct); });
        await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = @params });
        return await answer.Task;
    }

    private Task NotifyAsync(string method, JsonObject @params) =>
        WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = @params });

    private async Task WriteAsync(JsonObject message)
    {
        await writeLock.WaitAsync();
        try
        {
            if (endedWith is { } reason) throw new AgentEndedException(reason);
            string line = message.ToJsonString();   // ToJsonString escapes newlines: one message, one line
            Trace(">>", line);
            await toAgent.WriteLineAsync(line);
            await toAgent.FlushAsync();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { throw new AgentEndedException(endedWith ?? e.Message); }
        finally { writeLock.Release(); }
    }

    private async Task ReadAsync()
    {
        string reason = "The agent closed its output.";
        try
        {
            while (await fromAgent.ReadLineAsync() is { } line)
            {
                if (line.Trim().Length == 0) continue;
                Trace("<<", line);
                JsonObject? m;
                try { m = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { m = null; }
                if (m is null) { log.LogWarning("Skipped a line from the agent that is not a JSON-RPC message: {Line}", line.Length > 200 ? line[..200] : line); continue; }
                Dispatch(m);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { reason = e.Message; }
        await Task.WhenAny(errorsRead, Task.Delay(2000));   // the process's stderr closes when it exits: its last line names why
        End(lastError ?? reason);
    }

    private void Dispatch(JsonObject m)
    {
        string? method = m["method"]?.GetValue<string>();
        JsonNode? id = m["id"];
        if (method is null)
        {   // an answer to one of ours
            if (id is not null && long.TryParse(id.ToString(), out long n) && pending.TryRemove(n, out var answer))
            {
                if (m["error"] is JsonObject error) answer.TrySetException(new AgentErrorException(error["code"]?.GetValue<int>() ?? -32603, error["message"]?.GetValue<string>() ?? "The agent answered with an error."));
                else answer.TrySetResult(m["result"]);
            }
            return;
        }
        JsonObject p = m["params"] as JsonObject ?? [];
        switch (method)
        {
            case "session/update":   // in order, on this loop: a prompt's answer is read only after the updates before it are handled
                if (p["update"] is JsonObject u)
                    try { Updated?.Invoke(new SessionUpdate(p["sessionId"]?.GetValue<string>() ?? "", u["sessionUpdate"]?.GetValue<string>() ?? "", (u["content"] as JsonObject)?["text"]?.GetValue<string>(), u)); }   // a tool call's content is an array: no text of its own
                    catch (Exception e) { log.LogError(e, "A session/update handler failed"); }
                break;
            case "session/request_permission" when id is not null:
                _ = AnswerPermissionAsync(id.DeepClone(), p);
                break;
            case "mcp/message" when id is not null:   // MCP-over-ACP: off the loop, so a long tool call holds up no update
                JsonNode requestId = id.DeepClone();
                _ = Task.Run(() => AnswerMcpAsync(requestId, p));
                break;
            case "mcp/message":   // the agent's notifications to a server (cancel, progress): nothing to stop, as a board call is short
                break;
            default:   // fs/*, terminal/* and anything else: not offered, so refused
                log.Log(id is null ? LogLevel.Debug : LogLevel.Information, "The agent sent {Method} ({Kind}), which the app does not handle{Refused}", method, id is null ? "a notification" : "a request", id is null ? "" : ": refused");
                if (id is not null) _ = ReplyAsync(id.DeepClone(), null, new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" });
                break;
        }
    }

    private async Task AnswerPermissionAsync(JsonNode id, JsonObject p)
    {
        string key = id.ToJsonString();
        PermissionRequest request = new(
            p["sessionId"]?.GetValue<string>() ?? "",
            p["toolCall"]?["title"]?.GetValue<string>(),
            [.. (p["options"] as JsonArray ?? []).OfType<JsonObject>().Select(o => new PermissionOption(o["optionId"]?.GetValue<string>() ?? "", o["name"]?.GetValue<string>() ?? "", o["kind"]?.GetValue<string>() ?? ""))],
            p);
        TaskCompletionSource<PermissionOutcome> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        permissions[key] = (request.SessionId, answer);
        if (askPermission is { } ask)
            _ = Task.Run(async () =>
            {
                try { answer.TrySetResult(await ask(request)); }
                catch (Exception e) { log.LogError(e, "Answering a permission request failed; answered cancelled"); answer.TrySetResult(PermissionOutcome.Cancelled); }
            });
        else answer.TrySetResult(PermissionOutcome.Cancelled);
        PermissionOutcome outcome = await answer.Task;
        permissions.TryRemove(key, out _);
        JsonObject result = outcome.OptionId is { } option
            ? new() { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = option } }
            : new() { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } };
        await ReplyAsync(id, result, null);
    }

    /// <summary>
    /// Answers one mcp/message request: the inner MCP outcome as the response's result (<c>{"result": ...}</c> or <c>{"error": {code, message}}</c>); the outer JSON-RPC errors are the
    /// binding's own (@agentclientprotocol/sdk 2.12.0): -32602 for a malformed envelope, -33001 when no server is served, -33002 when serving it failed.
    /// </summary>
    private async Task AnswerMcpAsync(JsonNode id, JsonObject p)
    {
        static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : null;
        string? serverId = Text(p["serverId"]), method = Text(p["method"]), requestId = p["requestId"]?.ToString();
        if (serverId is null || method is null || requestId is null)
        {
            await ReplyAsync(id, null, new JsonObject { ["code"] = -32602, ["message"] = "mcp/message needs serverId, requestId and method." });
            return;
        }
        if (serveMcp is not { } serve)
        {
            await ReplyAsync(id, null, new JsonObject { ["code"] = -33001, ["message"] = $"MCP server registration unavailable: {serverId}" });
            return;
        }
        McpResponse answer;
        try { answer = await serve(new McpRequest(serverId, requestId, method, p["params"]?.DeepClone() as JsonObject, Text(p["sessionId"]), Text(p["toolCallId"]))); }
        catch (Exception e)
        {
            log.LogError(e, "Serving the agent's MCP request {Method} failed", method);
            await ReplyAsync(id, null, new JsonObject { ["code"] = -33002, ["message"] = e.Message });
            return;
        }
        await ReplyAsync(id, answer.Error is { } error
            ? new JsonObject { ["error"] = new JsonObject { ["code"] = error.Code, ["message"] = error.Message } }
            : new JsonObject { ["result"] = answer.Result?.DeepClone() }, null);   // result is required, even when null
    }

    private async Task ReplyAsync(JsonNode id, JsonNode? result, JsonObject? error)
    {
        JsonObject m = new() { ["jsonrpc"] = "2.0", ["id"] = id };
        if (error is null) m["result"] = result; else m["error"] = error;
        try { await WriteAsync(m); }
        catch (AgentEndedException) { }   // nobody left to answer
    }

    private async Task DrainErrorsAsync(TextReader errors)
    {
        try
        {
            while (await errors.ReadLineAsync() is { } line)
                if (line.Trim() is { Length: > 0 } t) { lastError = t; Trace("!!", t); log.LogDebug("agent: {Line}", t); }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    private void End(string reason)
    {
        if (Interlocked.CompareExchange(ref endedWith, reason, null) is not null) return;
        foreach (long id in pending.Keys)
            if (pending.TryRemove(id, out var a)) a.TrySetException(new AgentEndedException(reason));
        foreach (var (_, p) in permissions) p.Answer.TrySetResult(PermissionOutcome.Cancelled);
        log.LogInformation("The agent connection ended: {Reason}", reason);
        try { Ended?.Invoke(reason); }
        catch (Exception e) { log.LogError(e, "An Ended handler failed"); }
    }

    /// <summary>Closes the agent's stdin, gives it 3 s to exit, then kills it.</summary>
    public async ValueTask DisposeAsync()
    {
        await writeLock.WaitAsync();
        try { toAgent.Dispose(); }
        catch (Exception) { }
        finally { writeLock.Release(); }
        await Task.WhenAny(reading, Task.Delay(3000));
        kill?.Invoke();
        End("The chat was closed.");
    }
}
