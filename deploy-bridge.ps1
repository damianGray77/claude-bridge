# deploy-bridge.ps1 — rebuild claude-bridge after the stdin-payload fix.
#
# RUN THIS FROM A NORMAL POWERSHELL WINDOW, *after* you have:
#   1. Quit Claude Desktop      (releases the two --peer chat processes)
#   2. Closed ALL Claude Code   (releases the --peer code processes, incl. the one that fixed this)
# The running .exe is file-locked while those apps are open, so the build can't
# overwrite it until they're gone.

$ErrorActionPreference = 'Stop'
$proj = 'C:\Projects\claude-bridge'
$exe  = Join-Path $proj 'bin\Release\net7.0\claude-bridge.exe'

# 1. Kill any leftover bridge processes (orphans that outlived their parent app).
$live = Get-Process claude-bridge -ErrorAction SilentlyContinue
if ($live) {
    Write-Host "Stopping $($live.Count) leftover claude-bridge process(es): $($live.Id -join ', ')"
    $live | Stop-Process -Force
    Start-Sleep -Milliseconds 500   # let the OS release the file handles
}

# 2. Rebuild Release in place (overwrites the locked-no-more exe).
Write-Host "Building Release..."
dotnet build $proj -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw "build failed (exit $LASTEXITCODE)" }

# 3. Confirm the binary was refreshed.
$info = Get-Item $exe
Write-Host ""
Write-Host "Deployed : $($info.FullName)"
Write-Host "Built at : $($info.LastWriteTime)"
Write-Host ""
Write-Host "Done. Reopen Claude Desktop + Claude Code, then have 'chat' resend the spec document."
