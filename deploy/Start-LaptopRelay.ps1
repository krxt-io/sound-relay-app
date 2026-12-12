param(
    [switch]$PrepareOnly,
    [ValidateSet('tab', 'relay')] [string]$SmokeTest,
    [string]$AppPath
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$config = Join-Path $PSScriptRoot '.env.laptop'
if (!(Test-Path -LiteralPath $config)) {
    $bytes = [byte[]]::new(32)
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    $token = [BitConverter]::ToString($bytes).Replace('-', '')
    @(
        'SOUND_RELAY_DOMAIN=localhost'
        "SOUND_RELAY_HOSTED_TOKEN=$token"
        'SOUND_RELAY_MAX_ROOMS=1'
        'SOUND_RELAY_MAX_LISTENERS=8'
        'SOUND_RELAY_MAX_LISTENERS_PER_ROOM=8'
    ) | Set-Content -LiteralPath $config -Encoding ascii
}
if ($env:SOUND_RELAY_HOSTED_TOKEN -or $env:SOUND_RELAY_HOSTED_TOKEN_FILE) {
    throw 'Open a new PowerShell window without publishing credentials before starting the laptop relay.'
}
$tokenLine = Select-String -LiteralPath $config -Pattern '^SOUND_RELAY_HOSTED_TOKEN=([A-Fa-f0-9]{64})$'
if (@($tokenLine).Count -ne 1) { throw 'The laptop relay configuration needs one publishing token.' }
$token = $tokenLine.Matches[0].Groups[1].Value

$compose = @('compose', '--project-name', 'sound-relay-laptop', '--env-file', $config,
             '-f', "$PSScriptRoot/compose.yaml", '-f', "$PSScriptRoot/compose.laptop.yaml")
$docker = (Get-Command docker.exe -ErrorAction SilentlyContinue).Source
if (!$docker) { $docker = Join-Path $env:ProgramFiles 'Docker/Docker/resources/bin/docker.exe' }
& $docker @compose up -d --build --wait --wait-timeout 60
if ($LASTEXITCODE -ne 0) { throw 'Docker could not start the laptop relay. Check that Docker Desktop is running.' }
$local = 'http://127.0.0.1:43881'
if ((Invoke-WebRequest "$local/healthz" -UseBasicParsing -TimeoutSec 5).StatusCode -ne 204) {
    throw 'The laptop Docker relay did not pass its loopback health check.'
}
Write-Host 'Docker relay is healthy.'
if ($PrepareOnly) { return }

if (!$AppPath) {
    $desktop = [Environment]::GetFolderPath('DesktopDirectory')
    $shortcut = Join-Path $desktop 'Sound Relay.lnk'
    if (!(Test-Path -LiteralPath $shortcut)) { throw 'Install Sound Relay or pass the path to SoundRelay.exe with -AppPath.' }
    $AppPath = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcut).TargetPath
}
$app = (Resolve-Path -LiteralPath $AppPath).Path
if ([IO.Path]::GetFileName($app) -ine 'SoundRelay.exe') { throw 'Select the Sound Relay desktop executable.' }
$cloudflared = Join-Path (Split-Path -Parent $app) 'cloudflared.exe'
if ((Get-FileHash -LiteralPath $cloudflared -Algorithm SHA256).Hash -ine
    '555b46c85582461d189cac30d14ad05480d612613801be9f110b8ce08c5b2113') {
    throw 'The Cloudflare helper does not match the Sound Relay release checksum.'
}

$log = [IO.Path]::GetTempFileName()
$outputLog = [IO.Path]::GetTempFileName()
$settings = [IO.Path]::GetTempFileName()
$tunnel = $null
$previousPublic = $env:SOUND_RELAY_PUBLIC_URL
$previousHosted = $env:SOUND_RELAY_HOSTED_URL
$previousPool = $env:SOUND_RELAY_HOSTED_URLS

function Get-TunnelOrigin($Connector, [string]$AddressPattern, [int]$TimeoutSeconds) {
    $deadline = [datetime]::UtcNow.AddSeconds($TimeoutSeconds)
    $candidate = $null
    do {
        if ($Connector.HasExited) { return }
        if (!$candidate) {
            $messages = (Get-Content -Raw -LiteralPath $log) + (Get-Content -Raw -LiteralPath $outputLog)
            if ($messages -match $AddressPattern) { $candidate = 'https://' + $Matches[1] }
        }
        if ($candidate) {
            try {
                if ((Invoke-WebRequest "$candidate/healthz" -UseBasicParsing -TimeoutSec 3 -MaximumRedirection 0).StatusCode -eq 204) { return $candidate }
            } catch { }
        }
        Start-Sleep -Milliseconds 500
    } while ([datetime]::UtcNow -lt $deadline)
}

function Stop-Connector($Connector) {
    if (!$Connector) { return }
    if (!$Connector.HasExited) { $Connector.Kill(); $Connector.WaitForExit() }
    $Connector.Dispose()
}

try {
    '{}' | Set-Content -LiteralPath $settings -Encoding ascii
    $tunnel = Start-Process -FilePath $cloudflared -ArgumentList @(
        'tunnel', '--no-autoupdate', '--protocol', 'auto', '--config', ('"' + $settings + '"'), '--url', $local
    ) -RedirectStandardError $log -RedirectStandardOutput $outputLog -WindowStyle Hidden -PassThru
    $origin = Get-TunnelOrigin $tunnel 'https://([a-z0-9-]+\.trycloudflare\.com)' 24
    if (!$origin) {
        Stop-Connector $tunnel
        $tunnel = $null
        $ssh = Join-Path ([Environment]::GetFolderPath('System')) 'OpenSSH/ssh.exe'
        if (Test-Path -LiteralPath $ssh) {
            Write-Host 'Cloudflare is taking too long. Trying the free backup tunnel.'
            # Published ED25519 key also pinned in SoundRelay/OnlineShare.cs.
            'localhost.run ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAILVqOuSMnyeGDVO1lG6EaG5In/dXABCchhmHKkuRU2s9' |
                Set-Content -LiteralPath $settings -Encoding ascii
            $knownHosts = $settings.Replace('\', '/')
            $tunnel = Start-Process -FilePath $ssh -ArgumentList @(
                '-F', 'NUL', '-n', '-T', '-o', 'BatchMode=yes', '-o', 'StrictHostKeyChecking=yes',
                '-o', ('UserKnownHostsFile="' + $knownHosts + '"'), '-o', 'GlobalKnownHostsFile=none',
                '-o', 'HostKeyAlgorithms=ssh-ed25519', '-o', 'UpdateHostKeys=no', '-o', 'IdentityFile=none',
                '-o', 'IdentityAgent=none', '-o', 'ExitOnForwardFailure=yes', '-o', 'ConnectTimeout=8',
                '-o', 'ServerAliveInterval=15', '-o', 'ServerAliveCountMax=3',
                '-R', '80:127.0.0.1:43881', 'nokey@localhost.run', '--', '--output', 'json'
            ) -RedirectStandardError $log -RedirectStandardOutput $outputLog -WindowStyle Hidden -PassThru
            $origin = Get-TunnelOrigin $tunnel '"subject"\s*:\s*"([a-z0-9-]+\.app\.lhr\.life)"' 25
        }
    }
    if (!$origin) {
        throw 'The Docker relay is running, but a free public tunnel could not be reached. Start the launcher again in a moment.'
    }

    $env:SOUND_RELAY_PUBLIC_URL = $null
    $env:SOUND_RELAY_HOSTED_URLS = $null
    $env:SOUND_RELAY_HOSTED_URL = $origin
    $env:SOUND_RELAY_HOSTED_TOKEN = $token
    Write-Host 'Public relay is ready. Copy the listening link from Sound Relay after starting your share.'
    if ($SmokeTest) {
        $project = Join-Path $PSScriptRoot '../SoundRelay.Tests'
        $test = if ($SmokeTest -eq 'tab') { '--internet-tab' } else { '--hosted-proxy' }
        dotnet run --project $project -c Release --no-build -- $test
        if ($LASTEXITCODE -ne 0) { throw "The public $SmokeTest smoke test failed." }
    } else {
        $process = Start-Process -FilePath $app -WorkingDirectory (Split-Path -Parent $app) -PassThru
        $process.WaitForExit()
    }
} finally {
    $env:SOUND_RELAY_HOSTED_TOKEN = $null
    $env:SOUND_RELAY_PUBLIC_URL = $previousPublic
    $env:SOUND_RELAY_HOSTED_URL = $previousHosted
    $env:SOUND_RELAY_HOSTED_URLS = $previousPool
    Stop-Connector $tunnel
    Remove-Item -LiteralPath $log,$outputLog,$settings -Force
}
