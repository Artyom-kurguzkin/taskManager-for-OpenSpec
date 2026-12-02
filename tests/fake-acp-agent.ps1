# A scripted ACP v1 agent as a process (#wi247): the same scripts as TaskManager.Tests/Fakes/FakeAcpAgent.cs, for checks in the real app.
#   RTM_AGENT_COMMAND = pwsh -NoProfile -File <repo>\tests\fake-acp-agent.ps1 [-Script reply|permission|die]
# reply:      streams "Hello from the fake agent. " then "You said: **<prompt>**", ends end_turn
# permission: asks to "Edit README.md" and, once answered, ends cancelled if session/cancel came, else end_turn
# auth:       answers every prompt with ACP's authRequired error (code -32000, "Authentication required"), as the adapter does while Claude is not logged in
# die:        writes "fatal: the fake agent was told to die" to stderr and exits 1
# board:      (#wi247 C3) uses the board the client declared in session/new as an "acp" MCP server: server/discover, tools/list, then tools/call board_note
#             on the item the prompt names (#wiN, else -Item) with the prompt as the body, each an mcp/message request; replies with the call's answer text
# all:        (#wi247 C4) one of each thing the column shows, as TaskManager.Tests/Fakes/FakeAcpAgent.cs plays it: a thought and a message, a plan, board_note,
#             board_note kind decision and board_update adding a subtask on the item (#wi248: no board_create, no status) (each announced as an mcp__repo-tasks__ tool_call), a message, an edit of README.md that asks
#             permission first, the plan done, a last message
# Every script (#wi247 C7): promptCapabilities.image is true; session/new answers a "model" and a "mode" config option and is followed by available_commands_update;
#             session/set_config_option answers the options changed; "reply" and "board" end with a usage_update; "reply" names the attachments it got (their block types).
# -Log <file>: every message the client sent is appended to it, one line each (the checks read session/set_config_option and the board's tools/list from it).
# Newline-delimited JSON-RPC on stdin and stdout; stdout carries protocol only.
param([ValidateSet("reply", "permission", "die", "board", "all", "auth")][string]$Script = "reply", [int]$Item = 1, [string]$Log = "")
$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false)
$in = [IO.StreamReader]::new([Console]::OpenStandardInput(), $utf8)
$out = [IO.StreamWriter]::new([Console]::OpenStandardOutput(), $utf8); $out.AutoFlush = $true
$session = "fake-session-1"

function Send($message) { $out.WriteLine(($message | ConvertTo-Json -Depth 10 -Compress)) }
function Answer($id, $result) { Send @{ jsonrpc = "2.0"; id = $id; result = $result } }
function Chunk([string]$text, [string]$kind = "agent_message_chunk") { Update @{ sessionUpdate = $kind; content = @{ type = "text"; text = $text } } }
function Update($update) { Send @{ jsonrpc = "2.0"; method = "session/update"; params = @{ sessionId = $session; update = $update } } }
function Plan([string]$first, [string]$second) { Update @{ sessionUpdate = "plan"; entries = @(@{ content = "Log the findings"; priority = "high"; status = $first }, @{ content = "Edit README.md"; priority = "medium"; status = $second }) } }

# A board tool call as the adapter shows it: a tool_call named mcp__repo-tasks__<tool>, the mcp/message for it (with its toolCallId), and its completion.
function BoardCall([string]$id, [string]$tool, $arguments) {
    Update @{ sessionUpdate = "tool_call"; toolCallId = $id; title = "mcp__repo-tasks__$tool"; kind = "other"; status = "in_progress" }
    $null = Mcp "tools/call" @{ name = $tool; arguments = $arguments } $id
    Update @{ sessionUpdate = "tool_call_update"; toolCallId = $id; status = "completed" }
}

# Asks to edit README.md for the tool call $toolCallId and reads until the answer comes back; answers whether it was allowed. Sets $script:cancelled on session/cancel meanwhile.
function Ask([string]$toolCallId) {
    Send @{ jsonrpc = "2.0"; id = "perm-$toolCallId"; method = "session/request_permission"; params = @{ sessionId = $session; toolCall = @{ toolCallId = $toolCallId; title = "Edit README.md"; kind = "edit" }; options = @(@{ optionId = "allow"; name = "Allow once"; kind = "allow_once" }, @{ optionId = "reject"; name = "Reject"; kind = "reject_once" }) } }
    while ($null -ne ($l = $in.ReadLine())) {
        if (-not $l.Trim()) { continue }
        if ($Log) { Add-Content -LiteralPath $Log -Value $l -Encoding utf8 }
        $a = $l | ConvertFrom-Json
        if ($a.method -eq "session/cancel") { $script:cancelled = $true; continue }
        if (-not $a.method -and "$($a.id)" -eq "perm-$toolCallId") { return ($a.result.outcome.optionId -eq "allow") }
    }
    return $false
}

# One inner MCP request as the adapter sends it (mcp/message with MCP 2026-07-28's _meta); reads until its answer comes back, which it returns whole.
$script:mcpNo = 0
function Mcp([string]$method, $params, [string]$toolCallId = $null) {
    $script:mcpNo++; $id = "mcp-$script:mcpNo"
    $params["_meta"] = @{ "io.modelcontextprotocol/protocolVersion" = "2026-07-28"; "io.modelcontextprotocol/clientCapabilities" = @{} }
    Send @{ jsonrpc = "2.0"; id = $id; method = "mcp/message"; params = @{ serverId = $script:acpServer; requestId = "r$script:mcpNo"; method = $method; params = $params; sessionId = $session; toolCallId = $toolCallId } }
    while ($null -ne ($l = $in.ReadLine())) {
        if (-not $l.Trim()) { continue }
        if ($Log) { Add-Content -LiteralPath $Log -Value $l -Encoding utf8 }
        $a = $l | ConvertFrom-Json
        if (-not $a.method -and "$($a.id)" -eq $id) { return $a }
    }
}

function Options([string]$model, [string]$mode) {
    @(
        @{ id = "model"; name = "Model"; category = "model"; type = "select"; currentValue = $model; options = @(@{ value = "default"; name = "Default (recommended)" }, @{ value = "opus"; name = "Opus" }, @{ value = "haiku"; name = "Haiku" }) },
        @{ id = "mode"; name = "Mode"; category = "mode"; type = "select"; currentValue = $mode; options = @(@{ value = "default"; name = "Manual" }, @{ value = "acceptEdits"; name = "Accept edits" }, @{ value = "plan"; name = "Plan" }, @{ value = "auto"; name = "Auto" }) }
    )
}
$script:model = "default"; $script:mode = "default"; $script:used = 0

$script:acpServer = $null
$cancelled = $false
$promptId = $null   # the prompt waiting for the permission answer
while ($null -ne ($line = $in.ReadLine())) {
    if (-not $line.Trim()) { continue }
    if ($Log) { Add-Content -LiteralPath $Log -Value $line -Encoding utf8 }
    $m = $line | ConvertFrom-Json
    if (-not $m.method) {   # the answer to our permission request
        if ($m.id -eq "perm-1" -and $null -ne $promptId) { Answer $promptId @{ stopReason = $(if ($cancelled) { "cancelled" } else { "end_turn" }) }; $promptId = $null }
        continue
    }
    switch ($m.method) {
        "initialize" { Answer $m.id @{ protocolVersion = 1; agentCapabilities = @{ loadSession = $false; promptCapabilities = @{ image = $true; audio = $false; embeddedContext = $false }; mcpCapabilities = @{ http = $false; sse = $false; acp = $true } }; authMethods = @() } }
        "session/new" {
            $script:acpServer = @($m.params.mcpServers | Where-Object { $_.type -eq "acp" })[0].serverId
            $script:cwd = "$($m.params.cwd)"
            Answer $m.id @{ sessionId = $session; configOptions = (Options $script:model $script:mode) }
            Update @{ sessionUpdate = "available_commands_update"; availableCommands = @(@{ name = "compact"; description = "Compact the conversation" }, @{ name = "context"; description = "Show the context usage" }, @{ name = "review"; description = "Review the changes" }) }
        }
        "session/set_config_option" {
            if ($m.params.configId -eq "model") { $script:model = "$($m.params.value)" } elseif ($m.params.configId -eq "mode") { $script:mode = "$($m.params.value)" }
            Answer $m.id @{ configOptions = (Options $script:model $script:mode) }
        }
        "session/cancel" { $cancelled = $true }
        "session/prompt" {
            $text = "$($m.params.prompt[0].text)"
            if ($Script -eq "auth") {   # Claude not logged in: ACP's authRequired (code -32000), as claude-agent-acp answers the prompt
                Send @{ jsonrpc = "2.0"; id = $m.id; error = @{ code = -32000; message = "Authentication required" } }
            } elseif ($Script -eq "reply") {
                Chunk "Hello from the fake agent. "
                Start-Sleep -Milliseconds 300   # so the reply visibly streams
                Chunk "You said: **$text**"
                $attached = @($m.params.prompt | Select-Object -Skip 1 | ForEach-Object { if ($_.mimeType) { "$($_.type) ($($_.mimeType))" } else { "$($_.type)" } })
                if ($attached.Count) { Chunk "`n`nAttached: $($attached -join ', ')" }
                $script:used += 1200 + $text.Length
                Update @{ sessionUpdate = "usage_update"; used = $script:used; size = 200000; cost = @{ amount = [Math]::Round($script:used * 0.000015, 4); currency = "USD" } }
                Answer $m.id @{ stopReason = "end_turn" }
            } elseif ($Script -eq "board") {
                $said = "The board was not offered."
                if ($script:acpServer) {
                    $on = if ($text -match '#wi(\d+)') { [int]$Matches[1] } else { $Item }
                    $null = Mcp "server/discover" @{}
                    $null = Mcp "tools/list" @{}
                    $call = Mcp "tools/call" @{ name = "board_note"; arguments = @{ id = $on; body = $text } }
                    $said = if ($call.result.result) { "$($call.result.result.content[0].text)" } elseif ($call.result.error) { "$($call.result.error.message)" } else { "$($call.error.message)" }
                }
                Chunk $said
                $script:used += 1500 + $text.Length
                Update @{ sessionUpdate = "usage_update"; used = $script:used; size = 200000; cost = @{ amount = [Math]::Round($script:used * 0.000015, 4); currency = "USD" } }
                Answer $m.id @{ stopReason = "end_turn" }
            } elseif ($Script -eq "all") {
                $cancelled = $false
                $on = if ($text -match '#wi(\d+)') { [int]$Matches[1] } else { $Item }
                Chunk "Planning: log what I find, then edit the readme." "agent_thought_chunk"
                Chunk "I will log what I find. "
                Plan "in_progress" "pending"
                if ($script:acpServer) {
                    BoardCall "call-note" "board_note" @{ id = $on; body = "A note: $text" }
                    BoardCall "call-decision" "board_note" @{ id = $on; body = "Use the event log`n`nIt is the board's history."; kind = "decision" }
                    BoardCall "call-subtask" "board_update" @{ id = $on; subtasks = @(@{ text = "Check the readme" }) }
                }
                Start-Sleep -Milliseconds 300
                Chunk "Now the readme. "
                $readme = Join-Path $script:cwd "README.md"
                Update @{ sessionUpdate = "tool_call"; toolCallId = "edit-1"; title = "Edit README.md"; kind = "edit"; status = "pending"; locations = @(@{ path = $readme; line = 1 }); content = @(@{ type = "diff"; path = $readme; oldText = "# Demo"; newText = "# Demo`n`nEdited by the chat." }) }
                $allowed = Ask "edit-1"
                Update @{ sessionUpdate = "tool_call_update"; toolCallId = "edit-1"; status = $(if ($allowed) { "completed" } else { "failed" }); content = @(@{ type = "content"; content = @{ type = "text"; text = $(if ($allowed) { "Edited 1 line" } else { "Not allowed" }) } }) }
                Plan "completed" "completed"
                Chunk "Done."
                Answer $m.id @{ stopReason = $(if ($cancelled) { "cancelled" } else { "end_turn" }) }
            } elseif ($Script -eq "permission") {
                $cancelled = $false; $promptId = $m.id
                Send @{ jsonrpc = "2.0"; id = "perm-1"; method = "session/request_permission"; params = @{ sessionId = $session; toolCall = @{ toolCallId = "call-1"; title = "Edit README.md"; kind = "edit" }; options = @(@{ optionId = "allow"; name = "Allow once"; kind = "allow_once" }, @{ optionId = "reject"; name = "Reject"; kind = "reject_once" }) } }
            } else {
                [Console]::Error.WriteLine("starting the turn")
                [Console]::Error.WriteLine("fatal: the fake agent was told to die")
                exit 1
            }
        }
        default { if ($null -ne $m.id) { Send @{ jsonrpc = "2.0"; id = $m.id; error = @{ code = -32601; message = "Method not found" } } } }
    }
}
