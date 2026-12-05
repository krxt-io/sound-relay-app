param([Parameter(Mandatory)] [string]$Destination)
$ErrorActionPreference = 'Stop'
$version = '2026.11.2'
$exe = Join-Path $Destination 'cloudflared.exe'
$license = Join-Path $Destination 'Licenses/Cloudflared.txt'
$assets = "https://github.com/cloudflare/cloudflared/releases/download/$version"
Invoke-WebRequest -Uri "$assets/cloudflared-windows-amd64.exe" -OutFile $exe -TimeoutSec 90
if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -ine '555b46c85582461d189cac30d14ad05480d612613801be9f110b8ce08c5b2113') {
    throw 'Cloudflared SHA-256 verification failed.'
}
Invoke-WebRequest -Uri "https://raw.githubusercontent.com/cloudflare/cloudflared/$version/LICENSE" -OutFile $license -TimeoutSec 30
