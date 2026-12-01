#Requires -Version 7
<#
Measures what a sweep costs, against the published exe. Offline; opens no window.

  pwsh -NoProfile -File Tests\Measure-Sweep.ps1

  - wall and CPU time of `sweep --dry-run`, as the sweep's own summary line reports them, over $Runs runs:
    minimum, median and maximum
  - the size of the exe
  - peak private bytes (the highest committed private memory) of one `sweep` run, read from a job object
    after it has exited

The `sweep` run is a real sweep with the default minimum age. It runs only if none of the dry runs listed a
frozen process, so measuring never ends one.
#>
param(
    [string] $Exe = (Join-Path $PSScriptRoot '..\bin\Release\net11.0\win-x64\publish\SuspendSweeper.exe'),
    [int] $Runs = 20
)
$ErrorActionPreference = 'Stop'
[Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::InvariantCulture # same numbers everywhere
Add-Type -Path (Join-Path $PSScriptRoot 'TestNative.cs')
$Exe = (Resolve-Path -LiteralPath $Exe).Path

# Runs the exe with stdout redirected and waits for it (pwsh does not wait for a GUI-subsystem exe by itself).
function Invoke-Sweeper([string[]] $Arguments) {
    $psi = [Diagnostics.ProcessStartInfo]::new($Exe)
    foreach ($a in $Arguments) { $psi.ArgumentList.Add($a) }
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.CreateNoWindow = $true
    $p = [Diagnostics.Process]::Start($psi)
    $read = $p.StandardOutput.ReadToEndAsync()
    if (-not $p.WaitForExit(60000)) { $p.Kill(); throw "SuspendSweeper $Arguments did not finish within 60 s" }
    $p.WaitForExit()
    [pscustomobject]@{ ExitCode = $p.ExitCode; Lines = @($read.Result -split '\r?\n' | Where-Object { $_ -ne '' }) }
}

function Get-Spread([double[]] $Values) {
    $sorted = @($Values | Sort-Object)
    $n = $sorted.Count
    $median = if ($n % 2) { $sorted[($n - 1) / 2] } else { ($sorted[$n / 2 - 1] + $sorted[$n / 2]) / 2 }
    '{0:0.00} / {1:0.00} / {2:0.00}' -f $sorted[0], $median, $sorted[-1]
}

$rows = for ($i = 1; $i -le $Runs; $i++) {
    $run = Invoke-Sweeper 'sweep', '--dry-run'
    $summary = $run.Lines[-1]
    if ($run.ExitCode -ne 0 -or $summary -notmatch 'wall ([\d.]+) ms, cpu ([\d.]+) ms; (\d+) processes, (\d+) threads') {
        throw "run $i failed (exit $($run.ExitCode)): $($run.Lines -join ' | ')"
    }
    [pscustomobject]@{
        Run = $i; WallMs = [double]$Matches[1]; CpuMs = [double]$Matches[2]
        Processes = [int]$Matches[3]; Threads = [int]$Matches[4]; Listed = $run.Lines.Count - 1; Summary = $summary
    }
}

Write-Host "sweep --dry-run, $Runs runs (min / median / max):"
Write-Host "  wall ms: $(Get-Spread $rows.WallMs)"
Write-Host "  cpu ms:  $(Get-Spread $rows.CpuMs)"
$processes = $rows.Processes | Measure-Object -Minimum -Maximum
$threads = $rows.Threads | Measure-Object -Minimum -Maximum
Write-Host "  processes seen: $($processes.Minimum)..$($processes.Maximum), threads seen: $($threads.Minimum)..$($threads.Maximum)"
Write-Host '  per run:'
foreach ($r in $rows) { Write-Host ("    {0,2}  {1}" -f $r.Run, $r.Summary) }

$size = (Get-Item -LiteralPath $Exe).Length
Write-Host ''
Write-Host ("exe size: {0:N0} bytes ({1:0.00} MiB)" -f $size, ($size / 1MB))

$listedAny = @($rows | Where-Object Listed -GT 0).Count
if ($listedAny -gt 0) {
    Write-Host "peak private bytes: SKIPPED, $listedAny dry runs listed a frozen process and a real sweep would end it"
    exit 1
}
$result = [TestNative]::RunInJob($Exe, "`"$Exe`" sweep", 60000)
Write-Host ("peak private bytes of one ``sweep`` run: {0:N0} bytes ({1:0.00} MiB), exit code {2}" -f $result[1], ($result[1] / 1MB), $result[0])
