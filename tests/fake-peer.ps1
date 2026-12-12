# A stand-in for a launched peer, used by run-tests.ps1. It prints what Codex, the Antigravity CLI
# or Claude Code would print, but its "reply" is a file prepared by the test, so a whole discussion can be
# run in seconds, costs nothing, and comes out the same every time.
#
# It is started in the scenario folder (the thread's project folder). The reply for a step is
# <name>.<step>.md in that folder, where <step> is proposal, round1, round2, ..., ratify1, ...,
# with ".rerun" added when its turn is run again after a grant, and ".followup" when the bridge
# asks for the closing blocks again. No such file means the peer fails, the way a tool with an
# expired sign-in does. A first line "#delay N" makes it take N seconds. Every call is noted in
# calls.<name>.log. Arguments after its own (a launch's folders and settings file, as a real
# tool is given them) are noted in args.<name>.log, one call per line, separated by |.
param(
    [string]$Format,
    [string]$Name,
    [string]$ReplyFile = '',
    [string]$Session = '',
    [string]$Prompt
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)

function Emit($event) { [Console]::Out.WriteLine(($event | ConvertTo-Json -Compress -Depth 6)) }

if ($Prompt -notmatch 'Read the file (.+?) and follow') {
    [Console]::Error.WriteLine('fake peer: the prompt names no file')
    exit 1
}
$promptFile = $Matches[1]
$stepDir = Split-Path $promptFile -Parent
$stepName = Split-Path $stepDir -Leaf                        # proposals, a round number, or a final number
$above = Split-Path (Split-Path $stepDir -Parent) -Leaf      # rounds or ratify
$step = if ($stepName -eq 'proposals') { 'proposal' } elseif ($above -eq 'ratify') { "ratify$stepName" } else { "round$stepName" }
if ((Split-Path $promptFile -Leaf) -like '*.rerun.*') { $step += '.rerun' }
if ((Split-Path $promptFile -Leaf) -like '*.followup.*') { $step += '.followup' }

# One log per peer: two peers run at the same moment, and two appends to one file collide.
Add-Content -Path (Join-Path (Get-Location) "calls.$Name.log") -Value "$Name $step session=$Session"
if ($args.Count -gt 0) { Add-Content -Path (Join-Path (Get-Location) "args.$Name.log") -Value "$step|$($args -join '|')" }

$prepared = Join-Path (Get-Location) "$Name.$step.md"
if ($Format -eq 'claude-stream-json') {
    # A launched Claude Code must not see the variables of the session that started the bridge.
    $inherited = @(Get-ChildItem env: | Where-Object { $_.Name -like 'CLAUDE*' -or $_.Name -like 'ANTHROPIC*' } | ForEach-Object { $_.Name })
    if ($inherited.Count -gt 0) {
        [Console]::Error.WriteLine("fake peer: inherited the session's variables: $($inherited -join ', ')")
        exit 1
    }
    # The real tool reports a model the plan does not cover with an error result line and exit code 1.
    if (-not (Test-Path $prepared)) {
        Emit @{ type = 'system'; subtype = 'init'; session_id = "fake-$Name"; model = 'stand-in' }
        Emit @{ type = 'result'; subtype = 'success'; is_error = $true; result = 'Stand-in requires usage credits.'; session_id = "fake-$Name" }
        exit 1
    }
}
if (-not (Test-Path $prepared)) {
    [Console]::Error.WriteLine("fake peer: sign-in expired (there is no $Name.$step.md)")
    exit 1
}
$text = [IO.File]::ReadAllText($prepared, [Text.Encoding]::UTF8)
if ($text -match '^#delay (\d+)\r?\n') {
    Start-Sleep -Seconds ([int]$Matches[1])
    $text = $text.Substring($Matches[0].Length)
}

if ($Format -eq 'codex-json') {
    Emit @{ type = 'thread.started'; thread_id = "fake-$Name" }
    Emit @{ type = 'item.completed'; item = @{ type = 'error'; message = 'clamping SessionEnd hook timeout to 3s' } }
    Emit @{ type = 'item.started'; item = @{ type = 'command_execution'; command = "Get-Content $promptFile" } }
    Emit @{ type = 'item.completed'; item = @{ type = 'agent_message'; text = $text } }
    Emit @{ type = 'turn.completed'; usage = @{ input_tokens = 100; output_tokens = 50 } }
    [IO.File]::WriteAllText($ReplyFile, $text, (New-Object System.Text.UTF8Encoding($false)))
}
elseif ($Format -eq 'claude-stream-json') {
    # A resumed conversation keeps its id; a new one gets a fresh id, as the real tool does.
    $id = if ($Session) { $Session } else { "fake-$Name" }
    Emit @{ type = 'system'; subtype = 'init'; session_id = $id; model = 'stand-in' }
    Emit @{ type = 'assistant'; message = @{ content = @(@{ type = 'tool_use'; name = 'Read'; input = @{ file_path = $promptFile } }) } }
    Emit @{ type = 'user'; message = @{ content = @(@{ type = 'tool_result'; is_error = $false; content = 'the prompt' }) } }
    Emit @{ type = 'assistant'; message = @{ content = @(@{ type = 'text'; text = $text }) } }
    Emit @{ type = 'result'; subtype = 'success'; is_error = $false; result = $text; session_id = $id; usage = @{ input_tokens = 10; cache_read_input_tokens = 90; cache_creation_input_tokens = 0; output_tokens = 50 } }
}
else {
    $half = [int]($text.Length / 2)
    Emit @{ event = 'init'; conversation_id = "fake-$Name"; init = @{} }
    Emit @{ event = 'step_update'; step_update = @{ step_type = 'tool'; state = 'ACTIVE'; tool_name = 'read_file'; tool_info = @{ name = 'read_file'; parameters = @{ Path = $promptFile } } } }
    Emit @{ event = 'step_update'; step_update = @{ step_type = 'agent_response'; state = 'ACTIVE'; text_delta = $text.Substring(0, $half) } }
    Emit @{ event = 'step_update'; step_update = @{ step_type = 'agent_response'; state = 'DONE'; text_delta = $text.Substring($half) } }
    Emit @{ event = 'result'; result = @{ conversation_id = "fake-$Name"; status = 'SUCCESS'; response = $text; usage = @{ input_tokens = 100; output_tokens = 50 } } }
}
