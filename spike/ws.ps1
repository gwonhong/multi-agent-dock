<#
.SYNOPSIS
  Phase 0 spike: create (or refresh) an isolated 3P Claude Desktop workspace and launch it.

.DESCRIPTION
  - LOCALAPPDATA is redirected to <ws>\local  -> Desktop uses <ws>\local\Claude-3p (3P userData + configLibrary)
  - <ws>\local\Microsoft is a junction to the real %LOCALAPPDATA%\Microsoft (keeps the app execution alias visible)
  - The workspace is registered in the mock gateway config (token + haiku/sonnet/opus routes)
  - Optional .claude isolation (CLAUDE_CONFIG_DIR) with plugins/skills shared through junctions (+ plugin env var)
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory)] [string] $Name,
  [string] $Root = (Join-Path $env:TEMP 'agentdock-spike\workspaces'),
  [Parameter(Mandatory)] [string] $GatewayConfig,
  [string] $HaikuUpstream = "mock-$($Name.ToLower())-haiku",
  [string] $SonnetUpstream = "mock-$($Name.ToLower())-sonnet",
  [string] $OpusUpstream = "mock-$($Name.ToLower())-opus",
  [switch] $Sonnet1M,
  [switch] $IsolateClaude,
  [switch] $SharePlugins,
  [switch] $ShareSkills,
  [switch] $ShareProjects,          # isolated .claude but shared transcripts/memory (~/.claude/projects)
  [string] $SessionGroup,           # folder shared by workspaces that should list each other's Code sessions
  [hashtable] $ExtraEnv = @{},
  [string[]] $EgressHosts = @('127.0.0.1', 'localhost'),   # allowed forms: *, localhost, host[:port], *.host[:port]
  [switch] $Launch
)
$ErrorActionPreference = 'Stop'

function Get-RealLocalAppData {
  # Never trust an inherited override: resolve from the user profile shell folder.
  [Environment]::GetFolderPath('LocalApplicationData')
}

function Write-JsonFile([string] $Path, $Object) {
  New-Item -ItemType Directory -Force (Split-Path $Path) | Out-Null
  $Object | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $Path -Encoding utf8NoBOM
}

function Read-JsonFile([string] $Path) {
  if (Test-Path -LiteralPath $Path) { Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -AsHashtable } else { @{} }
}

function Set-Junction([string] $Link, [string] $Target) {
  New-Item -ItemType Directory -Force $Target | Out-Null
  if (Test-Path -LiteralPath $Link) {
    $item = Get-Item -LiteralPath $Link -Force
    if ($item.LinkType -eq 'Junction' -and ($item.Target -contains $Target -or "$($item.Target)" -eq $Target)) { return }
    if ($item.LinkType) { $item.Delete() } else { throw "Refusing to replace real directory with junction: $Link" }
  }
  New-Item -ItemType Junction -Path $Link -Target $Target | Out-Null
}

$realLocal = Get-RealLocalAppData
$id = $Name.ToLower()
$ws = Join-Path $Root $Name
$local = Join-Path $ws 'local'
$threeP = Join-Path $local 'Claude-3p'
$lib = Join-Path $threeP 'configLibrary'
New-Item -ItemType Directory -Force $lib, (Join-Path $ws 'logs') | Out-Null

# 1) Keep the app execution alias reachable under the redirected LOCALAPPDATA.
Set-Junction (Join-Path $local 'Microsoft') (Join-Path $realLocal 'Microsoft')

# 1b) Cowork VM bundle. cowork-svc resolves it itself as %USERPROFILE%\AppData\Local\Claude-3p\vm_bundles
#     (it only takes the folder *name* from the app) and refuses a junction there, so the real folder
#     holds the bundle and every workspace links to it.
$sharedVm = Join-Path $realLocal 'Claude-3p\vm_bundles'
$wsVm = Join-Path $threeP 'vm_bundles'
$sharedVmItem = Get-Item -LiteralPath $sharedVm -Force -ErrorAction SilentlyContinue
if ($sharedVmItem -and $sharedVmItem.LinkType) { throw "$sharedVm must be a real folder (cowork-svc refuses junctions)" }
$wsVmItem = Get-Item -LiteralPath $wsVm -Force -ErrorAction SilentlyContinue
if ($wsVmItem -and -not $wsVmItem.LinkType -and -not $sharedVmItem) {
  New-Item -ItemType Directory -Force (Split-Path $sharedVm) | Out-Null
  Move-Item -LiteralPath $wsVm -Destination $sharedVm          # first workspace donates its download
}
New-Item -ItemType Directory -Force $sharedVm | Out-Null
Set-Junction $wsVm $sharedVm

# 1c) Code-session list sharing: the list lives in <userData>\claude-code-sessions\<ant-did>\<org>\,
#     so group members need the same ant-did and the same folder.
if ($SessionGroup) {
  New-Item -ItemType Directory -Force (Join-Path $SessionGroup 'claude-code-sessions') | Out-Null
  $groupDid = Join-Path $SessionGroup 'ant-did'
  $wsDid = Join-Path $threeP 'ant-did'
  if (-not (Test-Path $groupDid)) {
    if (Test-Path $wsDid) { Copy-Item $wsDid $groupDid }
    else { [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([guid]::NewGuid().ToString())) | Set-Content $groupDid -NoNewline }
  }
  Copy-Item $groupDid $wsDid -Force
  $wsSessions = Join-Path $threeP 'claude-code-sessions'
  $item = Get-Item -LiteralPath $wsSessions -Force -ErrorAction SilentlyContinue
  if ($item -and -not $item.LinkType) {
    # keep the workspace's own earlier sessions: move them into the group, then link
    Get-ChildItem -LiteralPath $wsSessions -Force | ForEach-Object {
      $dest = Join-Path $SessionGroup "claude-code-sessions\$($_.Name)"
      if (Test-Path $dest) { Copy-Item $_.FullName (Split-Path $dest) -Recurse -Force } else { Move-Item $_.FullName $dest }
    }
    Remove-Item -LiteralPath $wsSessions -Recurse -Force
  }
  Set-Junction $wsSessions (Join-Path $SessionGroup 'claude-code-sessions')
}

# 2) Workspace token (spike only: plain file; the real app keeps it in DPAPI storage).
$tokenFile = Join-Path $ws 'token.txt'
if (-not (Test-Path $tokenFile)) { 'ws-' + [guid]::NewGuid().ToString('N') | Set-Content $tokenFile -NoNewline }
$token = (Get-Content $tokenFile -Raw).Trim()

# 3) Routes (client alias -> upstream) and gateway registration.
$routes = [ordered]@{
  'claude-haiku-5-5'  = @{ tier = 'haiku';  upstream = $HaikuUpstream;  label = "Haiku -> $HaikuUpstream" }
  'claude-sonnet-5-5' = @{ tier = 'sonnet'; upstream = $SonnetUpstream; label = "Sonnet -> $SonnetUpstream"; supports1m = [bool]$Sonnet1M }
  'claude-opus-5-5'   = @{ tier = 'opus';   upstream = $OpusUpstream;   label = "Opus -> $OpusUpstream" }
}
$gw = Read-JsonFile $GatewayConfig
if (-not $gw.port) { $gw.port = 15731 }
if (-not $gw.workspaces) { $gw.workspaces = @{} }
$gw.workspaces[$id] = @{ token = $token; routes = $routes }
Write-JsonFile $GatewayConfig $gw
$baseUrl = "http://127.0.0.1:$($gw.port)/ws/$id"

# 4) Desktop 3P configuration (rewritten on every launch: the workspace is the source of truth).
$cfgPath = Join-Path $threeP 'claude_desktop_config.json'
$cfg = Read-JsonFile $cfgPath
$cfg.deploymentMode = '3p'
Write-JsonFile $cfgPath $cfg

$profileId = '00000000-0000-4000-8000-0000ad0c0001'
Write-JsonFile (Join-Path $lib '_meta.json') @{ appliedId = $profileId; entries = @(@{ id = $profileId; name = 'AgentDock' }) }
$models = foreach ($k in $routes.Keys) {
  $r = $routes[$k]; $m = [ordered]@{ name = $k; labelOverride = $r.label }
  if ($r.supports1m) { $m.supports1m = $true }
  $m
}
Write-JsonFile (Join-Path $lib "$profileId.json") ([ordered]@{
  inferenceProvider            = 'gateway'
  inferenceGatewayBaseUrl      = $baseUrl
  inferenceGatewayApiKey       = $token
  inferenceGatewayAuthScheme   = 'bearer'
  disableDeploymentModeChooser = $true
  inferenceModels              = @($models)
  # Cowork VM egress is filtered by this allow-list; the gateway lives on the host loopback.
  coworkEgressAllowedHosts     = @($EgressHosts)
})

# 5) Process environment.
$envVars = [ordered]@{ LOCALAPPDATA = $local }
if ($IsolateClaude) {
  $userClaude = Join-Path $env:USERPROFILE '.claude'
  $cc = Join-Path $ws 'Data\.claude'
  New-Item -ItemType Directory -Force $cc | Out-Null
  $envVars.CLAUDE_CONFIG_DIR = $cc
  if ($SharePlugins) {
    Set-Junction (Join-Path $cc 'plugins') (Join-Path $userClaude 'plugins')   # Desktop plugin UI reads <config>\plugins
    $envVars.CLAUDE_CODE_PLUGIN_CACHE_DIR = Join-Path $userClaude 'plugins'      # Claude Code reads this
  }
  if ($ShareSkills) { Set-Junction (Join-Path $cc 'skills') (Join-Path $userClaude 'skills') }
  if ($ShareProjects) {
    $p = Join-Path $cc 'projects'
    $it = Get-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue
    if ($it -and -not $it.LinkType) {
      Get-ChildItem -LiteralPath $p -Force | ForEach-Object { Copy-Item $_.FullName (Join-Path $userClaude 'projects') -Recurse -Force }
      Remove-Item -LiteralPath $p -Recurse -Force
    }
    Set-Junction $p (Join-Path $userClaude 'projects')
  }
}
foreach ($k in $ExtraEnv.Keys) { $envVars[$k] = $ExtraEnv[$k] }
Write-JsonFile (Join-Path $ws 'workspace.json') ([ordered]@{ id = $id; name = $Name; gateway = $baseUrl; routes = $routes; env = $envVars; isolateClaude = [bool]$IsolateClaude; sharePlugins = [bool]$SharePlugins; shareSkills = [bool]$ShareSkills })

[pscustomobject]@{ Workspace = $ws; Gateway = $baseUrl; Env = ($envVars.Keys -join ', ') } | Format-List | Out-String | Write-Host

if ($Launch) {
  $alias = Join-Path $realLocal 'Microsoft\WindowsApps\claude-desktop.exe'
  $psi = [System.Diagnostics.ProcessStartInfo]::new($alias)
  $psi.UseShellExecute = $false
  $psi.RedirectStandardError = $true   # keep Electron noise out of the console
  $psi.RedirectStandardOutput = $true
  foreach ($k in $envVars.Keys) { $psi.EnvironmentVariables[$k] = [string]$envVars[$k] }
  $p = [System.Diagnostics.Process]::Start($psi)
  $p.Id | Set-Content (Join-Path $ws 'logs\last-launch.pid')
  Write-Host "launched pid $($p.Id)"
}
