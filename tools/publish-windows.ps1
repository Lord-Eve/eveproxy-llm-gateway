param([switch]$SkipNativeChecks, [string]$ExpectedVersion = "", [switch]$SkipValidatedChecks)
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot -Parent
$fixturePath = $null
$updaterOutput = $null
Push-Location $repoRoot
try {
    if ($env:OS -ne 'Windows_NT') { throw 'Build this package on Windows.' }
    $version = ([xml](Get-Content 'src/DeepSeekDesktop/DeepSeekDesktop.csproj' -Raw)).Project.PropertyGroup.Version | Where-Object { $_ }
    if ($ExpectedVersion -and $ExpectedVersion -ne $version) { throw 'Tag and project version do not match.' }
    if (!(Select-String -Path CHANGELOG.md -Pattern ('^## ' + [regex]::Escape($version) + ' '))) { throw 'Missing changelog section for this version.' }
    if ((Test-Path 'docs/releases') -and !(Test-Path ('docs/releases/v' + $version + '.md'))) { throw 'Missing release notes for this version.' }
    $updaterVersion = ([xml](Get-Content 'src/DeepSeekDesktop.Updater/DeepSeekDesktop.Updater.csproj' -Raw)).Project.PropertyGroup.Version
    if ($updaterVersion -ne $version) { throw 'Updater and desktop version do not match.' }
    & (Join-Path $PSScriptRoot 'prepare-engine.ps1')
    & (Join-Path $PSScriptRoot 'prepare-runtime.ps1')
    $runtimeSource = Join-Path $repoRoot 'artifacts/runtime'
    $updaterOutput = Join-Path $repoRoot 'artifacts/updater'
    if (Test-Path $updaterOutput) { Remove-Item $updaterOutput -Recurse -Force }
    dotnet publish src/DeepSeekDesktop.Updater/DeepSeekDesktop.Updater.csproj -c Release -r win-x64 -p:SelfContained=true -p:PublishSingleFile=true -p:PublishTrimmed=true -p:TrimMode=full -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:InvariantGlobalization=true -p:DebuggerSupport=false -p:EventSourceSupport=false -p:EnableUnsafeBinaryFormatterSerialization=false -p:HttpActivityPropagationSupport=false -p:MetadataUpdaterSupport=false -p:UseSystemResourceKeys=true --disable-build-servers -m:1 -o $updaterOutput
    if ($LASTEXITCODE -ne 0) { throw 'Updater publish failed.' }
    $publishedUpdater = Join-Path $updaterOutput 'DeepSeekDesktop.Updater.exe'
    # Local packaging may reuse checks already completed for the current changes. Extracted Corresponding Source omits test suites; CI never skips checks.
    if (!$SkipValidatedChecks -and (Test-Path 'tests/DeepSeekDesktop.Checks/DeepSeekDesktop.Checks.csproj')) {
        if (!(Get-Command python -ErrorAction SilentlyContinue)) { throw 'Python 3.11+ is required for protocol checks.' }
        $fixturePath = Join-Path ([IO.Path]::GetTempPath()) ('deepseek-fixture-' + [Guid]::NewGuid().ToString('N') + '.toml')
        dotnet run --project tests/DeepSeekDesktop.Checks -c Release -- --fixture $fixturePath
        if ($LASTEXITCODE -ne 0) { throw 'Core checks failed.' }
        if (!$SkipNativeChecks) {
            dotnet run --project tests/DeepSeekDesktop.WindowsChecks -c Release
            if ($LASTEXITCODE -ne 0) { throw 'Native Windows checks failed.' }
        }
        python tests/engine_contract.py --engine engine/ds-free-api.exe --config $fixturePath
        if ($LASTEXITCODE -ne 0) { throw 'Real-engine protocol checks failed.' }
        dotnet run --project tests/DeepSeekDesktop.GatewayChecks -c Release
        if ($LASTEXITCODE -ne 0) { throw 'Qingyan gateway checks failed.' }
        dotnet run --project tests/DeepSeekDesktop.GrokChecks -c Release
        if ($LASTEXITCODE -ne 0) { throw 'Grok OAuth and protocol checks failed.' }
        dotnet run --project tests/DeepSeekDesktop.BuddyChecks -c Release
        if ($LASTEXITCODE -ne 0) { throw 'CodeBuddy and WorkBuddy protocol checks failed.' }
        dotnet run --project tests/DeepSeekDesktop.DeepAiChecks -c Release
        if ($LASTEXITCODE -ne 0) { throw 'DeepAI Code OAuth and protocol checks failed.' }
        dotnet run --project tests/DeepSeekDesktop.UiChecks -c Release
        if ($LASTEXITCODE -ne 0) { throw 'WPF UI checks failed.' }
        dotnet run --project tests/DeepSeekDesktop.UpdateChecks -c Release -- --updater $publishedUpdater
        if ($LASTEXITCODE -ne 0) { throw 'Update install and rollback checks failed.' }
    }
    $packageName = 'DeepSeekDesktop-' + $version + '-win-x64'
    $outputDir = Join-Path $repoRoot ('dist/' + $packageName)
    if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($outputDir)) -ne [IO.Path]::GetFullPath((Join-Path $repoRoot 'dist'))) { throw 'Package output must stay in this workspace dist directory.' }
    if ((Test-Path $outputDir) -and ((Get-Item -LiteralPath $outputDir).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Package output cannot be a directory link.' }
    if (Test-Path $outputDir) { Remove-Item $outputDir -Recurse -Force }
    # Framework-dependent single file that only looks for .NET in the private runtime\ folder beside it, so it never
    # runs on a machine-wide installation; the self-contained updater can therefore replace that runtime.
    dotnet publish src/DeepSeekDesktop/DeepSeekDesktop.csproj -c Release -r win-x64 -p:SelfContained=false -p:PublishSingleFile=true -p:AppHostDotNetSearch=AppRelative -p:AppHostRelativeDotNet=runtime -p:DebuggerSupport=false -p:EnableUnsafeBinaryFormatterSerialization=false -p:MetadataUpdaterSupport=false --disable-build-servers -m:1 -o $outputDir
    if ($LASTEXITCODE -ne 0) { throw 'Desktop publish failed.' }
    $publishedVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $outputDir 'DeepSeekDesktop.exe'))
    if ($publishedVersion.ProductVersion.Split('+')[0] -ne $version -or $publishedVersion.FileVersion -ne ($version + '.0')) {
        throw 'Published executable and project version do not match.'
    }
    Copy-Item $publishedUpdater $outputDir
    Copy-Item $runtimeSource (Join-Path $outputDir 'runtime') -Recurse
    New-Item (Join-Path $outputDir 'engine') -ItemType Directory -Force | Out-Null
    Copy-Item engine/ds-free-api.exe (Join-Path $outputDir 'engine/')
    Copy-Item README.md,LICENSE,THIRD-PARTY-NOTICES.md,CHANGELOG.md $outputDir
    if (Test-Path 'docs') {
        New-Item (Join-Path $outputDir 'docs') -ItemType Directory -Force | Out-Null
        Get-ChildItem 'docs' -Filter '*.md' -File | ForEach-Object { Copy-Item $_.FullName (Join-Path $outputDir ('docs/' + $_.Name)) }
        if (Test-Path 'docs/assets') {
            New-Item (Join-Path $outputDir 'docs/assets') -ItemType Directory -Force | Out-Null
            Get-ChildItem 'docs/assets' -File | ForEach-Object { Copy-Item $_.FullName (Join-Path $outputDir ('docs/assets/' + $_.Name)) }
        }
    }
    Copy-Item vendor/engine-lock.json (Join-Path $outputDir 'engine-lock.json')
    Get-ChildItem $outputDir -Filter '*.pdb' | Remove-Item
    # Convey GPL-3.0 Corresponding Source (application source, build scripts, and locked engine archive) without bundling test harnesses or CI/agent metadata.
    $sourceDir = Join-Path $outputDir 'source'
    New-Item $sourceDir -ItemType Directory -Force | Out-Null
    foreach ($sourceRoot in @('src', 'tools', 'vendor')) {
        if (!(Test-Path $sourceRoot)) { continue }
        Get-ChildItem $sourceRoot -Recurse -File | Where-Object { $_.FullName -notmatch '[\\/](bin|obj|__pycache__)[\\/]' -and $_.Extension -notin @('.zip', '.pyc', '.pdb') } | ForEach-Object {
            $relative = $_.FullName.Substring($repoRoot.Length + 1)
            $target = Join-Path $sourceDir $relative
            New-Item (Split-Path $target -Parent) -ItemType Directory -Force | Out-Null
            Copy-Item $_.FullName $target
        }
    }
    Copy-Item README.md,LICENSE,THIRD-PARTY-NOTICES.md,CHANGELOG.md,global.json $sourceDir
    if (Test-Path 'docs') {
        New-Item (Join-Path $sourceDir 'docs') -ItemType Directory -Force | Out-Null
        Get-ChildItem 'docs' -Filter '*.md' -File | ForEach-Object { Copy-Item $_.FullName (Join-Path $sourceDir ('docs/' + $_.Name)) }
        if (Test-Path 'docs/assets') {
            New-Item (Join-Path $sourceDir 'docs/assets') -ItemType Directory -Force | Out-Null
            Get-ChildItem 'docs/assets' -File | ForEach-Object { Copy-Item $_.FullName (Join-Path $sourceDir ('docs/assets/' + $_.Name)) }
        }
    }
    $releaseNote = 'docs/releases/v' + $version + '.md'
    if (Test-Path $releaseNote) {
        New-Item (Join-Path $sourceDir 'docs/releases') -ItemType Directory -Force | Out-Null
        Copy-Item $releaseNote (Join-Path $sourceDir $releaseNote)
    }
    if (!$SkipValidatedChecks -and (Test-Path 'tests/DeepSeekDesktop.E2E/DeepSeekDesktop.E2E.csproj')) {
        # Drive the assembled package itself through UI Automation; the checks must leave its files untouched.
        $packageFiles = @(Get-ChildItem $outputDir -Recurse -File | ForEach-Object { $_.FullName.Substring($outputDir.Length) + '|' + $_.Length })
        $e2eArguments = @('--app', (Join-Path $outputDir 'DeepSeekDesktop.exe'))
        # The clipboard is only written on CI runners, never on a developer's desktop.
        if ($env:GITHUB_ACTIONS -eq 'true') { $e2eArguments += '--clipboard' }
        dotnet run --project tests/DeepSeekDesktop.E2E -c Release -- @e2eArguments
        if ($LASTEXITCODE -ne 0) { throw 'End-to-end UI checks failed.' }
        $checkedFiles = @(Get-ChildItem $outputDir -Recurse -File | ForEach-Object { $_.FullName.Substring($outputDir.Length) + '|' + $_.Length })
        if (Compare-Object $packageFiles $checkedFiles) { throw 'End-to-end UI checks changed the package directory.' }
    }
    $zipPath = $outputDir + '.zip'
    if (Test-Path $zipPath) { Remove-Item $zipPath }
    Compress-Archive -LiteralPath $outputDir -DestinationPath $zipPath -CompressionLevel Optimal
    $hash = (Get-FileHash $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText($zipPath + '.sha256', $hash + '  ' + [IO.Path]::GetFileName($zipPath) + "`n", [Text.UTF8Encoding]::new($false))
    # Split update assets: one package per component (app, private runtime, engine) and a manifest with the
    # SHA-256 of every file, so an in-app update downloads the runtime and the engine only when they change.
    # Components partition the package exactly as UpdateManifest.ComponentOf does.
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $components = [ordered]@{ app = [ordered]@{}; runtime = [ordered]@{}; engine = [ordered]@{} }
    foreach ($file in @(Get-ChildItem $outputDir -Recurse -File | Sort-Object FullName)) {
        $relative = $file.FullName.Substring($outputDir.Length + 1).Replace('\', '/')
        $component = if ($relative.StartsWith('runtime/', [StringComparison]::OrdinalIgnoreCase)) { 'runtime' }
            elseif ($relative.StartsWith('engine/', [StringComparison]::OrdinalIgnoreCase) -or $relative -ieq 'engine-lock.json' -or
                ($relative.StartsWith('source/vendor/', [StringComparison]::OrdinalIgnoreCase) -and $relative.EndsWith('-source.tar.gz', [StringComparison]::OrdinalIgnoreCase))) { 'engine' }
            else { 'app' }
        $components[$component][$relative] = (Get-FileHash $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    $manifestComponents = [ordered]@{}
    foreach ($component in $components.Keys) {
        if ($components[$component].Count -eq 0) { throw "The $component component is empty." }
        $manifestComponents[$component] = [ordered]@{ files = $components[$component] }
        $componentZip = $outputDir + '-' + $component + '.zip'
        if (Test-Path $componentZip) { Remove-Item $componentZip }
        $archive = [IO.Compression.ZipFile]::Open($componentZip, [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($relative in $components[$component].Keys) {
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $outputDir $relative), ($packageName + '/' + $relative), [IO.Compression.CompressionLevel]::Optimal)
            }
        } finally { $archive.Dispose() }
        Write-Host ('Component: ' + $componentZip + ' (' + ([Math]::Round((Get-Item $componentZip).Length / 1MB, 1)).ToString([Globalization.CultureInfo]::InvariantCulture) + ' MB, ' + $components[$component].Count + ' files)')
    }
    $manifestPath = $outputDir + '.manifest.json'
    [IO.File]::WriteAllText($manifestPath, ([ordered]@{ version = $version; components = $manifestComponents } | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
    if (!$SkipValidatedChecks -and (Test-Path 'tests/DeepSeekDesktop.UpdateChecks/DeepSeekDesktop.UpdateChecks.csproj')) {
        # The split assets must parse with the client's own code and rebuild exactly the full package.
        dotnet run --project tests/DeepSeekDesktop.UpdateChecks -c Release -- --release (Join-Path $repoRoot 'dist') $version
        if ($LASTEXITCODE -ne 0) { throw 'Split update assets do not match the full package.' }
    }
    Write-Host ('Package: ' + $zipPath)
} finally {
    if ($fixturePath -and (Test-Path $fixturePath)) { Remove-Item $fixturePath -Force }
    if ($updaterOutput -and (Test-Path $updaterOutput)) { Remove-Item $updaterOutput -Recurse -Force }
    Pop-Location
}
