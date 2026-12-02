param(
    [string]$GameDir = "",
    [switch]$NonInteractive
)

$ErrorActionPreference = "Stop"
Write-Host "==========================================" -ForegroundColor Cyan
Write-Host "  Game Sidekick - 星露谷联机 AI 一键安装器" -ForegroundColor Cyan
Write-Host "==========================================" -ForegroundColor Cyan

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$modsSrc = Join-Path $scriptDir "Mods"
if (-not (Test-Path (Join-Path $modsSrc "Together\Together.dll"))) {
    Write-Host "[错误] 未找到已编译的 Mods\Together\Together.dll。" -ForegroundColor Red
    Write-Host "如果你下载的是源码仓库，请先从 GitHub Releases 下载预编译即玩包，或运行 scripts\build-release.ps1 编译。" -ForegroundColor Yellow
    exit 1
}

function Find-StardewDir {
    $candidates = New-Object System.Collections.Generic.List[string]
    $steamRoots = New-Object System.Collections.Generic.List[string]
    foreach ($regPath in @("HKCU:\Software\Valve\Steam", "HKLM:\SOFTWARE\WOW6432Node\Valve\Steam", "HKLM:\SOFTWARE\Valve\Steam")) {
        try {
            $props = Get-ItemProperty -Path $regPath -ErrorAction SilentlyContinue
            foreach ($propName in @("SteamPath", "InstallPath")) {
                $val = $props.$propName
                if ($val -and -not $steamRoots.Contains($val)) { $steamRoots.Add($val) }
            }
        } catch {}
    }
    foreach ($root in $steamRoots) {
        $candidates.Add((Join-Path $root "steamapps\common\Stardew Valley"))
        $vdf = Join-Path $root "steamapps\libraryfolders.vdf"
        if (Test-Path $vdf) {
            try {
                $content = Get-Content $vdf -Raw -ErrorAction SilentlyContinue
                foreach ($m in [regex]::Matches($content, '"path"\s+"([^"]+)"')) {
                    $lib = $m.Groups[1].Value -replace '\\\\', '\'
                    if ($lib) { $candidates.Add((Join-Path $lib "steamapps\common\Stardew Valley")) }
                }
            } catch {}
        }
    }
    foreach ($fallback in @(
        "C:\Program Files (x86)\Steam\steamapps\common\Stardew Valley",
        "C:\Program Files\Steam\steamapps\common\Stardew Valley",
        "D:\Steam\steamapps\common\Stardew Valley",
        "E:\Steam\steamapps\common\Stardew Valley",
        "D:\SteamLibrary\steamapps\common\Stardew Valley",
        "E:\SteamLibrary\steamapps\common\Stardew Valley",
        "F:\SteamLibrary\steamapps\common\Stardew Valley",
        "D:\Games\Stardew Valley",
        "C:\GOG Games\Stardew Valley"
    )) {
        $candidates.Add($fallback)
    }
    foreach ($c in $candidates) {
        if ($c -and (Test-Path (Join-Path $c "Stardew Valley.dll"))) { return $c }
    }
    return ""
}

if (-not $GameDir) {
    $GameDir = Find-StardewDir
    if ($GameDir -and -not $NonInteractive) {
        Write-Host "自动检测到星露谷目录：$GameDir" -ForegroundColor Green
        $confirm = Read-Host "直接回车使用该目录，或粘贴你的星露谷目录路径"
        if ($confirm.Trim()) { $GameDir = $confirm.Trim().Trim('"') }
    } elseif (-not $GameDir -and -not $NonInteractive) {
        $GameDir = (Read-Host "请输入你的星露谷安装目录（包含 Stardew Valley.dll）").Trim().Trim('"')
    }
}

if (-not $GameDir -or -not (Test-Path (Join-Path $GameDir "Stardew Valley.dll"))) {
    Write-Host "[错误] 目录无效，未找到 Stardew Valley.dll：$GameDir" -ForegroundColor Red
    exit 1
}

$running = Get-Process -Name "StardewModdingAPI", "Stardew Valley" -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "[提示] 检测到星露谷或 SMAPI 正在运行，请先关闭游戏窗口后再运行安装器。" -ForegroundColor Yellow
    exit 1
}

if (-not (Test-Path (Join-Path $GameDir "StardewModdingAPI.exe"))) {
    $smapiZip = Join-Path $scriptDir "smapi\smapi-installer.zip"
    if (Test-Path $smapiZip) {
        Write-Host ""
        Write-Host "检测到尚未安装 SMAPI，正在自动安装随包内置的官方 SMAPI..." -ForegroundColor Cyan
        $tmpSmapi = Join-Path $env:TEMP ("gs-smapi-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
        try {
            Expand-Archive -Path $smapiZip -DestinationPath $tmpSmapi -Force
            $smapiExe = Get-ChildItem -Path $tmpSmapi -Filter "SMAPI.Installer.exe" -Recurse | Select-Object -First 1
            if (-not $smapiExe) { throw "未在 smapi-installer.zip 中找到 SMAPI.Installer.exe" }
            & $smapiExe.FullName --install --no-prompt --game-path $GameDir
            if ($LASTEXITCODE -ne 0 -or -not (Test-Path (Join-Path $GameDir "StardewModdingAPI.exe"))) {
                throw "SMAPI 安装器退出码：$LASTEXITCODE"
            }
            Write-Host "官方 SMAPI 已自动安装完成！" -ForegroundColor Green
        } catch {
            Write-Host "[警告] 自动安装 SMAPI 未完成：$($_.Exception.Message)" -ForegroundColor Yellow
            Write-Host "你仍可手动解压 smapi\smapi-installer.zip 运行 install on Windows.bat，或前往 https://smapi.io 安装。" -ForegroundColor Yellow
        } finally {
            if (Test-Path $tmpSmapi) { Remove-Item -LiteralPath $tmpSmapi -Recurse -Force -ErrorAction SilentlyContinue }
        }
    } else {
        Write-Host "[提示] 检测到尚未安装 SMAPI 4.5.2+！" -ForegroundColor Yellow
        Write-Host "请先前往 https://smapi.io 安装 SMAPI（或下载含 SMAPI 的完整版），然后再启动游戏。" -ForegroundColor Yellow
    }
} else {
    Write-Host "已检测到 SMAPI，跳过重复安装（保留你现有环境）。" -ForegroundColor DarkGray
}

$targetMods = Join-Path $GameDir "Mods"
New-Item -ItemType Directory -Force $targetMods | Out-Null

# 1. Install Together (preserve existing .env, config.json, and data/ on upgrade)
$dstTogether = Join-Path $targetMods "Together"
New-Item -ItemType Directory -Force $dstTogether | Out-Null
Get-ChildItem (Join-Path $modsSrc "Together") | ForEach-Object {
    $dest = Join-Path $dstTogether $_.Name
    if ($_.Name -in @("config.json", ".env") -and (Test-Path $dest)) {
        Write-Host "保留已有配置：$dest" -ForegroundColor DarkGray
    } else {
        Copy-Item $_.FullName $dest -Recurse -Force
    }
}

# 2. Install AgentBridge (for CoopBridge/v1 & AI MCP/SDK zero-config discovery)
$bridgePort = 18765
$bridgeToken = ""
if (Test-Path (Join-Path $modsSrc "AgentBridge\AgentBridge.dll")) {
    $dstBridge = Join-Path $targetMods "AgentBridge"
    New-Item -ItemType Directory -Force $dstBridge | Out-Null
    Copy-Item (Join-Path $modsSrc "AgentBridge\AgentBridge.dll") (Join-Path $dstBridge "AgentBridge.dll") -Force
    Copy-Item (Join-Path $modsSrc "AgentBridge\manifest.json") (Join-Path $dstBridge "manifest.json") -Force
    $bridgeCfgPath = Join-Path $dstBridge "config.json"
    if (Test-Path $bridgeCfgPath) {
        try {
            $existing = Get-Content $bridgeCfgPath -Raw | ConvertFrom-Json
            if ($existing.Port) { $bridgePort = [int]$existing.Port }
            if ($existing.Token -and $existing.Token.Length -ge 24) { $bridgeToken = [string]$existing.Token }
        } catch {}
    }
    if (-not $bridgeToken) {
        $bytes = New-Object byte[] 16
        [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
        $bridgeToken = ([BitConverter]::ToString($bytes) -replace "-", "").ToLowerInvariant()
        @{
            Port = $bridgePort
            Token = $bridgeToken
            EnableLab = $false
            Backend = "squad"
            Windowed = $false
            Muted = $false
        } | ConvertTo-Json | Set-Content -Path $bridgeCfgPath -Encoding UTF8
    }

    # Write unified auto-discovery file for SDK / MCP / external AI agents
    $metaDir = Join-Path $env:USERPROFILE ".game-sidekick"
    New-Item -ItemType Directory -Force $metaDir | Out-Null
    $connFile = Join-Path $metaDir "stardew-valley.json"
    @{
        protocol = "coop-bridge/v1"
        game_id = "stardew-valley"
        url = "http://127.0.0.1:$bridgePort/"
        token = $bridgeToken
        game_dir = $GameDir
    } | ConvertTo-Json | Set-Content -Path $connFile -Encoding UTF8
    Write-Host "已生成 AI 自动发现连接文件：$connFile" -ForegroundColor Green
}

# 3. Optional API key wizard (skipping still works with built-in offline local rules!)
$envPath = Join-Path $dstTogether ".env"
if (-not (Test-Path $envPath) -and -not $NonInteractive) {
    Write-Host ""
    Write-Host "【可选】配置大模型 API Key（支持 DeepSeek 等 OpenAI 兼容接口）" -ForegroundColor Cyan
    Write-Host "直接回车跳过也可以玩：AI 帮手会自动用内置本地规则干活、存箱、钓鱼和睡觉！" -ForegroundColor DarkGray
    $apiKey = Read-Host "请输入 DEEPSEEK_API_KEY（可留空跳过）"
    if ($apiKey.Trim()) {
        $baseUrl = Read-Host "API Base URL（直接回车默认 https://api.deepseek.com）"
        if (-not $baseUrl.Trim()) { $baseUrl = "https://api.deepseek.com" }
        @(
            "DEEPSEEK_API_KEY=$($apiKey.Trim())"
            "DEEPSEEK_BASE_URL=$($baseUrl.Trim())"
        ) | Set-Content -Path $envPath -Encoding UTF8
        Write-Host "已写入 $envPath" -ForegroundColor Green
    }
}

# 4. Create convenient desktop shortcut to StardewModdingAPI.exe (so beginners don't have to edit Steam launch options)
$smapiLaunch = Join-Path $GameDir "StardewModdingAPI.exe"
if ((Test-Path $smapiLaunch) -and -not $NonInteractive) {
    try {
        $desktop = [Environment]::GetFolderPath("Desktop")
        if ($desktop) {
            $lnkPath = Join-Path $desktop "启动星露谷AI伙伴.lnk"
            $wsh = New-Object -ComObject WScript.Shell
            $sc = $wsh.CreateShortcut($lnkPath)
            $sc.TargetPath = $smapiLaunch
            $sc.WorkingDirectory = $GameDir
            $sc.Description = "通过 SMAPI 启动星露谷物语（Game Sidekick AI 伙伴）"
            $sc.Save()
            Write-Host "已在桌面创建快捷方式：「启动星露谷AI伙伴」（直接双击即可启动，无需改 Steam 启动项）" -ForegroundColor Green
        }
    } catch {}
}

Write-Host ""
Write-Host "安装完成！" -ForegroundColor Green
Write-Host "1. 直接双击桌面「启动星露谷AI伙伴」（或通过 SMAPI 启动星露谷），选「合作 -> 主持」进入联机存档（确保农场有 1 间联机小屋，没有就找罗宾花 100 金建）。"
Write-Host "2. 进房后会自动在后台静音双开召唤 AI 伙伴（无需手动输入 IP）：伙伴默认自主照料农场、钓鱼与聊天互动，不会一直粘在身边；想让 TA 跟在身边一起玩，按 F8 开启「跟随陪玩」开关即可。"
Write-Host "3. 按 F8 可管理伙伴权限、预算、聊天，或再一键召唤第 2 位 AI 伙伴；双击 start-webui.bat 可捏性格、配语音连麦；随时双击 uninstall.bat 即可一键干净卸载！"
