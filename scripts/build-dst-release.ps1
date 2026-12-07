param(
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$dstDir = Join-Path $repoRoot "adapters\dont-starve-together"
if (-not $OutputDir) { $OutputDir = Join-Path $repoRoot "release-out" }

$modInfoText = Get-Content (Join-Path $dstDir "mod\game-sidekick-dst\modinfo.lua") -Raw
$verMatch = [regex]::Match($modInfoText, 'version\s*=\s*"([^"]+)"')
$version = if ($verMatch.Success) { $verMatch.Groups[1].Value } else { "0.1.0" }

Write-Host "Packaging Game Sidekick DST Adapter v$version ..." -ForegroundColor Cyan

$stage = Join-Path $OutputDir "GameSidekick-DST-v$version"
if (Test-Path -LiteralPath $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force "$stage\mods", "$stage\hub", "$stage\webui", "$stage\sdk\python", "$stage\sdk\mcp" | Out-Null

# 1. Stage DST Lua Mod
Copy-Item (Join-Path $dstDir "mod\game-sidekick-dst") "$stage\mods\game-sidekick-dst" -Recurse -Force

# 2. Stage the companion backend, settings UI, voice daemon, and SDK/MCP
Copy-Item (Join-Path $repoRoot "hub\__init__.py") "$stage\hub\" -Force
Copy-Item (Join-Path $repoRoot "hub\memory.py") "$stage\hub\" -Force
Copy-Item (Join-Path $repoRoot "hub\brain.py") "$stage\hub\" -Force
Copy-Item (Join-Path $repoRoot "hub\push_bridge.py") "$stage\hub\" -Force

Copy-Item (Join-Path $repoRoot "webui\server.py") "$stage\webui\server.py" -Force
Copy-Item (Join-Path $repoRoot "webui\voice_daemon.py") "$stage\webui\voice_daemon.py" -Force
Copy-Item (Join-Path $repoRoot "webui\index.html") "$stage\webui\index.html" -Force

Copy-Item (Join-Path $repoRoot "sdk\python\game_sidekick.py") "$stage\sdk\python\game_sidekick.py" -Force
Copy-Item (Join-Path $repoRoot "sdk\mcp\server.py") "$stage\sdk\mcp\server.py" -Force
Copy-Item (Join-Path $repoRoot "mcp.example.json") "$stage\mcp.example.json" -Force

# 3. Stage installers & root launchers
$utf8NoBom = New-Object System.Text.UTF8Encoding $false
foreach ($name in @("install", "uninstall")) {
    Copy-Item (Join-Path $dstDir "installer\$name.bat") "$stage\$name.bat" -Force
    # The batch launchers use Windows PowerShell 5.1, which needs a BOM for Chinese.
    [IO.File]::WriteAllText("$stage\$name.ps1", [IO.File]::ReadAllText((Join-Path $dstDir "installer\$name.ps1")), [Text.UTF8Encoding]::new($true))
    $shellText = [IO.File]::ReadAllText((Join-Path $dstDir "installer\$name.sh"), $utf8NoBom) -replace "`r`n", "`n"
    [IO.File]::WriteAllText("$stage\$name.sh", $shellText, $utf8NoBom)
}

# Resolve the installer's port instead of hardcoding the default in launchers.
$batTemplate = @'
@echo off
chcp 65001 >nul
py -3 -c "import sys; assert sys.version_info >= (3, 10)" >nul 2>&1
if errorlevel 1 goto try_python
py -3 "%~dp0webui\server.py" --game dont-starve-together __ARGS__ %*
exit /b %errorlevel%
:try_python
python -c "import sys; assert sys.version_info >= (3, 10)" >nul 2>&1
if errorlevel 1 goto missing
python "%~dp0webui\server.py" --game dont-starve-together __ARGS__ %*
exit /b %errorlevel%
:missing
echo [错误] 本地控制台需要 Python 3.10 或更新版本。
pause
exit /b 1
'@
$shTemplate = @'
#!/usr/bin/env bash
set -eu
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
for runtime in python3 python; do
  if "$runtime" -c 'import sys; assert sys.version_info >= (3, 10)' 2>/dev/null; then
    exec "$runtime" "$here/webui/server.py" --game dont-starve-together __ARGS__ "$@"
  fi
done
echo "本地控制台需要 Python 3.10 或更新版本。" >&2
exit 1
'@
foreach ($entry in @{ "start-webui"="--open"; "start-voice"="--voice-only"; "start-companion"="--no-voice-daemon" }.GetEnumerator()) {
    $bat = ($batTemplate.Replace("__ARGS__", $entry.Value) -replace '\r?\n', "`r`n") + "`r`n"
    $sh = ($shTemplate.Replace("__ARGS__", $entry.Value) -replace '\r\n', "`n") + "`n"
    [IO.File]::WriteAllText((Join-Path $stage ($entry.Key + ".bat")), $bat, $utf8NoBom)
    [IO.File]::WriteAllText((Join-Path $stage ($entry.Key + ".sh")), $sh, $utf8NoBom)
}

Copy-Item (Join-Path $repoRoot "docs\dst-coop-guide.md") "$stage\使用说明.md" -Force

$zipPath = Join-Path $OutputDir "GameSidekick-DST-v$version.zip"
Compress-Archive -Path "$stage\*" -DestinationPath $zipPath -Force
Write-Host "DST release package ready: $zipPath" -ForegroundColor Green
