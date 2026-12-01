#Requires -Version 7
# Test helper. Run-Tests.ps1 starts it as its own process (no window, no inherited handles, current directory
# %SystemRoot%\Temp). It creates one child the same way, writes "<pid> <creation time>" to $ResultFile, then:
#   frozen        exits at once without resuming the suspended child: the frozen child the sweeper must end
#   parent-alive  stays alive with its child suspended until $WatchPid exits (at most 10 minutes): control A
#   ran           lets the child run about a second, suspends it with NtSuspendProcess and exits: control B
#   ran-quiet     like ran, with a child that has been charged no CPU time (Windows charges it per clock tick),
#                 retried until one is; adds the number of tries to the result: control C
param(
    [Parameter(Mandatory)] [ValidateSet('frozen', 'parent-alive', 'ran', 'ran-quiet')] [string] $Mode,
    [Parameter(Mandatory)] [string] $ResultFile,
    [int] $WatchPid = 0
)
$ErrorActionPreference = 'Stop'

function Write-Result([string] $Text) {
    # Write then rename, so the caller never reads a half-written file.
    Set-Content -LiteralPath "$ResultFile.tmp" -Value $Text -NoNewline
    Move-Item -LiteralPath "$ResultFile.tmp" -Destination $ResultFile -Force
}

try {
    Add-Type -Path (Join-Path $PSScriptRoot 'TestNative.cs')
    $system32 = Join-Path $env:SystemRoot 'System32'
    switch ($Mode) {
        'frozen' {
            $child = [TestNative]::Start("$system32\cmd.exe", 'cmd.exe /c exit 0', $true)
            Write-Result "$($child.Pid) $($child.Created)"
            exit 0 # nobody is left to resume it
        }
        'parent-alive' {
            $child = [TestNative]::Start("$system32\cmd.exe", 'cmd.exe /c exit 0', $true)
            Write-Result "$($child.Pid) $($child.Created)"
            try {
                # Normally the test kills this helper and then the child. If the test dies first, end the child here
                # rather than leave it behind as a frozen orphan.
                $watched = [Diagnostics.Process]::GetProcessById($WatchPid)
                $null = $watched.WaitForExit([TimeSpan]::FromMinutes(10))
            }
            finally {
                $null = [TestNative]::Kill($child.Pid, $child.Created)
            }
            exit 0
        }
        'ran' {
            $child = [TestNative]::Start("$system32\PING.EXE", 'ping.exe -n 600 127.0.0.1', $false)
            Start-Sleep -Seconds 1
            [TestNative]::SuspendProcess($child.Process)
            Write-Result "$($child.Pid) $($child.Created)"
            exit 0
        }
        'ran-quiet' {
            # choice.exe starts, then waits on its hidden console in a wait that suspension interrupts (a console read,
            # as in cmd.exe /k, is not: that thread keeps wait reason Executive). Its start-up takes a few milliseconds
            # of CPU, which a clock tick often misses. Keep the first child that, once suspended, shows every thread
            # Waiting/Suspended and no CPU time.
            # A try takes about half a second, and roughly one in ten qualifies: 100 tries leave a negligible chance
            # of none. 300 ms is ample for the loader to have run and the child to be waiting.
            for ($try = 1; $try -le 100; $try++) {
                $child = [TestNative]::Start("$system32\choice.exe", 'choice.exe /t 600 /d y /n', $false)
                Start-Sleep -Milliseconds 300
                [TestNative]::SuspendProcess($child.Process)
                Start-Sleep -Milliseconds 100
                $entry = $null
                $null = ([TestNative]::Snapshot()).TryGetValue($child.Pid, [ref]$entry)
                if ($entry -and $entry.AllSuspended -and $entry.CpuTime100ns -eq 0) { break }
                $null = [TestNative]::Kill($child.Pid, $child.Created)
                [TestNative]::Close($child)
                $child = $null
            }
            if (-not $child) { throw 'all 100 tries were charged CPU time' }
            Write-Result "$($child.Pid) $($child.Created) $try"
            exit 0
        }
    }
}
catch {
    # The test cannot find a child it was not told about, so never leave one behind.
    if ($child) { $null = [TestNative]::Kill($child.Pid, $child.Created) }
    Write-Result "error $($_.Exception.Message)"
    exit 1
}
