<#
.SYNOPSIS
    Publishes Glystrata as a self-contained win-x64 single-file build and
    packages it into a zip under dist/, ready to copy to another machine.

.PARAMETER Fdd
    Build the framework-dependent variant (profile win-x64-fdd, output in
    dist/win-x64-fdd/, zip suffix "-fdd"). The target machine needs the
    .NET 10 Desktop Runtime (x64) installed.

.PARAMETER All
    Build and package both variants (self-contained and -Fdd) in one run.

.PARAMETER SkipPublish
    Skip the "dotnet publish" step and just zip whatever is already in
    dist/win-x64/. Use this if you published from Visual Studio's Publish UI
    instead (right-click the Glystrata project > Publish > win-x64 profile) -
    that also writes to dist/win-x64/ since the profile sets PublishDir.
#>
param(
    [string]$Configuration = "Release",
    [switch]$SkipPublish,
    [switch]$Fdd,
    [switch]$All
)

$ErrorActionPreference = "Stop"

if ($All) {
    # Run this script once per variant; each run publishes and zips on its own.
    & $PSCommandPath -Configuration $Configuration -SkipPublish:$SkipPublish
    & $PSCommandPath -Configuration $Configuration -SkipPublish:$SkipPublish -Fdd
    return
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $repoRoot "src\Glystrata\Glystrata.csproj"
$propsPath = Join-Path $repoRoot "Directory.Build.props"
$profileName = if ($Fdd) { "win-x64-fdd" } else { "win-x64" }
$publishDir = Join-Path $repoRoot "dist\$profileName"

$version = "0.0.0"
if (Test-Path $propsPath) {
    $match = Select-String -Path $propsPath -Pattern "<Version>(.*?)</Version>" | Select-Object -First 1
    if ($match) {
        $version = $match.Matches[0].Groups[1].Value
    }
}

if (-not $SkipPublish) {
    $dotnetExe = $null
    $dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($dotnetCmd) {
        $dotnetExe = $dotnetCmd.Source
    } else {
        foreach ($candidate in @("$env:ProgramFiles\dotnet\dotnet.exe", "${env:ProgramFiles(x86)}\dotnet\dotnet.exe")) {
            if (Test-Path $candidate) {
                $dotnetExe = $candidate
                break
            }
        }
    }

    if (-not $dotnetExe) {
        Write-Warning "dotnet CLI not found (not installed, and not at the default install path)."
        Write-Warning "Use Visual Studio instead: Solution Explorer > right-click Glystrata project > Publish > win-x64 profile > Publish."
        Write-Warning "After that finishes, re-run this script with -SkipPublish to just build the zip:"
        Write-Warning "  .\scripts\publish.ps1 -SkipPublish"
        exit 1
    }

    Write-Host "Publishing Glystrata v$version ($Configuration, $profileName)..." -ForegroundColor Cyan

    if (Test-Path $publishDir) {
        Remove-Item $publishDir -Recurse -Force
    }

    & $dotnetExe publish $csproj -c $Configuration -p:PublishProfile=$profileName
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE"
    }
}

if (-not (Test-Path $publishDir)) {
    throw "Publish output directory not found: $publishDir. Publish first (see notes above), or drop -SkipPublish."
}

# Sanity-check the staged output before zipping, so a stale or mismatched
# folder (e.g. -SkipPublish after a version bump, or the other variant's
# output) can never be packaged under a new name.
$requiredFiles = @(
    "Glystrata.exe",
    "LICENSE.txt",
    "THIRD-PARTY-NOTICES.txt",
    "DOTNET-THIRD-PARTY-NOTICES.txt",
    "TWEMOJI-LICENSE-GRAPHICS.txt"
)
foreach ($name in $requiredFiles) {
    if (-not (Test-Path (Join-Path $publishDir $name) -PathType Leaf)) {
        throw "Required file missing from ${publishDir}: $name. Not packaging."
    }
}

$exePath = Join-Path $publishDir "Glystrata.exe"
$exeInfo = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($exePath)
$exeVersion = ($exeInfo.ProductVersion -split '\+')[0]
if ($exeVersion -ne $version) {
    throw "Version mismatch: $exePath is v$exeVersion but Directory.Build.props says v$version. Republish (drop -SkipPublish). Not packaging."
}

# A self-contained single-file exe carries the whole runtime (~80 MB); the
# framework-dependent one is only a few MB. 30 MB cleanly separates them.
$exeSizeMB = (Get-Item $exePath).Length / 1MB
$looksSelfContained = $exeSizeMB -gt 30
if ($Fdd -and $looksSelfContained) {
    throw ("Variant mismatch: packaging -Fdd but $exePath looks self-contained ({0:N1} MB). Not packaging." -f $exeSizeMB)
}
if (-not $Fdd -and -not $looksSelfContained) {
    throw ("Variant mismatch: packaging self-contained but $exePath looks framework-dependent ({0:N1} MB). Not packaging." -f $exeSizeMB)
}

$zipSuffix = if ($Fdd) { "-fdd" } else { "" }
$zipName = "Glystrata-v$version-win-x64$zipSuffix.zip"
$zipPath = Join-Path $repoRoot "dist\$zipName"

# Build into a temp name and move into place only when complete, so a failure
# never destroys an existing good zip.
$tmpZipPath = "$zipPath.tmp.zip"
if (Test-Path $tmpZipPath) {
    Remove-Item $tmpZipPath -Force
}
try {
    Compress-Archive -Path (Join-Path $publishDir "*") -DestinationPath $tmpZipPath
    Move-Item -Path $tmpZipPath -Destination $zipPath -Force
} finally {
    if (Test-Path $tmpZipPath) {
        Remove-Item $tmpZipPath -Force
    }
}

Write-Host ""
Write-Host "Done." -ForegroundColor Green
Write-Host "  Raw output:  $publishDir"
Write-Host "  Zip package: $zipPath"
