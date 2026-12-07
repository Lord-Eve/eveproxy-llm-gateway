$ErrorActionPreference = 'Stop'
Import-Module Microsoft.PowerShell.Utility
$repoRoot = Split-Path $PSScriptRoot -Parent

# Exercise the actual workflow scripts with an in-memory GitHub and temporary files.
function Get-WorkflowScript([string]$Name) {
    $lines = [IO.File]::ReadAllLines((Join-Path $repoRoot '.github/workflows/release.yml'))
    $insideStep = $false
    $insideRun = $false
    $body = [Collections.Generic.List[string]]::new()
    foreach ($line in $lines) {
        if ($line -eq "      - name: $Name") { $insideStep = $true; continue }
        if (!$insideStep) { continue }
        if (!$insideRun) {
            if ($line -eq '        run: |') { $insideRun = $true }
            continue
        }
        if ($line.StartsWith('          ')) { $body.Add($line.Substring(10)) }
        elseif (!$line.Trim()) { $body.Add('') }
        else { break }
    }
    if (!$body.Count) { throw "Workflow script not found: $Name" }
    [scriptblock]::Create(($body -join "`n"))
}

$checkScript = Get-WorkflowScript 'Check existing release'
$publishScript = Get-WorkflowScript 'Publish release'
$package = 'EveProxy-0.4.1-win-x64'
$zipName = "$package.zip"
$hashName = "$zipName.sha256"
$manifestName = "$package.manifest.json"
$componentNames = @('app', 'runtime', 'engine') | ForEach-Object { "$package-$_.zip" }
$splitNames = @($componentNames) + $manifestName
$allNames = @($zipName, $hashName) + $splitNames
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
# A component package with one file per name, and the manifest that lists those files.
function New-Component([string]$Path, [hashtable]$Files) {
    $archive = [IO.Compression.ZipFile]::Open($Path, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in $Files.Keys) {
            $writer = [IO.StreamWriter]::new($archive.CreateEntry("$package/$name").Open())
            try { $writer.Write($Files[$name]) } finally { $writer.Dispose() }
        }
    } finally { $archive.Dispose() }
}
$componentFiles = @{ app = @{ 'EveProxy.exe' = 'app' }; runtime = @{ 'runtime/host/fxr/10.0.15/hostfxr.dll' = 'fxr' }; engine = @{ 'engine/ds-free-api.exe' = 'engine' } }
function Get-TextHash([string]$Text) { Get-Hash ([Text.Encoding]::UTF8.GetBytes($Text)) }
# Full packages as bytes. A rebuild has the same files in different ZIP bytes (here: other separators and compression,
# as Compress-Archive in Windows PowerShell writes `\`); a different build has different files.
function New-ZipBytes([hashtable]$Files, [string]$Separator, [IO.Compression.CompressionLevel]$Level) {
    $stream = [IO.MemoryStream]::new()
    $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $true)
    try {
        [void]$archive.CreateEntry("$package$Separator")
        foreach ($name in $Files.Keys | Sort-Object) {
            $writer = [IO.StreamWriter]::new($archive.CreateEntry("$package$Separator$($name.Replace('/', $Separator))", $Level).Open())
            try { $writer.Write($Files[$name]) } finally { $writer.Dispose() }
        }
    } finally { $archive.Dispose() }
    $stream.ToArray()
}
$packageFiles = @{}
foreach ($component in $componentFiles.Values) { foreach ($name in $component.Keys) { $packageFiles[$name] = $component[$name] } }
$localBytes = New-ZipBytes $packageFiles '\' ([IO.Compression.CompressionLevel]::Optimal)
$remoteBytes = New-ZipBytes $packageFiles '/' ([IO.Compression.CompressionLevel]::NoCompression)
$differentFiles = @{} + $packageFiles; $differentFiles['EveProxy.exe'] = 'an earlier build'
$differentBytes = New-ZipBytes $differentFiles '/' ([IO.Compression.CompressionLevel]::NoCompression)
function Get-Hash([byte[]]$Bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { ([BitConverter]::ToString($sha.ComputeHash($Bytes))).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}
$localChecksum = "$(Get-Hash $localBytes)  $zipName`n"
$remoteChecksum = "$(Get-Hash $remoteBytes)  $zipName`n"
function New-Release([string[]]$Names = @(), [bool]$Draft = $false, [int]$Size = 20) {
    @{ draft = $Draft; assets = @($Names | ForEach-Object { @{ name = $_; size = $Size } }) }
}
function Assert([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}

function Invoke-Scenario {
    param(
        [string]$Name,
        [scriptblock]$Code,
        [object[]]$Responses,
        [scriptblock]$Verify,
        [string]$ExpectedError = '',
        [int]$CreateExit = 0,
        [int]$UploadExit = 0,
        [int]$DownloadExit = 0,
        [string]$DownloadChecksum = $localChecksum,
        [string]$Tag = 'v0.4.1',
        [string]$PublishedManifest = '',
        [bool]$PublishedComponentDiffers = $false,
        [bool]$SplitBuild = $true,
        [bool]$PublishedZipDiffers = $false
    )
    $tempRoot = Join-Path ([IO.Path]::GetTempPath()) ('release-check-' + [Guid]::NewGuid().ToString('N'))
    New-Item $tempRoot -ItemType Directory | Out-Null
    $saved = @{}
    foreach ($key in @('RELEASE_TAG', 'GITHUB_API_URL', 'GITHUB_REPOSITORY', 'GITHUB_OUTPUT', 'GH_TOKEN', 'RUNNER_TEMP')) {
        $saved[$key] = [Environment]::GetEnvironmentVariable($key)
    }
    Push-Location $tempRoot
    try {
        $env:RELEASE_TAG = $Tag
        $env:GITHUB_API_URL = 'https://api.example.invalid'
        $env:GITHUB_REPOSITORY = 'fixture/desktop'
        $env:GITHUB_OUTPUT = Join-Path $tempRoot 'output.txt'
        $env:GH_TOKEN = 'fake-token-never-sent'
        $env:RUNNER_TEMP = $tempRoot
        New-Item 'dist', 'docs/releases' -ItemType Directory -Force | Out-Null
        [IO.File]::WriteAllBytes((Join-Path $tempRoot "dist/$zipName"), $localBytes)
        [IO.File]::WriteAllText((Join-Path $tempRoot "dist/$hashName"), $localChecksum)
        [IO.File]::WriteAllText((Join-Path $tempRoot 'docs/releases/v0.4.1.md'), 'fixture')
        $manifest = [ordered]@{ version = '0.4.1'; components = [ordered]@{} }
        foreach ($component in @('app', 'runtime', 'engine')) {
            New-Component (Join-Path $tempRoot "dist/$package-$component.zip") $componentFiles[$component]
            $files = [ordered]@{}
            foreach ($fileName in $componentFiles[$component].Keys) { $files[$fileName] = Get-TextHash $componentFiles[$component][$fileName] }
            $manifest.components[$component] = [ordered]@{ files = $files }
        }
        $localManifest = $manifest | ConvertTo-Json -Depth 5
        [IO.File]::WriteAllText((Join-Path $tempRoot "dist/$manifestName"), $localManifest)
        # An EveProxy source checkout: the workflow names the packages after it.
        New-Item 'src/EveProxy' -ItemType Directory -Force | Out-Null
        if (!$SplitBuild) { Remove-Item (Join-Path $tempRoot "dist/$package-*.zip"), (Join-Path $tempRoot "dist/$manifestName") }
        else { New-Item 'src/EveProxy.Core' -ItemType Directory -Force | Out-Null; [IO.File]::WriteAllText((Join-Path $tempRoot 'src/EveProxy.Core/UpdateManifest.cs'), '// split updates') }
        if (!$PublishedManifest) { $PublishedManifest = $localManifest }
        $uploadCalls = [Collections.Generic.List[object]]::new()
        $httpCalls = [Collections.Generic.List[string]]::new()
        $ghCalls = [Collections.Generic.List[object]]::new()
        $uploaded = @{}
        $queue = [Collections.Generic.Queue[object]]::new()
        foreach ($response in $Responses) { $queue.Enqueue($response) }
        function Invoke-RestMethod([string]$Uri, [hashtable]$Headers) {
            $httpCalls.Add($Uri)
            Assert ($Uri -eq 'https://api.example.invalid/repos/fixture/desktop/releases/tags/v0.4.1') 'Unexpected API URL.'
            Assert ($Headers.Authorization -eq 'Bearer fake-token-never-sent') 'Missing API authentication.'
            if (!$queue.Count) { throw 'Unexpected extra API request.' }
            $response = $queue.Dequeue()
            if ($response -is [int]) {
                $httpResponse = [Net.Http.HttpResponseMessage]::new([Net.HttpStatusCode]$response)
                throw [Microsoft.PowerShell.Commands.HttpResponseException]::new("HTTP $response", $httpResponse)
            }
            $response
        }
        function gh {
            $ghCalls.Add(@($args))
            Assert ($args[0] -eq 'release') 'Unexpected gh command.'
            Assert ('--clobber' -notin $args) 'Existing assets must never be overwritten.'
            switch ($args[1]) {
                'create' { $global:LASTEXITCODE = $CreateExit }
                'download' {
                    $pattern = $args[[Array]::IndexOf($args, '--pattern') + 1]
                    $directory = $args[[Array]::IndexOf($args, '--dir') + 1]
                    if ($pattern -eq $zipName) {
                        [IO.File]::WriteAllBytes((Join-Path $directory $zipName), $(if ($PublishedZipDiffers) { $differentBytes } else { $remoteBytes }))
                    } elseif ($pattern -eq $hashName) {
                        [IO.File]::WriteAllText((Join-Path $directory $hashName), $DownloadChecksum)
                    } elseif ($pattern -eq $manifestName) {
                        [IO.File]::WriteAllText((Join-Path $directory $manifestName), $PublishedManifest)
                    } elseif ($pattern -in $componentNames) {
                        $component = $pattern.Substring($package.Length + 1).Replace('.zip', '')
                        $files = if ($PublishedComponentDiffers) { @{ 'EveProxy.exe' = 'an earlier build' } } else { $componentFiles[$component] }
                        New-Component (Join-Path $directory $pattern) $files
                    } else { throw 'Unexpected download.' }
                    $global:LASTEXITCODE = $DownloadExit
                }
                'upload' {
                    $uploadCalls.Add(@($args[3..([Array]::IndexOf($args, '--repo') - 1)] | ForEach-Object { [IO.Path]::GetFileName($_) }))
                    foreach ($asset in $args[3..([Array]::IndexOf($args, '--repo') - 1)]) {
                        $assetPath = if ([IO.Path]::IsPathRooted($asset)) { $asset } else { Join-Path (Get-Location) $asset }
                        $uploaded[[IO.Path]::GetFileName($asset)] = [IO.File]::ReadAllBytes($assetPath)
                    }
                    $global:LASTEXITCODE = $UploadExit
                }
                default { throw 'Unexpected gh operation.' }
            }
        }
        $failure = $null
        try { & $Code } catch { $failure = $_ }
        if ($ExpectedError) {
            Assert ($null -ne $failure -and $failure.ToString().Contains($ExpectedError)) "${Name}: expected '$ExpectedError', got '$failure'."
        } elseif ($failure) { throw "${Name}: $failure" }
        & $Verify
        Write-Host "PASS: $Name"
    } finally {
        Pop-Location
        foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
        Remove-Item $tempRoot -Recurse -Force
    }
}

Invoke-Scenario 'New tag needs a build' $checkScript @(404) {
    Assert ((Get-Content $env:GITHUB_OUTPUT -Raw).Trim() -eq 'complete=false') 'New release skipped.'
}
Invoke-Scenario 'EveProxy release with a legacy-named package is refused' $checkScript @((New-Release @($zipName, 'DeepSeekDesktop-0.4.1-win-x64.zip'))) {
    Assert ($ghCalls.Count -eq 0) 'A refused release was modified.'
} -ExpectedError 'carries DeepSeekDesktop-named assets'
Invoke-Scenario 'Complete release skips the entire build' $checkScript @((New-Release $allNames)) {
    Assert ((Get-Content $env:GITHUB_OUTPUT -Raw).Trim() -eq 'complete=true') 'Complete release was not skipped.'
    Assert ($ghCalls.Count -eq 0) 'Complete release was modified.'
}
Invoke-Scenario 'Missing checksum needs repair' $checkScript @((New-Release @($zipName))) {
    Assert ((Get-Content $env:GITHUB_OUTPUT -Raw).Trim() -eq 'complete=false') 'Incomplete release skipped.'
}
Invoke-Scenario 'Missing split update assets need repair' $checkScript @((New-Release @($zipName, $hashName))) {
    Assert ((Get-Content $env:GITHUB_OUTPUT -Raw).Trim() -eq 'complete=false') 'A release without its update components was skipped.'
}
Invoke-Scenario 'A complete release of a tag from before split updates skips the build' $checkScript @((New-Release @($zipName, $hashName))) {
    Assert ((Get-Content $env:GITHUB_OUTPUT -Raw).Trim() -eq 'complete=true') 'A complete pre-split release was rebuilt.'
} -SplitBuild $false
Invoke-Scenario 'Invalid tag is rejected before API access' $checkScript @() {
    Assert ($httpCalls.Count -eq 0) 'Invalid tag reached GitHub.'
} -Tag 'main' -ExpectedError 'Expected an existing numeric version tag.'
foreach ($status in @(401, 403, 429, 500)) {
    Invoke-Scenario "HTTP $status is not mistaken for a missing release" $checkScript @($status) {
        Assert (!(Test-Path $env:GITHUB_OUTPUT)) 'API error produced a success output.'
    } -ExpectedError "HTTP $status"
}
Invoke-Scenario 'Draft is not silently accepted' $checkScript @((New-Release $allNames $true)) {} -ExpectedError 'is a draft'
Invoke-Scenario 'First publication creates one release' $publishScript @(404) {
    Assert ($ghCalls.Count -eq 1 -and $ghCalls[0][1] -eq 'create') 'First release was not created exactly once.'
}
Invoke-Scenario 'Existing complete release is untouched at publish time' $publishScript @((New-Release $allNames)) {
    Assert ($ghCalls.Count -eq 0) 'Existing release was changed.'
}
Invoke-Scenario 'Concurrent creation is recovered without another upload' $publishScript @(404, (New-Release $allNames)) {
    Assert ($ghCalls.Count -eq 1 -and $ghCalls[0][1] -eq 'create') 'Concurrent publication was not recovered.'
    Assert ($global:LASTEXITCODE -eq 0) 'Recovered creation left a failing native exit code for the Actions runner.'
} -CreateExit 1
Invoke-Scenario 'Legacy-named asset uploaded during the build is refused at publish time' $publishScript @((New-Release @($zipName, 'DeepSeekDesktop-0.4.1-win-x64-app.zip'))) {
    Assert ($ghCalls.Count -eq 0) 'A refused release was modified.'
} -ExpectedError 'carries DeepSeekDesktop-named assets'
Invoke-Scenario 'Creation failure remains a real failure' $publishScript @(404, 404) {} -CreateExit 1 -ExpectedError 'Release publication failed.'
Invoke-Scenario 'Release missing every asset gets all six, manifest last' $publishScript @((New-Release)) {
    Assert ($uploaded.Count -eq 6 -and @($allNames | Where-Object { !$uploaded.ContainsKey($_) }).Count -eq 0) 'Missing assets not uploaded.'
    Assert ($uploadCalls[$uploadCalls.Count - 1].Count -eq 1 -and $uploadCalls[$uploadCalls.Count - 1][0] -eq $manifestName) 'The manifest must be uploaded after every component.'
}
Invoke-Scenario 'Release with only the full package gets its split assets, manifest last' $publishScript @((New-Release @($zipName, $hashName))) {
    Assert ($uploaded.Count -eq 4 -and @($splitNames | Where-Object { !$uploaded.ContainsKey($_) }).Count -eq 0) 'Split assets not uploaded.'
    Assert ($uploadCalls.Count -eq 2 -and $uploadCalls[1][0] -eq $manifestName) 'The manifest must be uploaded after the components.'
}
Invoke-Scenario 'Missing component is restored when it matches the published manifest' $publishScript @((New-Release @($allNames | Where-Object { $_ -ne "$package-runtime.zip" }))) {
    Assert ($uploaded.Count -eq 1 -and $uploaded.ContainsKey("$package-runtime.zip")) 'Only the missing component should be uploaded.'
}
Invoke-Scenario 'Component that disagrees with the published manifest preserves assets' $publishScript @((New-Release @($allNames | Where-Object { $_ -ne "$package-runtime.zip" }))) {
    Assert ($uploaded.Count -eq 0) 'A component that does not match the published manifest was uploaded.'
} -PublishedManifest '{"version":"0.4.1","components":{"runtime":{"files":{"runtime/host/fxr/10.0.14/hostfxr.dll":"00"}}}}' -ExpectedError 'does not match the published manifest'
Invoke-Scenario 'Published component equal to the rebuild lets the manifest follow' $publishScript @((New-Release @($zipName, $hashName, "$package-app.zip"))) {
    Assert ($uploaded.Count -eq 3 -and !$uploaded.ContainsKey("$package-app.zip") -and $uploadCalls[$uploadCalls.Count - 1][0] -eq $manifestName) 'Missing components and then the manifest should be uploaded.'
}
Invoke-Scenario 'Published component that differs from the rebuild blocks the manifest' $publishScript @((New-Release @($zipName, $hashName, "$package-app.zip"))) {
    Assert ($uploaded.Count -eq 0) 'A manifest describing the rebuild was published over a different component.'
} -PublishedComponentDiffers $true -ExpectedError 'differs from the rebuild'
Invoke-Scenario 'Split assets are refused next to a published full package with other files' $publishScript @((New-Release @($zipName, $hashName))) {
    Assert ($uploaded.Count -eq 0) 'Split assets of a different build were published next to the full package.'
} -PublishedZipDiffers $true -ExpectedError 'differs from the published full package'
Invoke-Scenario 'A missing full package is restored next to matching split assets' $publishScript @((New-Release $splitNames)) {
    Assert ($uploaded.Count -eq 2 -and $uploaded.ContainsKey($zipName) -and $uploaded.ContainsKey($hashName)) 'Only the full package and its checksum should be uploaded.'
}
Invoke-Scenario 'A missing full package is refused when the rebuild disagrees with the published manifest' $publishScript @((New-Release $splitNames)) {
    Assert ($uploaded.Count -eq 0) 'A full package with a different app was published next to the split assets.'
} -PublishedManifest '{"version":"0.4.1","components":{"app":{"files":{"EveProxy.exe":"00"}},"runtime":{"files":{}},"engine":{"files":{}}}}' -ExpectedError 'does not match the published manifest'
Invoke-Scenario 'A tag built before split updates publishes only the full package' $publishScript @((New-Release @($zipName))) {
    Assert ($uploaded.Count -eq 1 -and $uploaded.ContainsKey($hashName)) 'Only the missing checksum of a pre-split tag should be uploaded.'
} -SplitBuild $false
Invoke-Scenario 'A complete pre-split release is left untouched' $publishScript @((New-Release @($zipName, $hashName))) {
    Assert ($ghCalls.Count -eq 0) 'A complete pre-split release was changed.'
} -SplitBuild $false
Invoke-Scenario 'Missing checksum is derived from the original published ZIP' $publishScript @((New-Release (@($zipName) + $splitNames))) {
    Assert ($uploaded.Count -eq 1 -and $uploaded.ContainsKey($hashName)) 'Only the missing checksum should be uploaded.'
    Assert ([Text.Encoding]::UTF8.GetString($uploaded[$hashName]) -ceq $remoteChecksum) 'Checksum describes the rebuild instead of the published ZIP.'
}
Invoke-Scenario 'Missing ZIP is restored only if its checksum matches' $publishScript @((New-Release (@($hashName) + $splitNames))) {
    Assert ($uploaded.Count -eq 1 -and $uploaded.ContainsKey($zipName)) 'Only the missing ZIP should be uploaded.'
}
Invoke-Scenario 'Mismatched rebuilt ZIP preserves existing assets' $publishScript @((New-Release (@($hashName) + $splitNames))) {
    Assert ($uploaded.Count -eq 0) 'Mismatched ZIP was uploaded.'
} -DownloadChecksum $remoteChecksum -ExpectedError 'does not match the published checksum'
Invoke-Scenario 'Upload failure remains visible' $publishScript @((New-Release)) {} -UploadExit 1 -ExpectedError 'Missing release asset upload failed.'
Invoke-Scenario 'Download failure cannot produce a replacement checksum' $publishScript @((New-Release (@($zipName) + $splitNames))) {
    Assert ($uploaded.Count -eq 0) 'Checksum uploaded after a failed download.'
} -DownloadExit 1 -ExpectedError 'Could not download the published ZIP'
Invoke-Scenario 'Empty existing asset is preserved for review' $publishScript @((New-Release @($zipName) $false 0)) {
    Assert ($uploaded.Count -eq 0) 'Empty existing asset was overwritten.'
} -ExpectedError 'existing release asset is empty'
Invoke-Scenario 'Publish permission error cannot create a new release' $publishScript @(403) {
    Assert ($ghCalls.Count -eq 0) 'API permission error reached a mutation.'
} -ExpectedError 'HTTP 403'
Write-Host 'PASS: 35 release workflow scenarios (mock GitHub only; no real assets or credentials)'
$global:LASTEXITCODE = 0
