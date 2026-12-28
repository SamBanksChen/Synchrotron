# SignalScope sample build script.
# Builds the C# Source and View, then links the C version against the NativeAOT
# import library already published to <repo>\bin (no MSVC required here).
#
# Requires gcc.exe on PATH, or MinGW-w64 at <drive>:\~Environment\mingw64\bin.

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$sample = $PSScriptRoot
$artifacts = Join-Path $sample 'artifacts'

function Resolve-Gcc {
    $cmd = Get-Command gcc.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    foreach ($drive in [IO.DriveInfo]::GetDrives()) {
        if ($drive.DriveType -ne 'Fixed') { continue }
        $candidate = Join-Path $drive.Name '~Environment\mingw64\bin\gcc.exe'
        if (Test-Path $candidate) { return $candidate }
    }

    throw "gcc not found on PATH or <drive>:\~Environment\mingw64\bin. Install MinGW-w64 GCC."
}

Write-Host "[build] building C# Source ..."
dotnet build (Join-Path $sample 'SignalScope.Source\SignalScope.Source.csproj') -c Release -o (Join-Path $artifacts 'source') | Out-Null
if ($LASTEXITCODE -ne 0) { throw "C# Source build failed" }

Write-Host "[build] building C# View ..."
dotnet build (Join-Path $sample 'SignalScope.View\SignalScope.View.csproj') -c Release -o (Join-Path $artifacts 'view') | Out-Null
if ($LASTEXITCODE -ne 0) { throw "C# View build failed" }

Write-Host "[build] building C version ..."
$gcc = Resolve-Gcc
$importLib = Join-Path $root 'bin\Synchrotron.Native.lib'
$nativeDll = Join-Path $root 'bin\Synchrotron.Native.dll'
if (-not (Test-Path $importLib)) { throw "import library not found: $importLib (publish Synchrotron.Native first)" }
if (-not (Test-Path $nativeDll)) { throw "native library not found: $nativeDll" }

$cOut = Join-Path $artifacts 'c'
New-Item -ItemType Directory -Force -Path $cOut | Out-Null

& $gcc -std=c17 -Wall -Wextra -O2 `
    -I (Join-Path $sample 'SignalScope.C') `
    (Join-Path $sample 'SignalScope.C\main.c') `
    $importLib `
    -o (Join-Path $cOut 'SignalScope.C.exe') `
    -lm
if ($LASTEXITCODE -ne 0) { throw "C build failed" }

Copy-Item $nativeDll (Join-Path $cOut 'Synchrotron.Native.dll') -Force

Write-Host "[build] done"
Write-Host "  C# Source : $(Join-Path $artifacts 'source\SignalScope.Source.exe')"
Write-Host "  C# View   : $(Join-Path $artifacts 'view\SignalScope.View.exe')"
Write-Host "  C         : $(Join-Path $cOut 'SignalScope.C.exe')"
