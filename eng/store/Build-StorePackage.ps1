param(
    [Parameter(Mandatory)] [string]$PublishDirectory,
    [Parameter(Mandatory)] [string]$MakeAppx,
    [Parameter(Mandatory)] [string]$OutputPackage,
    [string]$IdentityName,
    [string]$Publisher,
    [string]$PublisherDisplayName,
    [string]$DisplayName = 'Sound Relay'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Add-Type -AssemblyName System.Drawing.Common
$publish = (Resolve-Path -LiteralPath $PublishDirectory).Path
$packTool = (Resolve-Path -LiteralPath $MakeAppx).Path
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPackage)
if ([IO.Path]::GetExtension($output) -ne '.msix') { throw 'The output must be an .msix file.' }
if (Test-Path -LiteralPath $output) { throw 'Choose an unused output filename.' }
$projectRoot = (Resolve-Path "$PSScriptRoot/../..").Path
$hasIdentity = $PSBoundParameters.ContainsKey('IdentityName') -or $PSBoundParameters.ContainsKey('Publisher') -or $PSBoundParameters.ContainsKey('PublisherDisplayName')
if ($hasIdentity -and ([string]::IsNullOrWhiteSpace($IdentityName) -or [string]::IsNullOrWhiteSpace($Publisher) -or [string]::IsNullOrWhiteSpace($PublisherDisplayName))) {
    throw 'Provide all three Product identity values from Partner Center.'
}

[xml]$manifest = Get-Content -Raw -LiteralPath "$PSScriptRoot/AppxManifest.xml"
if ($hasIdentity) {
    $manifest.Package.Identity.Name = $IdentityName
    $manifest.Package.Identity.Publisher = $Publisher
    $manifest.Package.Properties.PublisherDisplayName = $PublisherDisplayName
}
$manifest.Package.Properties.DisplayName = $DisplayName
$manifest.Package.Applications.Application.VisualElements.DisplayName = $DisplayName
[xml]$project = Get-Content -Raw -LiteralPath "$projectRoot/SoundRelay/SoundRelay.csproj"
$version = [version]$project.Project.PropertyGroup.Version
$packageVersion = [version]::new($version.Major, $version.Minor, $version.Build, 0)
$manifest.Package.Identity.Version = $packageVersion.ToString()
if ([version](Get-Item -LiteralPath "$publish/SoundRelay.exe").VersionInfo.FileVersion -ne $packageVersion) {
    throw 'The Windows release executable does not match the source package version.'
}
if ((Get-FileHash -LiteralPath "$publish/cloudflared.exe").Hash -ine '555b46c85582461d189cac30d14ad05480d612613801be9f110b8ce08c5b2113') {
    throw 'The bundled tunnel helper does not match the approved release checksum.'
}

$stage = [IO.Directory]::CreateTempSubdirectory('sound-relay-msix-').FullName
try {
    Copy-Item -LiteralPath "$publish/SoundRelay.exe","$publish/cloudflared.exe","$publish/Licenses" -Destination $stage -Recurse
    Copy-Item -LiteralPath "$projectRoot/LICENSE" -Destination $stage
    $assets = New-Item -ItemType Directory -Path "$stage/Assets"
    $logo = [Drawing.Image]::FromFile("$projectRoot/Branding/Sound-Relay-Icon.png")
    try {
        foreach ($asset in @(@{ Name = 'StoreLogo'; Size = 50 }, @{ Name = 'Square44x44Logo'; Size = 44 }, @{ Name = 'Square150x150Logo'; Size = 150 })) {
            $bitmap = [Drawing.Bitmap]::new($asset.Size, $asset.Size)
            try {
                $graphics = [Drawing.Graphics]::FromImage($bitmap)
                try {
                    $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                    $graphics.DrawImage($logo, 0, 0, $asset.Size, $asset.Size)
                } finally { $graphics.Dispose() }
                $bitmap.Save((Join-Path $assets "$($asset.Name).png"), [Drawing.Imaging.ImageFormat]::Png)
            } finally { $bitmap.Dispose() }
        }
    } finally { $logo.Dispose() }
    $manifest.Save("$stage/AppxManifest.xml")
    & $packTool pack /d $stage /p $output /h SHA256
    if ($LASTEXITCODE -ne 0) { throw 'MakeAppx could not create a valid package.' }
    $sha = (Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash.ToLowerInvariant()
    "$sha  $([IO.Path]::GetFileName($output))" | Set-Content -LiteralPath "$output.sha256" -Encoding ascii
} finally {
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar)
    $stagePath = (Resolve-Path -LiteralPath $stage).Path
    if ([IO.Path]::GetDirectoryName($stagePath) -eq $tempRoot -and [IO.Path]::GetFileName($stagePath) -like 'sound-relay-msix-*') {
        Remove-Item -LiteralPath $stagePath -Recurse -Force
    }
}
