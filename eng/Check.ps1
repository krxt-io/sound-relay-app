$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    $PSNativeCommandUseErrorActionPreference = $false
    $pattern = 'gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,}|-----BEGIN ([A-Z ]+ )?PRIVATE KEY-----|https://[A-Za-z0-9-]+[.]trycloudflare[.]com[/#]+[0-9a-fA-F]{64}'
    $matchesFound = git grep --cached -I -l -E -e $pattern -- . ':!eng/Check.ps1'
    if ($LASTEXITCODE -eq 0) { throw "Possible committed credentials in: $($matchesFound -join ', ')" }
    if ($LASTEXITCODE -ne 1) { throw 'Tracked-file secret scan failed.' }
    $PSNativeCommandUseErrorActionPreference = $true
    dotnet restore SoundRelay.slnx -p:NuGetAuditMode=all -warnaserror:NU1900,NU1901,NU1902,NU1903,NU1904,NU1905
    dotnet build SoundRelay.slnx -c Release --no-restore
    dotnet run --project SoundRelay.Tests -c Release --no-build -- --ci
}
finally { Pop-Location }
