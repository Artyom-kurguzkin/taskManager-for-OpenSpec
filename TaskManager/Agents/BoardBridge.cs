using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OpenSpecStore;
using TaskManager.Agents.Acp;
using TaskManager.Helpers;
using TaskManager.Mcp;
using WorkItems;
using WorkItems.PublicDTOs;
using SdkServer = ModelContextProtocol.Server.McpServer;

namespace TaskManager.Agents;

/// <summary>
/// Who a chat's board call is for: the repository (on this computer) and the agent's name, the chat and the prompt in flight (<paramref name="PromptNo"/> from 1; 0 outside a prompt),
/// and the board tools the session may use (null: all of them; C7's Settings will set them per project). <paramref name="Agent"/> is what the bridge passes as a write's required `agent` when the model left it out (#wi217): the chat agent's own name, never a person's.
/// </summary>
public sealed record BoardSession(string Repo, string Agent, string? ChatId = null, int PromptNo = 0, IReadOnlySet<string>? Tools = null);

/// <summary>
/// The board served to a chat's agent over its own ACP pipe (#wi247 C3, route 1 of the plan's 2.2): the agent's MCP requests arrive as <c>mcp/message</c> and are answered here,
/// in this process, by the same nine tools the HTTP endpoint serves (<see cref="BoardMcp.AddBoardTools"/>). Nothing listens and no token is handed out.
/// The inner protocol is MCP 2026-07-28, the only one the adapter's bridge speaks: no initialize; <c>server/discover</c>, <c>tools/list</c>, <c>tools/call</c> (and ping).
/// Each call runs as the session's caller with its prompt set (<see cref="BoardMcp.Session"/>), so every event it writes carries <c>via</c>; a tool the session is not allowed is neither listed nor run.
/// </summary>
public sealed class BoardBridge
{
    public const string ServerName = BoardMcp.ServerName;
    public const string ProtocolVersion = "2026-07-28";
    private const string MetaVersion = "io.modelcontextprotocol/protocolVersion";

    private readonly ServiceProvider services;
    private readonly McpServerOptions options;
    private readonly Lazy<SdkServer> server;
    private readonly ILogger log = AppLog.Logger("BoardBridge");

    /// <param name="host">What the app tells the tools (its AfterWrite refreshes the window); none in tests.</param>
    public BoardBridge(BoardHost? host = null)
    {
        ServiceCollection collection = new();
        collection.AddMcpServer().AddBoardTools(host ?? new BoardHost(DefaultToWorkingDirectory: false));   // the repository is always the session's
        services = collection.BuildServiceProvider();
        options = services.GetRequiredService<IOptions<McpServerOptions>>().Value;
        // A tool call's context needs a server object; this one is never run: the requests come from the ACP pipe, not from its transport.
        server = new(() => SdkServer.Create(new StreamServerTransport(Stream.Null, Stream.Null), options, null, services));
    }

    /// <summary>The names of the board tools it serves, in order: what the chat Settings' allowlist offers (#wi247 C7).</summary>
    public IReadOnlyList<string> ToolNames => [.. (options.ToolCollection ?? []).Select(t => t.ProtocolTool.Name).Order(StringComparer.Ordinal)];

    private IEnumerable<McpServerTool> Tools(BoardSession session) =>
        options.ToolCollection?.Where(t => session.Tools is null || session.Tools.Contains(t.ProtocolTool.Name)) ?? [];

    /// <summary>The inner MCP outcome of one request for <paramref name="session"/>. Never throws for a tool's failure: that is the tool's error result, as over HTTP.</summary>
    public async Task<McpResponse> AnswerAsync(McpRequest request, BoardSession session, CancellationToken ct = default)
    {
        if (request.Params?["_meta"]?[MetaVersion] is JsonValue v && v.TryGetValue(out string? version) && version != ProtocolVersion)
            return McpResponse.Fail(-32022, $"Unsupported protocol version {version}; this server speaks {ProtocolVersion}.");
        switch (request.Method)
        {
            case "server/discover":
                return Ok(new DiscoverResult
                {
                    SupportedVersions = [ProtocolVersion],
                    Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
                    Instructions = options.ServerInstructions,
                    Meta = new JsonObject { ["io.modelcontextprotocol/serverInfo"] = new JsonObject { ["name"] = options.ServerInfo?.Name, ["version"] = options.ServerInfo?.Version } },
                });
            case "ping":
                return new McpResponse(new JsonObject());
            case "tools/list":
                return Ok(new ListToolsResult { Tools = [.. Tools(session).Select(t => t.ProtocolTool)] });
            case "tools/call":
                return await CallAsync(request, session, ct);
            default:
                return McpResponse.Fail(-32601, $"Method not found: {request.Method}");
        }
    }

    private async Task<McpResponse> CallAsync(McpRequest request, BoardSession session, CancellationToken ct)
    {
        CallToolRequestParams? call;
        try { call = request.Params?.Deserialize<CallToolRequestParams>(McpJsonUtilities.DefaultOptions); }
        catch (JsonException e) { return McpResponse.Fail(-32602, "Invalid tools/call params: " + e.Message); }
        if (call is null || string.IsNullOrEmpty(call.Name)) return McpResponse.Fail(-32602, "tools/call needs the tool's name.");
        if (options.ToolCollection is not { } all || !all.TryGetPrimitive(call.Name, out McpServerTool? tool)) return McpResponse.Fail(-32602, $"Unknown tool: {call.Name}");
        if (session.Tools is { } allowed && !allowed.Contains(call.Name))
            return McpResponse.Fail(-32602, $"The board tool {call.Name} is not allowed in this chat: the project's chat settings switch it off.");

        // #wi217: a write is signed by its required `agent`; the chat's agent is the caller here, so a call the model left unsigned is signed with the session's agent name. A name the model gives is
        // passed on as it is, and the tool refuses a person's.
        if (Signs(tool) && !(call.Arguments?.TryGetValue("agent", out JsonElement given) == true && given.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(given.GetString())))
        {
            call.Arguments = new Dictionary<string, JsonElement>(call.Arguments ?? new Dictionary<string, JsonElement>()) { ["agent"] = JsonSerializer.SerializeToElement(session.Agent) };
            request = request with { Params = JsonSerializer.SerializeToNode(call, McpJsonUtilities.DefaultOptions) as JsonObject };
        }
        // This call's working directory and prompt (AsyncLocals: they flow into the tool and end with this method).
        BoardMcp.CallerRepo.Value = session.Repo;
        BoardMcp.Session.Value = (session.ChatId, session.PromptNo);
        RequestContext<CallToolRequestParams> context = new(server.Value, new JsonRpcRequest { Id = new RequestId(request.RequestId), Method = RequestMethods.ToolsCall, Params = request.Params }, call) { Services = services };
        CallToolResult result;
        try { result = await tool.InvokeAsync(context, ct); }
        catch (OperationCanceledException) { throw; }
        catch (McpException e) { result = Failed(e.Message); }   // a refusal the tool explains, as the SDK answers it over HTTP
        catch (Exception e)
        {
            log.LogError(e, "The board tool {Tool} failed for chat {Chat}", call.Name, session.ChatId);
            result = Failed($"An error occurred invoking '{call.Name}'.");
        }
        return Ok(result);
    }

    /// <summary>The tool writes, so it takes the required `agent`.</summary>
    private static bool Signs(McpServerTool tool) =>
        tool.ProtocolTool.InputSchema.TryGetProperty("properties", out JsonElement properties) && properties.TryGetProperty("agent", out _);

    private static CallToolResult Failed(string message) => new() { IsError = true, Content = [new TextContentBlock { Text = message }] };

    private static McpResponse Ok<T>(T result) => new(JsonSerializer.SerializeToNode(result, McpJsonUtilities.DefaultOptions));

    private static readonly Regex LogAnswer = new(@"^#wi(\d+) (e|n)(\d+) (\S+)");

    /// <summary>
    /// The event a board tool's answer names, without the <c>via</c> link (the plan's route 2): <c>board_log</c> answers <c>#wiN eK kind</c> (the item's K-th event)
    /// or <c>#wiN nK note</c>; <c>board_note</c> answers its note's id and item, whose <c>note-added</c> event is returned. Null when the answer names none.
    /// K counts the item's events when the call answered, so an editing session that later replaced one of the item's earlier events can shift it; the kind is checked, and the newest event of that kind stands in.
    /// </summary>
    public static WorkItemEvent? FindEvent(string repo, string toolAnswer)
    {
        (int Item, Func<IReadOnlyList<WorkItemEvent>, WorkItemEvent?> Pick)? named = Named(toolAnswer.Trim());
        if (named is not { } n) return null;
        using IDisposable inRepo = OpenSpecStoreApi.InRepo(OpenSpecStoreApi.FindRepoRoot(repo) ?? repo);
        return n.Pick(WorkItemsApi.GetEvents(n.Item));
    }

    private static (int, Func<IReadOnlyList<WorkItemEvent>, WorkItemEvent?>)? Named(string answer)
    {
        static WorkItemEvent? NoteAdded(IReadOnlyList<WorkItemEvent> events, long note) => events.LastOrDefault(e => e.Kind == "note-added" && e.Text.StartsWith($"n{note}:", StringComparison.Ordinal));
        if (LogAnswer.Match(answer) is { Success: true } m)
        {
            int item = int.Parse(m.Groups[1].Value);
            long k = long.Parse(m.Groups[3].Value);
            string kind = m.Groups[4].Value;
            return m.Groups[2].Value == "n"
                ? (item, events => NoteAdded(events, k))
                : (item, events => k >= 1 && k <= events.Count && events[(int)k - 1].Kind == kind ? events[(int)k - 1] : events.LastOrDefault(e => e.Kind == kind));
        }
        if (answer.StartsWith('{') && TryObject(answer) is { } o && o["workItemId"] is JsonValue w && w.TryGetValue(out int id) && o["noteId"] is JsonValue nv && nv.TryGetValue(out long noteId))
            return (id, events => NoteAdded(events, noteId));
        return null;
    }

    private static JsonObject? TryObject(string text)
    {
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }
}
