<#
.SYNOPSIS
  Builds the single-file installer artifacts\AgentDock-Setup-<version>.exe.

.DESCRIPTION
  1. Publishes the launcher/gateway (AgentDock.exe) and the WinUI app (AgentDock.App.exe), self-contained win-x64,
     into one staging folder (the same layout scripts/install.ps1 installs).
  2. Zips it and embeds the zip into AgentDock.Setup, published as one self-contained exe.
  The result needs nothing preinstalled (.NET and Windows App SDK are inside) and no admin rights to run.
#>
[CmdletBinding()]
param(
  [string] $Configuration = 'Release',
  [string] $OutputDir = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts')
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$version = ([xml](Get-Content (Join-Path $repo 'Directory.Build.props'))).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw 'Version not found in Directory.Build.props' }

$work = Join-Path ([IO.Path]::GetTempPath()) ("agentdock-installer-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
$staging = Join-Path $work 'payload'
$zip = Join-Path $work 'payload.zip'
$setupOut = Join-Path $work 'setup'
try {
  foreach ($proj in 'src\AgentDock\AgentDock.csproj', 'src\AgentDock.App\AgentDock.App.csproj') {
    Write-Host "publishing $proj"
    dotnet publish (Join-Path $repo $proj) -c $Configuration -r win-x64 --self-contained true -p:Platform=x64 -o $staging --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "publish failed: $proj" }
  }
  # Debug symbols only bloat the download.
  Get-ChildItem $staging -Recurse -Filter *.pdb | Remove-Item -Force
  foreach ($exe in 'AgentDock.exe', 'AgentDock.App.exe') {
    if (-not (Test-Path (Join-Path $staging $exe))) { throw "missing $exe in publish output" }
  }

  Write-Host "compressing payload"
  Add-Type -AssemblyName System.IO.Compression.FileSystem
  [IO.Compression.ZipFile]::CreateFromDirectory($staging, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)

  Write-Host "publishing installer"
  dotnet publish (Join-Path $repo 'src\AgentDock.Setup\AgentDock.Setup.csproj') -c $Configuration -r win-x64 -p:Platform=x64 `
    "-p:PayloadZip=$zip" -o $setupOut --nologo -v q
  if ($LASTEXITCODE -ne 0) { throw 'publish failed: AgentDock.Setup' }

  New-Item -ItemType Directory -Force $OutputDir | Out-Null
  $final = Join-Path $OutputDir "AgentDock-Setup-$version.exe"
  Copy-Item (Join-Path $setupOut 'AgentDock.Setup.exe') $final -Force
  $mb = [math]::Round((Get-Item $final).Length / 1MB, 1)
  Write-Host "built $final ($mb MB)"
}
finally {
  Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
