<#
.SYNOPSIS
    Optional helper script to build a custom native whisper.cpp shared library (whisper.dll)
    on Windows for use with Whisper:NativeLibraryPath in veritas-cue.

.DESCRIPTION
    By default, veritas-cue uses prebuilt Whisper.net.Runtime / Runtime.Vulkan / Runtime.Cuda12
    NuGet packages and requires no C++ toolchain. Use this script only if you want a custom
    whisper.cpp build (for example with -DGGML_NATIVE=ON, Vulkan, or CUDA 12 for Pascal sm_61+).

.PARAMETER Backend
    Target backend: Cpu (default), Vulkan, or Cuda12.

.PARAMETER CudaArch
    CUDA architecture passed to CMAKE_CUDA_ARCHITECTURES when Backend=Cuda12 (default: 61 for GTX 1070 / Pascal).

.PARAMETER Native
    Enable -DGGML_NATIVE=ON for host-CPU SIMD tuning.

.PARAMETER WhisperTag
    Git tag or branch of ggml-org/whisper.cpp to build (default: v1.7.6).

.PARAMETER OutDir
    Destination directory for the built whisper.dll and ggml*.dll files (default: native/whisper.cpp/out).
#>
[CmdletBinding()]
param(
    [ValidateSet("Cpu", "Vulkan", "Cuda12")]
    [string]$Backend = "Cpu",

    [string]$CudaArch = "61",

    [switch]$Native,

    [string]$WhisperTag = "v1.7.6",

    [string]$OutDir = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $scriptRoot "out"
}

$srcDir = Join-Path $scriptRoot "src"
$buildDir = Join-Path $scriptRoot ("build-" + $Backend.ToLowerInvariant())

foreach ($tool in @("git", "cmake")) {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) {
        throw "Required build tool '$tool' not found on PATH."
    }
}

if (-not (Test-Path $srcDir)) {
    Write-Host "Cloning ggml-org/whisper.cpp ($WhisperTag)..."
    git clone --depth 1 --branch $WhisperTag https://github.com/ggml-org/whisper.cpp.git $srcDir
}

$cmakeArgs = @(
    "-S", $srcDir,
    "-B", $buildDir,
    "-DBUILD_SHARED_LIBS=ON",
    "-DWHISPER_BUILD_EXAMPLES=OFF",
    "-DWHISPER_BUILD_TESTS=OFF"
)

if ($Native) {
    $cmakeArgs += "-DGGML_NATIVE=ON"
}

switch ($Backend) {
    "Vulkan" {
        $cmakeArgs += "-DGGML_VULKAN=ON"
    }
    "Cuda12" {
        $cmakeArgs += "-DGGML_CUDA=ON"
        $cmakeArgs += "-DCMAKE_CUDA_ARCHITECTURES=$CudaArch"
    }
}

Write-Host "Configuring whisper.cpp ($Backend)..."
cmake @cmakeArgs

Write-Host "Building whisper.cpp ($Backend, Release)..."
cmake --build $buildDir --config Release --parallel

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$dlls = Get-ChildItem -Path (Join-Path $buildDir "bin\Release") -Filter "*.dll" -ErrorAction SilentlyContinue
if (-not $dlls) {
    $dlls = Get-ChildItem -Path $buildDir -Recurse -Filter "*.dll" | Where-Object { $_.DirectoryName -like "*Release*" }
}

foreach ($dll in $dlls) {
    Copy-Item -Path $dll.FullName -Destination (Join-Path $OutDir $dll.Name) -Force
}

Write-Host "Done. Output DLLs copied to: $OutDir"
Write-Host "Set Whisper:NativeLibraryPath to $(Join-Path $OutDir 'whisper.dll') to use this build."
