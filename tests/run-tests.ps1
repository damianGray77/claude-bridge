# Runs whole discussions through the real program against stand-in peers (fake-peer.ps1), and
# checks what the bridge decided. Nothing here calls a model, so it costs nothing and gives the
# same answer every time. Each test builds its own home folder under the temp folder; the real
# one is never touched.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-tests.ps1
#
# Exit code: the number of failed checks.
param([string]$Exe = (Join-Path $PSScriptRoot '..\src\bin\Debug\net10.0\claude-bridge.exe'))

[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$utf8 = New-Object System.Text.UTF8Encoding($false)
$root = Join-Path ([IO.Path]::GetTempPath()) ('claude-bridge-tests-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$bridgeHome = Join-Path $root 'home'
New-Item -ItemType Directory -Force $bridgeHome | Out-Null
$failures = 0

# Runs one bridge command against the test home. Returns everything it printed; $exit holds its exit code.
function Bridge {
    $out = (& $Exe @args --home $bridgeHome 2>&1 | ForEach-Object { "$_" }) -join "`n"
    $script:exit = $LASTEXITCODE
    $out
}

function Check([string]$what, [bool]$ok, [string]$shown = '') {
    if ($ok) { Write-Host "  pass  $what" }
    else {
        Write-Host "  FAIL  $what" -ForegroundColor Red
        if ($shown) { Write-Host $shown -ForegroundColor DarkGray }
        $script:failures++
    }
}

function Scenario([string]$folder, [string]$title) {
    $dir = Join-Path $root $folder
    New-Item -ItemType Directory -Force $dir | Out-Null
    Write-Host "`n$title"
    $dir
}

function Put([string]$dir, [string]$file, [string]$text) {
    $path = Join-Path $dir $file
    [IO.File]::WriteAllText($path, $text, $utf8)
    $path
}

# A post: prose, then the two closing blocks.
function Post([string]$prose, [string[]]$points = @(), [string[]]$votes = @()) {
    $fence = '```'
    "$prose`n`n${fence}points`n" + ($points -join "`n") + "`n$fence`n${fence}votes`n" + ($votes -join "`n") + "`n$fence`n"
}

function Ratify([string]$verdict, [string]$mismatches = 'none') {
    $fence = '```'
    "I compared the text with the points.`n`n${fence}ratify`nverdict: $verdict`nmismatches: $mismatches`n$fence`n"
}

function ThreadId([string]$openOutput) { [regex]::Match($openOutput, 'Thread (\d+) opened').Groups[1].Value }

# A path inside a thread's folder (the record the peers are pointed at) or its live folder.
function InThread([string]$t, [string]$rest) { Join-Path $bridgeHome "threads\$t\$rest" }
function InLive([string]$t, [string]$rest) { Join-Path $bridgeHome "live\$t\$rest" }

# ---------------------------------------------------------------- set-up

Bridge init | Out-Null
Copy-Item (Join-Path $PSScriptRoot 'fake-peer.ps1') $bridgeHome
$peer = @'
    { "name": "NAME", "letter": "LETTER", "model": "stand-in", "account": "none", "format": "FORMAT",
      "exe": "powershell.exe", "effort": "low", "timeoutMinutes": 1,
      "firstArgs": ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "{home}\\fake-peer.ps1", "-Format", "FORMAT", "-Name", "NAME", "-ReplyFile", "{replyFile}", "-Prompt", "{prompt}"],
      "resumeArgs": ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "{home}\\fake-peer.ps1", "-Format", "FORMAT", "-Name", "NAME", "-ReplyFile", "{replyFile}", "-Session", "{sessionId}", "-Prompt", "{prompt}"] }
'@
$astra = $peer.Replace('NAME', 'astra').Replace('LETTER', 'A').Replace('FORMAT', 'codex-json')
$neon = $peer.Replace('NAME', 'neon').Replace('LETTER', 'N').Replace('FORMAT', 'agy-stream-json')
Put $bridgeHome 'agents.json' "{ `"owner`": `"Damian`", `"sessionPeer`": { `"name`": `"claude`", `"letter`": `"C`" }, `"peers`": [`n$astra,`n$neon`n] }" | Out-Null

# ---------------------------------------------------------------- 1. agreement

$d = Scenario 'agreement' '1. Review of one draft, everyone agrees: consensus in two rounds, then the final text is confirmed'
$draft = Put $d 'draft.md' "# Draft`n`nKeep settings in a file."
$brain = Put $d 'brainstorm.md' "# Conversation`n`n## Damian`n`nWhere should settings live?"
Put $d 'astra.round1.md' (Post 'The draft is mostly right — two things.' @('A-1 [fact]: The settings file is read once at start; checked in app.cs line 10', 'A-2 [judgment]: Validate the file against a schema')) | Out-Null
Put $d 'neon.round1.md' (Post 'One addition and one question.' @('N-1 [judgment]: Document the settings in the README', 'N-2 [owner]: Should this ship before the audit?')) | Out-Null
Put $d 'astra.round2.md' (Post 'Agreed.' @() @('N-1: accept - the README is where people look first')) | Out-Null
Put $d 'neon.round2.md' (Post 'Agreed.' @() @('A-1: accept - I read app.cs line 10 and it matches', 'A-2: accept - a schema catches typing mistakes')) | Out-Null
Put $d 'astra.ratify1.md' (Ratify 'matches') | Out-Null
Put $d 'neon.ratify1.md' (Ratify 'matches') | Out-Null

$out = Bridge open --title 'Agreement' --draft $draft --project $d
Check 'open is refused when it is not told how the thread starts' ($exit -eq 1 -and $out.Contains('Say how the thread starts')) $out
$out = Bridge open --title 'Agreement' --draft $draft --brainstorm $brain --single-draft --project $d
Check 'open is refused when it is told both ways' ($exit -eq 1 -and $out.Contains('Say how the thread starts')) $out
$out = Bridge open --title 'Agreement' --draft $draft --single-draft --project $d
$t = ThreadId $out
Check 'open says the draft is the session peer''s round 1 position' $out.Contains('The draft is your position in round 1') $out
Check 'a single-draft thread keeps the draft in the thread folder' (Test-Path (InThread $t 'draft.md'))
$rules = Bridge rules --thread $t
Check 'the rules give the abstain vote, the evidence rule and the duplicate rule' ($rules.Contains('vote accept, reject or abstain') -and $rules.Contains('must be raised as a fact point of its own') -and $rules.Contains('the one whose id comes first stays')) $rules
Check 'the rules say how open facts and last-round points are reported, and what the starting text is for' ($rules.Contains('reported as disputed') -and $rules.Contains('reported as partly checked') -and $rules.Contains('reported as not reviewed') -and $rules.Contains('its order and its explanations only')) $rules
$out = Bridge start-round --thread $t --post $draft
Check 'a post from the session peer is refused in round 1' ($exit -eq 1 -and $out.Contains('does not post in round 1')) $out
Bridge start-round --thread $t | Out-Null
$out = Bridge wait --thread $t
Check 'round 1 is counted and the discussion continues' ($out.Contains('Round 1 of at most 4 is counted') -and $out.Contains('A-1 [fact]')) $out
Check 'the reply keeps its dash (UTF-8 end to end)' $out.Contains('mostly right — two things') $out
$out = Bridge start-round --thread $t
Check 'round 2 is refused without the session peer''s post' ($exit -eq 1 -and $out.Contains('--post is required')) $out
$bad = Put $d 'claude.bad.md' (Post 'I agree with most of it.' @() @('A-1: accept - checked', 'A-2: accept'))
$out = Bridge start-round --thread $t --post $bad
Check 'a post missing a vote and a reason is refused, saying what is missing' ($exit -eq 1 -and $out.Contains('There is no vote on N-1') -and $out.Contains('A-2: the vote has no reason')) $out
$good = Put $d 'claude.round2.md' (Post 'I agree with all three.' @() @('A-1: accept - I read app.cs line 10', 'A-2: accept - cheap to add', 'N-1: accept - yes', 'N-2: accept - I would ship after the audit'))
Bridge start-round --thread $t --post $good | Out-Null
$out = Bridge wait --thread $t
Check 'the outcome is consensus after round 2, ended because every point was settled' $out.Contains('The discussion is over after round 2 (every point was settled). Outcome: consensus.') $out
$status = Bridge status --thread $t
Check 'a fact that every other peer checked and accepted is verified' ($status -match '(?s)Verified facts.*A-1 \[fact\].*Claude: accept - I read app.cs line 10.*Neon: accept') $status
Check 'the owner point is listed for the owner, with a recommendation' ($status -match '(?s)For Damian to decide.*N-2 \[owner\].*Claude: accept - I would ship after the audit') $status
$final = Put $d 'final.md' "# Final`n`nSettings in a file, with a schema, documented."
Bridge submit-final --thread $t --final $final | Out-Null
$out = Bridge wait --thread $t
Check 'both peers confirm the final text' $out.Contains('Every peer confirmed that final proposal 1 says what was agreed') $out
$prompt = Get-Content (InThread $t 'ratify\1\astra.prompt.md') -Raw
Check 'the check of a single draft holds the text to the draft and the points, and is a check of fidelity' ($prompt.Contains('the text should be the draft') -and $prompt.Contains('check of fidelity, not of whether you agree')) $prompt
$out = Bridge close --thread $t --summary $final
Check 'the thread closes with its outcome and how it ended' $out.Contains('The thread is closed. Outcome: consensus (every point was settled).') $out
$calls = Get-Content (Join-Path $d 'calls.*.log')
Check 'round 1 starts new conversations and round 2 resumes them' (($calls -contains 'astra round1 session=') -and ($calls -contains 'astra round2 session=fake-astra') -and ($calls -contains 'neon round2 session=fake-neon')) ($calls -join "`n")
$out = Bridge watch --thread $t --no-follow
Check 'the watcher shows the whole dialogue' ($out.Contains('================ round 2 ================') -and $out.Contains('Claude, round 2') -and $out.Contains('Accepted by every peer') -and $out.Contains('The thread is closed.')) $out
Check 'the event feed is in the live folder, not the thread folder' ((Test-Path (InLive $t 'events.jsonl')) -and -not (Test-Path (InThread $t 'events.jsonl')))
Check 'a finished round''s posts are in the thread folder, the session peer''s included' ((Test-Path (InThread $t 'rounds\2\claude.post.md')) -and (Test-Path (InThread $t 'rounds\2\astra.post.md')) -and -not (Test-Path (InLive $t 'rounds\2')))

# ---------------------------------------------------------------- 2. lasting disagreement

$d = Scenario 'disagreement' '2. Independent start, lasting disagreement: majority, disputed and unverified facts, replaced and withdrawn points'
$draft = Put $d 'draft.md' "# Claude's proposal`n`nKeep settings in a file."
$brain = Put $d 'brainstorm.md' "# Conversation`n`n## Damian`n`nWhere should settings live?"
Put $d 'astra.proposal.md' "# Astra's proposal`n`nA file." | Out-Null
Put $d 'neon.proposal.md' "# Neon's proposal`n`nA database table." | Out-Null
Put $d 'astra.round1.md' (Post 'Comparing the three.' @('A-1 [fact]: The settings file is read once at start; checked in app.cs line 10', 'A-2 [judgment]: Store settings in a file', 'A-3 [judgment]: Add a web dashboard', 'A-4 [fact]: The loader keeps the file for an hour; checked in loader.cs line 22')) | Out-Null
Put $d 'neon.round1.md' "My view, and I forgot the votes block.`n`n``````points`nN-1 [judgment]: Use a database table for settings`n```````n" | Out-Null
Put $d 'neon.round1.followup.md' "``````points`nN-1 [judgment]: Use a database table for settings`n```````n``````votes`n```````n" | Out-Null
Put $d 'astra.round2.md' (Post 'Round 2.' @() @('C-1: accept - it is the most complete', 'N-1: accept - a table is queryable', 'A-3: withdraw')) | Out-Null
Put $d 'neon.round2.md' (Post 'Round 2.' @() @('C-1: reject - mine covers migration and it does not', 'A-1: accept - I read line 10', 'A-2: accept - simple', 'A-3: accept - useful', 'A-4: abstain - I cannot open loader.cs')) | Out-Null
Put $d 'astra.round3.md' (Post 'Round 3.' @() @('C-1: accept - still the most complete', 'N-1: accept - a table is queryable', 'C-2: accept - a checked file is better than a table')) | Out-Null
Put $d 'neon.round3.md' (Post 'Round 3.' @() @('C-1: reject - migration is still missing', 'A-1: accept - I read line 10', 'C-2: accept - I can live with a checked file', 'A-4: abstain - I cannot open loader.cs')) | Out-Null
Put $d 'astra.round4.md' (Post 'Round 4.' @() @('C-1: accept - still the most complete')) | Out-Null
Put $d 'neon.round4.md' (Post 'Round 4.' @() @('C-1: reject - migration is still missing', 'A-1: accept - I read line 10', 'A-4: abstain - I cannot open loader.cs')) | Out-Null
Put $d 'astra.ratify1.md' (Ratify 'mismatch' 'C-2 was accepted but section 2 still describes a table') | Out-Null
Put $d 'neon.ratify1.md' (Ratify 'matches') | Out-Null
Put $d 'astra.ratify2.md' (Ratify 'matches') | Out-Null
Put $d 'neon.ratify2.md' (Ratify 'matches') | Out-Null

$out = Bridge open --title 'Disagreement' --draft $draft --brainstorm $brain --project $d --max-rounds 6
$t = ThreadId $out
Check 'a thread with a brainstorm starts by collecting proposals' $out.Contains('run start-round to collect the other peers'' proposals') $out
Check 'an independent start puts no draft where the other peers read' ((Test-Path (InThread $t 'brainstorm.md')) -and -not (Test-Path (InThread $t 'draft.md')) -and -not (Test-Path (InThread $t 'proposals')))
Bridge start-round --thread $t | Out-Null
$out = Bridge wait --thread $t
Check 'the proposals come back and the session peer is asked for a round 1 post' ($out.Contains('A database table.') -and $out.Contains("write Claude's post for round 1")) $out
$prompt = Get-Content (InThread $t 'proposals\astra.prompt.md') -Raw
Check 'the proposal prompt points at the brainstorm and not at the draft' ($prompt.Contains('brainstorm.md') -and -not $prompt.Contains('draft.md')) $prompt
$mine = InThread $t 'proposals\claude.post.md'
Check 'the session peer''s proposal is put with the others once all of them are in' ((Test-Path $mine) -and (Get-Content $mine -Raw).Contains('Keep settings in a file.') -and (Test-Path (InThread $t 'proposals\neon.post.md')))
$p = Put $d 'claude.round1.md' (Post 'Comparing the three.' @('C-1 [judgment]: Use Claude''s proposal as the starting text'))
Bridge start-round --thread $t --post $p | Out-Null
$out = Bridge wait --thread $t
Check 'a peer that left out a block is asked again, and its point is counted once' (($out -split 'N-1 \[judgment\] Use a database table').Count -eq 2 -and $out.Contains('Round 1 of at most 6 is counted')) $out
$prompt = Get-Content (InThread $t 'rounds\1\astra.prompt.md') -Raw
Check 'the round 1 prompt names every peer''s proposal and says the starting text gives order and explanations only' ($prompt.Contains($mine) -and $prompt.Contains('its order and its explanations, and nothing more') -and $prompt.Contains('will contain only what accepted points say')) $prompt
$p = Put $d 'claude.round2.md' (Post 'Round 2.' @('C-2 [judgment]: Keep settings in a file with a schema check (replaces N-1)') @('A-1: reject - line 10 is inside the request handler, so it is read on every call', 'A-2: accept - simple', 'A-3: reject - out of scope', 'N-1: reject - a table cannot be corrected by hand', 'A-4: abstain - loader.cs is not in the folder I can read'))
Bridge start-round --thread $t --post $p | Out-Null
Bridge wait --thread $t | Out-Null
$p = Put $d 'claude.round3.md' (Post 'Round 3.' @() @('A-1: reject - line 10 is inside the request handler', 'N-1: reject - a table cannot be corrected by hand', 'A-4: abstain - loader.cs is not in the folder I can read'))
Bridge start-round --thread $t --post $p | Out-Null
$out = Bridge wait --thread $t
Check 'round 3 moved (first votes on C-2), so the discussion continues' $out.Contains('Round 3 of at most 6 is counted and the discussion continues') $out
$p = Put $d 'claude.round4.md' (Post 'Round 4.' @() @('A-1: reject - line 10 is inside the request handler', 'A-4: abstain - loader.cs is not in the folder I can read'))
Bridge start-round --thread $t --post $p | Out-Null
$out = Bridge wait --thread $t
Check 'nothing moved in round 4, so it ends there, two rounds before the limit, and says so' $out.Contains('The discussion is over after round 4 (nothing moved in that round). Outcome: unresolved.') $out
$status = Bridge status --thread $t
Check 'A-2 and C-2 are accepted by every peer' ($status -match '(?s)Accepted by every peer.*A-2 \[judgment\].*C-2 \[judgment\].*Accepted by majority') $status
Check 'C-1 is accepted by majority and the dissent is kept' ($status -match '(?s)Accepted by majority\s+C-1 \[judgment\].*Neon: reject - migration is still missing') $status
Check 'a fact with a reject standing is disputed, not decided by majority' ($status -match '(?s)Disputed facts.*A-1 \[fact\].*Claude: reject.*Neon: accept') $status
Check 'a fact that no other peer could check is unverified' ($status -match '(?s)Unverified facts.*A-4 \[fact\].*Claude: abstain.*Neon: abstain - I cannot open loader.cs') $status
Check 'N-1 is retired by the accepted point that replaces it' ($status -match '(?s)Replaced by a later point\s+N-1') $status
Check 'A-3 is withdrawn by its author' ($status -match '(?s)Withdrawn by its author\s+A-3') $status
$final = Put $d 'final.md' '# Final'
Bridge submit-final --thread $t --final $final | Out-Null
$out = Bridge wait --thread $t
Check 'a reported mismatch sends the text back for correction' ($out.Contains('reported mismatches') -and $out.Contains('Corrections used: 0 of 2') -and $out.Contains('section 2 still describes a table')) $out
$prompt = Get-Content (InThread $t 'ratify\1\astra.prompt.md') -Raw
Check 'the check after an independent start gives no proposal standing: every commitment needs an accepted point or the owner' ($prompt.Contains('supplies the order and the explanations only') -and $prompt.Contains('must rest on an accepted point or on something Damian asked for') -and $prompt.Contains('A commitment that rests on neither is a mismatch')) $prompt
Check 'the check asks for dissent, challenged points and conflicts between accepted points to be shown' ($prompt.Contains('must appear with the dissenting peer''s reason') -and $prompt.Contains('A point marked CHALLENGED') -and $prompt.Contains('present them as an unresolved conflict')) $prompt
Bridge submit-final --thread $t --final $final | Out-Null
$out = Bridge wait --thread $t
Check 'the corrected text is confirmed' $out.Contains('Every peer confirmed that final proposal 2 says what was agreed') $out
Check 'each submitted final is kept' ((Test-Path (InThread $t 'final-1.md')) -and (Test-Path (InThread $t 'final-2.md')))
Bridge close --thread $t --summary $final | Out-Null

# ---------------------------------------------------------------- 3. a peer fails

$d = Scenario 'failure' '3. A peer fails: nothing is counted or published, and a retry runs only that peer'
$draft = Put $d 'draft.md' '# Draft'
Put $d 'neon.round1.md' (Post 'Fine.' @('N-1 [judgment]: Ship it')) | Out-Null
$t = ThreadId (Bridge open --title 'Failure' --draft $draft --single-draft --project $d)
Bridge start-round --thread $t | Out-Null
$out = Bridge wait --thread $t
Check 'the failure is reported in the tool''s own words and nothing is counted' ($out.Contains('Round 1 is incomplete (Astra failed: fake peer: sign-in expired') -and $out.Contains('No points have been raised yet')) $out
Check 'the peer that did answer is not published while the round is incomplete' ((Test-Path (InLive $t 'rounds\1\neon.raw.jsonl')) -and -not (Test-Path (InThread $t 'rounds\1\neon.post.md')))
$out = Bridge start-round --thread $t
Check 'a new round is refused while one is incomplete' ($exit -eq 1 -and $out.Contains('Round 1 is incomplete')) $out
Put $d 'astra.round1.md' (Post 'Fine.' @('A-1 [judgment]: Add a changelog')) | Out-Null
Bridge start-round --thread $t --retry | Out-Null
$out = Bridge wait --thread $t
Check 'after the retry the round is counted with both peers'' points' ($out.Contains('Round 1 of at most 4 is counted') -and $out.Contains('A-1 [judgment]') -and $out.Contains('N-1 [judgment]')) $out
Check 'and both posts are then published together' ((Test-Path (InThread $t 'rounds\1\neon.post.md')) -and (Test-Path (InThread $t 'rounds\1\astra.post.md')) -and (Test-Path (InThread $t 'rounds\1\neon.raw.jsonl')))
$calls = Get-Content (Join-Path $d 'calls.*.log')
Check 'the peer that had already answered was not run again' (@($calls | Where-Object { $_ -like 'neon round1*' }).Count -eq 1) ($calls -join "`n")
Bridge stop --thread $t | Out-Null

# ---------------------------------------------------------------- 4. waiting, stopping, a dead runner

$d = Scenario 'slow' '4. A slow peer: wait times out, stop ends the thread, a dead runner is noticed'
$draft = Put $d 'draft.md' '# Draft'
Put $d 'astra.round1.md' ("#delay 30`n" + (Post 'Slow.')) | Out-Null
Put $d 'neon.round1.md' (Post 'Fast.') | Out-Null
$t = ThreadId (Bridge open --title 'Slow' --draft $draft --single-draft --project $d)
$started = Get-Date
Bridge start-round --thread $t | Out-Null
Check 'start-round returns at once and does not wait for the peers' (((Get-Date) - $started).TotalSeconds -lt 10)
$out = Bridge wait --thread $t --timeout 4
Check 'wait gives up at its time limit and says who is still working' ($exit -eq 2 -and $out.Contains('Still working on round 1: Astra')) $out
$out = Bridge stop --thread $t
$status = Bridge status --thread $t
Check 'stop ends the thread with the outcome stopped' ($status.Contains('The thread is closed. Outcome: stopped.')) $status

$t = ThreadId (Bridge open --title 'Dead runner' --draft $draft --single-draft --project $d)
Bridge start-round --thread $t | Out-Null
Start-Sleep -Seconds 2
Get-CimInstance Win32_Process -Filter "Name = 'claude-bridge.exe'" |
    Where-Object { $_.CommandLine -like '*run-round*' -and $_.CommandLine -like "*$bridgeHome*" } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
$out = Bridge wait --thread $t
Check 'a runner that died is noticed, and its posts are marked failed' ($out.Contains('Round 1 is incomplete') -and $out.Contains('The round runner stopped before this peer finished')) $out
Bridge stop --thread $t | Out-Null

# ---------------------------------------------------------------- 5. the round limit

$d = Scenario 'limit' '5. Ends at the round limit: abstain, a partly checked fact, a challenged point, a point not reviewed, an unratified final'
$draft = Put $d 'draft.md' "# Claude's proposal`n`nShip it plainly."
$brain = Put $d 'brainstorm.md' "# Conversation`n`n## Damian`n`nHow should this ship?"
Put $d 'astra.proposal.md' ("#delay 12`n# Astra's proposal`n`nBehind a flag.") | Out-Null
Put $d 'neon.proposal.md' "# Neon's proposal`n`nWith a guide." | Out-Null
Put $d 'astra.round1.md' (Post 'Three points.' @('A-1 [fact]: The build takes 40 seconds; checked by running build.cmd twice', 'A-2 [judgment]: Ship behind a flag', 'A-3 [fact]: The cache is never cleared')) | Out-Null
Put $d 'astra.round1.followup.md' (Post '' @('A-1 [fact]: The build takes 40 seconds; checked by running build.cmd twice', 'A-2 [judgment]: Ship behind a flag')) | Out-Null
Put $d 'neon.round1.md' (Post 'One point.' @('N-1 [judgment]: Write a migration guide')) | Out-Null
Put $d 'astra.round2.md' (Post 'Round 2.' @() @('C-1: accept - it is the clearest of the three', 'N-1: accept - people will need it')) | Out-Null
Put $d 'neon.round2.md' (Post 'Round 2.' @() @('C-1: accept - fine by me', 'A-1: accept - I ran build.cmd and it took 41 seconds', 'A-2: reject - a flag adds a path nobody tests')) | Out-Null
Put $d 'astra.round3.md' (Post 'Round 3.') | Out-Null
Put $d 'neon.round3.md' (Post 'Round 3.' @() @('A-1: accept - 41 seconds again', 'A-2: reject - a flag adds a path nobody tests')) | Out-Null
foreach ($n in 1..3) {
    Put $d "astra.ratify$n.md" (Ratify 'mismatch' 'N-1 is not flagged as challenged') | Out-Null
    Put $d "neon.ratify$n.md" (Ratify 'matches') | Out-Null
}

$t = ThreadId (Bridge open --title 'Limit' --draft $draft --brainstorm $brain --project $d --max-rounds 3)
Bridge start-round --thread $t | Out-Null
# Neon answers at once and Astra takes twelve seconds. Look at the thread folder in between.
$read = ''
foreach ($try in 1..40) {
    $read = Bridge read --thread $t --proposals
    if ($read.Contains('With a guide.')) { break }
    Start-Sleep -Milliseconds 250
}
$published = @(Get-ChildItem (InThread $t 'proposals') -Filter '*.post.md')
Check 'while a step is running, no peer''s text for it is in the thread folder' ($read.Contains('With a guide.') -and $read.Contains('(still working)') -and $published.Count -eq 0 -and (Test-Path (InLive $t 'proposals\neon.raw.jsonl'))) ($read + "`n" + ($published -join "`n"))
Bridge wait --thread $t | Out-Null
$published = @(Get-ChildItem (InThread $t 'proposals') -Filter '*.post.md' | ForEach-Object { $_.Name })
Check 'when the step is complete, every peer''s text is put there at once' (($published -join ' ') -eq 'astra.post.md claude.post.md neon.post.md' -and -not (Test-Path (InLive $t 'proposals'))) ($published -join ' ')

$bad = Put $d 'claude.bad1.md' (Post 'Round 1.' @('C-1 [judgment]: Use Neon''s proposal as the starting text', 'C-2 [fact]: The installer needs admin rights'))
$out = Bridge start-round --thread $t --post $bad
Check 'a fact point that does not say what was checked is refused' ($exit -eq 1 -and $out.Contains('C-2: a fact point must say what you checked and where')) $out
$p = Put $d 'claude.round1.md' (Post 'Round 1.' @('C-1 [judgment]: Use Neon''s proposal as the starting text'))
Bridge start-round --thread $t --post $p | Out-Null
$out = Bridge wait --thread $t
$followup = InThread $t 'rounds\1\astra.followup.prompt.md'
Check 'a launched peer is asked again for a fact point with no check, and the point is not counted without one' ((Test-Path $followup) -and (Get-Content $followup -Raw).Contains('A-3: a fact point must say what you checked and where') -and -not $out.Contains('A-3 [fact] The cache') -and $out.Contains('A-1 [fact] The build')) $out

$bad = Put $d 'claude.bad2.md' (Post 'Round 2.' @() @('C-1: reject - I changed my mind', 'A-1: abstain - I cannot run build.cmd from this session', 'A-2: accept - a flag is cheap', 'N-1: accept - people will need it'))
$out = Bridge start-round --thread $t --post $bad
Check 'a peer cannot vote against its own point; it withdraws it' ($exit -eq 1 -and $out.Contains('C-1 is your own point. To drop it, vote withdraw.')) $out
$bad = Put $d 'claude.bad3.md' (Post 'Round 2.' @() @('A-1: abstain', 'A-2: accept - a flag is cheap', 'N-1: accept - people will need it'))
$out = Bridge start-round --thread $t --post $bad
Check 'an abstain needs its reason like any other vote' ($exit -eq 1 -and $out.Contains('A-1: the vote has no reason') -and $out.Contains('an abstain must say why you cannot check it')) $out
$p = Put $d 'claude.round2.md' (Post 'Round 2.' @() @('A-1: abstain - I cannot run build.cmd from this session', 'A-2: accept - a flag is cheap', 'N-1: accept - people will need it'))
Bridge start-round --thread $t --post $p | Out-Null
$out = Bridge wait --thread $t
Check 'round 2 is counted and the discussion continues' $out.Contains('Round 2 of at most 3 is counted and the discussion continues') $out
$status = Bridge status --thread $t
Check 'an abstain is not an accept: the fact stays open, and is not verified' ($status -match '(?s)^.*\nOpen\n\s+A-1 \[fact\].*Claude: abstain - I cannot run build.cmd.*Neon: accept' -and -not $status.Contains('Verified facts')) $status

$p = Put $d 'claude.round3.md' (Post 'Round 3.' @('C-2 [judgment]: Put the migration notes in the changelog instead of a separate guide (replaces N-1)') @('A-1: abstain - I still cannot run build.cmd', 'A-2: accept - a flag is cheap'))
Bridge start-round --thread $t --post $p | Out-Null
$out = Bridge wait --thread $t
Check 'the round limit ends it while positions are still moving, and says so' $out.Contains('The discussion is over after round 3 (the round limit was reached with positions still moving). Outcome: majority.') $out
$status = Bridge status --thread $t
Check 'a fact one peer checked and another could not is partly checked, with both positions shown' ($status -match '(?s)Partly checked facts.*A-1 \[fact\].*Claude: abstain - I still cannot run build.cmd.*Neon: accept - 41 seconds again') $status
Check 'a point raised in the last round is reported as not reviewed, and does not make the outcome unresolved' ($status -match '(?s)Raised in the last round, not reviewed.*C-2 \[judgment\]' -and $status.Contains('Outcome: majority.')) $status
Check 'an accepted point with an unsettled replacement is flagged as challenged, and still stands' ($status -match '(?s)Accepted by every peer.*N-1 \[judgment\][^\n]*\n\s+CHALLENGED by C-2, which is not settled' -and -not $status.Contains('Replaced by a later point')) $status
Check 'the majority counts all the peers, so one accept and the author carry A-2' ($status -match '(?s)Accepted by majority\s+A-2 \[judgment\].*Neon: reject - a flag adds a path nobody tests') $status

$final = Put $d 'final.md' '# Final'
foreach ($n in 1..3) {
    Bridge submit-final --thread $t --final $final | Out-Null
    $out = Bridge wait --thread $t
}
Check 'when the corrections are used up, the final proposal is marked unratified' ($out.Contains('Final proposal 3 is UNRATIFIED') -and $out.Contains('Pass them to Damian as they stand') -and $out.Contains('Outcome: majority (the round limit was reached with positions still moving).')) $out
$out = Bridge submit-final --thread $t --final $final
Check 'no fourth version is taken' ($exit -eq 1 -and $out.Contains('UNRATIFIED')) $out
$out = Bridge close --thread $t --summary $final
Check 'the closed thread still says it is unratified' $out.Contains('The thread is closed. Outcome: majority (the round limit was reached with positions still moving). Final proposal 3 is unratified.') $out

# ---------------------------------------------------------------- 6. a launched Claude Code peer, and a peer turned off

$d = Scenario 'claude' '6. A launched Claude Code peer apart from the session, and a peer turned off'
# The bridge is normally run from inside a Claude Code session. These stand for that session's
# variables, which a launched Claude Code must not receive.
$env:CLAUDE_BRIDGE_TEST_SESSION = 'the session that runs the tests'
$env:ANTHROPIC_BRIDGE_TEST = 'the session that runs the tests'
$fable = $peer.Replace('NAME', 'fable').Replace('LETTER', 'F').Replace('FORMAT', 'claude-stream-json').Replace('"effort": "low",', '"effort": "low", "clearEnv": ["CLAUDE", "ANTHROPIC"],')
$lumen = $peer.Replace('NAME', 'lumen').Replace('LETTER', 'L').Replace('FORMAT', 'claude-stream-json').Replace('"effort": "low",', '"effort": "low", "enabled": false, "disabledReason": "the plan does not include it",')
$registry = "{ `"owner`": `"Damian`", `"sessionPeer`": { `"name`": `"SESSION`", `"letter`": `"C`" }, `"peers`": [`n$astra,`n$neon,`n$fable,`n$lumen`n] }"

Put $bridgeHome 'agents.json' $registry.Replace('SESSION', 'fable') | Out-Null
$out = Bridge peers
Check 'a session peer with the name of a launched peer is refused' ($exit -eq 1 -and $out.Contains('two peers share a name')) $out
Put $bridgeHome 'agents.json' $registry.Replace('SESSION', 'claude') | Out-Null
$out = Bridge peers
Check 'peers lists a peer that is turned off, and why' ($exit -eq 0 -and $out.Contains('lumen (L)') -and $out.Contains('TURNED OFF: the plan does not include it')) $out

$draft = Put $d 'draft.md' '# Draft'
$out = Bridge open --title 'Off by name' --draft $draft --single-draft --project $d --peers lumen
Check 'a peer that is turned off cannot be asked for by name' ($exit -eq 1 -and $out.Contains('Lumen is turned off') -and $out.Contains('the plan does not include it')) $out
$out = Bridge open --title 'Default peers' --draft $draft --single-draft --project $d
Check 'by default every peer that is turned on takes part, and the one turned off does not' ($out.Contains('Peers: Claude (this session), Astra, Neon, Fable') -and -not $out.Contains('Lumen')) $out
Bridge stop --thread (ThreadId $out) | Out-Null

Put $d 'fable.round1.md' (Post 'Short and clear.' @('F-1 [judgment]: Keep the draft to one page')) | Out-Null
Put $d 'fable.round2.md' (Post 'Nothing to add.') | Out-Null
$t = ThreadId (Bridge open --title 'Claude Code peer' --draft $draft --single-draft --project $d --peers fable)
Bridge start-round --thread $t | Out-Null
$out = Bridge wait --thread $t
Check 'the Claude Code peer''s reply is read and counted, so it did not receive the session''s variables' ($out.Contains('Round 1 of at most 4 is counted') -and $out.Contains('F-1 [judgment] Keep the draft to one page')) $out
Check 'its tool output is kept like any launched peer''s' (Test-Path (InThread $t 'rounds\1\fable.raw.jsonl'))
$p = Put $d 'claude.round2.md' (Post 'Agreed.' @() @('F-1: accept - one page is enough'))
Bridge start-round --thread $t --post $p | Out-Null
$out = Bridge wait --thread $t
Check 'round 2 settles the point' $out.Contains('The discussion is over after round 2 (every point was settled). Outcome: consensus.') $out
$calls = Get-Content (Join-Path $d 'calls.fable.log')
Check 'round 1 starts its conversation and round 2 resumes it by the id it reported' (($calls -contains 'fable round1 session=') -and ($calls -contains 'fable round2 session=fake-fable')) ($calls -join "`n")
Bridge stop --thread $t | Out-Null

$d2 = Scenario 'claude-unavailable' '6b. A Claude Code peer whose model the plan does not include'
$draft2 = Put $d2 'draft.md' '# Draft'
$t = ThreadId (Bridge open --title 'Not on the plan' --draft $draft2 --single-draft --project $d2 --peers fable)
Bridge start-round --thread $t | Out-Null
$out = Bridge wait --thread $t
Check 'the tool''s own reason is reported and nothing is counted' ($out.Contains('Round 1 is incomplete (Fable failed: Stand-in requires usage credits.') -and $out.Contains('No points have been raised yet')) $out
Bridge stop --thread $t | Out-Null
Remove-Item env:CLAUDE_BRIDGE_TEST_SESSION, env:ANTHROPIC_BRIDGE_TEST

# ---------------------------------------------------------------- 7. read grants

$d = Scenario 'grants' '7. Read grants: what is refused, a step held for access, a rerun with the grant, a release'
$files = Join-Path $root 'grant-files'   # outside the project folder, which the peers read anyway
$grantable = Join-Path $files 'grantable'
$standing = Join-Path $files 'standing'
$outside = Join-Path $files 'outside'
foreach ($dir in 'data', 'data2', 'data3', 'private', 'neon-no') { New-Item -ItemType Directory -Force (Join-Path $grantable $dir) | Out-Null }
New-Item -ItemType Directory -Force $standing, $outside | Out-Null
Put $grantable 'data\results.csv' "id,value`n1,2" | Out-Null
Put $grantable 'data\.env' 'KEY=1' | Out-Null
Put $grantable 'data2\x.txt' 'x' | Out-Null
Put $grantable 'data3\y.txt' 'y' | Out-Null
Put $outside 'notes.txt' 'outside' | Out-Null
New-Item -ItemType Junction -Path (Join-Path $grantable 'escape') -Target $outside | Out-Null
$j = { param($p) $p.Replace('\', '\\') }

# The stand-in's arguments after its own are a launch's folders and settings file. Every one of
# its own is given by name, so that PowerShell does not bind one of those to an unnamed parameter.
$named = '"-ReplyFile", "{replyFile}", "-Session", "{sessionId}", "-Prompt", "{prompt}"'
$fableG = $peer.Replace('NAME', 'fable').Replace('LETTER', 'F').Replace('FORMAT', 'claude-stream-json').Replace('"effort": "low",', ('"effort": "low", "clearEnv": ["CLAUDE", "ANTHROPIC"], "standing": ["' + (& $j $standing) + '"],')).Replace('"-ReplyFile", "{replyFile}", "-Prompt", "{prompt}"', $named).Replace('"-Prompt", "{prompt}"', '"-Prompt", "{prompt}", "--add-dir", "{readDir}", "{grants}", "--settings", "{settings}"')
$neonG = $neon.Replace('"effort": "low",', ('"effort": "low", "settings": { "permissions": { "deny": ["write_file(*)", "command(*)"] } }, "deny": ["' + (& $j (Join-Path $grantable 'neon-no')) + '"],')).Replace('"-ReplyFile", "{replyFile}", "-Prompt", "{prompt}"', $named).Replace('"-Prompt", "{prompt}"', '"-Prompt", "{prompt}", "--settings", "{settings}"')
$access = '"access": { "grantable": ["' + (& $j $grantable) + '"], "secrets": [".env", "*.pem", "' + (& $j (Join-Path $grantable 'private')) + '"] }'
$registry = "{ `"owner`": `"Damian`", `"sessionPeer`": { `"name`": `"claude`", `"letter`": `"C`" }, $access, `"peers`": [`n$astra,`n$neonG,`n$fableG`n] }"

Put $bridgeHome 'agents.json' $registry.Replace('"{grants}", "--settings"', '"--settings", "{grants}"') | Out-Null
$out = Bridge peers
Check '{grants} outside the value list of --add-dir is refused' ($exit -eq 1 -and $out.Contains('{grants} must come in the value list of --add-dir')) $out
Put $bridgeHome 'agents.json' $registry | Out-Null
$out = Bridge peers
Check 'peers says who takes grants and who reads every folder' ($exit -eq 0 -and $out.Contains('reads: every folder') -and $out.Contains("and what it is granted from $grantable")) $out

$draft = Put $d 'draft.md' '# Draft'
$out = Bridge open --title 'Refused at open' --draft $draft --single-draft --project $d --grant $outside
Check 'open with a grant outside the grantable folders is refused, and opens nothing' ($exit -eq 1 -and $out.Contains('Nothing was granted') -and -not $out.Contains('opened')) $out
$out = Bridge open --title 'Grants' --draft $draft --single-draft --project $d --grant (Join-Path $grantable 'data\results.csv')
$t = ThreadId $out
Check 'open --grant grants the folder that holds a file, to the peer that takes grants only' ($out.Contains("Fable is given folders, so it may read the folder that holds it, $grantable\data") -and $out.Contains('Astra and Neon read every folder already') -and $out.Contains("Read grants in this thread: Fable: $grantable\data.")) $out

foreach ($case in @(
        @($outside, 'outside the folders that can be granted', 'a folder outside the grantable folders'),
        @((Join-Path $grantable '..\outside'), 'outside the folders that can be granted', 'a .. path that leads outside'),
        @((Join-Path $grantable 'escape'), 'outside the folders that can be granted', 'a junction that leads outside'),
        @((Join-Path $grantable 'data\.env'), 'matches ".env" on the secrets list', 'a file whose name is on the secrets list'),
        @((Join-Path $grantable 'private'), 'which is on the secrets list', 'a folder whose path is on the secrets list'),
        @((Join-Path $grantable 'nothing'), 'there is no such file or folder', 'a path that does not exist'))) {
    $out = Bridge grant --thread $t --path $case[0]
    Check "grant refuses $($case[2])" ($exit -eq 1 -and $out.Contains('Nothing was granted') -and $out.Contains($case[1])) $out
}
$out = Bridge grant --thread $t --path (Join-Path $grantable 'data') --peer fable
Check 'a folder granted already is said to be readable, and recorded once' ($out.Contains("Fable can read $grantable\data already") -and ($out -split [regex]::Escape("$grantable\data")).Count -eq 3) $out
$out = Bridge grant --thread $t --path $grantable --peer astra
Check 'a grant to a peer that reads every folder changes nothing, and says so' ($exit -eq 0 -and $out.Contains('Astra reads every folder already') -and -not $out.Contains('Granted:')) $out
$status = Bridge status --thread $t
Check 'status shows each peer''s read access, standing and granted' ($status.Contains("Fable: the thread's folders, $standing (standing), $grantable\data (granted") -and $status.Contains('Astra: every folder')) $status

$fence = '```'
Put $d 'astra.round1.md' (Post 'Fine.' @('A-1 [judgment]: Ship it')) | Out-Null
Put $d 'neon.round1.md' ((Post 'The big file would not open.' @('N-1 [judgment]: Add a guide')) + "${fence}access`n$grantable\data3\huge.jsonl`n$fence`n") | Out-Null
Put $d 'fable.round1.md' ((Post 'I could not read x.txt, so I abstain on the data for now.' @('F-1 [judgment]: Keep the draft short')) + "${fence}access`n$grantable\data2\x.txt - the input I need`n$fence`n") | Out-Null
Put $d 'fable.round1.rerun.md' ((Post 'Having read x.txt, I add one point.' @('F-1 [judgment]: Keep the draft short', 'F-2 [fact]: x.txt holds one line; checked by reading data2\x.txt')) + "${fence}access`n$grantable\data2\x.txt`n$fence`n") | Out-Null
Bridge start-round --thread $t | Out-Null
$out = Bridge wait --thread $t
Check 'a step in which a peer asks for access it can be granted is held back, uncounted' ($out.Contains('Round 1 is complete but held back') -and $out.Contains("run grant --thread $t --path ""$grantable\data2"" --peer fable") -and $out.Contains("--rerun fable")) $out
Check 'a request from a peer that reads every folder is explained, not offered as a grant' $out.Contains("Neon asked to read $grantable\data3\huge.jsonl: Neon reads every folder already") $out
Check 'nothing in a held step is released into the thread folder' (-not (Test-Path (InThread $t 'rounds\1\astra.post.md')) -and (Bridge status --thread $t).Contains('No points have been raised yet'))
$out = Bridge start-round --thread $t
Check 'a held step does not go on without --rerun or --release' ($exit -eq 1 -and $out.Contains('held back')) $out
$out = Bridge grant --thread $t --path (Join-Path $grantable 'data2') --peer fable
Check 'after the grant, the held step says it is granted' ($out.Contains("Fable asked to read $grantable\data2\x.txt: granted.") -and $out.Contains('--rerun fable')) $out
Bridge start-round --thread $t --rerun fable | Out-Null
$out = Bridge wait --thread $t
Check 'the rerun replaces that peer''s post, and the round is then counted with everyone''s points' ($out.Contains('Round 1 of at most 4 is counted') -and $out.Contains('F-2 [fact]') -and $out.Contains('A-1 [judgment]') -and $out.Contains('N-1 [judgment]')) $out
Check 'the replaced post is kept in the record, and the round is released together' ((Test-Path (InThread $t 'rounds\1\fable.before-rerun.post.md')) -and (Test-Path (InThread $t 'rounds\1\astra.post.md')) -and (Get-Content (InThread $t 'rounds\1\fable.post.md') -Raw).Contains('Having read x.txt'))
$calls = Get-Content (Join-Path $d 'calls.fable.log')
Check 'the rerun resumes the peer''s own conversation, and the others are not run again' (($calls -contains 'fable round1.rerun session=fake-fable') -and @(Get-Content (Join-Path $d 'calls.astra.log') | Where-Object { $_ -like 'astra round1*' }).Count -eq 1) ($calls -join "`n")
$rerunPrompt = Get-Content (InThread $t 'rounds\1\fable.rerun.prompt.md') -Raw
Check 'the rerun prompt names the new access and the unchanged instructions' ($rerunPrompt.Contains("- $grantable\data2") -and $rerunPrompt.Contains('was not released to the other peers') -and $rerunPrompt.Contains((InThread $t 'rounds\1\fable.prompt.md'))) $rerunPrompt
$args1 = @(Get-Content (Join-Path $d 'args.fable.log'))
Check 'the first launch gets the standing folder and the grant at open, and not the later grant' ($args1[0].Contains("|$standing|$grantable\data|--settings|") -and -not $args1[0].Contains('data2')) ($args1 -join "`n")
Check 'the rerun gets the later grant too' ($args1[1].StartsWith('round1.rerun|') -and $args1[1].Contains("|$standing|$grantable\data|$grantable\data2|--settings|")) ($args1 -join "`n")
$settings = Get-Content (InThread $t 'rounds\1\fable.rerun.settings.json') -Raw
Check 'Fable''s settings refuse the secret names on its drive and the secret paths' ($settings.Contains('Read(//' + $d.Substring(0, 1).ToLower() + '/**/.env)') -and $settings.Contains('Read(//' + $d.Substring(0, 1).ToLower() + ($grantable.Substring(2) -replace '\\', '/') + '/private/**)')) $settings
$settings = Get-Content (InThread $t 'rounds\1\neon.settings.json') -Raw
Check 'Neon''s settings keep its own rules and add its deny list and the secret paths, but no name patterns' ($settings.Contains('write_file(*)') -and $settings.Contains((& $j "read_file($grantable\neon-no)")) -and $settings.Contains((& $j "read_file($grantable\private)")) -and -not $settings.Contains('.env')) $settings
$rules = Bridge rules --thread $t
Check 'the rules tell a peer to name what it could not read in an access block' ($rules.Contains('Name it in an access block') -and $rules.Contains("${fence}access")) $rules

Put $d 'astra.round2.md' (Post 'Agreed.' @() @('F-1: accept - short is good', 'F-2: accept - I read it', 'N-1: accept - a guide helps')) | Out-Null
Put $d 'neon.round2.md' (Post 'Agreed.' @() @('A-1: accept - fine', 'F-1: accept - short is good', 'F-2: accept - I read it')) | Out-Null
Put $d 'fable.round2.md' ((Post 'Agreed.' @() @('A-1: accept - fine', 'N-1: accept - a guide helps')) + "${fence}access`n$grantable\data3`n$fence`n") | Out-Null
$p = Put $d 'claude.round2.md' (Post 'Agreed.' @() @('A-1: accept - fine', 'F-1: accept - short', 'F-2: accept - one line', 'N-1: accept - yes'))
$out = Bridge start-round --thread $t --rerun fable
Check '--rerun is refused when nothing is held' ($exit -eq 1 -and $out.Contains('Nothing is held back')) $out
Bridge start-round --thread $t --post $p | Out-Null
$out = Bridge wait --thread $t
Check 'a new request holds the next round too' $out.Contains('Round 2 is complete but held back') $out
$out = Bridge start-round --thread $t --release
Check '--release counts the held round as it stands, and keeps the request on view' ($out.Contains('Released: round 2') -and $out.Contains('The discussion is over after round 2') -and $out.Contains("can be granted for later steps: grant --thread $t --path ""$grantable\data3""")) $out
Check 'the released round is in the thread folder' (Test-Path (InThread $t 'rounds\2\fable.post.md'))
Bridge stop --thread $t | Out-Null

# ---------------------------------------------------------------- done

Write-Host ''
if ($failures -eq 0) { Write-Host "All checks passed. (Test files: $root)" }
else { Write-Host "$failures check(s) failed. Test files are in $root" -ForegroundColor Red }
exit $failures
