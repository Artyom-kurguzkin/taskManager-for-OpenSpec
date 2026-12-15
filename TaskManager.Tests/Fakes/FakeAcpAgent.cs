using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using TaskManager.Agents;
using TaskManager.Agents.Acp;

namespace TaskManager.Tests.Fakes;

/// <summary>
/// A scripted ACP agent in this process, on real OS pipes (stdin, stdout, stderr), for tests. tests/fake-acp-agent.ps1 plays the same scripts as a process.
/// Scripts, chosen per prompt: "reply" streams <see cref="ReplyChunks"/> and ends end_turn; "permission" asks a permission and, once answered,
/// ends cancelled if session/cancel came, else end_turn; "die" writes <see cref="DeathLine"/> to stderr and closes its pipes;
/// "board" (#wi247 C3) uses the board the client declared in session/new as an <c>acp</c> MCP server: server/discover, tools/list, then tools/call board_note on
/// <see cref="BoardItem"/> with the prompt as the body, each an mcp/message request, and replies with the call's answer text;
/// "auth" (#wi247 fix 4) rejects the prompt with ACP's authRequired error, as the adapter does while Claude is not logged in;
/// "all" (#wi247 C4) plays one of each thing the column shows (<see cref="All"/>, <see cref="AllAsync"/>).
/// It advertises a <c>model</c> and a <c>mode</c> config option (<see cref="Options"/>, #wi247 C7) in session/new and answers session/set_config_option with them changed;
/// after session/new it sends its slash commands (<see cref="Commands"/>). <see cref="Image"/> and <see cref="EmbeddedContext"/> are its promptCapabilities.
/// </summary>
public sealed class FakeAcpAgent(string script = "reply") : IAgentLauncher, IAsyncDisposable
{
    public const string SessionId = "fake-session-1";
    /// <summary>ACP's authRequired JSON-RPC error code (the SDK's RequestError.authRequired).</summary>
    public const int AuthRequiredCode = -32000;
    public const string DeathLine = "fatal: the fake agent was told to die";
    public static string[] ReplyChunks(string prompt) => ["Hello from the fake agent. ", $"You said: **{prompt}**"];

    /// <summary>promptCapabilities.image: whether it takes image blocks (#wi247 C7).</summary>
    public bool Image { get; set; } = true;

    /// <summary>promptCapabilities.embeddedContext: whether it takes embedded resource blocks.</summary>
    public bool EmbeddedContext { get; set; }

    /// <summary>sessionCapabilities.systemPrompt: whether it takes a client system prompt on session/new and load, as the pinned claude-agent-acp does.</summary>
    public bool SystemPrompt { get; set; } = true;

    /// <summary>agentCapabilities.loadSession: whether it answers session/load.</summary>
    public bool LoadSession { get; set; }

    /// <summary>#wi263: sessionCapabilities.resume: whether it answers session/resume (nothing replayed).</summary>
    public bool Resume { get; set; }

    /// <summary>#wi263: the sessions it still has: session/load and session/resume of any other answer -32002 (resource not found). Starts with <see cref="SessionId"/>; each session/new adds its own.</summary>
    public HashSet<string> KnownSessions { get; } = [SessionId];

    /// <summary>#wi263: what session/load replays before its answer: (role user or agent, text), as user_message_chunk and agent_message_chunk updates.</summary>
    public List<(string Role, string Text)> Replay { get; set; } = [];

    private int sessions;                   // session/new calls so far: the first makes fake-session-1, the next fake-session-2 ...
    private readonly HashSet<string> seen = [];   // sessions a load or resume asked for: session/new never answers one of them (an agent's new session is never an old one's id)
    private string session = SessionId;     // the session the updates and requests name

    /// <summary>The slash commands it offers (available_commands_update after session/new): name and description.</summary>
    public static readonly (string Name, string Description)[] Commands = [("compact", "Compact the conversation"), ("context", "Show the context usage"), ("review", "Review the changes")];

    /// <summary>The model and mode config options as the pinned adapter shapes them (select options with a category), with the given current values.</summary>
    public static JsonArray Options(string model = "default", string mode = "default") =>
    [
        new JsonObject
        {
            ["id"] = "model", ["name"] = "Model", ["category"] = "model", ["type"] = "select", ["currentValue"] = model,
            ["options"] = new JsonArray(Choice("default", "Default (recommended)"), Choice("opus", "Opus"), Choice("haiku", "Haiku")),
        },
        new JsonObject
        {
            ["id"] = "mode", ["name"] = "Mode", ["category"] = "mode", ["type"] = "select", ["currentValue"] = mode,
            ["options"] = new JsonArray(Choice("default", "Manual"), Choice("acceptEdits", "Accept edits"), Choice("plan", "Plan"), Choice("auto", "Auto")),
        },
    ];

    private static JsonObject Choice(string value, string name) => new() { ["value"] = value, ["name"] = name };

    private string model = "default", mode = "default";

    /// <summary>The model choice the session starts with (#wi217 1.9: an agent that already runs another model than the chat knew).</summary>
    public string Model { set => model = value; }

    /// <summary>Sends one session/update now (a config_option_update or usage_update the test plays).</summary>
    public Task SendUpdateAsync(JsonObject update) => SendAsync(Update(update));

    /// <summary>The plan the "plan" script asks to approve (#wi255 1.33): markdown with a heading, a list and a code block.</summary>
    public const string PlanText = "# #wi272 - Keep the sign-in across restarts\n\n## Context\nThe session lives **only in memory**.\n\n- one\n- two\n\n```\ncode\n```";

    /// <summary>The tool kind the "permission" script's request is for (null: none given).</summary>
    public string? PermissionKind { get; set; } = "edit";

    /// <summary>The work item the "board" script writes its note on.</summary>
    public int BoardItem { get; set; } = 1;

    /// <summary>The script the next prompt plays (set between prompts, e.g. "die" to end the agent after a few board prompts).</summary>
    public string Script { get; set; } = script;

    /// <summary>The agent's side of its connection has ended: the client closed the agent's input (as a ChatSession does once it saw the agent end).</summary>
    public bool Closed => loop?.IsCompleted == true;

    /// <summary>Ends when <see cref="Closed"/> becomes true for the connection made last: the signal a test waits on instead of looking again and again. Ends at once when no connection was made.</summary>
    public async Task WhenClosed()
    {
        if (loop is not { } ended) return;
        try { await ended; } catch (Exception) { }   // how it ended is not the question
    }

    /// <summary>Each connection made to it (one agent process each), in order: whether it has ended.</summary>
    public IReadOnlyList<bool> ConnectionsClosed { get { lock (loops) return [.. loops.Select(l => l.IsCompleted)]; } }
    private readonly List<Task> loops = [];

    /// <summary>While set, <see cref="StartAsync"/> fails with it (an agent that cannot be started: a missing adapter, a sandbox problem).</summary>
    public Exception? StartFails { get; set; }

    /// <summary>The board's mcp/message answers the "board" script got, in order: (inner method, the client's whole response).</summary>
    public ConcurrentQueue<(string Method, JsonObject Answer)> McpAnswers { get; } = new();

    private string? acpServerId;   // the serverId of the acp server session/new declared
    private long requestNumber;    // the agent's own requests, numbered as the real adapter numbers them

    private static readonly UTF8Encoding Utf8 = new(false);
    private readonly ConcurrentQueue<JsonObject> received = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> waiting = new();
    private readonly SemaphoreSlim writeLock = new(1);
    private StreamWriter? stdout, stderr;
    private StreamReader? stdin;
    private Task? loop;
    private volatile bool cancelled;

    /// <summary>Every message the client sent, in order.</summary>
    public IReadOnlyList<JsonObject> Received => [.. received];

    /// <summary>Set when the "permission" script has asked and is waiting for the answer.</summary>
    public TaskCompletionSource PermissionAsked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The "late" script holds its last report until this is set (after the turn has ended), and sets <see cref="LateSettled"/> once the client has handled it.</summary>
    public TaskCompletionSource LateRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource LateSettled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A message from the client was recorded in <see cref="Received"/>.</summary>
    public event Action? Heard;

    /// <summary>The last message of <paramref name="method"/> the client sent, once it has sent one: waited for as it arrives, never looked for on a timer.</summary>
    public async Task<JsonObject> ReceivedAsync(string method)
    {
        TaskCompletionSource heard = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check() { if (Received.Any(m => (string?)m["method"] == method)) heard.TrySetResult(); }
        Heard += Check;
        try { Check(); await heard.Task; }
        finally { Heard -= Check; }
        return Received.Last(m => (string?)m["method"] == method);
    }

    /// <summary>The "hold" script has announced its command and waits: set once, then released by <see cref="HoldRelease"/> or a session/cancel.</summary>
    public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource HoldRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource holdCancel = new();

    /// <summary>The client's answer to the permission request.</summary>
    public TaskCompletionSource<JsonObject> PermissionAnswer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A new connection to this agent (an <see cref="IAgentLauncher"/>, so a ChatSession can start it).</summary>
    public async Task<IAgentConnection> StartAsync(string cwd, CancellationToken ct, Action<string>? progress = null)
    {
        if (StartHold is { } hold) await hold.Task;
        if (StartFails is { } fails) throw fails;
        return Connect();
    }

    /// <summary>While set, <see cref="StartAsync"/> waits for it (a start that takes a while).</summary>
    public TaskCompletionSource? StartHold { get; set; }

    /// <summary>What the "all" script says and does (#wi247 C4), for the tests to compare with.</summary>
    public static class All
    {
        public const string Thought = "Planning: log what I find, then edit the readme.";
        public const string First = "I will log what I find. ", Second = "Now the readme. ", Last = "Done.";
        public const string EditId = "edit-1", EditTitle = "Edit README.md", EditOutput = "Edited 1 line";
        public const string Decision = "Use the event log\n\nIt is the board's history.";
        public const string Subtask = "Check the readme";   // #wi248: an agent adds subtasks; it no longer creates items or moves them
        public static readonly string[] Plan = ["Log the findings", "Edit README.md"];
        public static string Note(string prompt) => "A note: " + prompt;
    }

    private string cwd = "";   // the session's working folder (session/new): the "all" script's README.md is in it

    public AcpClient Connect()
    {
        (Stream agentOut, Stream clientIn) = Pipe();
        (Stream clientOut, Stream agentIn) = Pipe();
        (Stream agentErr, Stream clientErr) = Pipe();
        stdout = new(agentOut, Utf8) { AutoFlush = true };
        stderr = new(agentErr, Utf8) { AutoFlush = true };
        stdin = new(agentIn, Utf8);
        (StreamReader input, StreamWriter output, StreamWriter errors) = (stdin, stdout, stderr);
        loop = Task.Run(() => RunAsync(input, output, errors));   // its own pipes: an earlier connection that ends later never closes this one's
        lock (loops) loops.Add(loop);
        return new AcpClient(new StreamReader(clientIn, Utf8), new StreamWriter(clientOut, Utf8) { AutoFlush = true }, new StreamReader(clientErr, Utf8));
    }

    /// <summary>A request from the agent to the client (fs/..., terminal/...); answers the client's whole response.</summary>
    public async Task<JsonObject> CallClientAsync(string method, JsonObject @params)
    {
        string id = "a" + Guid.NewGuid().ToString("N")[..6];
        TaskCompletionSource<JsonObject> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting[id] = answer;
        await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = @params });
        return await answer.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static (Stream write, Stream read) Pipe()
    {
        AnonymousPipeServerStream write = new(PipeDirection.Out);
        AnonymousPipeClientStream read = new(PipeDirection.In, write.ClientSafePipeHandle);
        return (write, read);
    }

    private async Task SendAsync(JsonObject message)
    {
        await writeLock.WaitAsync();
        try { await stdout!.WriteLineAsync(message.ToJsonString()); }
        finally { writeLock.Release(); }
    }

    private Task Answer(JsonNode? id, JsonNode result) => SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result });

    /// <summary>When set, the agent ends as soon as it starts, with this as its last error line (sbx exec of a command the sandbox does not have).</summary>
    public string? DiesWith { get; set; }

    private async Task RunAsync(StreamReader input, StreamWriter output, StreamWriter errors)
    {
        if (DiesWith is { } last)
        {
            try { await errors.WriteLineAsync(last); } catch { }
            try { await errors.DisposeAsync(); } catch { }
            try { await output.DisposeAsync(); } catch { }
            return;
        }
        try
        {
            while (await input.ReadLineAsync() is { } line)
            {
                if (JsonNode.Parse(line) is not JsonObject m) continue;
                received.Enqueue(m);
                Heard?.Invoke();
                string? method = m["method"]?.GetValue<string>();
                if (method is null)
                {   // an answer to one of the agent's requests
                    if (m["id"]?.ToString() is { } id && waiting.TryRemove(id, out var w)) w.TrySetResult(m);
                    continue;
                }
                switch (method)
                {
                    case "initialize":
                        await Answer(m["id"], new JsonObject
                        {
                            ["protocolVersion"] = 1,
                            ["agentCapabilities"] = new JsonObject
                            {
                                ["loadSession"] = LoadSession,
                                ["sessionCapabilities"] = SessionCapabilities(),
                                ["promptCapabilities"] = new JsonObject { ["image"] = Image, ["audio"] = false, ["embeddedContext"] = EmbeddedContext },
                                ["mcpCapabilities"] = new JsonObject { ["http"] = false, ["sse"] = false, ["acp"] = true },   // as the pinned claude-agent-acp advertises acp
                            },
                            ["authMethods"] = new JsonArray(),
                        });
                        break;
                    case "session/new":
                        cwd = m["params"]?["cwd"]?.GetValue<string>() ?? "";
                        acpServerId = (m["params"]?["mcpServers"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(s => (string?)s["type"] == "acp")?["serverId"]?.GetValue<string>();
                        do session = "fake-session-" + ++sessions; while (seen.Contains(session));
                        KnownSessions.Add(session);
                        await Answer(m["id"], new JsonObject { ["sessionId"] = session, ["configOptions"] = Options(model, mode) });
                        await SendAsync(Update(new JsonObject
                        {
                            ["sessionUpdate"] = "available_commands_update",
                            ["availableCommands"] = new JsonArray([.. Commands.Select(c => (JsonNode)new JsonObject { ["name"] = c.Name, ["description"] = c.Description })]),
                        }));
                        break;
                    case "session/load" or "session/resume":
                        string wanted = m["params"]?["sessionId"]?.GetValue<string>() ?? "";
                        seen.Add(wanted);
                        if (!KnownSessions.Contains(wanted)) { await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = m["id"]?.DeepClone(), ["error"] = new JsonObject { ["code"] = -32002, ["message"] = "Resource not found" } }); break; }
                        session = wanted;
                        cwd = m["params"]?["cwd"]?.GetValue<string>() ?? cwd;
                        acpServerId = (m["params"]?["mcpServers"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(s => (string?)s["type"] == "acp")?["serverId"]?.GetValue<string>() ?? acpServerId;
                        if (method == "session/load")
                            foreach ((string role, string text) in Replay)
                                await SendAsync(Update(Chunk(role == "user" ? "user_message_chunk" : "agent_message_chunk", text)));
                        await Answer(m["id"], new JsonObject { ["configOptions"] = Options(model, mode) });
                        break;
                    case "session/set_config_option":
                        string configId = m["params"]?["configId"]?.GetValue<string>() ?? "", value = m["params"]?["value"]?.GetValue<string>() ?? "";
                        if (configId == "model") model = value;
                        else if (configId == "mode") mode = value;
                        await Answer(m["id"], new JsonObject { ["configOptions"] = Options(model, mode) });
                        break;
                    case "session/cancel":
                        cancelled = true;
                        holdCancel.Cancel();
                        break;
                    case "session/prompt":
                        _ = Task.Run(() => PromptAsync(m));   // the loop keeps reading: a cancel can arrive mid-turn
                        break;
                    default:
                        if (m["id"] is { } unknown) await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = unknown.DeepClone(), ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" } });
                        break;
                }
            }
        }
        catch (IOException) { }      // the pipes closed ("die")
        catch (ObjectDisposedException) { }
        // stdin ended: a process would exit here, closing its output
        try { await output.DisposeAsync(); } catch { }
        try { await errors.DisposeAsync(); } catch { }
    }

    private async Task PromptAsync(JsonObject m)
    {
        string text = m["params"]?["prompt"]?[0]?["text"]?.GetValue<string>() ?? "";
        switch (Script)
        {
            case "reply":
                foreach (string chunk in ReplyChunks(text))
                    await SendAsync(Update(new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = chunk } }));
                await Answer(m["id"], new JsonObject { ["stopReason"] = "end_turn" });
                break;
            case "permission":
                await AskAsync("call-1");
                await Answer(m["id"], new JsonObject { ["stopReason"] = cancelled ? "cancelled" : "end_turn" });
                break;
            case "plan":   // #wi255 1.33, 1.36: ExitPlanMode as claude-agent-acp 0.113.0 sends it (captured from the real adapter, 16 Dec): an empty tool call, then the request (numeric id) whose toolCall carries the plan, then the answer's reports
                JsonObject exitMeta = new() { ["claudeCode"] = new JsonObject { ["toolName"] = "ExitPlanMode" } };
                await SendAsync(Update(new JsonObject
                {
                    ["_meta"] = exitMeta.DeepClone(), ["toolCallId"] = "plan-1", ["sessionUpdate"] = "tool_call", ["name"] = "ExitPlanMode", ["rawInput"] = new JsonObject(),
                    ["status"] = "pending", ["title"] = "Approve Plan", ["kind"] = "switch_mode", ["content"] = new JsonArray(),
                }));
                JsonObject approval = await AskAsync("plan-1", "Approve Plan", "switch_mode", new JsonArray(
                    new JsonObject { ["optionId"] = "exit-plan-default", ["name"] = "Yes, manually approve edits", ["kind"] = "allow_once" },
                    new JsonObject { ["optionId"] = "exit-plan-bypass", ["name"] = "Yes, and bypass permissions", ["kind"] = "allow_always" },
                    new JsonObject { ["optionId"] = "exit-plan-auto", ["name"] = "Yes, and use auto mode", ["kind"] = "allow_always" },
                    new JsonObject { ["optionId"] = "reject", ["name"] = "No, keep planning", ["kind"] = "reject_once" }),
                    numericId: true, toolCall: new JsonObject
                    {
                        ["toolCallId"] = "plan-1", ["name"] = "ExitPlanMode", ["status"] = "pending",
                        ["rawInput"] = new JsonObject { ["plan"] = PlanText, ["planFilePath"] = "/home/agent/.claude/plans/fake-plan.md" },
                        ["title"] = "Approve Plan", ["kind"] = "switch_mode",
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "content", ["content"] = new JsonObject { ["type"] = "text", ["text"] = PlanText } }),
                    });
                bool approved = ((string?)approval["result"]?["outcome"]?["optionId"])?.StartsWith("exit-plan", StringComparison.Ordinal) == true;
                if (approved)
                    await SendAsync(Update(new JsonObject
                    {
                        ["_meta"] = new JsonObject { ["claudeCode"] = new JsonObject { ["toolResponse"] = new JsonObject { ["plan"] = PlanText, ["isAgent"] = false, ["filePath"] = "/home/agent/.claude/plans/fake-plan.md" }, ["toolName"] = "ExitPlanMode" } },
                        ["toolCallId"] = "plan-1", ["sessionUpdate"] = "tool_call_update",
                    }));
                await SendAsync(Update(approved
                    ? new JsonObject { ["_meta"] = exitMeta.DeepClone(), ["toolCallId"] = "plan-1", ["sessionUpdate"] = "tool_call_update", ["status"] = "completed", ["rawOutput"] = "User has approved your plan. You can now start coding.\n\n## Approved Plan:\n" + PlanText, ["title"] = "Exited Plan Mode" }
                    : new JsonObject { ["_meta"] = exitMeta.DeepClone(), ["toolCallId"] = "plan-1", ["sessionUpdate"] = "tool_call_update", ["status"] = "failed" }));
                await Answer(m["id"], new JsonObject { ["stopReason"] = cancelled ? "cancelled" : "end_turn" });
                break;
            case "hold":   // #wi255 1.35: a command is announced and the turn waits for the test (or a cancel): the owner's view changes meanwhile
                await SendAsync(Update(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t-hold", ["title"] = "Terminal", ["kind"] = "execute", ["status"] = "pending" }));
                Held.TrySetResult();
                await Task.WhenAny(HoldRelease.Task, Task.Delay(Timeout.Infinite, holdCancel.Token));
                await Answer(m["id"], new JsonObject { ["stopReason"] = cancelled ? "cancelled" : "end_turn" });
                break;
            case "all":
                await AllAsync(m, text);
                break;
            case "board":
                string said = "The board was not offered.";
                if (acpServerId is { } server)
                {
                    await McpAsync(server, "server/discover", new JsonObject());
                    await McpAsync(server, "tools/list", new JsonObject());
                    JsonObject call = await McpAsync(server, "tools/call", new JsonObject { ["name"] = "board_note", ["arguments"] = new JsonObject { ["id"] = BoardItem, ["body"] = text } });
                    said = call["result"]?["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? call["result"]?["error"]?["message"]?.GetValue<string>() ?? call["error"]?["message"]?.GetValue<string>() ?? "no answer";
                }
                await SendAsync(Update(new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = said } }));
                await Answer(m["id"], new JsonObject { ["stopReason"] = "end_turn" });
                break;
            case "board-named":   // a command whose line mentions a board tool is a command; a real board call first shown as "Terminal" leaves no row
                await SendAsync(Update(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t-cat", ["title"] = "Terminal", ["kind"] = "execute", ["status"] = "pending" }));
                await SendAsync(Update(new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "t-cat", ["title"] = "cat /tmp/tool-results/mcp__repo-tasks__board_get-123.txt | head", ["status"] = "completed",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "content", ["content"] = new JsonObject { ["type"] = "text", ["text"] = "line one" } }),
                }));
                await SendAsync(Update(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t-real", ["title"] = "Terminal", ["kind"] = "execute", ["status"] = "pending" }));
                await SendAsync(Update(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "t-real", ["title"] = "mcp__repo-tasks__board_get", ["status"] = "in_progress" }));
                await Answer(m["id"], new JsonObject { ["stopReason"] = "end_turn" });
                break;
            case "tools":   // #wi280 fix2: a command that never reports its end, one that is still pending and one that completes (with its output in a fence, as the adapter writes it)
                await SendAsync(Update(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t-terminal", ["title"] = "Terminal", ["kind"] = "execute", ["status"] = "pending" }));
                await SendAsync(Update(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "t-terminal", ["title"] = "git log -1", ["status"] = "in_progress" }));
                await SendAsync(Update(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t-pending", ["title"] = "Terminal", ["kind"] = "execute", ["status"] = "pending" }));
                await SendAsync(Update(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t-done", ["title"] = "git status", ["kind"] = "execute", ["status"] = "pending" }));
                await SendAsync(Update(new JsonObject
                {
                    ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "t-done", ["status"] = "completed",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "content", ["content"] = new JsonObject { ["type"] = "text", ["text"] = "```console\nnothing to commit\n```" } }),
                }));
                await Answer(m["id"], new JsonObject { ["stopReason"] = "end_turn" });
                break;
            case "late":   // #wi280 fix2: the command's completion comes after the turn's answer
                await SendAsync(Update(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t-late", ["title"] = "Terminal", ["kind"] = "execute", ["status"] = "pending" }));
                await Answer(m["id"], new JsonObject { ["stopReason"] = "end_turn" });
                await LateRelease.Task;   // the test lets the late report go once the client has settled the turn
                await SendAsync(Update(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "t-late", ["title"] = "git log -1", ["status"] = "completed" }));
                await CallClientAsync("fs/read_text_file", new JsonObject { ["sessionId"] = session, ["path"] = "late.txt" });   // the client answers (refused) only after the update before it was handled: it reads in order
                LateSettled.TrySetResult();
                break;
            case "auth":   // a Claude that is not logged in: the adapter rejects the prompt with ACP's authRequired (code -32000), as claude-agent-acp does
                await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = m["id"]?.DeepClone(), ["error"] = new JsonObject { ["code"] = AuthRequiredCode, ["message"] = "Authentication required" } });
                break;
            case "die":
                await stderr!.WriteLineAsync("starting the turn");
                await stderr.WriteLineAsync(DeathLine);
                await stderr.DisposeAsync();
                await stdout!.DisposeAsync();
                break;
        }
    }

    /// <summary>Asks to edit README.md (the tool call <paramref name="toolCallId"/>) and waits for the answer; answers the client's whole response.</summary>
    private async Task<JsonObject> AskAsync(string toolCallId, string title = "Edit README.md", string? kind = null, JsonArray? options = null, bool numericId = false, JsonObject? toolCall = null)
    {
        long number = Interlocked.Increment(ref requestNumber);
        string id = numericId ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : "perm-" + toolCallId;   // the real adapter numbers its requests
        TaskCompletionSource<JsonObject> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting[id] = answer;
        await SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = numericId ? JsonValue.Create(number) : JsonValue.Create(id), ["method"] = "session/request_permission",
            ["params"] = new JsonObject
            {
                ["sessionId"] = session,
                ["toolCall"] = toolCall ?? new JsonObject { ["toolCallId"] = toolCallId, ["title"] = title, ["kind"] = kind ?? PermissionKind },
                ["options"] = options ?? new JsonArray(
                    new JsonObject { ["optionId"] = "allow", ["name"] = "Allow once", ["kind"] = "allow_once" },
                    new JsonObject { ["optionId"] = "reject", ["name"] = "Reject", ["kind"] = "reject_once" }),
            },
        });
        PermissionAsked.TrySetResult();
        JsonObject got = await answer.Task;
        PermissionAnswer.TrySetResult(got);
        return got;
    }

    /// <summary>
    /// The "all" script (#wi247 C4): one of each thing a turn shows. A thought and a message; a plan; with the board offered, board_note, board_note kind decision and
    /// board_update adding a subtask on <see cref="BoardItem"/>, each announced as a tool_call the way the adapter shows an MCP tool; a message; an edit of README.md that asks permission first;
    /// the plan again, all done; a last message. Ends end_turn (cancelled after session/cancel).
    /// </summary>
    private async Task AllAsync(JsonObject m, string text)
    {
        await SendAsync(Update(Chunk("agent_thought_chunk", All.Thought)));
        await SendAsync(Update(Chunk("agent_message_chunk", All.First)));
        await SendAsync(Update(Plan("in_progress", "pending")));
        if (acpServerId is { } server)
        {
            await BoardCallAsync(server, "call-note", "board_note", new JsonObject { ["id"] = BoardItem, ["body"] = All.Note(text) });
            await BoardCallAsync(server, "call-decision", "board_note", new JsonObject { ["id"] = BoardItem, ["body"] = All.Decision, ["kind"] = "decision" });
            await BoardCallAsync(server, "call-subtask", "board_update", new JsonObject { ["id"] = BoardItem, ["subtasks"] = new JsonArray(new JsonObject { ["text"] = All.Subtask }) });
        }
        await SendAsync(Update(Chunk("agent_message_chunk", All.Second)));
        string readme = Path.Combine(cwd, "README.md");
        await SendAsync(Update(new JsonObject
        {
            ["sessionUpdate"] = "tool_call", ["toolCallId"] = All.EditId, ["title"] = All.EditTitle, ["kind"] = "edit", ["status"] = "pending",
            ["locations"] = new JsonArray(new JsonObject { ["path"] = readme, ["line"] = 1 }),
            ["content"] = new JsonArray(new JsonObject { ["type"] = "diff", ["path"] = readme, ["oldText"] = "# Demo", ["newText"] = "# Demo\n\nEdited by the chat." }),
        }));
        JsonObject answer = await AskAsync(All.EditId);
        bool allowed = (string?)answer["result"]?["outcome"]?["optionId"] == "allow";
        await SendAsync(Update(new JsonObject
        {
            ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = All.EditId, ["status"] = allowed ? "completed" : "failed",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "content", ["content"] = new JsonObject { ["type"] = "text", ["text"] = allowed ? All.EditOutput : "Not allowed" } }),
        }));
        await SendAsync(Update(Plan("completed", "completed")));
        await SendAsync(Update(Chunk("agent_message_chunk", All.Last)));
        await Answer(m["id"], new JsonObject { ["stopReason"] = cancelled ? "cancelled" : "end_turn" });
    }

    private static JsonObject Chunk(string kind, string text) => new() { ["sessionUpdate"] = kind, ["content"] = new JsonObject { ["type"] = "text", ["text"] = text } };

    private static JsonObject Plan(string first, string second) => new()
    {
        ["sessionUpdate"] = "plan",
        ["entries"] = new JsonArray(
            new JsonObject { ["content"] = All.Plan[0], ["priority"] = "high", ["status"] = first },
            new JsonObject { ["content"] = All.Plan[1], ["priority"] = "medium", ["status"] = second }),
    };

    /// <summary>A board tool call as the adapter shows it: a tool_call named mcp__repo-tasks__&lt;tool&gt;, the mcp/message for it, and its completion.</summary>
    private async Task BoardCallAsync(string server, string toolCallId, string tool, JsonObject arguments)
    {
        await SendAsync(Update(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = toolCallId, ["title"] = "mcp__repo-tasks__" + tool, ["kind"] = "other", ["status"] = "in_progress" }));
        await McpAsync(server, "tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments }, toolCallId);
        await SendAsync(Update(new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = toolCallId, ["status"] = "completed" }));
    }

    /// <summary>One inner MCP request as the adapter sends it: an mcp/message request carrying MCP 2026-07-28's per-request _meta, for the session and a tool call.</summary>
    private async Task<JsonObject> McpAsync(string serverId, string method, JsonObject @params, string toolCallId = "toolu_fake_1")
    {
        @params["_meta"] = new JsonObject { ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28", ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject() };
        JsonObject answer = await CallClientAsync("mcp/message", new JsonObject
        {
            ["serverId"] = serverId, ["requestId"] = "mcp-" + Guid.NewGuid().ToString("N")[..6], ["method"] = method, ["params"] = @params,
            ["sessionId"] = session, ["toolCallId"] = method == "tools/call" ? toolCallId : null,
        });
        McpAnswers.Enqueue((method, answer));
        return answer;
    }

    private JsonObject Update(JsonObject update) => new()
    {
        ["jsonrpc"] = "2.0", ["method"] = "session/update",
        ["params"] = new JsonObject { ["sessionId"] = session, ["update"] = update },
    };

    private JsonObject SessionCapabilities()
    {
        JsonObject caps = [];
        if (SystemPrompt) caps["systemPrompt"] = new JsonObject { ["mode"] = new JsonObject { ["override"] = new JsonObject() } };
        if (Resume) caps["resume"] = new JsonObject();
        return caps;
    }

    public async ValueTask DisposeAsync()
    {
        try { if (stdout is not null) await stdout.DisposeAsync(); } catch { }
        try { if (stderr is not null) await stderr.DisposeAsync(); } catch { }
        try { stdin?.Dispose(); } catch { }
        if (loop is not null) await Task.WhenAny(loop, Task.Delay(2000));
    }
}
