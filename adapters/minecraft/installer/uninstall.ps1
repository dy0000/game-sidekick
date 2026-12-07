param([switch]$NonInteractive, [switch]$Purge)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $HOME '.game-sidekick'))
$config = Join-Path $root 'minecraft'
if (-not $Purge -and -not $NonInteractive -and (Test-Path -LiteralPath $config)) {
    $Purge = (Read-Host "Remove adapter configuration and memory at ${config}? [y/N]") -match '^y(es)?$'
}
$connection = Join-Path $root 'minecraft-sidekick.json'
if (Test-Path -LiteralPath $connection -PathType Leaf) { Remove-Item -LiteralPath $connection -Force }
if ($Purge -and (Test-Path -LiteralPath $config -PathType Container)) {
    [IO.Directory]::Delete($config, $true)
}
Write-Host 'Minecraft Sidekick registration removed.'
