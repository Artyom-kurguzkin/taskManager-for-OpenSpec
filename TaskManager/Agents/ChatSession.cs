using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Notes;
using TaskManager.Agents.Acp;
using OpenSpecStore;
using TaskManager.Helpers;
using TaskManager.Mcp;
using WorkItems;

namespace TaskManager.Agents;

/// <summary>
/// One chat with an agent (#wi247): its turns and the connection behind them. One per window (registered in Program.CreateWindow), so closing the panel
/// keeps the chat and a running turn; the app's close disposes it. The first prompt starts the agent (<see cref="IAgentLauncher"/>) and a session;
/// after the agent died the next prompt starts a new one. One prompt at a time. Kept in <see cref="ChatStore"/> when there is one: a chat file per agent session.
/// With a <see cref="BoardBridge"/> and an agent that advertises <c>mcpCapabilities.acp</c>, the board is declared in session/new and served over the same pipe (#wi247 C3):
/// its events carry <c>via</c> = <c>chat:&lt;Id&gt;#p&lt;prompt number&gt;</c>, and only <see cref="BoardTools"/> are listed and run.
/// With both, the via names the chat file and the <c>n</c> of the prompt's line in it, and each event a board call wrote with that via is kept in the file as an <c>event</c> line.
/// A turn is the list of what happened, in order (<see cref="Turn.Parts"/>, #wi247 C4): messages, board events, tool calls, the plan and permissions. A board tool call shows only as
/// the events it wrote; tool calls and file edits stay in the chat (and its file), never in the board's log. The file gets the parts in the same order: a message is written as its
/// own <c>reply</c> line when a tool call, an event, the plan or a permission ends it.
/// </summary>
public sealed partial class ChatSession(IAgentLauncher launcher, BoardBridge? board = null, ChatStore? store = null) : IAsyncDisposable
{
    /// <summary>The agent name the board's events are signed with when a call names none.</summary>
    public const string AgentName = "Claude chat";

    /// <summary>
    /// The chat's id: the <c>chat:&lt;id&gt;</c> of the <c>via</c> its agent's board events carry. With a store, the id of the current chat file once it is made
    /// (a new agent session after the agent died makes a new file, so a new id); before that, and without a store, its own random id.
    /// </summary>
    public string Id { get => chat?.Id ?? ownId; init => ownId = value; }
    private readonly string ownId = Guid.NewGuid().ToString("N")[..12];

    /// <summary>The board tools this chat's agent may use (null: all). Read at each call; C7's Settings will set it per project.</summary>
    public IReadOnlySet<string>? BoardTools { get; set; }

    /// <summary>One prompt and what came back. Written from the connection's threads; each property is replaced whole, never mutated in place.</summary>
    public sealed class Turn(string prompt)
    {
        public string Prompt { get; } = prompt;
        /// <summary>When the prompt was sent (a stored chat's: its line's <c>at</c>).</summary>
        public DateTime At { get; internal set; } = DateTime.Now;
        /// <summary>The files sent with the prompt, by reference (a stored chat's: its line's <c>att</c>).</summary>
        public IReadOnlyList<ChatAttachment> Attachments { get; internal set; } = [];
        /// <summary>What the turn holds, in the order it happened: one bubble each.</summary>
        public IReadOnlyList<ChatPart> Parts { get; internal set; } = [];
        /// <summary>The reply so far: the turn's messages joined.</summary>
        public string Reply => string.Concat(Parts.OfType<ReplyPart>().Select(p => p.Text));
        public StopReason? StopReason { get; internal set; }
        /// <summary>Why the turn ended without an answer ("The agent stopped: ..."), or null.</summary>
        public string? Error { get; internal set; }
        /// <summary>The turn failed because Claude is not logged in inside the project's sandbox: the line offers Log in (false when unsandboxed, or any other failure).</summary>
        public bool CanLogIn { get; internal set; }
        /// <summary>The project the turn was sent for: its sandbox is the one to log in to.</summary>
        public string? Repo { get; internal set; }
        /// <summary>A permission request waiting (its bubble answers it; Esc cancels), or null.</summary>
        public string? Waiting { get; internal set; }
        /// <summary>What starting the agent is doing while it takes long ("Building the sandbox image (first time, a few minutes)"), or null: the turn's status line.</summary>
        public string? Status { get; internal set; }
        /// <summary>The chat file the turn was written to, and its prompt's number there (a note made from its reply points at them, #wi247 C7).</summary>
        internal ChatLog? Log { get; set; }
        internal int No { get; set; }
        internal string? ChatId { get; set; }
    }

    private readonly ILogger log = AppLog.Logger("Chat");
    private readonly List<Turn> turns = [];
    private readonly object gate = new();   // a turn's parts: updates, board calls and answers arrive on different threads
    private IAgentConnection? connection;
    private string? sessionId;
    private Turn? current;
    private int currentNo;   // the prompt in flight, from 1 (its n in the chat file; without a store, its place among the turns); 0 between prompts
    private ChatLog? chat;               // the stored chat of the current agent session
    private ChatLog? turnLog;            // the file the turn in flight writes to (kept apart: the agent's end drops chat before the turn has written its end)
    private readonly HashSet<string> recorded = [];   // the board events already shown and kept as event lines
    private readonly HashSet<string> boardCalls = [];  // the tool calls that are board calls: shown as their events, not as tool bubbles
    private readonly Dictionary<string, (Turn Turn, TaskCompletionSource<PermissionOutcome> Answer)> asks = [];   // permissions waiting, by part id
    private string? agentName, agentVersion;

    public IReadOnlyList<Turn> Turns { get { lock (turns) return [.. turns]; } }
    public bool Running => current is not null;

    /// <summary>Something shown changed (a turn began, a chunk arrived, the turn ended). Raised on any thread.</summary>
    public event Action? Changed;

    /// <summary>
    /// Sends one prompt and completes when its turn ends, however it ends; never throws. Ignored while a turn runs. <paramref name="attachments"/> go as content blocks after the text
    /// (<see cref="BlockOf"/>); one the agent cannot take ends the turn with why, and nothing is sent. The chat file keeps them by reference only.
    /// </summary>
    public async Task SendAsync(string text, string cwd, IReadOnlyList<PromptAttachment>? attachments = null)
    {
        if (current is not null || text.Trim().Length == 0) return;
        Turn turn = new(text) { Repo = cwd, Attachments = [.. (attachments ?? []).Select(a => a.Reference)] };
        lock (turns) { turns.Add(turn); currentNo = turns.Count; }
        current = turn;
        Raise();
        try
        {
            (IAgentConnection agent, string session) = await ConnectAsync(cwd, turn);
            turn.Status = null;
            if (store is not null) { turnLog = chat ??= store.Start(cwd, agentName ?? "agent", agentVersion, session); currentNo = turnLog.Prompt(text, attachments?.Select(a => a.Reference)); }
            (turn.Log, turn.No, turn.ChatId) = (turnLog, currentNo, Id);
            Raise();
            List<ContentBlock> content = [ContentBlock.FromText(text)];
            foreach (PromptAttachment a in attachments ?? [])
            {
                (ContentBlock? block, string? why) = BlockOf(a, cwd);
                content.Add(block ?? throw new AttachmentRefusedException($"{a.Name} was not sent: {why}"));
            }
            turn.StopReason = await agent.PromptAsync(session, content, CancellationToken.None);
        }
        catch (AgentEndedException e) { turn.Error = "The agent stopped: " + e.Message; }
        catch (AttachmentRefusedException e) { turn.Error = e.Message + " Nothing was sent."; }
        catch (AgentErrorException e) when (e.Code == AgentErrorException.AuthRequired)
        {   // Claude is not logged in: say what to do (the login lives in the sandbox, or on this computer when the agent runs there)
            turn.Error = unsandboxedStart ? "Log in to Claude on this computer (run claude auth login in a terminal), then try again." : "Log in to Claude in the sandbox, then try again.";
            turn.CanLogIn = !unsandboxedStart;
        }
        catch (Exception e)
        {
            log.LogWarning(e, "A chat turn failed");
            turn.Error = e.Message;
        }
        finally
        {
            if (store is not null && turnLog is null) { turnLog = chat ??= store.Start(cwd, agentName ?? "agent", agentVersion, null); turn.No = turnLog.Prompt(text, attachments?.Select(a => a.Reference)); turn.Log = turnLog; }   // a launch that failed has no session
            foreach (string waiting in AsksOf(turn)) Settle(waiting, null);   // the agent ended with a question open: it was not approved
            Edit(turn, Flush);   // the last message
            turnLog?.End(turn.StopReason is { } reason ? ChatStore.StopReasonName(reason) : "error", turn.StopReason is null ? null : Usage, turn.Error);
            turn.Status = null;
            turn.Waiting = null;
            turnLog = null;
            current = null;
            currentNo = 0;
            Raise();
        }
    }

    /// <summary>Esc: session/cancel for the running turn; a waiting permission is answered cancelled. The turn then ends with the agent's answer.</summary>
    public async Task CancelAsync()
    {
        if (current is not { } turn || connection is null || sessionId is null) return;
        // the bubbles and the file say cancelled first (the turn's end line comes after them); the agent hears session/cancel before the answer, as the protocol has it
        List<TaskCompletionSource<PermissionOutcome>> open = [.. AsksOf(turn).Select(id => Settle(id, null, tell: false)).OfType<TaskCompletionSource<PermissionOutcome>>()];
        try { await connection.CancelAsync(sessionId); }
        catch (AgentEndedException) { }   // the turn ends with the reason already
        foreach (TaskCompletionSource<PermissionOutcome> answer in open) answer.TrySetResult(PermissionOutcome.Cancelled);
    }

    /// <summary>The owner answered a permission bubble: <paramref name="optionId"/> is one of its options, or null for cancelled. A second answer is ignored.</summary>
    public Task AnswerAsync(PermissionPart part, string? optionId)
    {
        if (optionId is not null && part.Options.All(o => o.OptionId != optionId)) throw new ArgumentException($"The agent did not offer {optionId}.", nameof(optionId));
        Settle(part.Id, optionId);
        return Task.CompletedTask;
    }

    private async Task<(IAgentConnection, string)> ConnectAsync(string cwd, Turn turn)
    {
        if (connection is not null && sessionId is not null) return (connection, sessionId);
        unsandboxedStart = Settings().Unsandboxed;   // as the launcher reads it now: auto-answer never applies to an agent started on the host
        IAgentConnection agent = await launcher.StartAsync(cwd, CancellationToken.None, status => { turn.Status = status; Raise(); });
        agent.Updated += OnUpdate;
        agent.Ended += OnEnded;
        agent.RequestPermission = OnPermission;
        connection = agent;
        AgentInfo info = await agent.InitializeAsync(CancellationToken.None);
        agentName = (string?)info.Raw["agentInfo"]?["name"];
        agentVersion = (string?)info.Raw["agentInfo"]?["version"];
        Accepts = new PromptCapabilities(Flag(info.Raw["agentCapabilities"]?["promptCapabilities"]?["image"]), Flag(info.Raw["agentCapabilities"]?["promptCapabilities"]?["embeddedContext"]));
        List<McpServer> servers = [];
        if (board is { } b && info.Raw["agentCapabilities"]?["mcpCapabilities"]?["acp"] is JsonValue acp && acp.TryGetValue(out bool served) && served)
        {   // the board over this pipe (MCP-over-ACP): only to an agent that says it takes it
            servers.Add(McpServer.OverAcp(BoardBridge.ServerName, $"{BoardBridge.ServerName}-{Id}"));
            agent.ServeMcp = async r =>
            {
                Turn? asking = current;
                if (r.Method == "tools/call" && r.ToolCallId is { } call && asking is not null) HideTool(asking, call);   // a board call shows as its events
                BoardSession s = new(cwd, AgentName, Id, currentNo, BoardTools ?? AllowedTools(b, cwd));   // read now: the chat file exists by the time the agent calls a tool, and Settings may have changed
                McpResponse answer = await b.AnswerAsync(r, s);
                if (r.Method == "tools/call" && asking is not null && BoardMcp.ViaOf((s.ChatId, s.PromptNo)) is { } via) ShowEvents(asking, cwd, via, r, answer);
                return answer;
            };
        }
        SessionInfo made = await agent.NewSessionAsync(cwd, servers, CancellationToken.None);
        sessionCwd = cwd;
        if (made.Raw?["configOptions"] is JsonArray options) SetOptions(options);
        sessionId = made.SessionId;
        return (agent, sessionId);
    }

    // ── board events ──

    /// <summary>
    /// The events a board call wrote, shown in the turn and kept in the chat file: read back from the item's events.log by this prompt's <paramref name="via"/> once the call has answered
    /// (the item is the call's <c>id</c>; #wi248: no tool makes an item any more). A <c>board_log</c> line carries no via: its event is found from the call's answer. Each event once. Never throws: a log that cannot be read is logged.
    /// </summary>
    private void ShowEvents(Turn turn, string cwd, string via, McpRequest call, McpResponse answer)
    {
        static int? ItemOf(JsonNode? node) => node is JsonValue v && v.TryGetValue(out int id) ? id : null;
        if (ItemOf(call.Params?["arguments"]?["id"]) is not { } item) return;
        try
        {
            string repo = OpenSpecStoreApi.FindRepoRoot(cwd) ?? cwd;
            List<EventPart> found = [];
            using (OpenSpecStoreApi.InRepo(repo))
            {
                foreach ((string id, string kind, string say) in WorkItemsApi.EventsVia(item, via))
                {
                    lock (recorded) if (!recorded.Add(id)) continue;
                    int? note = EventPart.NoteOf(kind, say);
                    found.Add(new EventPart(item, id, kind, say, EventPart.BubbleOf(kind, note is int n && NotesApi.Get(n)?.IsDecision == true), note));
                }
            }
            if (found.Count == 0 && (string?)call.Params?["name"] == "board_log" && answer.Result?["content"]?[0]?["text"] is JsonValue text
                && BoardBridge.FindEvent(repo, (string)text!) is { } logged)
                found.Add(new EventPart(item, null, logged.Kind, logged.Text, EventPart.BubbleOf(logged.Kind)));   // a plain line: no id to find it by later
            EventPart? made = found.FirstOrDefault(e => e.Bubble == EventPart.Created);   // making an item writes its proposal as an event too: one bubble, "created a task"
            foreach (EventPart e in found)
            {
                if (e.Shown && (made is null || e == made)) Edit(turn, parts => Add(parts, e));
                turnLog?.Event(e.Item, e.EventId ?? "", e.Kind, e.Say);   // every event of the prompt is kept (the chats list and loading read them all)
            }
        }
        catch (Exception e) { log.LogWarning(e, "The board events of chat {Chat} could not be read from #wi{Item}", Id, item); }
    }

    // ── session/update ──

    private void OnUpdate(SessionUpdate u)
    {
        if (OnSessionState(u)) return;   // the bottom bar's: they come between turns too
        if (current is not { } turn || u.SessionId != sessionId) return;
        switch (u.Kind)
        {
            case "agent_message_chunk" when u.Text is { } text:
                Edit(turn, parts => { if (parts.LastOrDefault() is ReplyPart { Index: null } open) parts[^1] = open with { Text = open.Text + text }; else parts.Add(new ReplyPart(text)); });
                break;
            case "agent_thought_chunk" when u.Text is { } thought:   // folded into the message it comes with
                Edit(turn, parts => { if (parts.LastOrDefault() is ReplyPart { Index: null } open) parts[^1] = open with { Thought = open.Thought + thought }; else parts.Add(new ReplyPart("", thought)); });
                break;
            case "tool_call" or "tool_call_update":
                OnTool(turn, u.Raw);
                break;
            case "plan":
                PlanPart plan = new([.. (u.Raw["entries"] as JsonArray ?? []).OfType<JsonObject>().Select(e => new PlanEntry((string?)e["content"] ?? "", (string?)e["status"] ?? "pending"))]);
                Edit(turn, parts => { int at = parts.FindIndex(p => p is PlanPart); if (at >= 0) parts[at] = plan; else Add(parts, plan); });   // one plan, replaced in its place
                break;
        }
    }

    private static readonly Regex BoardTool = new(@"(?:^|__|[^A-Za-z0-9_])board_[a-z]+", RegexOptions.CultureInvariant);

    /// <summary>A tool call or its update: a bubble in its place, a <c>tool</c> line when it appears and when it finishes. Board calls are left to their events.</summary>
    private void OnTool(Turn turn, JsonObject u)
    {
        if ((string?)u["toolCallId"] is not { Length: > 0 } id) return;
        lock (gate)
        {
            if (boardCalls.Contains(id)) return;
            if (BoardTool.IsMatch((string?)u["title"] ?? "") || BoardTool.IsMatch((string?)u["_meta"]?["claudeCode"]?["toolName"] ?? "")) { boardCalls.Add(id); return; }
        }
        ToolPart? before = null, after = null;
        Edit(turn, parts =>
        {
            int at = parts.FindIndex(p => p is ToolPart t && t.Id == id);
            before = at >= 0 ? (ToolPart)parts[at] : null;
            after = Merge(before, id, u);
            if (at >= 0) parts[at] = after; else Add(parts, after);
        });
        if (turnLog is { } file && after is { } now && (before is null || (now.Status != before.Status && now.Status is "completed" or "failed")))
            file.Tool(now.Id, now.Title, now.Kind, now.Status, now.Paths, Output(u));
    }

    /// <summary>The tool call as this update leaves it: a field the update does not carry keeps its value.</summary>
    private static ToolPart Merge(ToolPart? old, string id, JsonObject u)
    {
        JsonArray? locations = u["locations"] as JsonArray, content = u["content"] as JsonArray;
        List<ToolDiff>? diffs = content is null ? null : [.. content.OfType<JsonObject>().Where(c => (string?)c["type"] == "diff")
            .Select(c => new ToolDiff((string?)c["path"] ?? "", (string?)c["oldText"], (string?)c["newText"] ?? ""))];
        List<string>? paths = locations is null && diffs is null ? null
            : [.. (locations ?? []).OfType<JsonObject>().Select(l => (string?)l["path"]).Concat((diffs ?? []).Select(d => d.Path)).OfType<string>().Where(p => p.Length > 0).Distinct()];
        return new ToolPart(id, (string?)u["title"] ?? old?.Title, (string?)u["kind"] ?? old?.Kind, (string?)u["status"] ?? old?.Status,
            paths is { Count: > 0 } ? paths : old?.Paths ?? [], diffs is { Count: > 0 } ? diffs : old?.Diffs ?? []);
    }

    /// <summary>The text a tool's update carries (its <c>content</c> blocks), for the file; null when none.</summary>
    private static string? Output(JsonObject u)
    {
        string[] texts = [.. (u["content"] as JsonArray ?? []).OfType<JsonObject>().Where(c => (string?)c["type"] == "content").Select(c => (string?)c["content"]?["text"]).OfType<string>()];
        return texts.Length == 0 ? null : string.Join("\n", texts);
    }

    /// <summary>A tool call turned out to be a board call (its mcp/message named it): its bubble goes, its events stand in for it.</summary>
    private void HideTool(Turn turn, string id)
    {
        lock (gate) boardCalls.Add(id);
        Edit(turn, parts => parts.RemoveAll(p => p is ToolPart t && t.Id == id));
    }

    // ── permissions ──

    /// <summary>A permission request: a bubble with the agent's options, answered by the owner (<see cref="AnswerAsync"/>) or cancelled with the turn. Never approved by default.</summary>
    private Task<PermissionOutcome> OnPermission(PermissionRequest r)
    {
        if (current is not { } turn) return Task.FromResult(PermissionOutcome.Cancelled);
        PermissionPart part = new(Guid.NewGuid().ToString("N")[..8], r.Title, (string?)r.Raw["toolCall"]?["toolCallId"], (string?)r.Raw["toolCall"]?["kind"], r.Options);
        if (AutoAllow(part) is { } allow)
        {   // the project's auto-answer, inside the sandbox: shown and kept as answered, never asked
            Edit(turn, parts => Add(parts, part with { Answer = allow.OptionId }));
            turnLog?.Perm(part.Title, part.Options.Select(o => o.Name), allow.Name + " (auto-answer)");
            return Task.FromResult(new PermissionOutcome(allow.OptionId));
        }
        TaskCompletionSource<PermissionOutcome> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate) asks[part.Id] = (turn, answer);
        turn.Waiting = $"The agent asks to: {r.Title ?? "use a tool"}. Esc cancels the turn.";
        Edit(turn, parts => Add(parts, part));
        return answer.Task;
    }

    private string[] AsksOf(Turn turn) { lock (gate) return [.. asks.Where(a => a.Value.Turn == turn).Select(a => a.Key)]; }

    /// <summary>
    /// Answers the waiting permission <paramref name="id"/> (null: cancelled): the bubble shows it, the file gets its <c>perm</c> line and the agent is told (unless <paramref name="tell"/> is false:
    /// the caller tells it, with the answer returned). Null when it was answered already.
    /// </summary>
    private TaskCompletionSource<PermissionOutcome>? Settle(string id, string? optionId, bool tell = true)
    {
        (Turn Turn, TaskCompletionSource<PermissionOutcome> Answer) ask;
        lock (gate) if (!asks.Remove(id, out ask)) return null;   // answered already
        PermissionPart? answered = null;
        Edit(ask.Turn, parts =>
        {
            int at = parts.FindIndex(p => p is PermissionPart q && q.Id == id);
            if (at < 0) return;
            answered = (PermissionPart)parts[at] with { Answer = optionId ?? PermissionPart.Cancelled };
            parts[at] = answered;
        });
        if (AsksOf(ask.Turn).Length == 0) ask.Turn.Waiting = null;
        if (answered is not null)
            turnLog?.Perm(answered.Title, answered.Options.Select(o => o.Name), answered.Options.FirstOrDefault(o => o.OptionId == optionId)?.Name ?? PermissionPart.Cancelled);
        if (tell) ask.Answer.TrySetResult(optionId is null ? PermissionOutcome.Cancelled : new PermissionOutcome(optionId));
        Raise();
        return ask.Answer;
    }

    // ── the parts ──

    /// <summary>Changes a turn's parts under the lock (the list is replaced whole, so a reader never sees it half changed) and tells the column.</summary>
    private void Edit(Turn turn, Action<List<ChatPart>> change)
    {
        lock (gate)
        {
            List<ChatPart> parts = [.. turn.Parts];
            change(parts);
            turn.Parts = parts;
        }
        Raise();
    }

    /// <summary>A part that is not a message: it ends the message before it.</summary>
    private void Add(List<ChatPart> parts, ChatPart part)
    {
        Flush(parts);
        parts.Add(part);
    }

    /// <summary>The message in progress is done: written as its own <c>reply</c> line, and its bubble keeps the line's number.</summary>
    private void Flush(List<ChatPart> parts)
    {
        if (parts.Count > 0 && parts[^1] is ReplyPart { Index: null, Text.Length: > 0 } open && turnLog is { } file)
            parts[^1] = open with { Index = file.Reply(open.Text) };
    }

    private void OnEnded(string reason)
    {
        IAgentConnection? ended = connection;
        connection = null;
        sessionId = null;   // the next prompt starts a new agent and session
        chat = null;        // and a new chat file
        ConfigOptions = [];   // the bar lists only what a running agent offers
        Commands = [];
        Accepts = null;
        if (ended is not null) _ = ended.DisposeAsync().AsTask();
    }

    private void Raise()
    {
        try { Changed?.Invoke(); }
        catch (Exception e) { log.LogError(e, "A chat Changed handler failed"); }
    }

    public async ValueTask DisposeAsync()
    {
        if (connection is not { } agent) return;
        agent.Ended -= OnEnded;
        if (sessionId is { } s && current is not null)
            try { await agent.CancelAsync(s); } catch (AgentEndedException) { }
        connection = null;
        await agent.DisposeAsync();
    }
}
