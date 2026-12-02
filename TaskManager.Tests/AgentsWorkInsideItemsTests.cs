using System.Text.Json.Nodes;
using OpenSpecStore;
using TaskManager.Agents;
using TaskManager.Agents.Acp;
using TaskManager.Helpers;
using TaskManager.Mcp;
using TaskManager.Tests.Fakes;
using WorkItems;
using WorkItems.PublicDTOs;

namespace TaskManager.Tests;

/// <summary>
/// #wi248: the owner moves items and creates them; an agent works inside the item it was given (notes, log, subtasks, links) and asks the owner for the rest.
/// The tools are driven through the chat's bridge, which serves the same tools as the HTTP endpoint and the stdio shim. Every board here is a temporary demo repository.
/// </summary>
public class AgentsWorkInsideItemsTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    // board_update with a subtask, and a new item, validate through the pinned OpenSpec CLI: a node process of about 2 s, many seconds with the classes running together, which pushed
    // the turns of the chat tests past their waits (#wi247). The test run answers the validation itself.
    [Fact(DisplayName = "A test run never starts the OpenSpec CLI to validate an item")]
    public void ValidationDoesNotStartTheCli()
    {
        Assert.NotEqual(typeof(WorkItems.Infrastructure.OpenSpecCli), WorkItems.Commands.Validator.Method.DeclaringType);
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item to validate");
        using IDisposable inRepo = OpenSpecStoreApi.InRepo(repo.Path);
        Assert.True(WorkItemsApi.Validate(item).Success);
    }

    [Fact(DisplayName = "An agent cannot change an item's status, and is told the owner moves items")]
    public async Task CannotChangeStatus()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item an agent may not move");
        string log = File.ReadAllText(repo.LogPath(item));

        McpResponse r = await CallAsync(repo, "board_update", new JsonObject { ["id"] = item, ["status"] = "In Review" });

        Assert.Equal(true, (bool?)r.Result!["isError"]);
        string said = (string)r.Result!["content"]![0]!["text"]!;
        Assert.Contains("owner moves", said);
        Assert.Contains("ask the owner", said);
        Assert.Equal("Backlog", Status(repo, item));
        Assert.Equal(log, File.ReadAllText(repo.LogPath(item)));   // nothing written, not even the agent's stamp
    }

    [Fact(DisplayName = "An agent cannot create a work item")]
    public async Task CannotCreate()
    {
        using DemoRepo repo = new();
        repo.CreateItem("The only item");

        McpResponse r = await CallAsync(repo, "board_create", new JsonObject { ["title"] = "Made by an agent", ["why"] = new string('x', 60), ["whatChanges"] = "- nothing" });

        Assert.Contains("board_create", r.Error?.Message ?? (string?)r.Result?["content"]?[0]?["text"] ?? "");
        using (OpenSpecStoreApi.InRepo(repo.Path)) Assert.Single(WorkItemsApi.GetAll());
        Assert.Single(Directory.GetDirectories(Path.Combine(repo.Path, "openspec", "changes")));
    }

    [Fact(DisplayName = "An agent can still add and tick subtasks, and log notes")]
    public async Task StillWorksInsideTheItem()
    {
        using DemoRepo repo = new();
        int item = repo.CreateItem("Demo item an agent works in");

        await OkAsync(repo, "board_update", new JsonObject { ["id"] = item, ["subtasks"] = new JsonArray(new JsonObject { ["text"] = "Write the test" }) });
        await OkAsync(repo, "board_update", new JsonObject { ["id"] = item, ["subtasks"] = new JsonArray(new JsonObject { ["number"] = "1.1", ["done"] = true }) });
        await OkAsync(repo, "board_note", new JsonObject { ["id"] = item, ["body"] = "Found more work\n\n- [ ] Check the readme" });
        string logged = (string)(await OkAsync(repo, "board_log", new JsonObject { ["id"] = item, ["text"] = "tests are red", ["kind"] = "tests-red" }))["content"]![0]!["text"]!;

        WorkItem now;
        using (OpenSpecStoreApi.InRepo(repo.Path)) now = WorkItemsApi.Get(item)!;
        Assert.Equal([("Write the test", true), ("Check the readme", false)], now.Subtasks.Select(s => (s.Text, s.Done)));
        Assert.Matches($@"^#wi{item} e\d+ tests-red$", logged);
        Assert.Contains(repo.Events(item), e => e.Kind == "note-added");
        Assert.Equal("Backlog", now.Status);   // none of it moved the item
    }

    [Fact(DisplayName = "The tools an agent is offered no longer include board_create")]
    public async Task ToolsOffered()
    {
        using DemoRepo repo = new();
        BoardBridge bridge = new();

        McpResponse list = await bridge.AnswerAsync(new McpRequest("repo-tasks-test", "r-list", "tools/list", new JsonObject()), new BoardSession(repo.Path, "Claude chat")).WaitAsync(Wait);

        JsonArray tools = list.Result!["tools"]!.AsArray();
        Assert.DoesNotContain("board_create", tools.Select(t => (string?)t!["name"]));
        Assert.DoesNotContain("board_create", bridge.ToolNames);   // the chat Settings' list
        Assert.Equal(["board_features", "board_get", "board_list", "board_log", "board_note", "board_update", "board_validate"], bridge.ToolNames);
        JsonObject update = tools.Single(t => (string?)t!["name"] == "board_update")!["inputSchema"]!["properties"]!.AsObject();
        Assert.False(update.ContainsKey("status"));
        Assert.True(update.ContainsKey("subtasks"));
    }

    [Fact(DisplayName = "What the model is told never asks it to create or move an item")]
    public async Task WhatTheModelReads()
    {
        using DemoRepo repo = new();
        McpResponse list = await new BoardBridge().AnswerAsync(new McpRequest("repo-tasks-test", "r-list", "tools/list", new JsonObject()), new BoardSession(repo.Path, "Claude chat")).WaitAsync(Wait);
        string tools = list.Result!["tools"]!.ToJsonString();
        string guide = AgentGuide.Text("DevResources/plans");

        Assert.True(BoardMcp.Instructions.Length <= 4096, $"the instructions are {BoardMcp.Instructions.Length} characters; Claude Code cuts them at 4,096");
        foreach ((string name, string text) in new[] { ("instructions", BoardMcp.Instructions), ("tool descriptions", tools), ("REPO-TASKS.md", guide) })
            foreach (string asks in new[] { "board_create", "In Review", "set the status", "Set `In Progress`", "Look before you create", "status changes" })
                Assert.False(text.Contains(asks, StringComparison.OrdinalIgnoreCase), $"the {name} still say \"{asks}\"");
        foreach (string text in new[] { BoardMcp.Instructions, guide })
            Assert.Contains("ask the owner", text);
        Assert.StartsWith("<!-- repo-tasks-guide v20 ", guide);
    }

    private static string Status(DemoRepo repo, int item)
    {
        using IDisposable r = OpenSpecStoreApi.InRepo(repo.Path);
        return WorkItemsApi.Get(item)!.Status;
    }

    private static Task<McpResponse> CallAsync(DemoRepo repo, string tool, JsonObject arguments) =>
        new BoardBridge().AnswerAsync(new McpRequest("repo-tasks-test", "r-" + tool, "tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments }), new BoardSession(repo.Path, "Claude chat")).WaitAsync(Wait);

    private static async Task<JsonNode> OkAsync(DemoRepo repo, string tool, JsonObject arguments)
    {
        McpResponse r = await CallAsync(repo, tool, arguments);
        Assert.Null(r.Error);
        Assert.True((bool?)r.Result!["isError"] != true, r.Result!["content"]?[0]?["text"]?.ToString());
        return r.Result!;
    }
}
