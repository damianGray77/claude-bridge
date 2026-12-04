# Opens a new PowerShell window that shows a discussion as it happens.
#
#   watch.ps1 -Thread 3     that thread
#   watch.ps1               the latest thread
#
# The window stays open after the thread closes so the dialogue can be read back. It only reads.
param([string]$Thread = '')

$bridgeHome = if ($env:CLAUDE_BRIDGE_HOME) { $env:CLAUDE_BRIDGE_HOME } else { Join-Path $env:USERPROFILE '.claude\bridge' }
$exe = Join-Path $bridgeHome 'bin\claude-bridge.exe'
if (-not (Test-Path $exe)) {
    [Console]::Error.WriteLine("claude-bridge is not installed at $exe. Run install.ps1 from the claude-bridge repository.")
    exit 1
}
$command = "`$host.UI.RawUI.WindowTitle = 'claude-bridge'; & '$exe' watch"
if ($Thread) { $command += " --thread $Thread" }
Start-Process powershell -ArgumentList '-NoExit', '-NoProfile', '-Command', $command
