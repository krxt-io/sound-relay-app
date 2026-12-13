#requires -Version 7.4
param([string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
if (!$OutputDirectory) { $OutputDirectory = Join-Path $root artifacts }
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$null = New-Item -ItemType Directory -Force -Path $output
$project = Join-Path $root 'SoundRelay.Desktop/SoundRelay.Desktop.csproj'
[xml]$settings = Get-Content -Raw -LiteralPath $project
$version = $settings.Project.PropertyGroup.Version
$name = "Sound-Relay-v$version-Linux-x64"
$archive = Join-Path $output "$name.tar.gz"
$installer = Join-Path $output "$name-install.sh"
if (Test-Path -LiteralPath @($archive, "$archive.sha256", $installer, "$installer.sha256") | Where-Object { $_ }) {
    throw "The Linux package already exists at $archive."
}

$staging = [IO.Directory]::CreateTempSubdirectory('sound-relay-linux-')
try {
    dotnet publish $project -c Release -r linux-x64 --self-contained true -p:DebugType=None -p:NuGetAuditMode=all `
        -warnaserror:NU1900,NU1901,NU1902,NU1903,NU1904,NU1905 -o $staging.FullName
    Copy-Item -LiteralPath (Join-Path $root LICENSE) -Destination $staging.FullName
    Copy-Item -LiteralPath (Join-Path $root 'docs/linux.md') -Destination (Join-Path $staging.FullName 'README.md')
    Copy-Item -LiteralPath (Join-Path $root 'docs/relay-setup.md') -Destination $staging.FullName

    $licenses = Join-Path $staging.FullName Licenses
    $null = New-Item -ItemType Directory -Path $licenses
    Copy-Item -Path (Join-Path $root 'SoundRelay.Desktop/Licenses/*.txt') -Destination $licenses
    $assets = Get-Content -Raw -LiteralPath (Join-Path $root 'SoundRelay.Desktop/obj/project.assets.json') | ConvertFrom-Json -AsHashtable
    $deps = Get-Content -Raw -LiteralPath (Join-Path $staging.FullName 'SoundRelay.deps.json') | ConvertFrom-Json -AsHashtable
    foreach ($dependency in $deps.targets[$deps.runtimeTarget.name].Keys) {
        $package = $dependency.ToLowerInvariant() -replace '^runtimepack\.', ''
        if ($package -notmatch '^(concentus|harfbuzzsharp(\.nativeassets\.linux)?|skiasharp(\.nativeassets\.linux)?|microsoft\.(netcore|aspnetcore)\.app\.runtime\.linux-x64)/') { continue }
        $folders = $assets.packageFolders.Keys | ForEach-Object { Join-Path $_ $package }
        $folder = $folders | Where-Object { Test-Path -LiteralPath $_ -PathType Container } | Select-Object -First 1
        if (!$folder) { throw "Cannot locate the license files for $package." }
        $notices = @(Get-ChildItem -LiteralPath $folder -File | Where-Object Name -Match 'license|notice')
        if (!$notices) { throw "Missing license files for $package." }
        foreach ($notice in $notices) {
            Copy-Item -LiteralPath $notice.FullName -Destination (Join-Path $licenses "$($package.Split('/')[0])-$($notice.Name)")
        }
    }

    $file = [IO.File]::Open($archive, [IO.FileMode]::CreateNew)
    try {
        $gzip = [IO.Compression.GZipStream]::new($file, [IO.Compression.CompressionLevel]::Optimal, $true)
        try {
            $tar = [System.Formats.Tar.TarWriter]::new($gzip, $true)
            try {
                foreach ($item in Get-ChildItem -LiteralPath $staging.FullName -File -Recurse) {
                    $relative = [IO.Path]::GetRelativePath($staging.FullName, $item.FullName).Replace('\', '/')
                    $entry = [System.Formats.Tar.PaxTarEntry]::new('RegularFile', "$name/$relative")
                    $entry.Mode = if ($relative -in 'SoundRelay', 'createdump') { 'UserRead,UserWrite,UserExecute,GroupRead,GroupExecute,OtherRead,OtherExecute' }
                        else { 'UserRead,UserWrite,GroupRead,OtherRead' }
                    $entry.DataStream = $item.OpenRead()
                    try { $tar.WriteEntry($entry) }
                    finally { $entry.DataStream.Dispose() }
                }
            }
            finally { $tar.Dispose() }
        }
        finally { $gzip.Dispose() }
    }
    finally { $file.Dispose() }
    $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $([IO.Path]::GetFileName($archive))" | Set-Content -LiteralPath "$archive.sha256" -Encoding ascii
    $header = (Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot install-linux.sh)).Replace("`r`n", "`n").
        Replace('@PAYLOAD_SHA256@', $hash).Replace('@RELEASE_VERSION@', $version)
    $file = [IO.File]::Open($installer, [IO.FileMode]::CreateNew)
    try {
        $file.Write([Text.Encoding]::UTF8.GetBytes($header.TrimEnd() + "`n"))
        $compressed = [IO.File]::OpenRead($archive)
        try { $compressed.CopyTo($file) }
        finally { $compressed.Dispose() }
    }
    finally { $file.Dispose() }
    $installerHash = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToLowerInvariant()
    "$installerHash  $([IO.Path]::GetFileName($installer))" | Set-Content -LiteralPath "$installer.sha256" -Encoding ascii
    Write-Output $archive
    Write-Output $installer
}
finally {
    $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar)
    if ($staging.Parent.FullName -eq $temp -and $staging.Name.StartsWith('sound-relay-linux-')) { $staging.Delete($true) }
}
