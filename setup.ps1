#Requires -Version 5.1
[CmdletBinding()]
param(
    [ValidateSet('large-v3-turbo-q5_0', 'large-v3-turbo', 'medium')]
    [string]$WhisperModel = 'large-v3-turbo-q5_0',
    [switch]$SkipVision,
    [switch]$SkipDiarization,
    [switch]$SkipYtDlp,
    [switch]$Force,
    [switch]$Pause,
    [string]$ToolsDir,
    [string]$ModelsDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# -Pause keeps the console window open at the end (used when the app starts this script).
function Wait-BeforeClose {
    if ($Pause) {
        Read-Host "Press Enter to close this window" | Out-Null
    }
}

trap {
    Write-Host "Setup failed: $($_.Exception.Message)" -ForegroundColor Red
    Wait-BeforeClose
    exit 1
}

# Windows PowerShell 5.1 may not offer TLS 1.2 by default.
if ($PSVersionTable.PSVersion.Major -lt 6) {
    [Net.ServicePointManager]::SecurityProtocol =
        [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
}

# Set here because $PSScriptRoot is empty in parameter defaults on Windows PowerShell 5.1.
if (-not $ToolsDir) { $ToolsDir = Join-Path $PSScriptRoot 'tools' }
if (-not $ModelsDir) { $ModelsDir = Join-Path $PSScriptRoot 'models' }

$manifestPath = Join-Path $PSScriptRoot 'tools/manifest.json'
if (-not (Test-Path -LiteralPath $manifestPath)) {
    throw "Manifest not found at: $manifestPath"
}

$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding utf8 | ConvertFrom-Json

function Resolve-TargetPath {
    param([string]$RelativeTarget)

    $normalized = $RelativeTarget.Replace('/', [IO.Path]::DirectorySeparatorChar)
    if ($normalized.StartsWith("tools$([IO.Path]::DirectorySeparatorChar)", [StringComparison]::OrdinalIgnoreCase)) {
        $sub = $normalized.Substring(6)
        return Join-Path $ToolsDir $sub
    }
    if ($normalized.StartsWith("models$([IO.Path]::DirectorySeparatorChar)", [StringComparison]::OrdinalIgnoreCase)) {
        $sub = $normalized.Substring(7)
        return Join-Path $ModelsDir $sub
    }
    return Join-Path $PSScriptRoot $normalized
}

function Verify-Sha256 {
    param(
        [string]$FilePath,
        [string]$ExpectedSha256,
        [string]$Label
    )

    $actual = (Get-FileHash -LiteralPath $FilePath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ([string]::IsNullOrWhiteSpace($ExpectedSha256)) {
        Write-Host "  [hash] $Label SHA256 = $actual"
        return
    }

    $expected = $ExpectedSha256.Trim().ToLowerInvariant()
    if ($actual -ne $expected) {
        throw "SHA256 mismatch for $Label. Expected: $expected, Actual: $actual"
    }
    Write-Host "  [ok]   $Label SHA256 verified."
}

$selectedEntries = @()
foreach ($entry in $manifest.entries) {
    if ($entry.group -eq 'yt-dlp' -and $SkipYtDlp) { continue }
    if ($entry.group -eq 'vision' -and $SkipVision) { continue }
    if ($entry.group -eq 'diarization' -and $SkipDiarization) { continue }
    if ($entry.group -eq 'whisper' -and $entry.modelKey -ne $WhisperModel) { continue }
    $selectedEntries += $entry
}

$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("veritas-cue-setup-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
$downloadCache = @{}
$extractCache = @{}

try {
    foreach ($entry in $selectedEntries) {
        $targetPath = Resolve-TargetPath -RelativeTarget $entry.target
        $targetDir = Split-Path -Path $targetPath -Parent
        if (-not (Test-Path -LiteralPath $targetDir)) {
            New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
        }

        if ((Test-Path -LiteralPath $targetPath) -and (-not $Force)) {
            Write-Host "[skip] $($entry.name) already exists at $targetPath"
            continue
        }

        Write-Host "[get]  $($entry.name) <- $($entry.url)"
        $url = [string]$entry.url

        if ([string]::IsNullOrWhiteSpace($entry.extractFrom)) {
            $tmpDownload = "$targetPath.tmp"
            try {
                Invoke-WebRequest -Uri $url -OutFile $tmpDownload -UseBasicParsing
                Verify-Sha256 -FilePath $tmpDownload -ExpectedSha256 $entry.sha256 -Label $entry.name
                Move-Item -LiteralPath $tmpDownload -Destination $targetPath -Force
            }
            catch {
                if (Test-Path -LiteralPath $tmpDownload) { Remove-Item -LiteralPath $tmpDownload -Force }
                throw
            }
        }
        else {
            if (-not $downloadCache.ContainsKey($url)) {
                $isTarBz2 = $url.EndsWith('.tar.bz2', [StringComparison]::OrdinalIgnoreCase)
                $ext = if ($isTarBz2) { '.tar.bz2' } else { '.zip' }
                $archivePath = Join-Path $tempRoot ("archive-" + $downloadCache.Count + $ext)
                Invoke-WebRequest -Uri $url -OutFile $archivePath -UseBasicParsing
                Verify-Sha256 -FilePath $archivePath -ExpectedSha256 $entry.sha256 -Label "$($entry.name) archive"
                $downloadCache[$url] = $archivePath

                $extractDir = Join-Path $tempRoot ("extract-" + $extractCache.Count)
                New-Item -ItemType Directory -Path $extractDir -Force | Out-Null
                if ($isTarBz2) {
                    & tar -xjf $archivePath -C $extractDir
                    if ($LASTEXITCODE -ne 0) {
                        throw "tar -xjf failed with exit code $LASTEXITCODE for $archivePath"
                    }
                }
                else {
                    Expand-Archive -LiteralPath $archivePath -DestinationPath $extractDir -Force
                }
                $extractCache[$url] = $extractDir
            }

            $extractDir = $extractCache[$url]
            $expectedSuffix = ([string]$entry.extractFrom).Replace('/', [IO.Path]::DirectorySeparatorChar)
            $matchedFile = Get-ChildItem -LiteralPath $extractDir -Recurse -File |
                Where-Object { $_.FullName.EndsWith($expectedSuffix, [StringComparison]::OrdinalIgnoreCase) } |
                Select-Object -First 1

            if (-not $matchedFile) {
                throw "Could not find '$($entry.extractFrom)' inside archive from $url"
            }

            $tmpCopy = "$targetPath.tmp"
            Copy-Item -LiteralPath $matchedFile.FullName -Destination $tmpCopy -Force
            Move-Item -LiteralPath $tmpCopy -Destination $targetPath -Force
            Write-Host "  [ok]   Extracted $($entry.name) -> $targetPath"
        }
    }
}
finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host ""
Write-Host "=== Self-check ==="

$checks = @()
$failed = $false

function Add-ToolCheck {
    param(
        [string]$Name,
        [string]$ExePath,
        [string[]]$VersionArgs
    )

    if (-not (Test-Path -LiteralPath $ExePath)) {
        $script:failed = $true
        return [PSCustomObject]@{ Component = $Name; Status = 'MISSING'; Info = $ExePath }
    }

    # Windows PowerShell 5.1 turns native stderr output into errors.
    $ErrorActionPreference = 'Continue'
    try {
        $global:LASTEXITCODE = 0
        $allOutput = & $ExePath @VersionArgs 2>&1
        $exitCode = $LASTEXITCODE
        $firstLine = ($allOutput | Select-Object -First 1)
        if ($exitCode -ne 0) {
            $script:failed = $true
            return [PSCustomObject]@{ Component = $Name; Status = "FAIL($exitCode)"; Info = "$firstLine" }
        }
        return [PSCustomObject]@{ Component = $Name; Status = 'OK'; Info = "$firstLine".Trim() }
    }
    catch {
        $script:failed = $true
        return [PSCustomObject]@{ Component = $Name; Status = 'ERROR'; Info = $_.Exception.Message }
    }
}

function Add-ModelCheck {
    param(
        [string]$Name,
        [string]$FilePath
    )

    if (-not (Test-Path -LiteralPath $FilePath)) {
        $script:failed = $true
        return [PSCustomObject]@{ Component = $Name; Status = 'MISSING'; Info = $FilePath }
    }

    $sizeBytes = (Get-Item -LiteralPath $FilePath).Length
    if ($sizeBytes -le 0) {
        $script:failed = $true
        return [PSCustomObject]@{ Component = $Name; Status = 'EMPTY'; Info = $FilePath }
    }

    $sizeMb = [Math]::Round($sizeBytes / 1MB, 2)
    return [PSCustomObject]@{ Component = $Name; Status = 'OK'; Info = "$sizeMb MB" }
}

$checks += Add-ToolCheck -Name 'ffmpeg' -ExePath (Join-Path $ToolsDir 'ffmpeg.exe') -VersionArgs @('-version')
$checks += Add-ToolCheck -Name 'ffprobe' -ExePath (Join-Path $ToolsDir 'ffprobe.exe') -VersionArgs @('-version')

if (-not $SkipYtDlp) {
    $checks += Add-ToolCheck -Name 'yt-dlp' -ExePath (Join-Path $ToolsDir 'yt-dlp.exe') -VersionArgs @('--version')
    $checks += Add-ToolCheck -Name 'deno' -ExePath (Join-Path $ToolsDir 'deno.exe') -VersionArgs @('--version')
}

foreach ($entry in $selectedEntries | Where-Object { $_.group -in @('whisper', 'vision', 'diarization') }) {
    $targetPath = Resolve-TargetPath -RelativeTarget $entry.target
    $checks += Add-ModelCheck -Name $entry.name -FilePath $targetPath
}

$checks | Format-Table -AutoSize

if ($failed) {
    throw "One or more self-checks failed."
}

Write-Host "Setup complete."
Wait-BeforeClose
exit 0
