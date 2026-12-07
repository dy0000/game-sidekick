param([switch]$NonInteractive)

$ErrorActionPreference = 'Stop'
$nodeRequired = 'Install Node.js 20.12 or newer first.'
if (-not (Get-Command node -ErrorAction SilentlyContinue)) { throw $nodeRequired }
node -e "const [major, minor] = process.versions.node.split('.').map(Number); process.exit(major > 20 || major === 20 && minor >= 12 ? 0 : 1)"
if ($LASTEXITCODE -ne 0) { throw $nodeRequired }

$adapter = Join-Path $PSScriptRoot 'adapters/minecraft'
if (-not (Test-Path -LiteralPath (Join-Path $adapter 'package.json'))) {
    $adapter = Split-Path -Parent $PSScriptRoot
}
Push-Location -LiteralPath $adapter
try {
    npm.cmd install --omit=dev --no-package-lock
    if ($LASTEXITCODE -ne 0) { throw "npm install failed ($LASTEXITCODE)." }
} finally {
    Pop-Location
}

$config = Join-Path $HOME '.game-sidekick/minecraft'
New-Item -ItemType Directory -Force -Path $config | Out-Null
$envFile = Join-Path $config '.env'
if (-not $NonInteractive -and -not (Test-Path -LiteralPath $envFile)) {
    $secret = Read-Host 'Optional DeepSeek API key (Enter for offline mode)' -AsSecureString
    if ($secret.Length -gt 0) {
        $key = [Net.NetworkCredential]::new('', $secret).Password
        if ($key -notmatch '^[a-zA-Z0-9._:/+=-]+$') { throw 'Enter a single API key without spaces or quotes.' }
        [IO.File]::WriteAllText($envFile, "DEEPSEEK_API_KEY=$key" + [char]10, [Text.UTF8Encoding]::new($false))
    }
}
Write-Host "Minecraft Sidekick is installed. Config: $config"
