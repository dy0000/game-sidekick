param(
    [string]$GameDir = "",
    [switch]$NonInteractive,
    [switch]$RemoveSmapi
)

$ErrorActionPreference = "Stop"
Write-Host "==========================================" -ForegroundColor Cyan
Write-Host "  Game Sidekick - 星露谷联机 AI 一键卸载器" -ForegroundColor Cyan
Write-Host "==========================================" -ForegroundColor Cyan

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path

function Find-StardewDir {
    $candidates = New-Object System.Collections.Generic.List[string]
    $connFile = Join-Path $env:USERPROFILE ".game-sidekick\stardew-valley.json"
    if (Test-Path $connFile) {
        try {
            $meta = Get-Content $connFile -Raw | ConvertFrom-Json
            if ($meta.game_dir) { $candidates.Add([string]$meta.game_dir) }
        } catch {}
    }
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
        $confirm = Read-Host "直接回车卸载该目录中的 AI 伙伴插件，或粘贴你的星露谷目录路径"
        if ($confirm.Trim()) { $GameDir = $confirm.Trim().Trim('"') }
    } elseif (-not $GameDir -and -not $NonInteractive) {
        $GameDir = (Read-Host "请输入你的星露谷安装目录（包含 Stardew Valley.dll）").Trim().Trim('"')
    }
}

if (-not $GameDir -or -not (Test-Path (Join-Path $GameDir "Stardew Valley.dll"))) {
    Write-Host "[错误] 目录无效，未找到 Stardew Valley.dll：$GameDir" -ForegroundColor Red
    exit 1
}

# Ensure game is not currently running so DLL files can be deleted cleanly
$running = Get-Process -Name "StardewModdingAPI", "Stardew Valley" -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "[提示] 检测到星露谷或 SMAPI 正在运行，请先关闭游戏窗口后再运行卸载器。" -ForegroundColor Yellow
    exit 1
}

if (-not $NonInteractive) {
    Write-Host ""
    Write-Host "即将清理以下内容（不会触碰你的星露谷存档！）：" -ForegroundColor Yellow
    Write-Host "  - $GameDir\Mods\Together"
    Write-Host "  - $GameDir\Mods\AgentBridge"
    Write-Host "  - $env:USERPROFILE\.game-sidekick\stardew-valley.json"
    Write-Host "  - 桌面快捷方式「启动星露谷AI伙伴」（如存在）"
    $go = Read-Host "确认卸载请输入 Y 并回车（直接回车取消）"
    if ($go.Trim().ToUpperInvariant() -ne "Y") {
        Write-Host "已取消卸载。" -ForegroundColor DarkGray
        exit 0
    }
}

$removedAny = $false
foreach ($modName in @("Together", "AgentBridge")) {
    $target = Join-Path $GameDir "Mods\$modName"
    if (Test-Path $target) {
        Remove-Item -LiteralPath $target -Recurse -Force
        Write-Host "已移除：$target" -ForegroundColor Green
        $removedAny = $true
    }
}

$connFile = Join-Path $env:USERPROFILE ".game-sidekick\stardew-valley.json"
if (Test-Path $connFile) {
    Remove-Item -LiteralPath $connFile -Force
    Write-Host "已移除连接文件：$connFile" -ForegroundColor Green
    $removedAny = $true
}

$desktop = [Environment]::GetFolderPath("Desktop")
if ($desktop) {
    $lnk = Join-Path $desktop "启动星露谷AI伙伴.lnk"
    if (Test-Path $lnk) {
        Remove-Item -LiteralPath $lnk -Force
        Write-Host "已移除桌面快捷方式：$lnk" -ForegroundColor Green
        $removedAny = $true
    }
}

# Optional: also uninstall SMAPI if requested (off by default so other mods keep working)
$smapiZip = Join-Path $scriptDir "smapi\smapi-installer.zip"
$hasSmapiInstalled = Test-Path (Join-Path $GameDir "StardewModdingAPI.exe")
$wantRemoveSmapi = $RemoveSmapi.IsPresent
if (-not $NonInteractive -and $hasSmapiInstalled -and (Test-Path $smapiZip)) {
    Write-Host ""
    $ans = Read-Host "是否同时卸载 SMAPI？（如果你还玩其他星露谷 Mod 请直接回车保留；输入 Y 同时卸载 SMAPI）"
    if ($ans.Trim().ToUpperInvariant() -eq "Y") { $wantRemoveSmapi = $true }
}

if ($wantRemoveSmapi -and $hasSmapiInstalled -and (Test-Path $smapiZip)) {
    $tmp = Join-Path $env:TEMP ("gs-smapi-uninstall-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
    try {
        Expand-Archive -Path $smapiZip -DestinationPath $tmp -Force
        $installer = Get-ChildItem -Path $tmp -Filter "SMAPI.Installer.exe" -Recurse | Select-Object -First 1
        if ($installer) {
            Write-Host "正在调用官方 SMAPI 卸载程序..." -ForegroundColor Cyan
            & $installer.FullName --uninstall --no-prompt --game-path $GameDir
            if ($LASTEXITCODE -eq 0) {
                Write-Host "已卸载 SMAPI。" -ForegroundColor Green
                $removedAny = $true
            } else {
                Write-Host "[提示] SMAPI 卸载程序返回退出码 $LASTEXITCODE，可手动运行 SMAPI 安装器选择 Uninstall。" -ForegroundColor Yellow
            }
        }
    } finally {
        if (Test-Path $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
    }
} elseif ($wantRemoveSmapi -and $hasSmapiInstalled) {
    Write-Host "[提示] 精简版未附带 smapi-installer.zip。请使用完整版卸载 SMAPI，或运行官方 SMAPI 安装器并选择 Uninstall。" -ForegroundColor Yellow
}

Write-Host ""
if ($removedAny) {
    Write-Host "卸载完成！你的星露谷游戏本体和所有存档均完好无损。" -ForegroundColor Green
} else {
    Write-Host "未在目标目录发现已安装的 Game Sidekick 插件，无需额外清理。" -ForegroundColor DarkGray
}
