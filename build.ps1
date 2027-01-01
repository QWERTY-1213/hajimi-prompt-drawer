<#
.SYNOPSIS
    Build, seed, test, and package Hajimi PromptDrawer (Windows .NET 8 WPF).

.EXAMPLE
    .\build.ps1
    .\build.ps1 -Test
    .\build.ps1 -Test -Offline
    .\build.ps1 -Package -Version v1.1.0
#>
[CmdletBinding()]
param(
    [switch]$SkipSeed,
    [switch]$Test,
    [switch]$Offline,
    [switch]$Package,
    [switch]$SkipPackageGateTest,
    [string]$Version = "dev"
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$RootDir = $PSScriptRoot
$Csproj = Join-Path $RootDir "src\PromptDrawer.csproj"
$BinDir = Join-Path $RootDir "bin"
$SeedScript = Join-Path $RootDir "scripts\seed-prompts.mjs"
$TestScript = Join-Path $RootDir "tests\test-prompt-drawer.mjs"
# Construct Chinese launcher filename from UTF-8 bytes so this script stays 100% ASCII & PS 5.1 BOM-safe
$LauncherFileName = [System.Text.Encoding]::UTF8.GetString([byte[]]@(0xE5,0x90,0xAF,0xE5,0x8A,0xA8,0xE6,0x8F,0x90,0xE7,0xA4,0xBA,0xE8,0xAF,0x8D,0xE6,0x8A,0xBD,0xE5,0xB1,0x89)) + ".vbs"

function Resolve-NodeExe {
    $cmd = Get-Command node -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    if ($env:NODE_EXE -and (Test-Path $env:NODE_EXE)) { return $env:NODE_EXE }
    return $null
}

function Invoke-WinExeCapture {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string[]]$ArgumentList,
        [string]$WorkingDirectory = "",
        [int]$TimeoutMs = 30000
    )
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $FilePath
    $psi.Arguments = ($ArgumentList -join " ")
    if (-not [string]::IsNullOrWhiteSpace($WorkingDirectory)) {
        $psi.WorkingDirectory = $WorkingDirectory
    }
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    $psi.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $psi.StandardErrorEncoding = [System.Text.UTF8Encoding]::new($false)

    $proc = [System.Diagnostics.Process]::Start($psi)
    try {
        $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
        $stderrTask = $proc.StandardError.ReadToEndAsync()
        if (-not $proc.WaitForExit($TimeoutMs)) {
            try { $proc.Kill() } catch {}
            throw "Process timed out after ${TimeoutMs}ms: $FilePath"
        }
        $proc.WaitForExit()
        return [PSCustomObject]@{
            ExitCode = $proc.ExitCode
            StdOut   = $stdoutTask.GetAwaiter().GetResult()
            StdErr   = $stderrTask.GetAwaiter().GetResult()
        }
    } finally {
        $proc.Dispose()
    }
}

function New-Utf8ZipFromDirectory {
    param(
        [Parameter(Mandatory = $true)][string]$SourceDir,
        [Parameter(Mandatory = $true)][string]$ZipPath
    )
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    if (Test-Path $ZipPath) { Remove-Item -LiteralPath $ZipPath -Force }
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $SourceDir,
        $ZipPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false,
        [System.Text.Encoding]::UTF8
    )
}

function Assert-ZipArchiveValid {
    param(
        [Parameter(Mandatory = $true)][string]$ZipPath,
        [Parameter(Mandatory = $true)][string]$VariantName,
        [Parameter(Mandatory = $true)][string]$ExpectedLauncherName
    )
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem

    # 1. Inspect archive entry whitelist & forbidden files using UTF-8 entry names
    $zip = [System.IO.Compression.ZipFile]::Open($ZipPath, [System.IO.Compression.ZipArchiveMode]::Read, [System.Text.Encoding]::UTF8)
    try {
        $entries = @($zip.Entries | ForEach-Object { $_.FullName -replace '\\', '/' })
    } finally {
        $zip.Dispose()
    }

    # 1b. Verify UTF-8 general-purpose bit flag (bit 11 = 0x0800) on non-ASCII launcher header
    $zipBytes = [System.IO.File]::ReadAllBytes($ZipPath)
    $launcherUtf8Verified = $false
    for ($i = 0; $i -lt $zipBytes.Length - 30; $i++) {
        if ($zipBytes[$i] -eq 0x50 -and $zipBytes[$i + 1] -eq 0x4B -and $zipBytes[$i + 2] -eq 0x03 -and $zipBytes[$i + 3] -eq 0x04) {
            $flags = [BitConverter]::ToUInt16($zipBytes, $i + 6)
            $nameLen = [BitConverter]::ToUInt16($zipBytes, $i + 26)
            if ($i + 30 + $nameLen -le $zipBytes.Length) {
                $entryName = [System.Text.Encoding]::UTF8.GetString($zipBytes, $i + 30, $nameLen)
                if ($entryName -eq $ExpectedLauncherName) {
                    if (($flags -band 0x0800) -eq 0) {
                        throw "Release archive ($VariantName) launcher entry missing UTF-8 bit 11 flag (0x0800)"
                    }
                    $launcherUtf8Verified = $true
                    break
                }
            }
        }
    }
    if (-not $launcherUtf8Verified) {
        throw "Release archive ($VariantName) could not verify UTF-8 local header for launcher"
    }

    $required = @(
        "LICENSE",
        "THIRD-PARTY-NOTICES.txt",
        "README.md",
        "docs/design-style-gallery.md",
        "docs/assets/style-sheet-1-interface.png",
        "docs/assets/style-sheet-2-multimedia.jpg",
        $ExpectedLauncherName,
        "bin/PromptDrawer.exe",
        "bin/PromptDrawer.dll",
        "data/prompts.json",
        "data/settings.example.json",
        "scripts/extract-social.mjs",
        "scripts/seed-prompts.mjs"
    )
    foreach ($req in $required) {
        if ($entries -notcontains $req) {
            throw "Release archive ($VariantName) missing required entry: $req"
        }
    }

    $forbiddenPatterns = @('\.pdb$', '^data/settings\.json$', '^data/.*\.bak$', '^data/compose-queue\.json$', '^data/feishu-seen\.json$')
    foreach ($entry in $entries) {
        foreach ($pat in $forbiddenPatterns) {
            if ($entry -match $pat) {
                throw "Release archive ($VariantName) leaked forbidden entry: $entry"
            }
        }
    }

    # 2. Extract final zip into a fresh temp folder and run end-to-end verification from an unrelated working directory
    $verifyDir = Join-Path $env:TEMP ("promptdrawer-verify-" + $VariantName + "-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
    try {
        [System.IO.Compression.ZipFile]::ExtractToDirectory($ZipPath, $verifyDir, [System.Text.Encoding]::UTF8)

        $launcherPath = Join-Path $verifyDir $ExpectedLauncherName
        if (-not (Test-Path -LiteralPath $launcherPath)) {
            throw "Extracted archive ($VariantName) missing UTF-8 launcher: $ExpectedLauncherName"
        }

        $promptsPath = Join-Path $verifyDir "data\prompts.json"
        $promptsBytes = [System.IO.File]::ReadAllBytes($promptsPath)
        if ($promptsBytes.Length -ge 3 -and $promptsBytes[0] -eq 0xEF -and $promptsBytes[1] -eq 0xBB -and $promptsBytes[2] -eq 0xBF) {
            throw "Extracted data/prompts.json ($VariantName) must not have UTF-8 BOM"
        }
        $promptsObj = ([System.Text.Encoding]::UTF8.GetString($promptsBytes)) | ConvertFrom-Json
        if ($promptsObj.prompts.Count -ne 55) {
            throw "Extracted data/prompts.json ($VariantName) expected 55 curated prompts, got $($promptsObj.prompts.Count)"
        }

        $exePath = Join-Path $verifyDir "bin\PromptDrawer.exe"
        $smoke = Invoke-WinExeCapture -FilePath $exePath -ArgumentList @("--self-test") -WorkingDirectory $env:TEMP
        if ($smoke.ExitCode -ne 0 -or $smoke.StdOut -notmatch "ALL 9 C# SELF-TESTS PASSED") {
            throw "Extracted binary end-to-end smoke test failed ($VariantName, exit=$($smoke.ExitCode)):`nSTDOUT:`n$($smoke.StdOut)`nSTDERR:`n$($smoke.StdErr)"
        }
        Write-Host "    Archive verified end-to-end ($VariantName): $($entries.Count) entries, 55 prompts, 9/9 C# self-tests from external cwd." -ForegroundColor Green
    } finally {
        if (Test-Path -LiteralPath $verifyDir) {
            Remove-Item -LiteralPath $verifyDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

Write-Host "==> Building PromptDrawer (Release) -> $BinDir" -ForegroundColor Cyan
dotnet build $Csproj -c Release -o $BinDir --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }

$NodeExe = Resolve-NodeExe
if (-not $SkipSeed) {
    if (-not $NodeExe) {
        throw "Node.js (>= 18) not found in PATH or NODE_EXE. Install Node.js to initialize the 55-prompt library, or pass -SkipSeed explicitly to build binary only."
    }
    Write-Host "==> Seeding curated 55-prompt library (non-destructive)" -ForegroundColor Cyan
    & $NodeExe $SeedScript
    if ($LASTEXITCODE -ne 0) { throw "seed-prompts.mjs failed with exit code $LASTEXITCODE" }
} else {
    Write-Host "==> Skipped data/prompts.json seeding (-SkipSeed specified)." -ForegroundColor Yellow
}

$shouldRunTests = $Test -or ($Package -and -not $SkipPackageGateTest)
if ($shouldRunTests) {
    if (-not $NodeExe) { throw "Node.js is required to run full-stack tests." }
    if (-not (Test-Path -LiteralPath (Join-Path $RootDir "data\prompts.json"))) {
        Write-Host "==> Initializing data/prompts.json before test gate" -ForegroundColor Cyan
        & $NodeExe $SeedScript
        if ($LASTEXITCODE -ne 0) { throw "seed-prompts.mjs failed with exit code $LASTEXITCODE" }
    }
    $testArgs = @($TestScript)
    if ($Offline -or (-not $Test -and $Package)) { $testArgs += "--offline" }
    Write-Host "==> Running full-stack test suite ($($testArgs -join ' '))" -ForegroundColor Cyan
    & $NodeExe @testArgs
    if ($LASTEXITCODE -ne 0) { throw "Tests failed with exit code $LASTEXITCODE" }
}

if ($Package) {
    if (-not $NodeExe) { throw "Node.js is required to generate clean seed prompts for release archives." }
    if ($Version -notmatch '^[0-9A-Za-z._-]+$') {
        throw "Invalid Version string: $Version"
    }

    $ReleaseDir = Join-Path $RootDir "release"
    $BackupReleaseDir = Join-Path $RootDir "release.prev"
    # Stage on the same volume as $ReleaseDir so directory swap is an atomic same-volume rename
    $StageRoot = Join-Path $RootDir (".release-staging-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
    $StagedOut = Join-Path $StageRoot "_out"
    New-Item -ItemType Directory -Path $StagedOut -Force | Out-Null

    try {
        $variants = @(
            @{ Name = "framework-dependent"; SelfContained = "false" },
            @{ Name = "standalone";          SelfContained = "true"  }
        )

        $whitelistedScripts = @("extract-social.mjs", "seed-prompts.mjs")
        $stagedZips = @()

        foreach ($v in $variants) {
            $stageDir = Join-Path $StageRoot $v.Name
            $stageBin = Join-Path $stageDir "bin"
            $stageScripts = Join-Path $stageDir "scripts"
            $stageData = Join-Path $stageDir "data"

            New-Item -ItemType Directory -Path $stageBin, $stageScripts, $stageData -Force | Out-Null

            Write-Host "==> Publishing $($v.Name) (win-x64, self-contained=$($v.SelfContained))" -ForegroundColor Cyan
            dotnet publish $Csproj `
                -c Release `
                -r win-x64 `
                --self-contained $v.SelfContained `
                -p:PublishSingleFile=false `
                -p:DebugType=none `
                -p:DebugSymbols=false `
                -o $stageBin `
                --nologo
            if ($LASTEXITCODE -ne 0) { throw "dotnet publish ($($v.Name)) failed with exit code $LASTEXITCODE" }

            Get-ChildItem -Path $stageBin -Filter "*.pdb" -ErrorAction SilentlyContinue | Remove-Item -Force

            # Explicit whitelist copy (zero wildcards)
            foreach ($scriptName in $whitelistedScripts) {
                Copy-Item -LiteralPath (Join-Path $RootDir "scripts\$scriptName") -Destination $stageScripts -Force
            }
            Copy-Item -LiteralPath (Join-Path $RootDir $LauncherFileName) -Destination $stageDir -Force
            Copy-Item -LiteralPath (Join-Path $RootDir "README.md") -Destination $stageDir -Force
            $stageDocsAssets = Join-Path $stageDir "docs\assets"
            New-Item -ItemType Directory -Path $stageDocsAssets -Force | Out-Null
            Copy-Item -LiteralPath (Join-Path $RootDir "docs\design-style-gallery.md") -Destination (Join-Path $stageDir "docs\design-style-gallery.md") -Force
            Copy-Item -LiteralPath (Join-Path $RootDir "docs\assets\style-sheet-1-interface.png") -Destination (Join-Path $stageDocsAssets "style-sheet-1-interface.png") -Force
            Copy-Item -LiteralPath (Join-Path $RootDir "docs\assets\style-sheet-2-multimedia.jpg") -Destination (Join-Path $stageDocsAssets "style-sheet-2-multimedia.jpg") -Force
            Copy-Item -LiteralPath (Join-Path $RootDir "LICENSE") -Destination $stageDir -Force
            Copy-Item -LiteralPath (Join-Path $RootDir "THIRD-PARTY-NOTICES.txt") -Destination $stageDir -Force
            Copy-Item -LiteralPath (Join-Path $RootDir "data\settings.example.json") -Destination $stageData -Force

            # Generate a completely clean 55-prompt data/prompts.json isolated inside stageDir
            & $NodeExe (Join-Path $stageScripts "seed-prompts.mjs")
            if ($LASTEXITCODE -ne 0) { throw "Seeding release stage ($($v.Name)) failed" }

            $zipName = "hajimi-prompt-drawer-$Version-win-x64-$($v.Name).zip"
            $stagedZipPath = Join-Path $StagedOut $zipName
            New-Utf8ZipFromDirectory -SourceDir $stageDir -ZipPath $stagedZipPath

            # End-to-end verification on the final zip itself (extract -> validate entries & 55 prompts -> run exe from external cwd)
            Assert-ZipArchiveValid -ZipPath $stagedZipPath -VariantName $v.Name -ExpectedLauncherName $LauncherFileName

            $stagedZips += $stagedZipPath
        }

        # Write SHA256SUMS.txt inside isolated staging output (strict LF line endings for cross-platform sha256sum -c)
        $stagedSumPath = Join-Path $StagedOut "SHA256SUMS.txt"
        $sumLines = foreach ($z in $stagedZips) {
            $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $z).Hash.ToLowerInvariant()
            "$hash  $(Split-Path -Leaf $z)"
        }
        [System.IO.File]::WriteAllText($stagedSumPath, (($sumLines -join "`n") + "`n"), [System.Text.UTF8Encoding]::new($false))

        # All checks passed: same-volume directory swap with rollback protection
        if (Test-Path -LiteralPath $BackupReleaseDir) {
            Remove-Item -LiteralPath $BackupReleaseDir -Recurse -Force
        }
        $hadPrevious = Test-Path -LiteralPath $ReleaseDir
        try {
            if ($hadPrevious) {
                Move-Item -LiteralPath $ReleaseDir -Destination $BackupReleaseDir -Force
            }
            Move-Item -LiteralPath $StagedOut -Destination $ReleaseDir -Force
            if ($hadPrevious -and (Test-Path -LiteralPath $BackupReleaseDir)) {
                Remove-Item -LiteralPath $BackupReleaseDir -Recurse -Force
            }
        } catch {
            if (-not (Test-Path -LiteralPath $ReleaseDir) -and (Test-Path -LiteralPath $BackupReleaseDir)) {
                Move-Item -LiteralPath $BackupReleaseDir -Destination $ReleaseDir -Force -ErrorAction SilentlyContinue
            }
            throw
        }
        Write-Host "==> Verified release bundle atomically committed to $ReleaseDir" -ForegroundColor Green
    } finally {
        if (Test-Path -LiteralPath $StageRoot) {
            Remove-Item -LiteralPath $StageRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

Write-Host "==> Done." -ForegroundColor Green
