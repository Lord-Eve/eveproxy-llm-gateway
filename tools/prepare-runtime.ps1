param()
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$repoRoot = Split-Path $PSScriptRoot -Parent
# Assembles the private .NET runtime that DeepSeekDesktop.exe loads from runtime\ (AppHostRelativeDotNet):
# the official Windows Desktop and ASP.NET Core runtime archives pinned in vendor/runtime-lock.json,
# merged into one .NET installation layout under artifacts/runtime.
$lock = Get-Content (Join-Path $repoRoot 'vendor/runtime-lock.json') -Raw | ConvertFrom-Json
$version = [string]$lock.version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'vendor/runtime-lock.json must pin a numeric .NET runtime version.' }
$frameworks = @('Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App', 'Microsoft.AspNetCore.App')
$artifacts = Join-Path $repoRoot 'artifacts'
$destination = Join-Path $artifacts 'runtime'
if ((Test-Path $destination) -and ((Get-Item -LiteralPath $destination).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'The runtime output cannot be a directory link.' }
if (Test-Path $destination) { Remove-Item $destination -Recurse -Force }
New-Item $destination -ItemType Directory -Force | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$archives = @($lock.archives)
if ($archives.Count -ne 2) { throw 'Expected the Windows Desktop and ASP.NET Core runtime archives.' }
$kinds = @()
foreach ($archive in $archives) {
    $url = [string]$archive.url
    $name = $url.Substring($url.LastIndexOf('/') + 1)
    if (!$url.StartsWith('https://builds.dotnet.microsoft.com/dotnet/') -or !($name -match ('^(windowsdesktop|aspnetcore)-runtime-' + [regex]::Escape($version) + '-win-x64\.zip$'))) {
        throw "Unexpected runtime archive: $url"
    }
    $kind = $Matches[1]
    if ($kind -in $kinds) { throw "Duplicate runtime archive: $kind" }
    $kinds += $kind
    $expected = ([string]$archive.sha512).ToLowerInvariant()
    if ($expected -notmatch '^[0-9a-f]{128}$') { throw "Invalid SHA-512 for $name." }
    $archivePath = Join-Path $repoRoot ('vendor/' + $name)
    if (!(Test-Path $archivePath) -or (Get-FileHash $archivePath -Algorithm SHA512).Hash.ToLowerInvariant() -ne $expected) {
        $partial = $archivePath + '.part'
        if (Test-Path $partial) { Remove-Item $partial -Force }
        Invoke-WebRequest -Uri $url -OutFile $partial -UseBasicParsing
        if ((Get-FileHash $partial -Algorithm SHA512).Hash.ToLowerInvariant() -ne $expected) {
            Remove-Item $partial -Force
            throw "Runtime archive SHA-512 mismatch: $name"
        }
        Move-Item $partial $archivePath -Force
    }
    $extract = Join-Path ([IO.Path]::GetTempPath()) ('eveproxy-runtime-' + [Guid]::NewGuid().ToString('N'))
    try {
        [IO.Compression.ZipFile]::ExtractToDirectory($archivePath, $extract)
        foreach ($file in Get-ChildItem $extract -Recurse -File) {
            $relative = $file.FullName.Substring($extract.Length + 1)
            $parts = $relative.Split([char[]]@('\', '/'))
            if ($parts.Count -eq 1) {
                # The dotnet.exe muxer is not needed by an application host; notices are kept per archive.
                if ($relative -eq 'dotnet.exe') { continue }
                if ($relative -notin @('LICENSE.txt', 'ThirdPartyNotices.txt')) { throw "Unexpected file in ${name}: $relative" }
                Copy-Item $file.FullName (Join-Path $destination ($kind + '-' + $relative))
                continue
            }
            if ($parts[0] -notin @('host', 'shared')) { throw "Unexpected folder in ${name}: $relative" }
            $target = Join-Path $destination $relative
            if (Test-Path $target) {
                # Both archives carry the same host and base runtime; they must be byte-identical.
                if ((Get-FileHash $target -Algorithm SHA256).Hash -ne (Get-FileHash $file.FullName -Algorithm SHA256).Hash) { throw "The runtime archives disagree on $relative." }
                continue
            }
            New-Item (Split-Path $target -Parent) -ItemType Directory -Force | Out-Null
            Copy-Item $file.FullName $target
        }
    } finally {
        if (Test-Path $extract) { Remove-Item $extract -Recurse -Force }
    }
}
# Exactly one host resolver and one version of each framework, all at the pinned version.
$fxr = @(Get-ChildItem (Join-Path $destination 'host/fxr') -Directory)
if ($fxr.Count -ne 1 -or $fxr[0].Name -ne $version -or !(Test-Path (Join-Path $fxr[0].FullName 'hostfxr.dll'))) { throw 'The private runtime must contain exactly the pinned hostfxr.' }
$shared = @(Get-ChildItem (Join-Path $destination 'shared') -Directory | ForEach-Object { $_.Name } | Sort-Object)
if (Compare-Object $shared ($frameworks | Sort-Object)) { throw ('The private runtime must contain exactly ' + ($frameworks -join ', ') + '.') }
foreach ($framework in $frameworks) {
    $versions = @(Get-ChildItem (Join-Path $destination ('shared/' + $framework)) -Directory)
    if ($versions.Count -ne 1 -or $versions[0].Name -ne $version) { throw "$framework must be present at exactly $version." }
}
Write-Host ('Private .NET runtime ' + $version + ' prepared in ' + $destination)
