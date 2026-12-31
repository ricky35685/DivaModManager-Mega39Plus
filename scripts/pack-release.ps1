[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?$')]
    [string] $Version,

    [string] $UpdateOwner,
    [string] $UpdateRepository,
    [switch] $SkipTests,
    [switch] $NoArchive
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repositoryRoot = Split-Path -Parent $PSScriptRoot
$solutionPath = Join-Path $repositoryRoot 'DivaModManager.sln'
$projectPath = Join-Path $repositoryRoot 'DivaModManager/DivaModManager.csproj'
$releaseRoot = Join-Path $repositoryRoot 'artifacts/release'
$publishRoot = Join-Path $repositoryRoot 'artifacts/publish'
$packageName = "DivaModManager-v$Version-win-x64"
$packageRoot = Join-Path $releaseRoot $packageName
$thirdPartyLibrary = Join-Path $repositoryRoot 'DivaModManager/ThirdParty/MikuMikuLibrary/MikuMikuLibrary.dll'
$expectedThirdPartyHash = '2B2CE669CD9AE64C90E44AB9B6B2C1B3D51DDB4A2FA9663117CE2DAFCDF222F9'
$releaseNotesPath = Join-Path $repositoryRoot "docs/RELEASE_NOTES_$Version.md"
$numericVersion = [regex]::Match($Version, '^(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)')
$assemblyVersion = '{0}.{1}.{2}.0' -f
    $numericVersion.Groups['major'].Value,
    $numericVersion.Groups['minor'].Value,
    $numericVersion.Groups['patch'].Value

if ([string]::IsNullOrWhiteSpace($UpdateOwner) -xor
    [string]::IsNullOrWhiteSpace($UpdateRepository)) {
    throw 'UpdateOwner and UpdateRepository must be supplied together.'
}

$thirdPartyHash = (Get-FileHash -LiteralPath $thirdPartyLibrary -Algorithm SHA256).Hash
if ($thirdPartyHash -ne $expectedThirdPartyHash) {
    throw "Unexpected MikuMikuLibrary.dll SHA-256: $thirdPartyHash"
}

$thirdPartyBytes = [System.IO.File]::ReadAllBytes($thirdPartyLibrary)
$thirdPartyText = [System.Text.Encoding]::ASCII.GetString($thirdPartyBytes)
if ($thirdPartyText -match '[A-Za-z]:\\Users\\[^\\]+\\') {
    throw 'MikuMikuLibrary.dll contains a local user profile path. Rebuild it with deterministic PathMap settings before release.'
}

if (-not (Test-Path -LiteralPath $releaseNotesPath -PathType Leaf)) {
    $releaseNotesPath = Join-Path $repositoryRoot 'CHANGELOG.md'
}

Push-Location $repositoryRoot
try {
    foreach ($path in @((Join-Path $repositoryRoot 'artifacts'), $releaseRoot, $publishRoot)) {
        if ((Test-Path -LiteralPath $path) -and
            ((Resolve-Path -LiteralPath $path).Path -ne $path -or
             (Get-Item -LiteralPath $path).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint))) {
            throw "Refusing to clean a redirected package directory: $path"
        }
    }
    foreach ($path in @($releaseRoot, $publishRoot)) {
        if (Test-Path -LiteralPath $path) {
            Remove-Item -LiteralPath $path -Recurse -Force
        }
    }
    New-Item -ItemType Directory -Path $packageRoot -Force | Out-Null
    New-Item -ItemType Directory -Path $publishRoot -Force | Out-Null

    dotnet restore $solutionPath `
        -p:NuGetAudit=true `
        -p:NuGetAuditMode=all `
        -p:WarningsAsErrors=NU1901%3BNU1902%3BNU1903%3BNU1904
    if ($LASTEXITCODE -ne 0) {
        throw 'dotnet restore or dependency audit failed.'
    }

    if (-not $SkipTests) {
        dotnet test $solutionPath -c Release --no-restore
        if ($LASTEXITCODE -ne 0) {
            throw 'Release tests failed.'
        }
        $auditProject = Join-Path $repositoryRoot 'scripts/ZhAudit/ZhAudit.csproj'
        dotnet run --project $auditProject -c Release -- --self-test
        if ($LASTEXITCODE -ne 0) {
            throw 'Interface checker self-test failed.'
        }
        dotnet run --project $auditProject -c Release --no-build -- --check
        if ($LASTEXITCODE -ne 0) {
            throw 'Chinese interface check failed. See artifacts/zh-audit/report.md.'
        }
    }

    $publishArguments = @(
        'publish', $projectPath,
        '-c', 'Release',
        # Publish restores the additional runtime packs used by the self-contained build.
        '--self-contained', 'true',
        '-r', 'win-x64',
        '-o', $publishRoot,
        '-p:NuGetAudit=true',
        '-p:NuGetAuditMode=all',
        '-p:WarningsAsErrors=NU1901%3BNU1902%3BNU1903%3BNU1904',
        "-p:Version=$Version",
        "-p:AssemblyVersion=$assemblyVersion",
        "-p:FileVersion=$assemblyVersion",
        '-p:PublishSingleFile=true',
        '-p:DebugType=portable',
        '-p:DebugSymbols=true',
        '-p:ContinuousIntegrationBuild=true',
        "-p:PathMap=$repositoryRoot=/_/DivaModManager"
    )
    if (-not [string]::IsNullOrWhiteSpace($UpdateOwner)) {
        $publishArguments += "-p:DmmUpdateOwner=$UpdateOwner"
        $publishArguments += "-p:DmmUpdateRepository=$UpdateRepository"
    }
    & dotnet @publishArguments
    if ($LASTEXITCODE -ne 0) {
        throw 'dotnet publish failed.'
    }

    $requiredFiles = @(
        'DivaModManager.exe',
        'DivaModManager.pdb',
        'x64/7z.dll',
        'x86/7z.dll'
    )
    foreach ($relativePath in $requiredFiles) {
        $sourcePath = Join-Path $publishRoot $relativePath
        if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf)) {
            throw "Required publish output is missing: $relativePath"
        }
    }

    Copy-Item -LiteralPath (Join-Path $publishRoot 'DivaModManager.exe') -Destination $packageRoot
    New-Item -ItemType Directory -Path (Join-Path $packageRoot 'x64') -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $packageRoot 'x86') -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $publishRoot 'x64/7z.dll') -Destination (Join-Path $packageRoot 'x64/7z.dll')
    Copy-Item -LiteralPath (Join-Path $publishRoot 'x86/7z.dll') -Destination (Join-Path $packageRoot 'x86/7z.dll')
    Copy-Item -LiteralPath (Join-Path $repositoryRoot 'LICENSE') -Destination $packageRoot
    $commit = (git rev-parse HEAD).Trim()
    $repo = if ($UpdateOwner) { "$UpdateOwner/$UpdateRepository" } else { 'ricky35685/DivaModManager-Mega39Plus' }
    # Top-level guides are read from the extracted directory, not the source tree.
    $baseUrl = "https://github.com/$repo"
    $guideFiles = @{
        'README.md' = (Join-Path $repositoryRoot 'README.md')
        'THIRD-PARTY-NOTICES.md' = (Join-Path $repositoryRoot 'THIRD-PARTY-NOTICES.md')
        'RELEASE-NOTES.md' = $releaseNotesPath
    }
    $previousNotes = @(Get-ChildItem -LiteralPath (Join-Path $repositoryRoot 'docs') -File -Filter 'RELEASE_NOTES_*.md' |
        Where-Object { $_.Name -ne "RELEASE_NOTES_$Version.md" } | ForEach-Object { "docs/$($_.Name)" })
    foreach ($guideName in $guideFiles.Keys) {
        $guideBody = [IO.File]::ReadAllText($guideFiles[$guideName])
        $guideBody = $guideBody.Replace('](../../releases)', "]($baseUrl/releases)")
        $guideBody = $guideBody.Replace('](SongLibrary.md)', '](docs/SongLibrary.md)')
        $guideBody = $guideBody.Replace("](docs/RELEASE_NOTES_$Version.md)", '](RELEASE-NOTES.md)')
        $guideBody = $guideBody.Replace('](DivaModManager/ThirdParty/MikuMikuLibrary)', '](licenses/MikuMikuLibrary/README.md)')
        $guideBody = $guideBody.Replace('](DivaModManager/ThirdParty/MikuMikuLibrary/', '](licenses/MikuMikuLibrary/')
        foreach ($webOnly in @('scripts/ZhAudit/README.md', 'CHANGELOG.md') + $previousNotes) {
            $guideBody = $guideBody.Replace("]($webOnly)", "]($baseUrl/blob/$commit/$webOnly)")
        }
        [IO.File]::WriteAllText((Join-Path $packageRoot $guideName), $guideBody)
    }
    $guides = Join-Path $packageRoot 'docs'
    New-Item -ItemType Directory -Path $guides -Force | Out-Null
    foreach ($guide in @('SongLibrary.md', 'ModClassification.md')) {
        Copy-Item -LiteralPath (Join-Path $repositoryRoot "docs/$guide") -Destination $guides
    }

    $mikuLicenseRoot = Join-Path $packageRoot 'licenses/MikuMikuLibrary'
    New-Item -ItemType Directory -Path $mikuLicenseRoot -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $repositoryRoot 'DivaModManager/ThirdParty/MikuMikuLibrary/LICENSE.md') -Destination $mikuLicenseRoot
    Copy-Item -LiteralPath (Join-Path $repositoryRoot 'DivaModManager/ThirdParty/MikuMikuLibrary/README.md') -Destination $mikuLicenseRoot

    # Read the runtime versions and licenses from the exact packs selected by the SDK.
    $resolved = dotnet msbuild $projectPath -t:ResolveFrameworkReferences -p:SelfContained=true `
        -p:RuntimeIdentifier=win-x64 -getItem:ResolvedRuntimePack
    if ($LASTEXITCODE -ne 0) {
        throw 'Could not inspect the .NET runtime packs.'
    }
    $packs = ($resolved | ConvertFrom-Json).Items.ResolvedRuntimePack
    $core = $packs | Where-Object FrameworkName -eq 'Microsoft.NETCore.App'
    $desktop = $packs | Where-Object FrameworkName -eq 'Microsoft.WindowsDesktop.App'
    if (-not $core -or -not $desktop -or $desktop.NuGetPackageVersion -notmatch '^10\.0\.\d+$' -or
        $core.NuGetPackageVersion -ne $desktop.NuGetPackageVersion) {
        throw 'Expected matching .NET 10 and Windows Desktop runtime packs.'
    }
    $dotnetLicenses = Join-Path $packageRoot 'licenses/dotnet'
    New-Item -ItemType Directory -Path $dotnetLicenses -Force | Out-Null
    foreach ($notice in @('LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT')) {
        Copy-Item -LiteralPath (Join-Path $core.PackageDirectory $notice) -Destination $dotnetLicenses
    }
    Copy-Item -LiteralPath (Join-Path $desktop.PackageDirectory 'LICENSE') `
        -Destination (Join-Path $dotnetLicenses 'WINDOWS-DESKTOP-LICENSE.TXT')

    $template = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'build-info.zh-CN.txt'))
    $buildInfo = $template.TrimEnd() -f $Version, $commit, $desktop.NuGetPackageVersion
    # Windows PowerShell 5.1 does not expose the utf8NoBOM encoding name.
    # UTF-8 with a BOM is valid for this plain-text metadata file and keeps the
    # release script usable from both Windows PowerShell and PowerShell 7.
    Set-Content -LiteralPath (Join-Path $packageRoot 'BUILD-INFO.txt') -Value $buildInfo -Encoding UTF8

    $verify = Start-Process -FilePath (Join-Path $packageRoot 'DivaModManager.exe') `
        -ArgumentList '--verify-install' -WindowStyle Hidden -PassThru
    if (-not $verify.WaitForExit(60000)) {
        $verify.Kill()
        throw 'The packaged application timed out during startup verification.'
    }
    if ($verify.ExitCode -ne 0) {
        throw "Failed to verify the bundled runtime, main window, logo or 7-Zip. Exit code $($verify.ExitCode)."
    }
    Write-Host "Verified Windows x64 application with .NET Desktop Runtime $($desktop.NuGetPackageVersion)."

    if ($NoArchive) {
        Write-Host "Package directory: $packageRoot"
        return
    }

    $runtimeArchive = Join-Path $releaseRoot "$packageName.zip"
    $symbolsArchive = Join-Path $releaseRoot "DivaModManager-v$Version-symbols.zip"
    Compress-Archive -Path (Join-Path $packageRoot '*') -DestinationPath $runtimeArchive -CompressionLevel Optimal
    Compress-Archive -LiteralPath (Join-Path $publishRoot 'DivaModManager.pdb') -DestinationPath $symbolsArchive -CompressionLevel Optimal

    $hashLines = Get-ChildItem -LiteralPath $releaseRoot -Filter '*.zip' |
        Sort-Object Name |
        ForEach-Object {
            $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            "$hash  $($_.Name)"
        }
    Set-Content -LiteralPath (Join-Path $releaseRoot 'SHA256SUMS.txt') -Value $hashLines -Encoding ascii

    Write-Host "Runtime archive: $runtimeArchive"
    Write-Host "Symbols archive: $symbolsArchive"
    Write-Host "Checksums: $(Join-Path $releaseRoot 'SHA256SUMS.txt')"
}
finally {
    Pop-Location
}
