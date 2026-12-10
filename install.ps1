<#
.SYNOPSIS
    Install claude-bridge's proposal discussion on this machine.

.DESCRIPTION
      1. Program    build src\ with the .NET 10 SDK into <BridgeHome>\bin
      2. Home       create the bridge's database when it is missing
      3. Registry   write <BridgeHome>\agents.json from config\agents.template.json, once.
                    It is never overwritten: it is where you correct paths and flags by hand.
      4. Skill      link skills\proposal-review into Claude's skills folder, so the skill is
                    always the one in this repository
      5. Optional   -Check sends each peer a real request and a write attempt that must be refused,
                    at the effort the registry sets

    It installs none of the other tools and signs in to nothing. It reports whether Codex and the
    Antigravity CLI are where the registry expects them, and leaves installing them and signing
    in to you. It does not change Claude's settings or permissions.

    Safe to re-run, which is also how you upgrade after pulling a newer version.

.PARAMETER Owner
    Your name, as the peers should use it ("owner points go to <name>"). Needed the first time,
    when agents.json is written. Ignored afterwards.

.PARAMETER BridgeHome
    Where the program, the registry, the database and the discussion threads live.
    Default: %USERPROFILE%\.claude\bridge.

.PARAMETER Check
    After installing, check each peer with a real request. Each must already be signed in.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\install.ps1 -Owner Alex -Check
#>
param(
    [string]$Owner = '',
    [string]$BridgeHome = (Join-Path $env:USERPROFILE '.claude\bridge'),
    [switch]$Check
)
$ErrorActionPreference = 'Stop'
$repo = $PSScriptRoot
$exe = Join-Path $BridgeHome 'bin\claude-bridge.exe'
$registry = Join-Path $BridgeHome 'agents.json'

if (-not (Test-Path $registry) -and -not $Owner) {
    throw 'This is a first install, so pass your name: install.ps1 -Owner <name>'
}

# ---- 1. Program
Write-Host '1. Program'
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue) -or -not ((& dotnet --list-sdks) -match '^10\.')) {
    throw 'The .NET 10 SDK is needed to build the program. Get it from https://dotnet.microsoft.com/download/dotnet/10.0 and run this again.'
}
& dotnet publish (Join-Path $repo 'src') -c Release -o (Join-Path $BridgeHome 'bin') --nologo -v q
if ($LASTEXITCODE -ne 0) {
    throw "The build failed. If the message above says claude-bridge.exe is in use, something is running it from $BridgeHome\bin: wait for any running discussion to finish, close any watcher window, and run this again."
}
Write-Host "   built into $BridgeHome\bin"

# ---- 2. Home
Write-Host '2. Home'
& $exe init --home $BridgeHome | ForEach-Object { "   $_" }
Copy-Item (Join-Path $repo 'config\neon-readonly.json') $BridgeHome -Force

# ---- 3. Registry
Write-Host '3. Registry'
if (Test-Path $registry) {
    Write-Host "   $registry kept as it is"
}
else {
    $text = [IO.File]::ReadAllText((Join-Path $repo 'config\agents.template.json'))
    $text = $text.Replace('"owner": "OWNER"', '"owner": ' + (ConvertTo-Json $Owner))
    [IO.File]::WriteAllText($registry, $text, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "   wrote $registry"
}
$listing = & $exe peers --home $BridgeHome
$listing | ForEach-Object { "   $_" }
if ($listing -match 'NOT FOUND') {
    Write-Host ''
    Write-Host '   A program marked NOT FOUND is not installed, or is installed somewhere else.' -ForegroundColor Yellow
    foreach ($tool in 'codex.exe', 'agy.exe', 'claude.exe') {
        $found = Get-Command $tool -ErrorAction SilentlyContinue
        if ($found) { Write-Host "   $tool is on your PATH at $($found.Source). Put that path in the peer's ""exe"" in agents.json." -ForegroundColor Yellow }
    }
    Write-Host '   Codex CLI: https://developers.openai.com/codex/cli    Antigravity CLI: https://antigravity.google/' -ForegroundColor Yellow
    Write-Host '   Install and sign in to them yourself, then run this again with -Check.' -ForegroundColor Yellow
}

# ---- 4. Skill
Write-Host '4. Skill'
$skills = Join-Path $env:USERPROFILE '.claude\skills'
$link = Join-Path $skills 'proposal-review'
$target = Join-Path $repo 'skills\proposal-review'
New-Item -ItemType Directory -Force $skills | Out-Null
$existing = Get-Item $link -ErrorAction SilentlyContinue
if ($existing -and $existing.LinkType -eq 'Junction' -and $existing.Target -contains $target) {
    Write-Host "   $link already points at this repository"
}
elseif ($existing) {
    Write-Warning "$link exists and is not a link to this repository. It was left alone; remove it and run this again to link the skill."
}
else {
    New-Item -ItemType Junction -Path $link -Target $target | Out-Null
    Write-Host "   linked $link -> $target"
}

# ---- 5. Check
if ($Check) {
    # At the effort the registry sets, because that is the launch a discussion will make. A check
    # at another effort can pass while the real one fails.
    Write-Host '5. Check (a real request to each peer, at the effort set in the registry; this can take a few minutes)'
    & $exe peers --check --home $BridgeHome | ForEach-Object { "   $_" }
    if ($LASTEXITCODE -ne 0) {
        Write-Host ''
        Write-Host '   A peer failed its check. The line above says why, in the tool''s own words. An expired sign-in is the usual reason: sign in to that tool again and re-run with -Check.' -ForegroundColor Yellow
        exit 1
    }
}

Write-Host ''
Write-Host 'Installed. In Claude Code, ask for a proposal to be discussed with the other models, or type /proposal-review.'
