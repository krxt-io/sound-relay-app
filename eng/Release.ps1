param([Parameter(Mandatory)] [string]$Tag)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    if ($Tag -cnotmatch '^v\d+\.\d+\.\d+$') { throw 'Expected a version tag such as v1.1.0.' }
    [xml]$project = Get-Content SoundRelay/SoundRelay.csproj -Raw
    $version = $project.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
    if ($Tag -cne "v$version") { throw 'Tag and app version must match.' }
    $staging = Join-Path (Get-Location) 'artifacts-staging'
    $output = Join-Path (Get-Location) 'artifacts'
    if ((Test-Path -LiteralPath $staging) -or (Test-Path -LiteralPath $output)) { throw 'Use a clean checkout for packaging.' }
    $null = New-Item -ItemType Directory -Path $output
    dotnet publish SoundRelay -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:NuGetAuditMode=all -warnaserror:NU1900,NU1901,NU1902,NU1903,NU1904,NU1905 -o $staging
    Copy-Item -LiteralPath README.md, CONTRIBUTING.md, SECURITY.md -Destination $staging
    foreach ($asset in @('Branding/Sound-Relay-Icon.svg', 'docs/sound-relay-windows.png')) {
        $destination = Join-Path $staging $asset
        $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination)
        Copy-Item -LiteralPath $asset -Destination $destination
    }
    Copy-Item -LiteralPath Licenses -Destination $staging -Recurse
    $licenses = Join-Path $staging 'Licenses'
    $assets = Get-Content -LiteralPath SoundRelay/obj/project.assets.json -Raw | ConvertFrom-Json -AsHashtable
    $packages = @($assets.packageFolders.Keys)
    $runtime = $assets.project.frameworks.Values.downloadDependencies
    if (!$runtime) { throw 'The self-contained runtime package list was unavailable.' }
    foreach ($dependency in $runtime) {
        $package = $dependency.name.ToLowerInvariant()
        $resolvedVersion = ($dependency.version -split ',')[0].Trim('[', ']', ' ')
        $folder = $packages | ForEach-Object { Join-Path $_ "$package/$resolvedVersion" } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Container } | Select-Object -First 1
        if (!$folder) { throw "Cannot locate the runtime notices for $package $resolvedVersion." }
        $notices = @(Get-ChildItem -LiteralPath $folder -File | Where-Object Name -Match 'license|notice')
        if (!$notices) { throw "Missing runtime notices for $package $resolvedVersion." }
        $notices | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $licenses "$package-$($_.Name)") }
    }
    $tensors = $packages | ForEach-Object { Join-Path $_ 'system.numerics.tensors/9.0.0' } |
        Where-Object { Test-Path -LiteralPath $_ -PathType Container } | Select-Object -First 1
    Get-ChildItem -LiteralPath $tensors -File | Where-Object Name -Match 'license|notice' |
        ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $licenses "system.numerics.tensors-$($_.Name)") }
    $add = Join-Path $PSScriptRoot 'Add-ReleaseDependencies.ps1'
    if (Test-Path -LiteralPath $add) { & $add -Destination $staging }
    $name = "Sound-Relay-$Tag-Windows-x64.zip"
    $archive = Join-Path $output $name
    [IO.Compression.ZipFile]::CreateFromDirectory($staging, $archive)
    "$((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant())  $name" |
        Set-Content -LiteralPath (Join-Path $output "$name.sha256") -Encoding ascii
}
finally { Pop-Location }
