# A stand-in for a launched peer, used by run-tests.ps1. It prints what Codex or the Antigravity
# CLI would print, but its "reply" is a file prepared by the test, so a whole discussion can be
# run in seconds, costs nothing, and comes out the same every time.
#
# It is started in the scenario folder (the thread's project folder). The reply for a step is
# <name>.<step>.md in that folder, where <step> is proposal, round1, round2, ..., ratify1, ...,
# with ".followup" added when the bridge asks for the closing blocks again. No such file means
# the peer fails, the way a tool with an expired sign-in does. A first line "#delay N" makes it
# take N seconds. Every call is noted in calls.<name>.log.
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
if ((Split-Path $promptFile -Leaf) -like '*.followup.*') { $step += '.followup' }

# One log per peer: two peers run at the same moment, and two appends to one file collide.
Add-Content -Path (Join-Path (Get-Location) "calls.$Name.log") -Value "$Name $step session=$Session"

$prepared = Join-Path (Get-Location) "$Name.$step.md"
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
else {
    $half = [int]($text.Length / 2)
    Emit @{ event = 'init'; conversation_id = "fake-$Name"; init = @{} }
    Emit @{ event = 'step_update'; step_update = @{ step_type = 'tool'; state = 'ACTIVE'; tool_name = 'read_file'; tool_info = @{ name = 'read_file'; parameters = @{ Path = $promptFile } } } }
    Emit @{ event = 'step_update'; step_update = @{ step_type = 'agent_response'; state = 'ACTIVE'; text_delta = $text.Substring(0, $half) } }
    Emit @{ event = 'step_update'; step_update = @{ step_type = 'agent_response'; state = 'DONE'; text_delta = $text.Substring($half) } }
    Emit @{ event = 'result'; result = @{ conversation_id = "fake-$Name"; status = 'SUCCESS'; response = $text; usage = @{ input_tokens = 100; output_tokens = 50 } } }
}
