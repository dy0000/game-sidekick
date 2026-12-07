param(
    [Parameter(Mandatory=$true)]
    [ValidateSet("stardew-valley", "dont-starve-together", "minecraft")]
    [string]$Game,
    [string]$OutputDir = "",
    [string]$GamePath = "",
    [string]$Dotnet = "dotnet",
    [string]$SmapiZip = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$adapter = Join-Path $repoRoot "adapters\$Game"
if (-not $OutputDir) { $OutputDir = Join-Path $repoRoot "release-out" }
$OutputDir = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir))
$utf8 = [Text.UTF8Encoding]::new($false)
$bom = [Text.UTF8Encoding]::new($true)

function Clear-Stage([string]$Path) {
    if (Test-Path -LiteralPath $Path) {
        $item = Get-Item -LiteralPath $Path -Force
        if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $item.Parent.FullName.TrimEnd([char]92, [char]47) -ne $OutputDir.TrimEnd([char]92, [char]47)) {
            throw "Invalid release staging directory: $Path"
        }
        [IO.Directory]::Delete($item.FullName, $true)
    }
}

function Write-Launcher([string]$Name, [string]$Content) {
    $eol = if ($Name.EndsWith(".bat")) { "`r`n" } else { "`n" }
    [IO.File]::WriteAllText((Join-Path $stage $Name), ($Content -replace '\r?\n', $eol) + $eol, $utf8)
}

function Write-ReleaseZip([string]$Source, [string]$Destination) {
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    if (Test-Path -LiteralPath $Destination) { Remove-Item -LiteralPath $Destination -Force }
    $archive = [IO.Compression.ZipFile]::Open($Destination, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $roots = Get-ChildItem -LiteralPath $Source
        $items = foreach ($directory in $roots | Where-Object PSIsContainer) {
            Get-ChildItem -LiteralPath $directory.FullName -Recurse
        }
        foreach ($item in @($items) + @($roots | Where-Object { -not $_.PSIsContainer })) {
            $name = $item.FullName.Substring($Source.Length + 1).Replace('\', '/')
            if ($item.PSIsContainer) {
                # Compress-Archive also emitted directory entries for folders containing only subfolders.
                if ($item.GetFiles().Count -eq 0) {
                    $archive.CreateEntry("$name/") | Out-Null
                }
            } else {
                [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $item.FullName, $name) | Out-Null
            }
        }
    } finally {
        $archive.Dispose()
    }
}

function Stage-Shared {
    foreach ($file in @(
        "hub/__init__.py", "hub/memory.py", "hub/brain.py", "hub/push_bridge.py",
        "hub/__main__.py", "hub/http_server.py", "hub/llm.py",
        "hub/games/__init__.py", "hub/games/dont_starve_together.py",
        "webui/server.py", "webui/games.py", "webui/voice_daemon.py", "webui/index.html",
        "sdk/python/game_sidekick.py", "sdk/mcp/server.py", "mcp.example.json",
        "protocol/coop-bridge-v1.schema.json", "protocol/memory-provider-v1.schema.json"
    )) {
        $destination = Join-Path $stage $file
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination) | Out-Null
        Copy-Item -LiteralPath (Join-Path $repoRoot $file) -Destination $destination
    }
    Copy-Item -LiteralPath (Join-Path $repoRoot "webui/static") -Destination (Join-Path $stage "webui") -Recurse
    $memory = New-Item -ItemType Directory -Force -Path (Join-Path $stage "memory")
    foreach ($file in "server.py", "README.md") {
        Copy-Item -LiteralPath (Join-Path $repoRoot "examples/memory-provider-python/$file") -Destination $memory.FullName
    }

    foreach ($verb in "install", "uninstall") {
        $source = Join-Path $adapter "installer/$verb"
        Copy-Item -LiteralPath "$source.bat" -Destination $stage
        [IO.File]::WriteAllText((Join-Path $stage "$verb.ps1"), [IO.File]::ReadAllText("$source.ps1"), $bom)
        $shell = [IO.File]::ReadAllText("$source.sh") -replace "`r`n", "`n"
        [IO.File]::WriteAllText((Join-Path $stage "$verb.sh"), $shell, $utf8)
    }

    $bat = @'
@echo off
chcp 65001 >nul
py -3 -c "import sys; assert sys.version_info >= (3, 10)" >nul 2>&1
if errorlevel 1 goto try_python
py -3 "%~dp0webui\server.py" --game __GAME__ __ARGS__ %*
exit /b %errorlevel%
:try_python
python -c "import sys; assert sys.version_info >= (3, 10)" >nul 2>&1
if errorlevel 1 goto missing
python "%~dp0webui\server.py" --game __GAME__ __ARGS__ %*
exit /b %errorlevel%
:missing
echo [错误] 本地控制台需要 Python 3.10 或更新版本。
pause
exit /b 1
'@
    $sh = @'
#!/usr/bin/env bash
set -eu
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
for runtime in python3 python; do
  if "$runtime" -c 'import sys; assert sys.version_info >= (3, 10)' 2>/dev/null; then
    exec "$runtime" "$here/webui/server.py" --game __GAME__ __ARGS__ "$@"
  fi
done
echo "本地控制台需要 Python 3.10 或更新版本。" >&2
exit 1
'@
    $launchers = [ordered]@{ "start-webui" = "--open"; "start-voice" = "--voice-only" }
    if ($Game -eq "dont-starve-together") { $launchers["start-companion"] = "--no-voice-daemon" }
    foreach ($entry in $launchers.GetEnumerator()) {
        Write-Launcher ($entry.Key + ".bat") ($bat.Replace("__GAME__", $Game).Replace("__ARGS__", $entry.Value))
        Write-Launcher ($entry.Key + ".sh") ($sh.Replace("__GAME__", $Game).Replace("__ARGS__", $entry.Value))
    }
    $memoryBat = $bat.Replace('webui\server.py" --game __GAME__ __ARGS__', 'memory\server.py"')
    $memorySh = $sh.Replace('webui/server.py" --game __GAME__ __ARGS__', 'memory/server.py"')
    if ($memoryBat.Contains('__GAME__') -or $memorySh.Contains('__GAME__') -or $memoryBat -eq $bat -or $memorySh -eq $sh) {
        throw "Could not substitute the start-memory launch command"
    }
    Write-Launcher "start-memory.bat" ($memoryBat.Replace('本地控制台', '共享记忆服务'))
    Write-Launcher "start-memory.sh" ($memorySh.Replace('本地控制台', '共享记忆服务'))
}

switch ($Game) {
    "stardew-valley" {
        if (-not $GamePath) { throw "-GamePath is required for a Stardew Valley build" }
        $version = (Get-Content -LiteralPath (Join-Path $adapter "mod/Together/manifest.json") -Raw -Encoding UTF8 | ConvertFrom-Json).Version
        $name = "GameSidekick-StardewValley-v$version"
    }
    "dont-starve-together" {
        $raw = Get-Content -LiteralPath (Join-Path $adapter "mod/game-sidekick-dst/modinfo.lua") -Raw -Encoding UTF8
        $match = [regex]::Match($raw, '(?m)^\s*version\s*=\s*"([^"]+)"')
        if (-not $match.Success) { throw "Version is missing from DST modinfo.lua" }
        $version = $match.Groups[1].Value
        $name = "GameSidekick-DST-v$version"
    }
    "minecraft" {
        $version = (Get-Content -LiteralPath (Join-Path $adapter "package.json") -Raw -Encoding UTF8 | ConvertFrom-Json).version
        $name = "GameSidekick-Minecraft-v$version"
    }
}
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid $Game version: $version" }

if ($Game -eq "stardew-valley") {
    foreach ($mod in "Together", "AgentBridge") {
        & $Dotnet build (Join-Path $adapter "mod/$mod/$mod.csproj") -c Release "-p:GamePath=$GamePath" -p:EnableModDeploy=false -p:EnableModZip=false --nologo
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
}

$stage = Join-Path $OutputDir $name
Clear-Stage $stage
Stage-Shared
switch ($Game) {
    "stardew-valley" {
        $sdvDir = $adapter
        New-Item -ItemType Directory -Force "$stage\Mods\Together\third-party", "$stage\Mods\AgentBridge" | Out-Null
        # Stage Together
        Copy-Item (Join-Path $sdvDir "mod\Together\bin\Release\net6.0\Together.dll") "$stage\Mods\Together\Together.dll" -Force
        Copy-Item (Join-Path $sdvDir "mod\Together\manifest.json") "$stage\Mods\Together\manifest.json" -Force
        Copy-Item (Join-Path $sdvDir "mod\Together\third-party\*.txt") "$stage\Mods\Together\third-party\" -Force
        Copy-Item (Join-Path $sdvDir "examples\coop-farmhand.example.json") "$stage\Mods\Together\config.json" -Force
        "DEEPSEEK_API_KEY=your_api_key_here`nDEEPSEEK_BASE_URL=https://api.deepseek.com`n" | Set-Content "$stage\Mods\Together\.env.example" -Encoding UTF8

        # Stage AgentBridge
        Copy-Item (Join-Path $sdvDir "mod\AgentBridge\bin\Release\net6.0\AgentBridge.dll") "$stage\Mods\AgentBridge\AgentBridge.dll" -Force
        Copy-Item (Join-Path $sdvDir "mod\AgentBridge\manifest.json") "$stage\Mods\AgentBridge\manifest.json" -Force
        Copy-Item -LiteralPath (Join-Path $repoRoot "docs/stardew-coop-guide.md") -Destination (Join-Path $stage "使用说明.md")
        Copy-Item -LiteralPath (Join-Path $repoRoot "llms.txt") -Destination $stage
    }
    "dont-starve-together" {
        New-Item -ItemType Directory -Force (Join-Path $stage "mods") | Out-Null
        Copy-Item -LiteralPath (Join-Path $adapter "mod/game-sidekick-dst") -Destination (Join-Path $stage "mods") -Recurse
        Copy-Item -LiteralPath (Join-Path $repoRoot "docs/dst-coop-guide.md") -Destination (Join-Path $stage "使用说明.md")
    }
    "minecraft" {
        $adapterStage = Join-Path $stage "adapters/minecraft"
        New-Item -ItemType Directory -Force $adapterStage | Out-Null
        foreach ($item in "package.json", "package-lock.json", "src", "README.md") {
            Copy-Item -LiteralPath (Join-Path $adapter $item) -Destination $adapterStage -Recurse
        }
        foreach ($file in "README.md", "start-webui.bat", "start-webui.sh", "start-voice.bat", "start-voice.sh") {
            Copy-Item -LiteralPath (Join-Path $repoRoot "webui/$file") -Destination (Join-Path $stage "webui")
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
        Write-Launcher "start-minecraft-sidekick.bat" $minecraftBat
        Write-Launcher "start-minecraft-sidekick.sh" $minecraftSh
        Copy-Item -LiteralPath (Join-Path $repoRoot "docs/minecraft-coop-guide.md") -Destination (Join-Path $stage "使用说明.md")
    }
}

$zipPath = Join-Path $OutputDir "$name.zip"
Write-ReleaseZip $stage $zipPath
Write-Host "Release package ready: $zipPath" -ForegroundColor Green

# Optional: also build all-in-one bundle with unmodified official SMAPI installer (LGPL-3.0)
if ($Game -eq 'stardew-valley' -and $SmapiZip -and (Test-Path $SmapiZip)) {
    $stageFull = Join-Path $OutputDir "GameSidekick-StardewValley-v$version-with-SMAPI"
    Clear-Stage $stageFull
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
    [System.IO.File]::WriteAllText("$stageFull\smapi\NOTICE-SMAPI.txt", $smapiNotice, $utf8)
    $fullZipPath = Join-Path $OutputDir "GameSidekick-StardewValley-v$version-with-SMAPI.zip"
    Write-ReleaseZip $stageFull $fullZipPath
    Write-Host "Release package (with SMAPI) ready: $fullZipPath" -ForegroundColor Green
}
