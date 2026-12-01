<#
.SYNOPSIS
  Publishes AgentDock (launcher/gateway + WinUI app) to the fixed per-user install folder
  %LOCALAPPDATA%\Programs\AgentDock and adds a Start menu entry for the app.

.DESCRIPTION
  The install path never changes, so workspace .lnk files (AgentDock.exe launch --id <id>) keep working across
  reinstalls. Data lives in ~/.agent-dock and is never touched by install/uninstall.
#>
[CmdletBinding()]
param(
  [string] $Configuration = 'Release',
  [string] $Destination = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\AgentDock')
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot

# A running gateway or app locks files in the install folder.
$launcher = Join-Path $Destination 'AgentDock.exe'
if (Test-Path $launcher) { & $launcher stop | Out-Null; Start-Sleep -Milliseconds 800 }
Get-Process -Name 'AgentDock', 'AgentDock.App' -ErrorAction SilentlyContinue |
  Where-Object { $_.Path -and $_.Path.StartsWith($Destination, [StringComparison]::OrdinalIgnoreCase) } |
  Stop-Process -Force -ErrorAction SilentlyContinue

$staging = Join-Path ([IO.Path]::GetTempPath()) ("agentdock-publish-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
try {
  foreach ($proj in 'src\AgentDock\AgentDock.csproj', 'src\AgentDock.App\AgentDock.App.csproj') {
    Write-Host "publishing $proj"
    dotnet publish (Join-Path $repo $proj) -c $Configuration -r win-x64 --self-contained true -p:Platform=x64 -o $staging --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "publish failed: $proj" }
  }
  New-Item -ItemType Directory -Force $Destination | Out-Null
  robocopy $staging $Destination /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
  if ($LASTEXITCODE -ge 8) { throw "copy to $Destination failed ($LASTEXITCODE)" }
}
finally {
  Remove-Item -Recurse -Force $staging -ErrorAction SilentlyContinue
}

# Start menu entry for the app itself (workspace shortcuts are created by the app).
$programs = [Environment]::GetFolderPath('Programs')
$lnk = Join-Path $programs 'AgentDock.lnk'
$shell = New-Object -ComObject WScript.Shell
$s = $shell.CreateShortcut($lnk)
$s.TargetPath = Join-Path $Destination 'AgentDock.App.exe'
$s.WorkingDirectory = $Destination
$s.IconLocation = (Join-Path $Destination 'AgentDock.App.exe') + ',0'
$s.Description = 'AgentDock — Claude Desktop 3P workspaces'
$s.Save()

Write-Host "installed to $Destination"

# robocopy leaves 1 in $LASTEXITCODE on success
exit 0
