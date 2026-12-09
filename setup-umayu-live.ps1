<#
.SYNOPSIS
    Applies the UmaYuLive add-on and zero-context patches onto a clean checkout of
    katboi01/UmaViewer at the exact pinned commit (07f82e9f, 2026-07-18), and optionally
    builds UmaYuLive.exe with Unity 2022.3.62f3 / 2022.3.62f1.

.DESCRIPTION
    This repository distributes ONLY UmaYuLive's own add-on scripts/assets and minimal
    zero-context line patches. Upstream UmaViewer source files are NOT included and are
    fetched directly from https://github.com/katboi01/UmaViewer on the user's machine.

.PARAMETER SourceDir
    Optional path to an existing local katboi01/UmaViewer directory at commit 07f82e9f.
    If omitted, the script downloads commit 07f82e9f directly from GitHub (via git or ZIP).

.PARAMETER OutputProjectDir
    Destination folder for the patched Unity project. Defaults to .\work\UmaYuLiveProject.
    Ignored when -InPlace is set.

.PARAMETER InPlace
    Patch -SourceDir directly in place instead of copying to -OutputProjectDir.

.PARAMETER Build
    After applying patches and add-on files, invoke Unity Editor in batch mode to compile
    Windows x64 IL2CPP UmaYuLive.exe.

.PARAMETER BuildOutputDir
    Output folder for UmaYuLive.exe when -Build is set. Defaults to .\work\UmaYuLiveBuild.

.PARAMETER UnityExe
    Optional explicit path to Unity.exe (2022.3.62f3 or 2022.3.62f1). Auto-detected if omitted.

.PARAMETER CleanBuild
    When -Build succeeds, remove Unity debug folders (*_DoNotShip, *_BackUpThisFolder*) and *.pdb
    files so the output directory stays clean and free of local machine build paths.

.PARAMETER PreserveLibrary
    Keep an existing Unity Library\ import cache inside the destination project so a rebuild
    re-imports only the changed assets instead of reimporting the whole UmaViewer project.

.PARAMETER DryRun
    Verify SHA-256 hashes of every file to patch without modifying any files on disk.

.PARAMETER CheckEnvironment
    Report the build toolchain state (Unity Editor, Windows IL2CPP module, Visual Studio C++
    tools, build output lock) and exit without patching or building.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\setup-umayu-live.ps1 -PreserveLibrary

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\setup-umayu-live.ps1 -CheckEnvironment
#>
[CmdletBinding()]
param(
    [string]$SourceDir,
    [string]$OutputProjectDir,
    [switch]$InPlace,
    [switch]$Build,
    [string]$BuildOutputDir,
    [string]$UnityExe,
    [switch]$CleanBuild,
    [switch]$PreserveLibrary,
    [switch]$DryRun,
    [switch]$CheckEnvironment
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$RepoRoot = $PSScriptRoot
$ManifestPath = Join-Path $RepoRoot 'patches\manifest.json'
$DeleteListPath = Join-Path $RepoRoot 'patches\delete_files.json'
$AddonDir = Join-Path $RepoRoot 'addon'

# Upstream commit 07f82e9f ships a legacy physics plugin that strict antivirus products
# quarantine during extraction; the installer probes it to report a precise diagnostic.
$UpstreamQuarantineProbe = 'Assets\Plugins\CySpringPlugin.dll'

if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
    throw "Missing manifest file: $ManifestPath"
}
if (-not (Test-Path -LiteralPath $DeleteListPath -PathType Leaf)) {
    throw "Missing delete list file: $DeleteListPath"
}
if (-not (Test-Path -LiteralPath $AddonDir -PathType Container)) {
    throw "Missing addon directory: $AddonDir"
}

function Read-JsonFile([string]$Path) {
    $raw = [System.IO.File]::ReadAllText($Path, [System.Text.Encoding]::UTF8)
    if ($PSVersionTable.PSVersion.Major -lt 6) {
        try {
            Add-Type -AssemblyName System.Web.Extensions -ErrorAction Stop
            $ser = New-Object System.Web.Script.Serialization.JavaScriptSerializer
            $ser.MaxJsonLength = 67108864
            $ser.RecursionLimit = 256
            return $ser.DeserializeObject($raw)
        } catch {
            return ($raw | ConvertFrom-Json)
        }
    }
    return ($raw | ConvertFrom-Json -AsHashtable)
}

function Get-LfNormalizedBytes([byte[]]$Bytes) {
    $offset = 0
    if ($Bytes.Length -ge 3 -and $Bytes[0] -eq 0xEF -and $Bytes[1] -eq 0xBB -and $Bytes[2] -eq 0xBF) {
        $offset = 3
    }
    $text = [System.Text.Encoding]::UTF8.GetString($Bytes, $offset, $Bytes.Length - $offset)
    $lfText = $text.Replace("`r`n", "`n")
    return [System.Text.Encoding]::UTF8.GetBytes($lfText)
}

function Get-Sha256Hex([byte[]]$Bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha.ComputeHash($Bytes)
        $sb = New-Object System.Text.StringBuilder ($hash.Length * 2)
        foreach ($b in $hash) {
            [void]$sb.Append($b.ToString('x2'))
        }
        return $sb.ToString()
    } finally {
        $sha.Dispose()
    }
}

function Get-FileLfState([string]$FilePath) {
    $rawBytes = [System.IO.File]::ReadAllBytes($FilePath)
    $lfBytes = Get-LfNormalizedBytes $rawBytes
    return @{
        Sha256Lf = Get-Sha256Hex $lfBytes
        LfText   = [System.Text.Encoding]::UTF8.GetString($lfBytes)
    }
}

function Assert-SafeRelativePath([string]$RelPath) {
    if ([string]::IsNullOrWhiteSpace($RelPath)) {
        throw "Empty relative path in patch metadata."
    }
    $norm = $RelPath.Replace('\', '/')
    if ($norm.StartsWith('/') -or $norm.Contains(':') -or ($norm.Split('/') -contains '..')) {
        throw "Unsafe relative path rejected: '$RelPath'"
    }
    return $norm
}

function Copy-ProjectTree([string]$FromDir, [string]$ToDir, [switch]$KeepLibrary) {
    Write-Host "[UmaYuLive] Copying upstream UmaViewer files to: $ToDir"
    if (Test-Path -LiteralPath $ToDir) {
        if ($KeepLibrary) {
            Get-ChildItem -LiteralPath $ToDir -Force | Where-Object { $_.Name -ne 'Library' } | Remove-Item -Recurse -Force
            Write-Host "[UmaYuLive] Preserving the existing Unity Library\ import cache (-PreserveLibrary)."
        } else {
            Remove-Item -LiteralPath $ToDir -Recurse -Force
        }
    }
    if (-not (Test-Path -LiteralPath $ToDir)) {
        New-Item -ItemType Directory -Path $ToDir -Force | Out-Null
    }

    $skipDirs = @('.git', 'Library', 'Temp', 'Obj', 'Logs', 'UserSettings', 'Build', 'Builds')
    $entries = Get-ChildItem -LiteralPath $FromDir -Force
    foreach ($entry in $entries) {
        if ($entry.PSIsContainer -and ($skipDirs -contains $entry.Name)) {
            continue
        }
        if (-not $entry.PSIsContainer -and ($entry.Name -ieq 'Config.json' -or $entry.Extension -ieq '.log')) {
            continue
        }
        Copy-Item -LiteralPath $entry.FullName -Destination (Join-Path $ToDir $entry.Name) -Recurse -Force
    }
}

function Assert-PinnedUpstreamSource([hashtable]$Upstream) {
    $repository = [string]$Upstream['repository']
    $zipUrl = [string]$Upstream['zip_url']
    if ($repository -notlike 'https://github.com/katboi01/UmaViewer') {
        throw "manifest.json upstream.repository must be https://github.com/katboi01/UmaViewer (found '$repository')."
    }
    if ($zipUrl -notlike 'https://github.com/katboi01/UmaViewer/*') {
        throw "manifest.json upstream.zip_url must point into https://github.com/katboi01/UmaViewer/ (found '$zipUrl')."
    }
    if ([string]$Upstream['commit'] -notmatch '^[0-9a-f]{40}$') {
        throw "manifest.json upstream.commit must be a full 40-character Git SHA-1 (found '$($Upstream['commit'])')."
    }
}

function Fetch-PinnedUpstream([hashtable]$Upstream, [string]$DestDir, [switch]$KeepLibrary) {
    $repoUrl = "$($Upstream['repository']).git"
    $commit = $Upstream['commit']
    $zipUrl = $Upstream['zip_url']
    $commitShort = $commit.Substring(0, 8)

    Write-Host "[UmaYuLive] Fetching pinned upstream UmaViewer commit $commit ($($Upstream['commit_date']))..."
    Write-Host "            Source: $($Upstream['repository'])"

    $libraryStash = $null
    if ($KeepLibrary -and (Test-Path -LiteralPath (Join-Path $DestDir 'Library') -PathType Container)) {
        $libraryStash = Join-Path (Split-Path -Parent $DestDir) "_library_cache_$([guid]::NewGuid().ToString('N').Substring(0, 8))"
        Move-Item -LiteralPath (Join-Path $DestDir 'Library') -Destination $libraryStash
        Write-Host "[UmaYuLive] Preserving the existing Unity Library\ import cache (-PreserveLibrary)."
    }

    try {
        if (Test-Path -LiteralPath $DestDir) {
            Remove-Item -LiteralPath $DestDir -Recurse -Force
        }
        New-Item -ItemType Directory -Path $DestDir -Force | Out-Null

        $gitCmd = Get-Command git -ErrorAction SilentlyContinue
        if ($gitCmd) {
            Write-Host "[UmaYuLive] Using git shallow fetch for exact commit $commit ..."
            & git -C $DestDir init --quiet
            if ($LASTEXITCODE -ne 0) { throw "git init failed." }
            & git -C $DestDir fetch --depth 1 $repoUrl $commit
            if ($LASTEXITCODE -ne 0) {
                Write-Warning "git fetch by commit failed; falling back to the GitHub archive ZIP..."
                Remove-Item -LiteralPath $DestDir -Recurse -Force
                New-Item -ItemType Directory -Path $DestDir -Force | Out-Null
                $gitCmd = $null
            } else {
                & git -C $DestDir checkout --quiet FETCH_HEAD
                if ($LASTEXITCODE -ne 0) { throw "git checkout FETCH_HEAD failed." }
                Remove-Item -LiteralPath (Join-Path $DestDir '.git') -Recurse -Force -ErrorAction SilentlyContinue
                return
            }
        }

        # ZIP fallback (no Git required): download to a .part file first so an interrupted
        # transfer can never be mistaken for a complete archive.
        $workRoot = Split-Path -Parent $DestDir
        if (-not (Test-Path -LiteralPath $workRoot)) {
            New-Item -ItemType Directory -Path $workRoot -Force | Out-Null
        }
        $zipPath = Join-Path $workRoot "UmaViewer-$commitShort.zip"
        $partPath = "$zipPath.part"
        $extractDir = Join-Path $workRoot "_extract_$commitShort"
        if (Test-Path -LiteralPath $extractDir) { Remove-Item -LiteralPath $extractDir -Recurse -Force }
        if (Test-Path -LiteralPath $partPath) { Remove-Item -LiteralPath $partPath -Force }

        Write-Host "[UmaYuLive] Downloading archive: $zipUrl"
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        try {
            Invoke-WebRequest -Uri $zipUrl -OutFile $partPath -UseBasicParsing
            Move-Item -LiteralPath $partPath -Destination $zipPath -Force
        } catch {
            Remove-Item -LiteralPath $partPath -Force -ErrorAction SilentlyContinue
            throw "Failed to download the pinned UmaViewer archive from $zipUrl : $($_.Exception.Message)"
        }

        Write-Host "[UmaYuLive] Extracting archive (path-traversal guarded)..."
        Expand-ZipSafely -ZipPath $zipPath -DestDir $extractDir
        $inner = Get-ChildItem -LiteralPath $extractDir -Directory | Select-Object -First 1
        if (-not $inner) {
            throw "Extracted ZIP did not contain an UmaViewer root directory."
        }
        $probePath = Join-Path $inner.FullName $UpstreamQuarantineProbe
        if (-not (Test-Path -LiteralPath $probePath -PathType Leaf)) {
            throw (Get-QuarantineDiagnostic $probePath 'file missing right after extraction (removed by antivirus quarantine)')
        }
        Remove-Item -LiteralPath $DestDir -Recurse -Force
        Move-Item -LiteralPath $inner.FullName -Destination $DestDir
        Remove-Item -LiteralPath $extractDir -Recurse -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $zipPath -Force -ErrorAction SilentlyContinue
    } finally {
        if ($libraryStash -and (Test-Path -LiteralPath $libraryStash)) {
            if (Test-Path -LiteralPath $DestDir -PathType Container) {
                Move-Item -LiteralPath $libraryStash -Destination (Join-Path $DestDir 'Library')
            } else {
                Remove-Item -LiteralPath $libraryStash -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    }
}

function Test-ExeInUse([string]$ExePath) {
    if (-not (Test-Path -LiteralPath $ExePath -PathType Leaf)) {
        return $false
    }
    $processName = [System.IO.Path]::GetFileNameWithoutExtension($ExePath)
    if (@(Get-Process -Name $processName -ErrorAction SilentlyContinue).Count -gt 0) {
        return $true
    }
    try {
        $handle = [System.IO.File]::Open($ExePath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
        $handle.Dispose()
        return $false
    } catch {
        return $true
    }
}

function Get-UnityHubEditorRoots {
    $roots = New-Object System.Collections.Generic.List[string]
    foreach ($candidate in @(
            (Join-Path $env:ProgramFiles 'Unity\Hub\Editor'),
            'C:\Program Files\Unity\Hub\Editor',
            'D:\Program Files\Unity\Hub\Editor')) {
        if (-not [string]::IsNullOrWhiteSpace($candidate)) {
            [void]$roots.Add($candidate)
        }
    }

    # Unity Hub stores custom editor install roots in secondaryInstallPath.json (string or array).
    $secondaryPathFile = Join-Path (Join-Path $env:APPDATA 'UnityHub') 'secondaryInstallPath.json'
    if (Test-Path -LiteralPath $secondaryPathFile -PathType Leaf) {
        try {
            $parsed = Read-JsonFile $secondaryPathFile
            $entries = if ($parsed -is [string]) { @($parsed) } elseif ($parsed -is [System.Collections.IDictionary]) { @() } else { @($parsed) }
            foreach ($entry in $entries) {
                if (($entry -is [string]) -and -not [string]::IsNullOrWhiteSpace($entry)) {
                    [void]$roots.Add($entry.TrimEnd('\'))
                }
            }
        } catch {
            Write-Warning "Could not read the Unity Hub secondary install path file: $secondaryPathFile"
        }
    }
    return ,([string[]]($roots | Select-Object -Unique))
}

function Get-UnityHubRegisteredExecutables {
    # Unity Hub 3.x records every installed editor's location in editors-v2.json.
    $registryFile = Join-Path (Join-Path $env:APPDATA 'UnityHub') 'editors-v2.json'
    if (-not (Test-Path -LiteralPath $registryFile -PathType Leaf)) {
        return ,([string[]]@())
    }
    try {
        $data = Read-JsonFile $registryFile
    } catch {
        Write-Warning "Could not parse the Unity Hub editor registry: $registryFile"
        return ,([string[]]@())
    }

    $locations = New-Object System.Collections.Generic.List[string]
    $pending = New-Object System.Collections.Stack
    $pending.Push($data)
    while ($pending.Count -gt 0) {
        $node = $pending.Pop()
        if ($null -eq $node) { continue }
        if ($node -is [System.Collections.IDictionary]) {
            foreach ($key in @($node.Keys)) {
                if ([string]$key -ieq 'location') {
                    $value = $node[$key]
                    if (($value -is [string]) -and -not [string]::IsNullOrWhiteSpace($value)) {
                        [void]$locations.Add($value)
                    }
                } else {
                    $pending.Push($node[$key])
                }
            }
        } elseif (($node -is [System.Collections.IEnumerable]) -and -not ($node -is [string])) {
            foreach ($item in $node) {
                $pending.Push($item)
            }
        }
    }
    return ,([string[]]($locations | Select-Object -Unique))
}

function Resolve-UnityExecutable([string]$Location) {
    if ([string]::IsNullOrWhiteSpace($Location)) { return $null }
    foreach ($candidate in @(
            $Location,
            (Join-Path $Location 'Editor\Unity.exe'),
            (Join-Path $Location 'Unity.exe'))) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return $candidate
        }
    }
    return $null
}

function Find-UnityEditor([string]$ExplicitUnity, [string[]]$PreferredVersions) {
    if (-not [string]::IsNullOrWhiteSpace($ExplicitUnity)) {
        if (-not (Test-Path -LiteralPath $ExplicitUnity -PathType Leaf)) {
            throw "Specified Unity.exe not found: $ExplicitUnity"
        }
        return $ExplicitUnity
    }

    $registered = Get-UnityHubRegisteredExecutables
    $hubRoots = Get-UnityHubEditorRoots

    foreach ($ver in $PreferredVersions) {
        foreach ($location in $registered) {
            $resolved = Resolve-UnityExecutable $location
            if (-not $resolved) { continue }
            if ($resolved -notmatch "[\\/]$([regex]::Escape($ver))[\\/]") { continue }
            return $resolved
        }
        foreach ($hub in $hubRoots) {
            $cand = Join-Path $hub "$ver\Editor\Unity.exe"
            if (Test-Path -LiteralPath $cand -PathType Leaf) {
                return $cand
            }
        }
    }
    return $null
}

# The "Windows Build Support (IL2CPP)" Unity Hub module ships this player variation.
function Test-WindowsIl2CppModule([string]$UnityExecutable) {
    $editorFolder = Split-Path -Parent $UnityExecutable
    $variation = Join-Path $editorFolder 'Data\PlaybackEngines\WindowsStandaloneSupport\Variations\win64_player_nondevelopment_il2cpp'
    return (Test-Path -LiteralPath $variation -PathType Container)
}

function Get-VsCppBuildTools {
    $vswhereCandidates = New-Object System.Collections.Generic.List[string]
    $x86ProgramFiles = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
    if (-not [string]::IsNullOrWhiteSpace($x86ProgramFiles)) {
        [void]$vswhereCandidates.Add((Join-Path $x86ProgramFiles 'Microsoft Visual Studio\Installer\vswhere.exe'))
    }
    if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
        [void]$vswhereCandidates.Add((Join-Path $env:ProgramFiles 'Microsoft Visual Studio\Installer\vswhere.exe'))
    }

    foreach ($vswhere in $vswhereCandidates) {
        if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) { continue }
        $found = @(& $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null)
        if ($LASTEXITCODE -ne 0) { continue }
        $installPath = $found | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -First 1
        if ($installPath) {
            return ([string]$installPath).Trim()
        }
    }
    return $null
}

function Get-QuarantineDiagnostic([string]$AffectedPath, [string]$Reason) {
    return @"
Antivirus software blocked an upstream UmaViewer file (legacy CySpring physics plugin):
    $AffectedPath
    Reason: $Reason

That file belongs to upstream katboi01/UmaViewer @ 07f82e9f, not to UmaYuLive; Windows Defender
or another AV product may quarantine it on strict machines. Add the workspace folder to your
antivirus exclusions and re-run, or follow the manual setup guide in UmaYu -> Settings -> Game audio.
"@
}

# Extracts a ZIP archive while rejecting absolute paths, drive prefixes, '..' components and
# symlink entries (Zip-Slip), and reports an access error on the quarantine probe as an
# antivirus diagnostic instead of a bare PowerShell failure.
function Expand-ZipSafely([string]$ZipPath, [string]$DestDir) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem -ErrorAction SilentlyContinue

    $destFull = [System.IO.Path]::GetFullPath($DestDir)
    if (-not (Test-Path -LiteralPath $destFull)) {
        New-Item -ItemType Directory -Path $destFull -Force | Out-Null
    }
    $destPrefix = $destFull.TrimEnd('\') + '\'
    $probeLeaf = Split-Path -Leaf $UpstreamQuarantineProbe

    $archive = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        foreach ($entry in $archive.Entries) {
            if ([string]::IsNullOrWhiteSpace($entry.Name)) { continue }

            $unixMode = ($entry.ExternalAttributes -shr 16) -band 0xF000
            if ($unixMode -eq 0xA000) {
                throw "Symlink entry rejected in archive: '$($entry.FullName)'"
            }

            $rel = Assert-SafeRelativePath $entry.FullName
            $targetPath = [System.IO.Path]::GetFullPath((Join-Path $destFull ($rel.Replace('/', '\'))))
            if (-not $targetPath.StartsWith($destPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "Unsafe archive entry rejected: '$($entry.FullName)'"
            }

            $parentDir = Split-Path -Parent $targetPath
            if (-not (Test-Path -LiteralPath $parentDir)) {
                New-Item -ItemType Directory -Path $parentDir -Force | Out-Null
            }
            try {
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $targetPath, $true)
            } catch {
                if ([System.IO.Path]::GetFileName($rel) -ieq $probeLeaf) {
                    throw (Get-QuarantineDiagnostic $targetPath $_.Exception.Message)
                }
                throw
            }
        }
    } finally {
        $archive.Dispose()
    }
}

function Assert-BuildEnvironment([string]$UnityExecutable, [string]$OutputDir) {
    $problems = New-Object System.Collections.Generic.List[string]
    $warnings = New-Object System.Collections.Generic.List[string]

    if (Test-WindowsIl2CppModule $UnityExecutable) {
        Write-Host "[PREFLIGHT] Windows IL2CPP module : present" -ForegroundColor Green
    } else {
        Write-Host "[PREFLIGHT] Windows IL2CPP module : MISSING" -ForegroundColor Red
        $problems.Add('The Windows Build Support (IL2CPP) module is missing for this Unity Editor. Install it from Unity Hub -> Installs -> Add modules, then re-run.')
    }

    $vsPath = Get-VsCppBuildTools
    if ($vsPath) {
        Write-Host "[PREFLIGHT] Visual Studio C++    : $vsPath" -ForegroundColor Green
    } else {
        Write-Host "[PREFLIGHT] Visual Studio C++    : NOT DETECTED" -ForegroundColor Yellow
        $warnings.Add('Visual Studio 2022 with the "Desktop development with C++" workload was not detected; Unity IL2CPP linking fails until it is installed (https://visualstudio.microsoft.com/downloads/).')
    }

    $targetExe = Join-Path $OutputDir 'UmaYuLive.exe'
    if (Test-ExeInUse $targetExe) {
        Write-Host "[PREFLIGHT] Build output         : LOCKED ($targetExe)" -ForegroundColor Red
        $problems.Add("$targetExe is running or locked. Close UmaYuLive and any active UmaYu Live 3D / Race 3D session, then retry the build.")
    } else {
        Write-Host "[PREFLIGHT] Build output         : ready ($OutputDir)"
    }

    foreach ($w in $warnings) {
        Write-Warning $w
    }
    if ($problems.Count -gt 0) {
        Write-Host ""
        Write-Host "[ERROR] Build environment is not ready:" -ForegroundColor Red
        foreach ($p in $problems) {
            Write-Host "        - $p" -ForegroundColor Red
        }
        exit 1
    }
}

$manifest = Read-JsonFile $ManifestPath
$deleteObj = Read-JsonFile $DeleteListPath
$upstream = $manifest['upstream']
$pinnedCommit = $upstream['commit']
Assert-PinnedUpstreamSource $upstream

Write-Host "==============================================================================="
Write-Host " UmaYuLive Add-on & Patch Installer"
Write-Host " Pinned upstream UmaViewer commit: $pinnedCommit ($($upstream['commit_date']))"
Write-Host "==============================================================================="

# 1. Resolve target project directory
if ([string]::IsNullOrWhiteSpace($OutputProjectDir)) {
    $OutputProjectDir = Join-Path $RepoRoot 'work\UmaYuLiveProject'
}
if ([string]::IsNullOrWhiteSpace($BuildOutputDir)) {
    $BuildOutputDir = Join-Path $RepoRoot 'work\UmaYuLiveBuild'
}

if ($CheckEnvironment) {
    $probeUnityPath = Find-UnityEditor -ExplicitUnity $UnityExe -PreferredVersions @($upstream['compatible_unity_versions'])
    if (-not $probeUnityPath) {
        Write-Host "[ERROR] Unity Editor ($($upstream['compatible_unity_versions'] -join ' or ')) not found. Install it via Unity Hub or pass -UnityExe <path>." -ForegroundColor Red
        exit 1
    }
    Write-Host "[PREFLIGHT] Unity Editor          : $probeUnityPath"
    Assert-BuildEnvironment -UnityExecutable $probeUnityPath -OutputDir $BuildOutputDir
    Write-Host ""
    Write-Host "[OK] Build environment is ready for the UmaYuLive Unity build." -ForegroundColor Green
    exit 0
}

$targetDir = $null
if ($DryRun) {
    if ([string]::IsNullOrWhiteSpace($SourceDir)) {
        throw "DryRun requires -SourceDir pointing to an UmaViewer folder to verify."
    }
    if (-not (Test-Path -LiteralPath $SourceDir -PathType Container)) {
        throw "SourceDir not found: $SourceDir"
    }
    $targetDir = (Resolve-Path -LiteralPath $SourceDir).Path
} elseif ([string]::IsNullOrWhiteSpace($SourceDir)) {
    $targetDir = $OutputProjectDir
    Fetch-PinnedUpstream -Upstream $upstream -DestDir $targetDir -KeepLibrary:$PreserveLibrary
} else {
    if (-not (Test-Path -LiteralPath $SourceDir -PathType Container)) {
        throw "SourceDir not found: $SourceDir"
    }
    $resolvedSource = (Resolve-Path -LiteralPath $SourceDir).Path
    if ($InPlace) {
        $targetDir = $resolvedSource
    } else {
        $targetDir = $OutputProjectDir
        Copy-ProjectTree -FromDir $resolvedSource -ToDir $targetDir -KeepLibrary:$PreserveLibrary
    }
}

# 2. Pre-flight verification of ALL 64 patch target files BEFORE writing anything
Write-Host ""
Write-Host "[1/4] Verifying upstream file checksums ($($manifest['patches'].Count) files)..."
$readyCount = 0
$alreadyCount = 0
$mismatches = New-Object System.Collections.Generic.List[string]
$missing = New-Object System.Collections.Generic.List[string]

foreach ($entry in $manifest['patches']) {
    $rel = Assert-SafeRelativePath $entry['path']
    $full = Join-Path $targetDir ($rel.Replace('/', '\'))
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
        $missing.Add($rel)
        continue
    }
    $state = Get-FileLfState $full
    if ($state.Sha256Lf -eq $entry['base_sha256_lf']) {
        $readyCount++
    } elseif ($state.Sha256Lf -eq $entry['target_sha256_lf']) {
        $alreadyCount++
    } else {
        $mismatches.Add("$rel (found $($state.Sha256Lf.Substring(0,12)), expected base $($entry['base_sha256_lf'].Substring(0,12)))")
    }
}

Write-Host "      Ready to patch  : $readyCount"
Write-Host "      Already patched : $alreadyCount"
Write-Host "      Missing         : $($missing.Count)"
Write-Host "      Version mismatch: $($mismatches.Count)"

if ($missing.Count -gt 0 -or $mismatches.Count -gt 0) {
    Write-Host ""
    Write-Host "[ERROR] Upstream UmaViewer version mismatch detected!" -ForegroundColor Red
    Write-Host "        This patch kit requires katboi01/UmaViewer commit $pinnedCommit ($($upstream['commit_date']))." -ForegroundColor Red
    Write-Host "        Newer UmaViewer releases (e.g. v2.1.35 / 2026-12-02) refactored 35 patched files" -ForegroundColor Red
    Write-Host "        and cannot be patched directly." -ForegroundColor Red
    if ($missing.Count -gt 0) {
        Write-Host ""
        Write-Host "Missing files (first 10):" -ForegroundColor Yellow
        $missing | Select-Object -First 10 | ForEach-Object { Write-Host "  - $_" -ForegroundColor Yellow }
    }
    if ($mismatches.Count -gt 0) {
        Write-Host ""
        Write-Host "Mismatched files (first 10):" -ForegroundColor Yellow
        $mismatches | Select-Object -First 10 | ForEach-Object { Write-Host "  - $_" -ForegroundColor Yellow }
    }
    Write-Host ""
    Write-Host "Fix: run setup-umayu-live.ps1 WITHOUT -SourceDir so it automatically fetches" -ForegroundColor Cyan
    Write-Host "     commit $pinnedCommit directly from $($upstream['repository'])." -ForegroundColor Cyan
    exit 1
}

if ($DryRun) {
    Write-Host ""
    Write-Host "[OK] DryRun verification passed cleanly. No files were modified." -ForegroundColor Green
    exit 0
}

# 3. Delete legacy/duplicate upstream files
Write-Host ""
Write-Host "[2/4] Removing legacy/duplicate upstream files ($($deleteObj['files'].Count) entries)..."
$removedFiles = 0
foreach ($delRelRaw in $deleteObj['files']) {
    $delRel = Assert-SafeRelativePath $delRelRaw
    $delFull = Join-Path $targetDir ($delRel.Replace('/', '\'))
    if (Test-Path -LiteralPath $delFull -PathType Leaf) {
        Remove-Item -LiteralPath $delFull -Force
        $removedFiles++
    }
}
# Clean now-empty legacy directories and their .meta files
$legacyDirs = @(
    'Assets\Plugins\StandaloneFileBrowser',
    'Assets\Scripts\umamusume\Gallop\DereScript',
    'Assets\Scripts\umamusume\Gallop\StageScript\CySpring'
)
foreach ($ld in $legacyDirs) {
    $ldFull = Join-Path $targetDir $ld
    if (Test-Path -LiteralPath $ldFull -PathType Container) {
        $remaining = Get-ChildItem -LiteralPath $ldFull -Recurse -File -ErrorAction SilentlyContinue
        if (-not $remaining) {
            Remove-Item -LiteralPath $ldFull -Recurse -Force
            $meta = "$ldFull.meta"
            if (Test-Path -LiteralPath $meta -PathType Leaf) {
                Remove-Item -LiteralPath $meta -Force
            }
        }
    }
}
Write-Host "      Removed $removedFiles file(s)."

# 4. Apply zero-context patches with bit-exact SHA-256 verification
Write-Host ""
Write-Host "[3/4] Applying $($manifest['patches'].Count) zero-context patches..."
$appliedCount = 0
$skippedCount = 0

foreach ($entry in $manifest['patches']) {
    $rel = Assert-SafeRelativePath $entry['path']
    $full = Join-Path $targetDir ($rel.Replace('/', '\'))
    $state = Get-FileLfState $full
    if ($state.Sha256Lf -eq $entry['target_sha256_lf']) {
        $skippedCount++
        continue
    }

    $patchPath = Join-Path $RepoRoot ($entry['patch_file'].Replace('/', '\'))
    $patch = Read-JsonFile $patchPath
    $baseLines = $state.LfText.Split(@("`n"), [System.StringSplitOptions]::None)

    $rebuilt = New-Object System.Collections.Generic.List[string] ($baseLines.Length + 64)
    $cursor = 0
    foreach ($op in $patch['ops']) {
        $start = [int]$op[0]
        $delCnt = [int]$op[1]
        $insLines = $op[2]

        for ($k = $cursor; $k -lt $start; $k++) {
            $rebuilt.Add($baseLines[$k])
        }
        if ($null -ne $insLines) {
            foreach ($line in $insLines) {
                $rebuilt.Add([string]$line)
            }
        }
        $cursor = $start + $delCnt
    }
    for ($k = $cursor; $k -lt $baseLines.Length; $k++) {
        $rebuilt.Add($baseLines[$k])
    }

    $newLfText = [string]::Join("`n", $rebuilt.ToArray())
    $newLfBytes = [System.Text.Encoding]::UTF8.GetBytes($newLfText)
    $actualSha = Get-Sha256Hex $newLfBytes
    if ($actualSha -ne $patch['target_sha256_lf']) {
        throw "Post-patch checksum mismatch on '$rel'! Expected $($patch['target_sha256_lf']), got $actualSha."
    }

    $targetEol = [string]$patch['target_eol']
    $outText = if ($targetEol -eq "`r`n") { $newLfText.Replace("`n", "`r`n") } else { $newLfText }
    $enc = New-Object System.Text.UTF8Encoding ([bool]$patch['target_bom'])
    [System.IO.File]::WriteAllText($full, $outText, $enc)
    $appliedCount++
}
Write-Host "      Applied: $appliedCount | Already up-to-date: $skippedCount (100% SHA-256 verified)"

# 5. Copy UmaYuLive add-on files
Write-Host ""
Write-Host "[4/4] Installing UmaYuLive add-on files..."
$addonFiles = Get-ChildItem -LiteralPath $AddonDir -Recurse -File
$copiedAddons = 0
foreach ($af in $addonFiles) {
    $rel = $af.FullName.Substring($AddonDir.Length).TrimStart('\', '/')
    $dest = Join-Path $targetDir $rel
    $destParent = Split-Path -Parent $dest
    if (-not (Test-Path -LiteralPath $destParent)) {
        New-Item -ItemType Directory -Path $destParent -Force | Out-Null
    }
    Copy-Item -LiteralPath $af.FullName -Destination $dest -Force
    $copiedAddons++
}
Write-Host "      Copied $copiedAddons add-on file(s)."

Write-Host ""
Write-Host "===============================================================================" -ForegroundColor Green
Write-Host " [SUCCESS] UmaYuLive Unity project is ready!" -ForegroundColor Green
Write-Host "           Project path: $targetDir" -ForegroundColor Green
Write-Host "===============================================================================" -ForegroundColor Green

# 6. Optional Unity batch build
if ($Build) {
    Write-Host ""
    Write-Host "[BUILD] Searching for Unity Editor ($($upstream['compatible_unity_versions'] -join ' / '))..."
    $unityPath = Find-UnityEditor -ExplicitUnity $UnityExe -PreferredVersions @($upstream['compatible_unity_versions'])
    if (-not $unityPath) {
        throw "Unity Editor ($($upstream['compatible_unity_versions'] -join ' or ')) not found. Install it via Unity Hub or pass -UnityExe <path>."
    }
    Write-Host "[BUILD] Unity Editor : $unityPath"
    Write-Host "[BUILD] Output folder: $BuildOutputDir"
    if (-not (Test-Path -LiteralPath $BuildOutputDir)) {
        New-Item -ItemType Directory -Path $BuildOutputDir -Force | Out-Null
    }
    Write-Host "[BUILD] Verifying build environment (IL2CPP module, C++ toolset, output lock)..."
    Assert-BuildEnvironment -UnityExecutable $unityPath -OutputDir $BuildOutputDir
    $logPath = Join-Path $BuildOutputDir 'build.log'
    Write-Host "[BUILD] Running batch IL2CPP Windows x64 build (this may take several minutes)..."

    $proc = Start-Process -FilePath $unityPath -ArgumentList @(
        '-batchmode',
        '-quit',
        '-projectPath', "`"$targetDir`"",
        '-executeMethod', 'UmaYuLiveBuildScript.BuildWindows64',
        '-buildOutput', "`"$BuildOutputDir`"",
        '-logFile', "`"$logPath`""
    ) -Wait -PassThru

    if ($proc.ExitCode -ne 0) {
        throw "Unity build failed with exit code $($proc.ExitCode). Inspect build log: $logPath"
    }

    $exePath = Join-Path $BuildOutputDir 'UmaYuLive.exe'
    if (-not (Test-Path -LiteralPath $exePath -PathType Leaf)) {
        throw "Unity exited 0 but UmaYuLive.exe was not found at: $exePath"
    }

    if ($CleanBuild) {
        Write-Host "[BUILD] Cleaning debug folders and PDB symbols (-CleanBuild)..."
        Get-ChildItem -LiteralPath $BuildOutputDir -Directory -ErrorAction SilentlyContinue | Where-Object {
            $_.Name -like '*_DoNotShip' -or $_.Name -like '*_BackUpThisFolder*'
        } | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
        Get-ChildItem -LiteralPath $BuildOutputDir -Recurse -Filter '*.pdb' -File -ErrorAction SilentlyContinue |
            Remove-Item -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $logPath -Force -ErrorAction SilentlyContinue
    }

    Write-Host ""
    Write-Host "[SUCCESS] Build completed: $exePath" -ForegroundColor Green
    Write-Host "          Select this exe in UmaYu -> Settings -> Game audio -> Unity Live (3D)." -ForegroundColor Green
}
