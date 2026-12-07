param(
    [Parameter(Mandatory=$true)][string]$GamePath,
    [string]$Dotnet = "dotnet",
    [string]$OutputDir = "",
    [string]$SmapiZip = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$sdvDir = Join-Path $repoRoot "adapters\stardew-valley"
if (-not $OutputDir) { $OutputDir = Join-Path $repoRoot "release-out" }

$manifest = Get-Content (Join-Path $sdvDir "mod\Together\manifest.json") -Raw | ConvertFrom-Json
$version = $manifest.Version

Write-Host "Building Together & AgentBridge v$version ..." -ForegroundColor Cyan
& $Dotnet build (Join-Path $sdvDir "mod\Together\Together.csproj") -c Release "-p:GamePath=$GamePath" -p:EnableModDeploy=false -p:EnableModZip=false --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& $Dotnet build (Join-Path $sdvDir "mod\AgentBridge\AgentBridge.csproj") -c Release "-p:GamePath=$GamePath" -p:EnableModDeploy=false -p:EnableModZip=false --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$stage = Join-Path $OutputDir "GameSidekick-StardewValley-v$version"
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force "$stage\Mods\Together\third-party", "$stage\Mods\AgentBridge", "$stage\hub", "$stage\sdk\python", "$stage\sdk\mcp", "$stage\webui" | Out-Null

# Stage Together
Copy-Item (Join-Path $sdvDir "mod\Together\bin\Release\net6.0\Together.dll") "$stage\Mods\Together\Together.dll" -Force
Copy-Item (Join-Path $sdvDir "mod\Together\manifest.json") "$stage\Mods\Together\manifest.json" -Force
Copy-Item (Join-Path $sdvDir "mod\Together\third-party\*.txt") "$stage\Mods\Together\third-party\" -Force
Copy-Item (Join-Path $sdvDir "examples\coop-farmhand.example.json") "$stage\Mods\Together\config.json" -Force
"DEEPSEEK_API_KEY=your_api_key_here`nDEEPSEEK_BASE_URL=https://api.deepseek.com`n" | Set-Content "$stage\Mods\Together\.env.example" -Encoding UTF8

# Stage AgentBridge
Copy-Item (Join-Path $sdvDir "mod\AgentBridge\bin\Release\net6.0\AgentBridge.dll") "$stage\Mods\AgentBridge\AgentBridge.dll" -Force
Copy-Item (Join-Path $sdvDir "mod\AgentBridge\manifest.json") "$stage\Mods\AgentBridge\manifest.json" -Force

# Stage one-click installer & uninstaller (Windows + macOS/Linux) + local WebUI + AI SDK + MCP + docs
Copy-Item (Join-Path $sdvDir "installer\install.bat") "$stage\install.bat" -Force
Copy-Item (Join-Path $sdvDir "installer\install.ps1") "$stage\install.ps1" -Force
Copy-Item (Join-Path $sdvDir "installer\uninstall.bat") "$stage\uninstall.bat" -Force
Copy-Item (Join-Path $sdvDir "installer\uninstall.ps1") "$stage\uninstall.ps1" -Force
$utf8NoBom = New-Object System.Text.UTF8Encoding $false
$installSh = ([System.IO.File]::ReadAllText((Join-Path $sdvDir "installer\install.sh"), $utf8NoBom)) -replace "`r`n", "`n"
[System.IO.File]::WriteAllText("$stage\install.sh", $installSh, $utf8NoBom)
$uninstallSh = ([System.IO.File]::ReadAllText((Join-Path $sdvDir "installer\uninstall.sh"), $utf8NoBom)) -replace "`r`n", "`n"
[System.IO.File]::WriteAllText("$stage\uninstall.sh", $uninstallSh, $utf8NoBom)
Copy-Item (Join-Path $repoRoot "hub\__init__.py") "$stage\hub\" -Force
Copy-Item (Join-Path $repoRoot "hub\memory.py") "$stage\hub\" -Force
Copy-Item (Join-Path $repoRoot "hub\brain.py") "$stage\hub\" -Force
Copy-Item (Join-Path $repoRoot "hub\push_bridge.py") "$stage\hub\" -Force
Copy-Item (Join-Path $repoRoot "webui\server.py") "$stage\webui\server.py" -Force
Copy-Item (Join-Path $repoRoot "webui\voice_daemon.py") "$stage\webui\voice_daemon.py" -Force
Copy-Item (Join-Path $repoRoot "webui\index.html") "$stage\webui\index.html" -Force
$webuiBat = "@echo off`r`nchcp 65001 >nul`r`necho Starting Game Sidekick WebUI & Always-On Voice Hub at http://127.0.0.1:6199 ...`r`nwhere py >nul 2>&1`r`nif %errorlevel%==0 (`r`n  py -3 `"%~dp0webui\server.py`" --port 6199 --open`r`n  goto :done`r`n)`r`npython --version >nul 2>&1`r`nif %errorlevel%==0 (`r`n  python `"%~dp0webui\server.py`" --port 6199 --open`r`n  goto :done`r`n)`r`necho [错误] 未检测到 Python 3，请先从 https://www.python.org/downloads/ 安装 Python 3（勾选 Add to PATH）。`r`n:done`r`npause`r`n"
[System.IO.File]::WriteAllText("$stage\start-webui.bat", $webuiBat, (New-Object System.Text.UTF8Encoding $false))
$voiceBat = "@echo off`r`nchcp 65001 >nul`r`necho Starting Game Sidekick Always-On Background Voice & TTS Companion (No browser needed)...`r`nwhere py >nul 2>&1`r`nif %errorlevel%==0 (`r`n  py -3 `"%~dp0webui\server.py`" --port 6199 --voice-only`r`n  goto :done`r`n)`r`npython --version >nul 2>&1`r`nif %errorlevel%==0 (`r`n  python `"%~dp0webui\server.py`" --port 6199 --voice-only`r`n  goto :done`r`n)`r`necho [错误] 未检测到 Python 3，请先从 https://www.python.org/downloads/ 安装 Python 3（勾选 Add to PATH）。`r`n:done`r`npause`r`n"
[System.IO.File]::WriteAllText("$stage\start-voice.bat", $voiceBat, (New-Object System.Text.UTF8Encoding $false))
$webuiSh = "#!/usr/bin/env bash`nset -euo pipefail`nSCRIPT_DIR=`"`$(cd `"`$(dirname `"`${BASH_SOURCE[0]}`")`"` && pwd)`"`necho `"Starting Game Sidekick WebUI & Always-On Voice Hub at http://127.0.0.1:6199 ...`"`nif command -v python3 >/dev/null 2>&1; then`n  exec python3 `"`$SCRIPT_DIR/webui/server.py`" --port 6199 --open `"`$@`"`nelif command -v python >/dev/null 2>&1; then`n  exec python `"`$SCRIPT_DIR/webui/server.py`" --port 6199 --open `"`$@`"`nelse`n  echo `"[错误] 未检测到 Python 3，请先安装 Python 3 后再运行。`" >&2`n  exit 1`nfi`n"
[System.IO.File]::WriteAllText("$stage\start-webui.sh", $webuiSh, (New-Object System.Text.UTF8Encoding $false))
$voiceSh = "#!/usr/bin/env bash`nset -euo pipefail`nSCRIPT_DIR=`"`$(cd `"`$(dirname `"`${BASH_SOURCE[0]}`")`"` && pwd)`"`necho `"Starting Game Sidekick Always-On Voice & TTS Companion ...`"`nif command -v python3 >/dev/null 2>&1; then`n  exec python3 `"`$SCRIPT_DIR/webui/server.py`" --port 6199 --voice-only `"`$@`"`nelif command -v python >/dev/null 2>&1; then`n  exec python `"`$SCRIPT_DIR/webui/server.py`" --port 6199 --voice-only `"`$@`"`nelse`n  echo `"[错误] 未检测到 Python 3，请先安装 Python 3 后再运行。`" >&2`n  exit 1`nfi`n"
[System.IO.File]::WriteAllText("$stage\start-voice.sh", $voiceSh, (New-Object System.Text.UTF8Encoding $false))
Copy-Item (Join-Path $repoRoot "sdk\python\game_sidekick.py") "$stage\sdk\python\game_sidekick.py" -Force
Copy-Item (Join-Path $repoRoot "sdk\mcp\server.py") "$stage\sdk\mcp\server.py" -Force
Copy-Item (Join-Path $repoRoot "mcp.example.json") "$stage\mcp.example.json" -Force
Copy-Item (Join-Path $repoRoot "docs\stardew-coop-guide.md") "$stage\使用说明.md" -Force
Copy-Item (Join-Path $repoRoot "llms.txt") "$stage\llms.txt" -Force

# Clean temporary bin/obj inside source tree
Remove-Item -Recurse -Force (Join-Path $sdvDir "mod\Together\bin"), (Join-Path $sdvDir "mod\Together\obj"), (Join-Path $sdvDir "mod\AgentBridge\bin"), (Join-Path $sdvDir "mod\AgentBridge\obj") -ErrorAction SilentlyContinue

# Always build standard lite ZIP (for users who already have SMAPI)
$zipPath = Join-Path $OutputDir "GameSidekick-StardewValley-v$version.zip"
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
Compress-Archive -Path "$stage\*" -DestinationPath $zipPath -Force
Write-Host "Release package (lite) ready: $zipPath" -ForegroundColor Green

# Optional: also build all-in-one bundle with unmodified official SMAPI installer (LGPL-3.0)
if ($SmapiZip -and (Test-Path $SmapiZip)) {
    $stageFull = Join-Path $OutputDir "GameSidekick-StardewValley-v$version-with-SMAPI"
    if (Test-Path $stageFull) { Remove-Item -Recurse -Force $stageFull }
    Copy-Item $stage $stageFull -Recurse -Force
    New-Item -ItemType Directory -Force "$stageFull\smapi" | Out-Null
    Copy-Item $SmapiZip "$stageFull\smapi\smapi-installer.zip" -Force
    $smapiNotice = @"
SMAPI (Stardew Modding API) Third-Party Notice
==============================================

This bundle includes the unmodified official SMAPI installer archive (smapi-installer.zip)
for convenience so players can install SMAPI automatically without manual downloads.

- Project: SMAPI by Pathoschild and contributors
- Official Website: https://smapi.io/
- Source Code: https://github.com/Pathoschild/SMAPI
- License: GNU Lesser General Public License v3.0 (LGPL-3.0)
- Full License Text: https://www.gnu.org/licenses/lgpl-3.0.txt

SMAPI is redistributed unmodified under the LGPL-3.0. Game Sidekick's own mods and scripts
remain licensed under the MIT License and are not endorsed by Pathoschild.
"@
    [System.IO.File]::WriteAllText("$stageFull\smapi\NOTICE-SMAPI.txt", $smapiNotice, $utf8NoBom)
    $fullZipPath = Join-Path $OutputDir "GameSidekick-StardewValley-v$version-with-SMAPI.zip"
    if (Test-Path $fullZipPath) { Remove-Item -Force $fullZipPath }
    Compress-Archive -Path "$stageFull\*" -DestinationPath $fullZipPath -Force
    Write-Host "Release package (with SMAPI) ready: $fullZipPath" -ForegroundColor Green
}
