// SuspendSweeper ends frozen processes. A frozen process was created with its first thread suspended, and its
// parent died before resuming it: CreateProcess always creates the first thread suspended and resumes it at the
// end of the call, so a parent killed inside that window leaves the child suspended forever. Such a child never
// runs and uses no CPU, but it keeps every handle it inherited and its current folder in use, and Windows never
// removes it. Resuming it would run a stale command, so the only fix is to end it.
//
//   SuspendSweeper.exe                                     resident loop (what the Startup-folder copy runs)
//   SuspendSweeper.exe sweep [--dry-run] [--min-age <minutes>]
//   SuspendSweeper.exe install | uninstall

using System.Globalization;

if (args.Length == 0) return Resident.Run();

Native.AttachParentConsoleUnlessRedirected();
try
{
    switch (args[0].ToLowerInvariant())
    {
        case "sweep": return Commands.Sweep(args.AsSpan(1));
        case "install" when args.Length == 1: return Commands.Install();
        case "uninstall" when args.Length == 1: return Commands.Uninstall();
        case "help" or "--help" or "-h" or "/?": return Commands.Usage(0);
        default: return Commands.Usage(2);
    }
}
catch (Exception ex)
{
    Console.WriteLine("error: " + ex.Message);
    return 1;
}

// ------------------------------------------------------------------------------------------------------------

/// <summary>The resident loop: one instance, lowest priority, a sweep every 15 minutes until asked to stop.</summary>
internal static class Resident
{
    public const string MutexName = @"Local\SuspendSweeper";
    public const string StopEventName = @"Local\SuspendSweeper.Stop";
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MinAge = TimeSpan.FromMinutes(10);

    public static int Run()
    {
        using var mutex = new Mutex(false, MutexName);
        if (!TryAcquire(mutex, TimeSpan.Zero)) return 0; // another instance is running
        try
        {
            // Stay out of the way: background mode (very low I/O and low memory priority), then the lowest priority
            // class. The order matters: entering background mode sets the priority class back to normal, while setting
            // the idle class afterwards keeps the background I/O priority.
            Native.SetPriorityClass(Native.CurrentProcess, Native.PROCESS_MODE_BACKGROUND_BEGIN);
            Native.SetPriorityClass(Native.CurrentProcess, Native.IDLE_PRIORITY_CLASS);
            // Hold no folder open, whatever folder it was started in.
            Environment.CurrentDirectory = Environment.SystemDirectory;

            using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName);
            using var sweeper = new Sweeper(dryRun: false, print: null, log: true);
            Log.Write($"started: version {Log.Version}, pid {Environment.ProcessId}; sweeping now and every " +
                      $"{Interval.TotalMinutes:0} minutes for frozen processes at least {MinAge.TotalMinutes:0} minutes old");
            string? lastError = null;
            do
            {
                try
                {
                    sweeper.Sweep(MinAge);
                    lastError = null;
                }
                catch (Exception ex)
                {
                    // Log a sweep that fails the same way every time once, not every 15 minutes.
                    if (ex.Message != lastError) Log.Write("error: sweep failed: " + ex.Message);
                    lastError = ex.Message;
                }
            }
            while (!stop.WaitOne(Interval));
            return 0;
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    /// <summary>Takes the mutex if it is free within <paramref name="timeout"/>. A mutex abandoned by a killed
    /// owner counts as free: the wait that reports the abandonment also takes it.</summary>
    public static bool TryAcquire(Mutex mutex, TimeSpan timeout)
    {
        try { return mutex.WaitOne(timeout); }
        catch (AbandonedMutexException) { return true; }
    }
}

// ------------------------------------------------------------------------------------------------------------

/// <summary>The one-shot commands.</summary>
internal static class Commands
{
    private static string StartupCopy =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "SuspendSweeper.exe");

    private const int StartTimeoutMs = 60_000; // how long install waits for the started copy to take the mutex

    public static int Sweep(ReadOnlySpan<string> args)
    {
        bool dryRun = false;
        double minAgeMinutes = 10;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--dry-run") dryRun = true;
            else if (args[i] == "--min-age" && i + 1 < args.Length
                     && double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out minAgeMinutes)
                     && minAgeMinutes >= 0 && minAgeMinutes <= 1e6) i++;
            else return Usage(2);
        }

        using var sweeper = new Sweeper(dryRun, Console.WriteLine, log: !dryRun);
        SweepStats s = sweeper.Sweep(TimeSpan.FromMinutes(minAgeMinutes));
        // Windows charges CPU time per clock tick, which would show this sweep as 0 or 15.6 ms. The thread's
        // cycle count is exact; divided by the rated clock it gives the CPU time.
        uint mhz = Native.ProcessorMhz();
        string cpu = mhz > 0
            ? $"cpu {s.Cycles / (mhz * 1000.0):0.00} ms"
            : $"cpu {s.Cycles / 1e6:0.0} M cycles";
        Console.WriteLine($"{(dryRun ? "dry run" : "sweep")}: {s.Frozen} frozen, {s.Killed} killed, {s.LeftAlone} left alone, " +
                          $"{s.Errors} errors; wall {s.WallMs:0.00} ms, {cpu}; {s.Processes} processes, {s.Threads} threads");
        return 0;
    }

    public static int Install()
    {
        if (!StopResident()) return 1;
        string source = Environment.ProcessPath ?? throw new InvalidOperationException("cannot find my own executable");
        string target = StartupCopy;
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"already in the Startup folder: {target}");
        }
        else
        {
            RetryWhileInUse(() => File.Copy(source, target, overwrite: true));
            Console.WriteLine($"copied to {target}");
        }

        // Started through explorer.exe, the copy runs outside this process's tree and job, as it does at sign-in.
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string explorer = Path.Combine(windows, "explorer.exe");
        Native.StartDetached(explorer, $"\"{explorer}\" \"{target}\"", windows);
        Console.WriteLine("started it through explorer.exe");

        // The running instance holds the mutex; nothing else does once StopResident has closed its handle.
        // Explorer can be slow to start it: in one test it took 10 s.
        for (int waited = 0; waited < StartTimeoutMs; waited += 250)
        {
            if (Mutex.TryOpenExisting(Resident.MutexName, out Mutex? running))
            {
                running.Dispose();
                Console.WriteLine("running: it sweeps now and every 15 minutes, and starts again at every sign-in");
                Console.WriteLine($"log: {Log.FilePath}");
                return 0;
            }
            Thread.Sleep(250);
        }
        Console.WriteLine($"error: it did not start within {StartTimeoutMs / 1000} s");
        return 1;
    }

    public static int Uninstall()
    {
        if (!StopResident()) return 1;
        string target = StartupCopy;
        if (File.Exists(target))
        {
            RetryWhileInUse(() => File.Delete(target));
            Console.WriteLine($"deleted {target}");
        }
        else
        {
            Console.WriteLine($"nothing to delete: {target} does not exist");
        }
        return 0;
    }

    // A stopped instance releases the mutex just before it exits, and Windows keeps its exe in use until the process is
    // fully gone, so copying over it or deleting it can fail for a moment. Retry for up to 10 s.
    private static void RetryWhileInUse(Action action)
    {
        for (int waited = 0; ; waited += 250)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && waited < 10_000)
            {
                Thread.Sleep(250);
            }
        }
    }

    // Asks a running instance to exit and waits up to 10 s until it has. The stop event is cleared only while this
    // process holds the mutex, so no instance can be running to miss it, and the next one does not see it.
    private static bool StopResident()
    {
        using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, Resident.StopEventName);
        using var mutex = new Mutex(false, Resident.MutexName);
        bool wasRunning = !Resident.TryAcquire(mutex, TimeSpan.Zero);
        if (wasRunning)
        {
            stop.Set();
            if (!Resident.TryAcquire(mutex, TimeSpan.FromSeconds(10)))
            {
                Console.WriteLine("error: the running instance did not stop within 10 s");
                return false;
            }
        }
        stop.Reset();
        mutex.ReleaseMutex();
        Console.WriteLine(wasRunning ? "stopped the running instance" : "no instance was running");
        return true;
    }

    public static int Usage(int exitCode)
    {
        Console.WriteLine($"SuspendSweeper {Log.Version}");
        Console.WriteLine(
            """
            Ends frozen processes: processes created with their first thread suspended
            whose parent died before resuming them.

              SuspendSweeper                  resident loop: sweep now, then every 15 minutes
                                              (the copy in the Startup folder runs this)
              SuspendSweeper sweep [--dry-run] [--min-age <minutes>]
                                              one sweep now; --dry-run ends nothing;
                                              only processes at least min-age old (default 10)
              SuspendSweeper install          copy to the Startup folder and start it there
              SuspendSweeper uninstall        stop it and delete the Startup-folder copy
            """);
        Console.WriteLine($"log: {Log.FilePath}");
        return exitCode;
    }
}

// ------------------------------------------------------------------------------------------------------------

/// <summary>One line per start, kill and error, in %LOCALAPPDATA%\SuspendSweeper\SuspendSweeper.log.</summary>
internal static class Log
{
    public static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SuspendSweeper", "SuspendSweeper.log");

    public static string Version => typeof(Log).Assembly.GetName().Version?.ToString(3) ?? "?";

    public static void Write(string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.AppendAllText(FilePath,
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " + text + Environment.NewLine);
        }
        catch
        {
            // The log is best effort: a sweep never fails because the log cannot be written.
        }
    }
}
