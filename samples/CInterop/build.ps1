# Synchrotron C ABI demo build script.
# Builds the NativeAOT library, the C# peer, and the C peer (MinGW-w64 GCC).
#
# gcc resolution order:
#   1) gcc already on PATH
#   2) <drive>:\~Environment\mingw64\bin next to this script's drive (portable toolchain)
#   3) error with instructions

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$sample = $PSScriptRoot
$out = Join-Path $root 'artifacts' | Join-Path -ChildPath 'cinterop'

function Resolve-Gcc {
    $cmd = Get-Command gcc.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $drive = (Get-Item $PSScriptRoot).PSDrive.Name
    $candidate = "${drive}:\~Environment\mingw64\bin"
    if (Test-Path (Join-Path $candidate 'gcc.exe')) {
        $env:PATH = "$candidate;$env:PATH"
        return (Join-Path $candidate 'gcc.exe')
    }

    throw "gcc not found. Install MinGW-w64 GCC (or add it to PATH), or place the portable toolchain at ${drive}:\~Environment\mingw64."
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
    -I (Join-Path $root 'include') `
    (Join-Path $sample 'CInterop.C\main.c') `
    $importLib `
    -o (Join-Path $cOut 'CInterop.C.exe')
if ($LASTEXITCODE -ne 0) { throw "C peer build failed" }

Copy-Item (Join-Path $out 'native\Synchrotron.Native.dll') (Join-Path $cOut 'Synchrotron.Native.dll') -Force

Write-Host "[build] done"
Write-Host "  C   : $(Join-Path $cOut 'CInterop.C.exe')"
Write-Host "  C#  : $(Join-Path $out 'csharp\CInterop.CSharp.exe')"
Write-Host "  DLL : $(Join-Path $out 'native\Synchrotron.Native.dll')"
