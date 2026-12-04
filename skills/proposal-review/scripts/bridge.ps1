# Runs one claude-bridge command and passes its output and exit code straight through.
#
#   bridge.ps1 status --thread 3
#   bridge.ps1 start-round --thread 3 --post C:\path\to\my-post.md
#
# Text you wrote (a post, a final proposal, a summary) always goes in a file whose path you pass.
# It is never typed on the command line: ordinary prose breaks quoting, and every different
# command line would need its own approval.
#
# The program is looked for in the bridge's home folder, %USERPROFILE%\.claude\bridge, or in
# CLAUDE_BRIDGE_HOME when that is set.

$bridgeHome = if ($env:CLAUDE_BRIDGE_HOME) { $env:CLAUDE_BRIDGE_HOME } else { Join-Path $env:USERPROFILE '.claude\bridge' }
$exe = Join-Path $bridgeHome 'bin\claude-bridge.exe'
if (-not (Test-Path $exe)) {
    [Console]::Error.WriteLine("claude-bridge is not installed at $exe. Run install.ps1 from the claude-bridge repository.")
    exit 1
}
& $exe @args
exit $LASTEXITCODE
