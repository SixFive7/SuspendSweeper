#Requires -Version 7
<#
Functional test of SuspendSweeper's kill rule, run against the published exe. Offline; opens no window.

  pwsh -NoProfile -File Tests\Run-Tests.ps1

It creates four test processes, each through Helper.ps1:
  frozen     cmd.exe created suspended by a helper that then exits without resuming it
  control A  cmd.exe created suspended by a helper that stays alive during the sweeps
  control B  ping.exe that ran about a second, was suspended with NtSuspendProcess, and whose helper then exited
  control C  like control B, but choice.exe that Windows has charged no CPU time (it does so per clock tick), so the
             snapshot test takes it for a candidate and only the PEB.Ldr check can tell that it ran
It records each one's CPU time, cycle time and PEB.Ldr, then:
  1. `sweep --dry-run --min-age 0` must list the frozen child and no control. Anything else it lists must be a
     genuine frozen leftover (parent gone, PEB.Ldr null); if not, or if PEB.Ldr does not tell the frozen child
     from controls B and C, the test stops here and kills nothing.
  2. `sweep --min-age 0` must end the frozen child, write its log line, and leave every control running.
Every process the test created is ended in `finally`.

Step 2 is a real sweep: like the installed tool it ends every frozen process it finds, whatever its age, and it
writes to the real log, %LOCALAPPDATA%\SuspendSweeper\SuspendSweeper.log.
Exit code: 0 all passed, 1 a check failed, 2 stopped before the kill run.
#>
param(
    [string] $Exe = (Join-Path $PSScriptRoot '..\bin\Release\net11.0\win-x64\publish\SuspendSweeper.exe')
)
$ErrorActionPreference = 'Stop'
Add-Type -Path (Join-Path $PSScriptRoot 'TestNative.cs')
$Exe = (Resolve-Path -LiteralPath $Exe).Path
$work = Join-Path (Split-Path $PSScriptRoot -Parent) '.work'
$null = New-Item -ItemType Directory -Force -Path $work
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$pwsh = [Environment]::ProcessPath
$helperScript = Join-Path $PSScriptRoot 'Helper.ps1'
$logFile = Join-Path $env:LOCALAPPDATA 'SuspendSweeper\SuspendSweeper.log'

$failures = [Collections.Generic.List[string]]::new()
$stopReasons = [Collections.Generic.List[string]]::new()
$helpers = [Collections.Generic.List[object]]::new()
$children = [ordered]@{}

function Test-That([bool] $Ok, [string] $What) {
    if ($Ok) { Write-Host "PASS  $What" } else { Write-Host "FAIL  $What"; $failures.Add($What) }
}

# Runs the exe with stdout redirected and waits for it. (pwsh neither waits for a GUI-subsystem exe nor captures
# its output when it is only assigned to a variable.)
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

function Start-TestProcess([string] $Name, [string] $Mode) {
    $result = Join-Path $work "helper-$Mode-$stamp.txt"
    $cmd = "`"$pwsh`" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$helperScript`" -Mode $Mode -ResultFile `"$result`" -WatchPid $PID"
    $helper = [TestNative]::Start($pwsh, $cmd, $false)
    $helpers.Add($helper)
    $deadline = [DateTime]::UtcNow.AddSeconds(180) # control C may take up to 100 tries of about half a second
    while (-not (Test-Path -LiteralPath $result)) {
        if ([DateTime]::UtcNow -gt $deadline) { throw "$Name helper gave no result within 180 s" }
        if ([TestNative]::WaitExit($helper, 0) -and -not (Test-Path -LiteralPath $result)) { throw "$Name helper exited without a result" }
        Start-Sleep -Milliseconds 200
    }
    $text = Get-Content -LiteralPath $result -Raw
    if ($text -notmatch '^(\d+) (\d+)(?: (\d+))?$') { throw "$Name helper failed: $text" }
    $child = [pscustomobject]@{
        Name = $Name; Pid = [int]$Matches[1]; Created = [long]$Matches[2]; HelperPid = $helper.Pid; Tries = $Matches[3]
    }
    $children[$Name] = $child
    if ($Mode -ne 'parent-alive' -and -not [TestNative]::WaitExit($helper, 30000)) { throw "$Name helper did not exit" }
    $child
}

function Get-Facts($Child) {
    $snap = [TestNative]::Snapshot()
    $entry = $null
    $null = $snap.TryGetValue([int]$Child.Pid, [ref]$entry)
    $f = [TestNative]::Read($Child.Pid)
    [pscustomobject]@{
        Name              = $Child.Name
        Pid               = $Child.Pid
        Image             = $entry.Name
        Threads           = $entry.Threads
        'State/Wait'      = $entry.ThreadStates
        AllSuspended      = $entry.AllSuspended
        'CPU (100 ns)'    = $f.CpuTime100ns
        CycleTime         = $f.CycleTime
        Ldr               = '0x{0:X}' -f $f.Ldr
        ProcessParameters = '0x{0:X}' -f $f.ProcessParameters
        ParentPid         = $entry.ParentPid
        ParentAlive       = [TestNative]::ParentAlive($snap, [int]$Child.Pid)
        LdrValue          = $f.Ldr
        ParamsValue       = $f.ProcessParameters
        Error             = $f.Error
    }
}

function Show-Lines([string] $Title, $Run) {
    Write-Host "$Title (exit $($Run.ExitCode)):"
    foreach ($line in $Run.Lines) { Write-Host "  | $line" }
}

function Get-Listed($Run) {
    foreach ($line in $Run.Lines) {
        if ($line -match '^(would kill|killed|error:) pid (\d+)') {
            [pscustomobject]@{ Kind = $Matches[1]; Pid = [int]$Matches[2]; Line = $line }
        }
    }
}

$exitCode = 0
try {
    Write-Host "SuspendSweeper functional test, $stamp"
    Write-Host "exe: $Exe"
    Write-Host ''

    $frozen = Start-TestProcess 'frozen' 'frozen'
    $controlA = Start-TestProcess 'control A' 'parent-alive'
    $controlB = Start-TestProcess 'control B' 'ran'
    $controlC = Start-TestProcess 'control C' 'ran-quiet'
    $controls = @($controlA, $controlB, $controlC)
    $testPids = @($frozen.Pid, $controlA.Pid, $controlB.Pid, $controlC.Pid)

    $facts = @($frozen, $controlA, $controlB, $controlC | ForEach-Object { Get-Facts $_ })
    Write-Host 'test processes:'
    $facts | Select-Object Name, Pid, Image, Threads, 'State/Wait', AllSuspended, 'CPU (100 ns)', CycleTime, Ldr, ProcessParameters, ParentPid, ParentAlive, Error |
        Format-List | Out-String -Width 200 | Write-Host
    Write-Host "control C needed $($controlC.Tries) start(s) to get one with no CPU time charged"

    $fFrozen, $fA, $fB, $fC = $facts
    Test-That ($fFrozen.AllSuspended -and -not $fFrozen.ParentAlive -and $fFrozen.LdrValue -eq 0 -and $fFrozen.ParamsValue -ne 0) 'frozen child: every thread suspended, parent gone, PEB.Ldr null, ProcessParameters set'
    Test-That ($fA.AllSuspended -and $fA.ParentAlive -and $fA.LdrValue -eq 0) 'control A: every thread suspended, parent alive, PEB.Ldr null'
    Test-That ($fB.AllSuspended -and -not $fB.ParentAlive -and $fB.LdrValue -ne 0) 'control B: every thread suspended, parent gone, PEB.Ldr set'
    Test-That ($fC.AllSuspended -and -not $fC.ParentAlive -and $fC.LdrValue -ne 0 -and $fC.'CPU (100 ns)' -eq 0) 'control C: every thread suspended, parent gone, no CPU time, PEB.Ldr set'
    if (-not ($fFrozen.LdrValue -eq 0 -and $fB.LdrValue -ne 0 -and $fC.LdrValue -ne 0)) {
        $stopReasons.Add('PEB.Ldr does not separate the frozen child from controls B and C')
    }
    Write-Host ("control B {0}" -f $(if ($fB.'CPU (100 ns)' -eq 0) { 'shows no CPU time: the snapshot test takes it for a candidate' }
                                     else { 'shows CPU time: the snapshot test excludes it before the PEB.Ldr check' }))
    Write-Host ''

    # --- 1. Dry run -------------------------------------------------------------------------------------------
    $dry = Invoke-Sweeper 'sweep', '--dry-run', '--min-age', '0'
    Show-Lines 'sweep --dry-run --min-age 0' $dry
    $listed = @(Get-Listed $dry)
    Test-That ($dry.ExitCode -eq 0 -and $dry.Lines[-1] -match '^dry run: ') 'dry run exits 0 and ends with its summary line'
    Test-That (@($listed | Where-Object { $_.Kind -eq 'would kill' -and $_.Pid -eq $frozen.Pid }).Count -eq 1) "dry run lists the frozen child (pid $($frozen.Pid))"
    foreach ($c in $controls) {
        Test-That (@($listed | Where-Object Pid -EQ $c.Pid).Count -eq 0) "dry run does not list $($c.Name) (pid $($c.Pid))"
    }
    # Control C passed the snapshot test, so the sweep must have counted it as left alone after reading its PEB.
    $leftAlone = if ($dry.Lines[-1] -match '(\d+) left alone') { [int]$Matches[1] } else { -1 }
    Test-That ($leftAlone -ge 1) "dry run left at least one candidate alone after the checks through its handle (control C): $leftAlone"
    Test-That ([TestNative]::IsAlive($frozen.Pid, $frozen.Created)) 'the dry run ended nothing: the frozen child still exists'
    if ($failures.Count -gt 0) { $stopReasons.Add('the dry run or the recorded facts did not match what the test expects') }

    foreach ($other in @($listed | Where-Object { $_.Pid -notin $testPids })) {
        $f = [TestNative]::Read($other.Pid)
        $snap = [TestNative]::Snapshot()
        $genuine = $other.Kind -eq 'would kill' -and $f.Open -and $f.Ldr -eq 0 -and $f.ProcessParameters -ne 0 -and
            -not [TestNative]::ParentAlive($snap, $other.Pid)
        if ($genuine) {
            Write-Host "NOTE  genuine frozen leftover, not a test process (parent gone, PEB.Ldr null): pid $($other.Pid)"
        }
        else {
            Write-Host "STOP  cannot account for: $($other.Line) [$($f.Error)]"
            $stopReasons.Add("the dry run listed something it cannot account for: pid $($other.Pid)")
        }
    }
    Write-Host ''

    if ($stopReasons.Count -gt 0) {
        Write-Host 'STOPPED before the kill run; nothing was killed by the sweeper:'
        $stopReasons | ForEach-Object { Write-Host "  - $_" }
        $exitCode = 2
    }
    else {
        # --- 2. Kill run --------------------------------------------------------------------------------------
        $logLength = if (Test-Path -LiteralPath $logFile) { (Get-Item -LiteralPath $logFile).Length } else { 0 }
        $kill = Invoke-Sweeper 'sweep', '--min-age', '0'
        Show-Lines 'sweep --min-age 0' $kill
        $killedListed = @(Get-Listed $kill)
        Test-That ($kill.ExitCode -eq 0 -and $kill.Lines[-1] -match '^sweep: ') 'sweep exits 0 and ends with its summary line'
        Test-That (@($killedListed | Where-Object { $_.Kind -eq 'killed' -and $_.Pid -eq $frozen.Pid }).Count -eq 1) "sweep reports the frozen child (pid $($frozen.Pid)) killed"
        Test-That (-not [TestNative]::IsAlive($frozen.Pid, $frozen.Created)) 'the frozen child is gone'
        foreach ($c in $controls) {
            Test-That ([TestNative]::IsAlive($c.Pid, $c.Created)) "$($c.Name) is still running"
            Test-That (@($killedListed | Where-Object Pid -EQ $c.Pid).Count -eq 0) "sweep does not list $($c.Name)"
        }

        $newLog = ''
        if (Test-Path -LiteralPath $logFile) {
            $stream = [IO.File]::Open($logFile, 'Open', 'Read', 'ReadWrite')
            try { $null = $stream.Seek($logLength, 'Begin'); $newLog = [IO.StreamReader]::new($stream).ReadToEnd() } finally { $stream.Dispose() }
        }
        Write-Host 'new log lines:'
        foreach ($line in ($newLog -split '\r?\n' | Where-Object { $_ -ne '' })) { Write-Host "  | $line" }
        Test-That ($newLog -match "(?m)^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d killed pid $($frozen.Pid) ") 'the log has a kill line for the frozen child'
    }
}
catch {
    Write-Host "ERROR  $($_.Exception.Message)"
    $failures.Add($_.Exception.Message)
}
finally {
    Write-Host ''
    Write-Host 'cleanup:'
    foreach ($c in $children.Values) {
        $gone = [TestNative]::Kill($c.Pid, $c.Created)
        Write-Host "  $($c.Name) pid $($c.Pid): $(if ($gone) { 'gone' } else { 'STILL RUNNING' })"
    }
    foreach ($h in $helpers) {
        $gone = [TestNative]::Kill($h.Pid, $h.Created)
        [TestNative]::Close($h)
        Write-Host "  helper pid $($h.Pid): $(if ($gone) { 'gone' } else { 'STILL RUNNING' })"
    }
    # A console child gets a console host; it should end with its last client. End any that has not.
    Start-Sleep -Milliseconds 500
    $snap = [TestNative]::Snapshot()
    $owners = @($helpers | ForEach-Object { [pscustomobject]@{ Pid = $_.Pid; Created = $_.Created } }) + @($children.Values)
    $leftovers = 0
    foreach ($o in $owners) {
        $reused = $snap.ContainsKey([int]$o.Pid) -and $snap[[int]$o.Pid].Created -ne $o.Created
        if ($reused) { continue } # the pid belongs to someone else now: its children are not ours
        foreach ($k in [TestNative]::ChildrenOf($snap, [int]$o.Pid, [long]$o.Created)) {
            $leftovers++
            if ($k.Name -eq 'conhost.exe') {
                $gone = [TestNative]::Kill($k.Pid, $k.Created)
                Write-Host "  leftover conhost.exe pid $($k.Pid) of pid $($o.Pid): $(if ($gone) { 'ended' } else { 'STILL RUNNING' })"
            }
            else {
                Write-Host "  leftover $($k.Name) pid $($k.Pid) of pid $($o.Pid): left alone, check it by hand"
            }
        }
    }
    if ($leftovers -eq 0) { Write-Host '  no other process was left by the test processes' }
    Get-ChildItem -LiteralPath $work -Filter "helper-*-$stamp.txt" | Remove-Item

    Write-Host ''
    if ($exitCode -eq 2) { Write-Host 'RESULT: STOPPED (see above)' }
    elseif ($failures.Count -gt 0) { $exitCode = 1; Write-Host "RESULT: $($failures.Count) FAILED"; $failures | ForEach-Object { Write-Host "  - $_" } }
    else { Write-Host 'RESULT: all checks passed' }
}
exit $exitCode
