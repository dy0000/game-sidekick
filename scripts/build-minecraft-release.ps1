param([string]$OutputDir)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$adapter = Join-Path $repo 'adapters/minecraft'
$version = (Get-Content -LiteralPath (Join-Path $adapter 'package.json') -Raw | ConvertFrom-Json).version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid Minecraft package version: $version" }

if (-not $OutputDir) { $OutputDir = Join-Path $repo 'release-out' }
$output = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir))
$name = "GameSidekick-Minecraft-v$version"
$stage = Join-Path $output $name
if (Test-Path -LiteralPath $stage) {
    if ((Get-Item -LiteralPath $stage -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Release staging directory is a link: $stage"
    }
    [IO.Directory]::Delete($stage, $true)
}
foreach ($dir in 'adapters/minecraft', 'webui', 'hub', 'sdk/python', 'sdk/mcp') {
    New-Item -ItemType Directory -Force -Path (Join-Path $stage $dir) | Out-Null
}
$adapterStage = Join-Path $stage 'adapters/minecraft'
foreach ($item in 'package.json', 'src', 'README.md') {
    Copy-Item -LiteralPath (Join-Path $adapter $item) -Destination $adapterStage -Recurse
}
foreach ($dir in 'webui', 'hub') {
    Get-ChildItem -LiteralPath (Join-Path $repo $dir) -File |
        Where-Object { $_.Name -notlike 'test_*' } |
        Copy-Item -Destination (Join-Path $stage $dir)
}
foreach ($file in 'sdk/python/game_sidekick.py', 'sdk/mcp/server.py', 'mcp.example.json') {
    Copy-Item -LiteralPath (Join-Path $repo $file) -Destination (Join-Path $stage $file)
}

$utf8 = [Text.UTF8Encoding]::new($false)
$bom = [Text.UTF8Encoding]::new($true)
function Write-ShellScript($Name, $Content) {
    [IO.File]::WriteAllText((Join-Path $stage $Name), $Content.Replace([string][char]13, ''), $utf8)
}
foreach ($script in 'install', 'uninstall') {
    $source = Join-Path $adapter "installer/$script"
    Copy-Item -LiteralPath "$source.bat" -Destination $stage
    [IO.File]::WriteAllText((Join-Path $stage "$script.ps1"), [IO.File]::ReadAllText("$source.ps1"), $bom)
    Write-ShellScript "$script.sh" ([IO.File]::ReadAllText("$source.sh"))
}

$minecraftBat = @'
@echo off
node "%~dp0adapters\minecraft\src\cli.js" %*
exit /b %errorlevel%
'@
$minecraftSh = @'
#!/usr/bin/env bash
set -eu
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
exec node "$here/adapters/minecraft/src/cli.js" "$@"
'@
$webuiBat = @'
@echo off
py -3 -c "import sys; assert sys.version_info >= (3, 10)" >nul 2>&1
if errorlevel 1 goto try_python
py -3 "%~dp0webui\server.py" --game minecraft __ARGS__ %*
exit /b %errorlevel%
:try_python
python -c "import sys; assert sys.version_info >= (3, 10)" >nul 2>&1
if errorlevel 1 goto missing
python "%~dp0webui\server.py" --game minecraft __ARGS__ %*
exit /b %errorlevel%
:missing
echo Install Python 3.10 or newer to use the console.
exit /b 1
'@
$webuiSh = @'
#!/usr/bin/env bash
set -eu
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
exec bash "$here/webui/__NAME__.sh" --game minecraft "$@"
'@

[IO.File]::WriteAllText((Join-Path $stage 'start-minecraft-sidekick.bat'), $minecraftBat + [Environment]::NewLine, $utf8)
Write-ShellScript 'start-minecraft-sidekick.sh' ($minecraftSh + [char]10)
foreach ($entry in @{ 'start-webui' = '--open'; 'start-voice' = '--voice-only' }.GetEnumerator()) {
    $launcher = $entry.Key
    [IO.File]::WriteAllText((Join-Path $stage "$launcher.bat"), $webuiBat.Replace('__ARGS__', $entry.Value) + [Environment]::NewLine, $utf8)
    Write-ShellScript "$launcher.sh" ($webuiSh.Replace('__NAME__', $launcher) + [char]10)
}

Copy-Item -LiteralPath (Join-Path $repo 'docs/minecraft-coop-guide.md') -Destination (Join-Path $stage '使用说明.md')
$zip = Join-Path $output "$name.zip"
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -Force
Write-Host "Minecraft release package ready: $zip"
