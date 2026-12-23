# Synchrotron C ABI demo runner.
# Runs the C and C# peers against each other in both role directions.
# Requires build.ps1 to have been run first.

param(
    [string]$C = (Join-Path $PSScriptRoot '..\..\artifacts\cinterop\c\CInterop.C.exe'),
    [string]$CSharp = (Join-Path $PSScriptRoot '..\..\artifacts\cinterop\csharp\CInterop.CSharp.exe')
)

$ErrorActionPreference = 'Stop'

function Invoke-Pair {
    param([string]$Creator, [string]$Opener, [string]$Label)

    $name = "synchrotron.cinterop." + [guid]::NewGuid().ToString('N').Substring(0, 8)
    $logDir = Join-Path ([IO.Path]::GetTempPath()) 'synchrotron-cinterop'
    New-Item -ItemType Directory -Force -Path $logDir | Out-Null

    $creatorLog = Join-Path $logDir "creator.log"
    $openerLog = Join-Path $logDir "opener.log"

    $p1 = Start-Process -FilePath (Resolve-Path $Creator) -ArgumentList @('--role', 'creator', '--name', $name) `
        -PassThru -NoNewWindow -RedirectStandardOutput $creatorLog -RedirectStandardError (Join-Path $logDir 'creator.err')
    Start-Sleep -Milliseconds 400
    $p2 = Start-Process -FilePath (Resolve-Path $Opener) -ArgumentList @('--role', 'opener', '--name', $name) `
        -PassThru -NoNewWindow -RedirectStandardOutput $openerLog -RedirectStandardError (Join-Path $logDir 'opener.err')

    [void]$p1.WaitForExit(20000)
    [void]$p2.WaitForExit(20000)

    Write-Host "=== $Label : creator exit=$($p1.ExitCode), opener exit=$($p2.ExitCode) ==="

    $passed = ($p1.ExitCode -eq 0 -and $p2.ExitCode -eq 0)

    foreach ($entry in @(
            @{ Name = 'creator'; Path = $creatorLog },
            @{ Name = 'opener '; Path = $openerLog })) {
        $lines = Get-Content $entry.Path
        $lines | Select-String 'FAIL|FATAL|final writePending|all checks' |
            ForEach-Object { Write-Host "  $($entry.Name): $_" }
        if (-not ($lines -match 'all checks passed')) { $passed = $false }
    }

    return $passed
}

$ok = $true
$ok = (Invoke-Pair -Creator $C -Opener $CSharp -Label 'C-creator / C#-opener') -and $ok
$ok = (Invoke-Pair -Creator $CSharp -Opener $C -Label 'C#-creator / C-opener') -and $ok

if ($ok) {
    Write-Host '[run] both directions passed'
    exit 0
}
Write-Host '[run] FAILED'
exit 1
