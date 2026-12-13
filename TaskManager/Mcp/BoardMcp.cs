using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace TaskManager.Mcp;

/// <summary>
/// What the app that serves the tools tells them. <paramref name="AfterWrite"/>: called after a call that wrote, so the window shows it (in the app's own process the file watcher
/// ignores the app's own writes, and an agent's is one). <paramref name="DefaultToWorkingDirectory"/>: false in the app, which serves every repository, so its own working directory and RTM_REPO are nobody's default.
/// </summary>
public sealed record BoardHost(Action? AfterWrite = null, bool DefaultToWorkingDirectory = true);

/// <summary>
/// The board as ten MCP tools; none of them creates a work item or moves one (#wi248: the owner does). The app (<c>TaskManager/Api</c>) registers them with
/// <c>services.AddMcpServer().AddBoardTools(host)</c> and adds the HTTP transport; the stdio relay (<c>McpShim</c>) only borrows their definitions.
/// </summary>
public static class BoardMcp
{
    public const string ServerName = "repo-tasks";

    /// <summary>
    /// Where the caller works, when the transport knows: the HTTP host sets it per request from what the stdio shim sends (its working directory), and the chat's bridge from its session,
    /// because one server answers many callers and environment variables cannot tell them apart. Never a signer: every write names its agent in its own required `agent` argument (#wi217).
    /// </summary>
    public static readonly AsyncLocal<string?> CallerRepo = new();

    /// <summary>
    /// The chat and prompt a call comes from, when a chat's agent makes it (#wi247: the app serves the board to the session over the ACP pipe and knows the prompt in flight).
    /// The tools then write every board event with <c>"via":"chat:&lt;chatId&gt;#p&lt;promptNo&gt;"</c> (<see cref="ViaOf"/>).
    /// </summary>
    public static readonly AsyncLocal<(string? ChatId, int PromptNo)> Session = new();

    /// <summary>The <c>via</c> of the events written in <paramref name="session"/>, or null outside a chat.</summary>
    public static string? ViaOf((string? ChatId, int PromptNo) session) =>
        session is { ChatId: { Length: > 0 } chat, PromptNo: > 0 and var n } ? $"chat:{chat}#p{n}" : null;

    /// <summary>What the model reads once when it connects. Claude Code truncates server instructions at 4,096 characters.</summary>
    public const string Instructions = """
        Repo Tasks is the board of work items (openspec/changes/). These tools are the only way to touch the board: never edit openspec/ by hand while they load. They allocate ids, sign your writes and keep the files valid. Every tool takes `repo` (any path inside the repository or a git worktree of it: a worktree reaches the base checkout's board, one board per repository; its own openspec/ copy is git's); writes require `agent` (your own name as the agent, never a person's: a git user.name, commit author or saved contributor is refused); reads take `format` concise or detailed.

        Rules
        - The owner creates work items and moves them between statuses; you work inside the item you were given and keep its feed. When you think it should move (for example, the work is done) or that a new item is needed, ask the owner: say so in your reply and, where useful, in a board_note. The tools do neither.
        - An item is one deliverable; its steps are subtasks: add the steps you find, tick the ones you finish.
        - Workflow: board_get the item -> do the work -> board_update (tick and add subtasks, link tests, commits and docs; its `note` writes the hand-off in the same call) -> board_validate.
        - Before acting on an item, board_get it in detailed format and read its worklog: notes, decisions and events added since you last looked are part of the brief; say what is new before acting. board_get takes `sections`, `since` and `limit`.
        - board_update's list fields (dependsOn, contributors, tests, commits, docs) replace the whole list: read first, or use testsAdd, testsRemove, docsAdd, docsRemove, commitsAdd. Pass `revision` from board_get when you read first. Subtasks: `number` with `done`, `text` or `remove: true` changes one; without `number` it adds one.
        - A change that alters what the product does needs a delta spec per capability (`specs`: capability path to markdown): requirements with SHALL or MUST, each with a #### Scenario of WHEN and THEN lines. To MODIFY a requirement repeat it whole: board_features with format detailed, `feature` and `requirement` returns its text. A refactoring or chore needs none.
        - An item that ends undone: board_update `resolution` (cancelled, duplicate of #wiN, superseded by #wiN) hides it (its status stays) and writes a decision note.
        - Linked tests: `suite` is the test class short name, `test` the display name, exactly as the latest results file; unknown names come back as warnings, so run the tests first. A plan is a markdown file you write in the plans folder (openspec/REPO-TASKS.md names it) and link with `plan`. Write #wiN or #nN to link items and notes; commits that mention #wiN link themselves.
        - Attachments: board_get detailed lists each note's and the description's (path, size, type); board_attachment returns one (an image as image content). board_attach stores a file (`content` base64, or `path` on this computer; up to 10 MB) on a `note`, else on the description, which links it.
        - board_chats: search past chats before asking the owner what was decided in one. `query` finds turns best first, `chat` returns one chat's turns (`from`, `next` to page), `item` lists the chats that touched an item. A read: no agent.
        - Errors say how to fix the call: read them, fix, call again.
        - Supervisor: merge finished chunks into the current branch yourself (uncommitted), run the suite; never ask first. Report when done.

        Log as you go: the supervisor and every subagent post one short event per step with board_log id=N kind=<kind> text=..., which answers one line. Kinds: started, found, decision (line one what was decided, line two why), tests-red, tests-green (with the Passed line), verified, blocked, done (the final report); leave `kind` out for a plain line. The text may span lines up to 4,000 characters (longer becomes a note). A subagent in a worktree may pass its own path as `repo` or leave it out (both reach the base board, where the others see its entries) and passes its own `agent`. board_note (kind decision for a decision) is for a hand-off worth a note file; links and ticked subtasks are logged for you.
        """;

    /// <summary>Registers the ten board tools and sets the server's name and instructions. <paramref name="host"/>: what the app that serves them tells them (none: a plain library host).</summary>
    public static IMcpServerBuilder AddBoardTools(this IMcpServerBuilder builder, BoardHost? host = null)
    {
        if (host is not null) builder.Services.AddSingleton(host);
        builder.Services.Configure<McpServerOptions>(Configure);
        builder.Services.PostConfigure<McpServerOptions>(AgentRequired);
        return builder.WithTools<BoardTools>(ResultOptions);
    }

    /// <summary>
    /// #wi217: `agent` is required on every tool that writes. The methods keep it optional (a missing or blank name is refused by the tool itself, with how to fix the call,
    /// rather than by the SDK's binder), so the schema the clients read is told here.
    /// </summary>
    private static void AgentRequired(McpServerOptions options)
    {
        foreach (McpServerTool tool in options.ToolCollection ?? [])
        {
            if (JsonNode.Parse(tool.ProtocolTool.InputSchema.GetRawText()) is not JsonObject schema || schema["properties"]?["agent"] is null) continue;
            JsonArray required = schema["required"] as JsonArray ?? [];
            if (required.Any(n => (string?)n == "agent")) continue;
            required.Add("agent");
            schema["required"] = required;
            tool.ProtocolTool.InputSchema = JsonSerializer.SerializeToElement(schema);
        }
    }

    /// <summary>
    /// How tool results are serialised and their output schemas generated. The SDK's defaults drop null properties while the schema
    /// lists every property without a default value as required, so a client that enforces the schema (Claude Code) rejects the result.
    /// Writing nulls makes the JSON agree with the schema for every tool; optional properties (record parameters with a default) are
    /// not in the schema's required list and may still carry JsonIgnore(WhenWritingNull) to keep concise results short.
    /// </summary>
    public static readonly JsonSerializerOptions ResultOptions = new(McpJsonUtilities.DefaultOptions) { DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    /// <summary>Sets <c>ServerInfo</c> and <c>ServerInstructions</c>; for hosts that build <see cref="McpServerOptions"/> themselves.</summary>
    public static void Configure(McpServerOptions options)
    {
        options.ServerInfo = new Implementation { Name = ServerName, Version = typeof(BoardMcp).Assembly.GetName().Version?.ToString(3) ?? "1.0.0" };
        options.ServerInstructions = Instructions;
    }
}
