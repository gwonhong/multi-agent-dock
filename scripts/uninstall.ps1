<#
.SYNOPSIS
  Removes the AgentDock program files and its Start menu entry.
  ~/.agent-dock (DB, workspaces, icons) and workspace shortcuts are kept, so a reinstall continues where it left off.
#>
[CmdletBinding()]
param(
  [string] $Destination = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\AgentDock')
)
$ErrorActionPreference = 'Stop'
$launcher = Join-Path $Destination 'AgentDock.exe'
if (Test-Path $launcher) { & $launcher stop | Out-Null; Start-Sleep -Milliseconds 800 }
Get-Process -Name 'AgentDock', 'AgentDock.App' -ErrorAction SilentlyContinue |
  Where-Object { $_.Path -and $_.Path.StartsWith($Destination, [StringComparison]::OrdinalIgnoreCase) } |
  Stop-Process -Force -ErrorAction SilentlyContinue

if (Test-Path $Destination) { Remove-Item -Recurse -Force $Destination }
$lnk = Join-Path ([Environment]::GetFolderPath('Programs')) 'AgentDock.lnk'
if (Test-Path $lnk) { Remove-Item -Force $lnk }
Remove-Item -Recurse -Force 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\AgentDock' -ErrorAction SilentlyContinue
Write-Host "removed $Destination (data in ~/.agent-dock kept)"
