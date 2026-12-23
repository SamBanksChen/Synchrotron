# Synchrotron C ABI demo build script.
# Builds the NativeAOT library, the C# peer, and the C peer (MinGW-w64 GCC).
#
# Requires gcc.exe on PATH (e.g. MinGW-w64 GCC).

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$sample = $PSScriptRoot
$out = Join-Path $root 'artifacts' | Join-Path -ChildPath 'cinterop'

function Resolve-Gcc {
    $cmd = Get-Command gcc.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    throw "gcc not found on PATH. Install MinGW-w64 GCC and add its bin folder to PATH."
}

Write-Host "[build] publishing NativeAOT library ..."
dotnet publish (Join-Path $root 'Synchrotron.Native\Synchrotron.Native.csproj') -c Release -o (Join-Path $out 'native') | Out-Null
if ($LASTEXITCODE -ne 0) { throw "NativeAOT publish failed" }

Write-Host "[build] building C# peer ..."
dotnet build (Join-Path $sample 'CInterop.CSharp\CInterop.CSharp.csproj') -c Release -o (Join-Path $out 'csharp') | Out-Null
if ($LASTEXITCODE -ne 0) { throw "C# peer build failed" }

Write-Host "[build] building C peer ..."
$gcc = Resolve-Gcc
$importLib = Join-Path $root 'Synchrotron.Native\bin\Release\net11.0\win-x64\native\Synchrotron.Native.lib'
if (-not (Test-Path $importLib)) { throw "import library not found: $importLib" }

$cOut = Join-Path $out 'c'
New-Item -ItemType Directory -Force -Path $cOut | Out-Null

& $gcc -std=c17 -Wall -Wextra -O2 `
    -I (Join-Path $sample 'CInterop.C') `
    (Join-Path $sample 'CInterop.C\main.c') `
    $importLib `
    -o (Join-Path $cOut 'CInterop.C.exe')
if ($LASTEXITCODE -ne 0) { throw "C peer build failed" }

Copy-Item (Join-Path $out 'native\Synchrotron.Native.dll') (Join-Path $cOut 'Synchrotron.Native.dll') -Force

Write-Host "[build] done"
Write-Host "  C   : $(Join-Path $cOut 'CInterop.C.exe')"
Write-Host "  C#  : $(Join-Path $out 'csharp\CInterop.CSharp.exe')"
Write-Host "  DLL : $(Join-Path $out 'native\Synchrotron.Native.dll')"
