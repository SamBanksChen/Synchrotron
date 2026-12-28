# Release build script for the repository root.
#   1) Builds the managed library (Synchrotron.CSharp).
#   2) Publishes the NativeAOT C ABI library (Synchrotron.Native).
# Both projects copy their Release output to <repo>\bin via their own MSBuild targets.
# Publishing the NativeAOT library requires the MSVC linker
# (Visual Studio "Desktop development with C++" workload).

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "dotnet not found on PATH."
}

Write-Host "[build] building managed library (Release) ..."
dotnet build (Join-Path $root 'Synchrotron.CSharp\Synchrotron.CSharp.csproj') -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw "managed library build failed" }

Write-Host "[build] publishing NativeAOT library (Release) ..."
dotnet publish (Join-Path $root 'Synchrotron.Native\Synchrotron.Native.csproj') -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw "native library publish failed (NativeAOT needs the MSVC linker)" }

$bin = Join-Path $root 'bin'
Write-Host "[build] done. Root bin output:"
if (Test-Path $bin) {
    Get-ChildItem $bin -File | Sort-Object Name | ForEach-Object {
        Write-Host ("  {0,-28} {1,10}  {2:yyyy-MM-dd HH:mm:ss}" -f $_.Name, $_.Length, $_.LastWriteTime)
    }
}
