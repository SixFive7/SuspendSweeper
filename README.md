# SuspendSweeper

A tiny Windows tool that ends *frozen* processes: processes that were created with their first thread suspended and whose parent died before resuming them. It runs invisibly from the Startup folder, looks once every 15 minutes, and logs every process it ends.

## Why

`CreateProcess` always creates a new process with its first thread suspended, and resumes that thread at the very end of the call. If the parent is killed inside that window, the child stays suspended forever:

- it never runs and uses no CPU;
- it keeps every handle it inherited open (pipes, files, the console), so a tool waiting for those to close can wait forever;
- it keeps its current folder in use, so that folder cannot be deleted or renamed;
- Windows never removes it.

Known sources are apps that cancel git commands (killing Git for Windows' `Git\cmd\git.exe` launcher while it starts the real `git.exe`), status-line tools that kill commands on a timeout, and PowerShell's `Start-Process`. Resuming such a process would run a stale command, so the only fix is to end it.

## How it works

Each sweep takes one snapshot of every process and thread (`NtQuerySystemInformation`, `SystemProcessInformation`) into a buffer that is reused between sweeps, and parses it in place. A process is a **candidate** when all of these hold:

- its pid is above 4 and it is not SuspendSweeper itself;
- it has at least one thread, and every thread is Waiting with wait reason Suspended;
- its user plus kernel CPU time is zero;
- its parent is gone: the parent pid is not in the snapshot, or it now belongs to a process created after the child;
- it is at least the minimum age old (10 minutes by default).

Zero CPU time is not proof that a process never ran: Windows charges CPU time per clock tick, so a process that ran for a few milliseconds can still show zero. The proof is in the process's PEB: its `Ldr` pointer stays null until the loader has run in the process. So for each candidate, through one handle, SuspendSweeper checks:

1. the process's creation time still matches the snapshot (the pid was not reused);
2. `PEB.Ldr` is null, and `PEB.ProcessParameters` is set (a PEB that its creator filled in, and that never ran);
3. its image path and command line can be read, for the log.

Only then does it call `TerminateProcess` and wait up to 5 seconds for the process to be gone. Any check that fails, or cannot be made, leaves the process alone. A process running as another user, or elevated, cannot be opened without elevation; it is reported as an error (logged once) and left alone.

The resident loop runs at idle priority in background mode (low I/O and memory priority), holds no folder open, and allocates almost nothing per sweep. It uses no timers other than one wait, no GPU, no network, and no disk except its log.

## Use

```
SuspendSweeper                                          resident loop: sweep now, then every 15 minutes
SuspendSweeper sweep [--dry-run] [--min-age <minutes>]  one sweep now
SuspendSweeper install                                  copy to the Startup folder and start it there
SuspendSweeper uninstall                                stop it and delete the Startup-folder copy
```

`sweep` prints one line per frozen process (`killed ...`, or `would kill ...` with `--dry-run`), one line per process it could not check, and a last line with the sweep's own wall time, CPU time, and the number of processes and threads it saw. Its CPU time is the sweeping thread's cycle count divided by the processor's rated clock, because Windows' own per-thread CPU time is counted in whole clock ticks. A dry run writes nothing to the log. Every `would kill` or `killed` line names the process, its parent, its image path and its command line.

SuspendSweeper is a Windows (GUI-subsystem) program, so it never opens a window. When it runs a command from a terminal it attaches to that terminal for its output, but the shell does not wait for it, so the prompt may come back before the output. To wait for it, pipe it: `.\SuspendSweeper.exe sweep --dry-run | Out-Host` in PowerShell, or `SuspendSweeper.exe sweep --dry-run | more` in cmd.

## Install

```
SuspendSweeper.exe install
```

This asks any running copy to stop, copies the exe to your Startup folder as `SuspendSweeper.exe`, and starts that copy through `explorer.exe`, so it runs outside the calling process's tree and job, just as it does at sign-in. From then on it starts at every sign-in. Only one copy runs at a time (named mutex `Local\SuspendSweeper`); a running copy exits when the named event `Local\SuspendSweeper.Stop` is set, which is how `install` and `uninstall` stop it.

```
SuspendSweeper.exe uninstall
```

stops it the same way and deletes the Startup-folder copy. The log is kept.

## Log

`%LOCALAPPDATA%\SuspendSweeper\SuspendSweeper.log` gets one line when the resident loop starts, one line per process ended, and one line per error. A failure on the same process is logged once (by pid and creation time), not every 15 minutes.

## Build from source

```
dotnet publish -c Release -r win-x64
```

Needs the .NET 11 SDK. Produces one self-contained, trimmed NativeAOT exe at `bin\Release\net11.0\win-x64\publish\SuspendSweeper.exe`. Windows x64 only; it reads x64 structure layouts directly.

## Tests

The `Tests` folder holds PowerShell 7 scripts that run against the published exe. They need no network and open no window.

```
pwsh -NoProfile -File Tests\Run-Tests.ps1
pwsh -NoProfile -File Tests\Measure-Sweep.ps1
```

`Run-Tests.ps1` creates four test processes through `Helper.ps1`, each without inherited handles and with `%SystemRoot%\Temp` as its current folder:

- a frozen child: `cmd.exe` created suspended by a helper that then exits without resuming it;
- control A: `cmd.exe` created suspended by a helper that stays alive;
- control B: `ping.exe` that ran for about a second, was then suspended, and whose helper exited;
- control C: like control B, but `choice.exe`, retried until Windows has charged it no CPU time. The snapshot test therefore takes it for a candidate, and only the `PEB.Ldr` check shows that it ran.

It records each one's CPU time, cycle time and `PEB.Ldr`. It then checks that `sweep --dry-run --min-age 0` lists the frozen child and no control, and leaves control C alone after the checks through its handle. Finally it checks that `sweep --min-age 0` ends the frozen child, logs it, and leaves every control running. If the dry run lists anything it cannot account for, or `PEB.Ldr` does not tell the frozen child from controls B and C, it stops before the real sweep. Every test process is ended when it finishes. The real sweep ends every frozen process it finds, not only the test's, and writes to the real log.

`Measure-Sweep.ps1` reports the wall and CPU time of 20 dry runs (minimum, median, maximum), the exe size, and the peak private bytes of one real sweep.

## Project layout

| File | Purpose |
|---|---|
| `Program.cs` | Entry point: command dispatch, the resident loop, install and uninstall, the log |
| `Sweeper.cs` | One sweep: the snapshot, the candidate test, the checks through a handle, the kill |
| `Native.cs` | P/Invokes for ntdll, kernel32 and advapi32 |
| `Tests/` | PowerShell 7 test and measurement scripts, and the C# helpers they compile |
| `SuspendSweeper.csproj` | NativeAOT and trimming switches, version metadata |
| `app.manifest` | Runs as the invoking user, no elevation |
| `LICENSE` | MIT license |
| `CHANGELOG.md` | Version history |

## License

MIT; see [LICENSE](LICENSE).
