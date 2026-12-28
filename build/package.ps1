#Requires -Version 7.2
<#
.SYNOPSIS
    Builds the self-contained win-x64 release package of veritas-cue.
.DESCRIPTION
    Publishes the App and the Cli into publish/app, adds setup.ps1, the tool manifest, empty model
    folders and the documentation, then writes publish/veritas-cue-<version>-win-x64.zip and its
    .sha256 file. External tools, models, samples, exports and user data are never packaged.
.EXAMPLE
    ./build/package.ps1 -Version 0.1.0
#>
[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$')]
    [string]$Version = '0.1.0'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Path $PSScriptRoot -Parent
$publishRoot = Join-Path $repoRoot 'publish'
$appDir = Join-Path $publishRoot 'app'
$stagingDir = Join-Path $publishRoot 'staging'
$packageName = "veritas-cue-$Version-win-x64"
$zipPath = Join-Path $publishRoot "$packageName.zip"
$shaPath = "$zipPath.sha256"

foreach ($path in @($appDir, $stagingDir, $zipPath, $shaPath)) {
    if (Test-Path -LiteralPath $path) {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
New-Item -ItemType Directory -Path $appDir -Force | Out-Null

function Publish-Project {
    param([string]$Name)

    # A separate artifacts path keeps the Vulkan/ReadyToRun restore out of the developer's obj/ folders.
    # DebugType=none keeps local build paths out of the shipped assemblies.
    & dotnet publish (Join-Path $repoRoot 'src' $Name "$Name.csproj") `
        -c Release -r win-x64 --self-contained true `
        --artifacts-path (Join-Path $stagingDir 'artifacts') `
        -p:PublishSingleFile=false `
        -p:PublishReadyToRun=true `
        -p:WhisperGpu=Vulkan `
        -p:DebugType=none `
        "-p:Version=$Version" `
        -o (Join-Path $stagingDir $Name)
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed for $Name (exit code $LASTEXITCODE)."
    }
}

Publish-Project 'VeritasCue.Cli'
Publish-Project 'VeritasCue.App'

# The App must be copied last: the desktop runtime has full versions of files such as WindowsBase.dll,
# for which the plain runtime published with the Cli only has a small facade.
foreach ($name in @('VeritasCue.Cli', 'VeritasCue.App')) {
    Copy-Item -Path (Join-Path $stagingDir $name '*') -Destination $appDir -Recurse -Force
}
# NuGet runtime packages also bring natives for other platforms; keep win-x64 only.
@(
    Get-ChildItem -LiteralPath (Join-Path $appDir 'runtimes') -Directory -Exclude 'win-x64', 'vulkan'
    Get-ChildItem -LiteralPath (Join-Path $appDir 'runtimes/vulkan') -Directory -Exclude 'win-x64'
    Get-ChildItem -LiteralPath (Join-Path $appDir 'libvlc') -Directory -Exclude 'win-x64'
) | Remove-Item -Recurse -Force
Get-ChildItem -LiteralPath $appDir -Recurse -File -Include '*.pdb', '*.lib' | Remove-Item -Force

foreach ($file in @('setup.ps1', 'README.md', 'LICENSE', 'THIRD-PARTY-NOTICES.md')) {
    Copy-Item -LiteralPath (Join-Path $repoRoot $file) -Destination $appDir
}
Copy-Item -LiteralPath (Join-Path $repoRoot 'licenses') -Destination $appDir -Recurse
New-Item -ItemType Directory -Path (Join-Path $appDir 'tools') -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $repoRoot 'tools' 'manifest.json') -Destination (Join-Path $appDir 'tools')
foreach ($group in @('whisper', 'diarization', 'vision')) {
    $modelDir = Join-Path $appDir 'models' $group
    New-Item -ItemType Directory -Path $modelDir -Force | Out-Null
    New-Item -ItemType File -Path (Join-Path $modelDir '.gitkeep') | Out-Null
}

$files = Get-ChildItem -LiteralPath $appDir -Recurse -File -Force
$relativePaths = $files | ForEach-Object { [IO.Path]::GetRelativePath($appDir, $_.FullName).Replace('\', '/') }

$required = @(
    'VeritasCue.App.exe', 'vcue.exe', 'coreclr.dll', 'PresentationFramework.dll',
    'runtimes/win-x64/whisper.dll', 'runtimes/vulkan/win-x64/whisper.dll',
    'runtimes/vulkan/win-x64/ggml-vulkan-whisper.dll',
    'OpenCvSharpExtern.dll', 'sherpa-onnx-c-api.dll', 'onnxruntime.dll', 'libvlc/win-x64/libvlc.dll',
    'prompts/linguistic-system.md', 'setup.ps1', 'tools/manifest.json',
    'README.md', 'LICENSE', 'THIRD-PARTY-NOTICES.md'
)
$missing = @($required | Where-Object { $_ -notin $relativePaths })
if ($missing.Count -gt 0) {
    throw "Package is incomplete. Missing: $($missing -join ', ')"
}

$forbidden = @($relativePaths | Where-Object {
        ($_ -match '^tools/' -and $_ -ne 'tools/manifest.json') -or
        ($_ -match '^models/' -and $_ -notmatch '/\.gitkeep$') -or
        $_ -match '^(samples|exports|jobs|logs)/' -or
        $_ -match '\.(bin|gguf|onnx|mp4|mkv|mov|webm|wav|srt|env|cookies|log)$' -or
        $_ -match '(^|/)(ffmpeg|ffprobe|yt-dlp|deno)\.exe$' -or
        $_ -match '(^|/)(settings\.json|report\.json|cookies.*\.txt)$'
    })
if ($forbidden.Count -gt 0) {
    throw "Files that must not be shipped are in the package: $($forbidden -join ', ')"
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::Open($zipPath, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($relativePath in $relativePaths) {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $zip, (Join-Path $appDir $relativePath), "$packageName/$relativePath",
            [IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
}
finally {
    $zip.Dispose()
}

$hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText($shaPath, "$hash  $packageName.zip`n")
Remove-Item -LiteralPath $stagingDir -Recurse -Force

$unpackedMb = [Math]::Round(($files | Measure-Object -Property Length -Sum).Sum / 1MB, 1)
$zipMb = [Math]::Round((Get-Item -LiteralPath $zipPath).Length / 1MB, 1)
Write-Host "Package:  $zipPath"
Write-Host "Size:     $zipMb MB zipped, $unpackedMb MB unpacked, $($files.Count) files"
Write-Host "SHA-256:  $hash"
