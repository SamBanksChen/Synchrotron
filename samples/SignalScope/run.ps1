# SignalScope sample runner.
# Runs four sessions:
#   1) C# Source  + C# View  (pure C#)
#   2) C# Source  + C View
#   3) C Source   + C# View
#   4) C Source   + C View   (pure C)
# Requires build.ps1 to have been run first.

$ErrorActionPreference = 'Stop'
$artifacts = Join-Path $PSScriptRoot 'artifacts'

$source = Join-Path $artifacts 'source\SignalScope.Source.exe'
$view = Join-Path $artifacts 'view\SignalScope.View.exe'
$c = Join-Path $artifacts 'c\SignalScope.C.exe'
foreach ($exe in @($source, $view, $c)) {
    if (-not (Test-Path $exe)) { throw "missing $exe; run samples\SignalScope\build.ps1 first" }
}

$logDir = Join-Path $artifacts 'logs'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null

function Invoke-Session {
    param([string]$Creator, [string]$CreatorRole, [string]$Opener, [string]$OpenerRole, [string]$Label)

    $name = "synchrotron.signalscope." + [guid]::NewGuid().ToString('N').Substring(0, 8)
    $creatorLog = Join-Path $logDir "$Label.creator.log"
    $openerLog = Join-Path $logDir "$Label.opener.log"
    $creatorErr = Join-Path $logDir "$Label.creator.err"
    $openerErr = Join-Path $logDir "$Label.opener.err"

    $creatorArgs = @()
    if ($CreatorRole) { $creatorArgs += @('--role', $CreatorRole) }
    $creatorArgs += @('--name', $name)
    $openerArgs = @()
    if ($OpenerRole) { $openerArgs += @('--role', $OpenerRole) }
    $openerArgs += @('--name', $name)

    $p1 = Start-Process -FilePath (Resolve-Path $Creator) -ArgumentList $creatorArgs -PassThru -NoNewWindow `
        -RedirectStandardOutput $creatorLog -RedirectStandardError $creatorErr
    Start-Sleep -Milliseconds 300
    $p2 = Start-Process -FilePath (Resolve-Path $Opener) -ArgumentList $openerArgs -PassThru -NoNewWindow `
        -RedirectStandardOutput $openerLog -RedirectStandardError $openerErr

    $passed = $true
    if (-not $p1.WaitForExit(30000)) { $p1.Kill(); $passed = $false; Write-Host "  creator timeout" }
    if (-not $p2.WaitForExit(30000)) { $p2.Kill(); $passed = $false; Write-Host "  opener timeout" }

    $exit1 = if ($p1.HasExited) { $p1.ExitCode } else { 'killed' }
    $exit2 = if ($p2.HasExited) { $p2.ExitCode } else { 'killed' }
    Write-Host "=== $Label : creator exit=$exit1, opener exit=$exit2 ==="
    if ($exit1 -ne 0 -or $exit2 -ne 0) { $passed = $false }

    foreach ($entry in @(
            @{ Name = 'creator'; Path = $creatorLog },
            @{ Name = 'opener '; Path = $openerLog })) {
        $text = if (Test-Path $entry.Path) { Get-Content $entry.Path -Raw -Encoding UTF8 } else { '' }
        if ($text -match 'FAIL') {
            $passed = $false
            Write-Host "  $($entry.Name): FAIL detected"
        }
        if ($text -notmatch 'all checks passed') {
            $passed = $false
            Write-Host "  $($entry.Name): missing 'all checks passed'"
        }
    }

    return $passed
}

$results = @()
$results += Invoke-Session -Creator $source -CreatorRole '' -Opener $view -OpenerRole '' -Label 'csharp-csharp'
$results += Invoke-Session -Creator $source -CreatorRole '' -Opener $c -OpenerRole 'view' -Label 'csharp-c'
$results += Invoke-Session -Creator $c -CreatorRole 'source' -Opener $view -OpenerRole '' -Label 'c-csharp'
$results += Invoke-Session -Creator $c -CreatorRole 'source' -Opener $c -OpenerRole 'view' -Label 'c-c'

if ($results -contains $false) {
    Write-Host '[run] FAILED'
    exit 1
}

Write-Host '[run] all sessions passed'
exit 0
