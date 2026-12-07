param(
    [string]$GameDir = "",
    [switch]$NonInteractive,
    [switch]$RemoveConnection
)

$ErrorActionPreference = "Stop"
$connFile = Join-Path $env:USERPROFILE ".game-sidekick\dont-starve-together.json"

function Find-DstDir {
    if (Test-Path -LiteralPath $connFile -PathType Leaf) {
        try {
            $recorded = (Get-Content -LiteralPath $connFile -Raw -Encoding UTF8 | ConvertFrom-Json).game_dir
            if ($recorded -and (Test-Path -LiteralPath (Join-Path $recorded "mods") -PathType Container)) {
                return $recorded
            }
        } catch {}
    }
    $roots = @()
    foreach ($key in @("HKCU:\Software\Valve\Steam", "HKLM:\SOFTWARE\WOW6432Node\Valve\Steam", "HKLM:\SOFTWARE\Valve\Steam")) {
        $steam = Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue
        $roots += @($steam.SteamPath, $steam.InstallPath)
    }
    $roots += @("${env:ProgramFiles(x86)}\Steam", "$env:ProgramFiles\Steam", "D:\Steam", "E:\Steam",
        "D:\SteamLibrary", "E:\SteamLibrary", "F:\SteamLibrary")
    $libraries = foreach ($root in ($roots | Where-Object { $_ } | Select-Object -Unique)) {
        $root
        $vdf = Join-Path $root "steamapps\libraryfolders.vdf"
        if (Test-Path -LiteralPath $vdf -PathType Leaf) {
            foreach ($match in [regex]::Matches((Get-Content -LiteralPath $vdf -Raw), '"path"\s+"([^"]+)"')) {
                $match.Groups[1].Value.Replace('\\', '\')
            }
        }
    }
    foreach ($library in $libraries) {
        $candidate = Join-Path $library "steamapps\common\Don't Starve Together"
        if (Test-Path -LiteralPath (Join-Path $candidate "mods") -PathType Container) { return $candidate }
    }
}

if (-not $GameDir) {
    $GameDir = Find-DstDir
    if (-not $NonInteractive) {
        if ($GameDir) {
            Write-Host "自动检测到饥荒联机版目录：$GameDir"
            $answer = Read-Host "直接回车使用该目录，或输入其他安装目录"
            if ($answer.Trim()) { $GameDir = $answer.Trim().Trim('"') }
        } else {
            $GameDir = (Read-Host "请输入饥荒联机版安装目录（包含 mods 文件夹）").Trim().Trim('"')
        }
    }
}

if (-not $GameDir -or -not (Test-Path -LiteralPath (Join-Path $GameDir "mods") -PathType Container)) {
    throw "目录无效，未找到 mods：$GameDir"
}
$root = (Resolve-Path -LiteralPath $GameDir).ProviderPath
$mods = Get-Item -LiteralPath (Join-Path $root "mods") -Force
$target = Join-Path $mods.FullName "game-sidekick-dst"
$installed = Get-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue
if (($mods.Attributes -band [IO.FileAttributes]::ReparsePoint) -or ($installed -and (
    -not $installed.PSIsContainer -or ($installed.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    $installed.FullName -ne (Join-Path $root "mods\game-sidekick-dst")
))) {
    throw "卸载目标不是安装目录下的普通文件夹：$target"
}

if (-not $NonInteractive) {
    Write-Host "即将卸载：$target"
    if ((Read-Host "确认卸载请输入 Y（直接回车取消）").Trim() -ine "Y") { return }
    if (-not $RemoveConnection -and (Test-Path -LiteralPath $connFile -PathType Leaf)) {
        $RemoveConnection = (Read-Host "同时删除本地控制台连接配置？输入 Y 删除（默认保留）").Trim() -ieq "Y"
    }
}

if ($installed) {
    Remove-Item -LiteralPath $installed.FullName -Recurse -Force
    Write-Host "已移除模组：$target"
} else {
    Write-Host "未找到已安装的模组：$target"
}
if ($RemoveConnection -and (Test-Path -LiteralPath $connFile -PathType Leaf)) {
    Remove-Item -LiteralPath $connFile -Force
    Write-Host "已移除连接配置：$connFile"
}
