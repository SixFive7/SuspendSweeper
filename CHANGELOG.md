# Changelog

All notable changes to this project are documented in this file.

## [1.0.0] - 2026-12-01

### Added
- First release. Ends frozen processes: processes created with their first thread suspended whose parent died
  before resuming them. A candidate has only suspended threads, no CPU time, a parent that is gone, and an age
  of at least 10 minutes. It is ended only after a check through its handle that its creation time still matches
  and its `PEB.Ldr` is still null, which proves that it never ran.
- Resident loop for the Startup folder: one instance, idle priority and background mode, a sweep at start and
  every 15 minutes, and a clean exit when the `Local\SuspendSweeper.Stop` event is set.
- `sweep [--dry-run] [--min-age <minutes>]` for a one-shot sweep, with a summary of the sweep's own wall time,
  CPU time, and the processes and threads it saw.
- `install` and `uninstall`: copy to or delete from the Startup folder, stopping any running copy first. A new
  copy is started through `explorer.exe`, outside the caller's process tree and job.
- Log at `%LOCALAPPDATA%\SuspendSweeper\SuspendSweeper.log`: one line per start, kill and error, with a failure
  on the same process logged once.
- PowerShell 7 tests (`Tests/`): a frozen child and three controls (parent alive; ran with CPU time; ran with
  no CPU time charged), a dry run and a real sweep, plus a cost measurement.
