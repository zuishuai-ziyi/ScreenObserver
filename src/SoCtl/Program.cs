using System.Diagnostics;
using System.Globalization;
using System.Text;
using ScreenObserver.Core.Capture;
using ScreenObserver.Core.Config;
using ScreenObserver.Core.Encoding;
using ScreenObserver.Core.Interop;
using ScreenObserver.Core.Logging;
using ScreenObserver.Core.Runtime;
using ScreenObserver.Core.Storage;
using ScreenObserver.Core.Upload;

namespace SoCtl;

/// <summary>
/// ScreenObserver control CLI (PLN-001 §3.15).
/// Commands: install / uninstall / status / ensure / doctor / password reset / queue list|flush.
/// All output is silent-scriptable: exit code 0 = ok, non-zero = failure (details on stderr).
/// </summary>
public static class Program
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private static readonly string[] FixedBinaries =
        ["nxenc.exe", "nxprobe.exe", "soctl.exe", "reviewer.exe"];

    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 2;
        }

        try
        {
            var command = args[0].ToLowerInvariant();
            var rest = args.Skip(1).ToArray();
            return command switch
            {
                "install" => CmdInstall(rest),
                "uninstall" => CmdUninstall(rest),
                "status" => CmdStatus(rest),
                "ensure" => CmdEnsure(rest),
                "doctor" => CmdDoctor(rest),
                "password" => CmdPassword(rest),
                "queue" => CmdQueue(rest),
                "help" or "--help" or "-h" => PrintUsage(),
                _ => Unknown(command),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("soctl: " + ex.Message);
            return 1;
        }
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"soctl: unknown command '{command}'");
        PrintUsage();
        return 2;
    }

    private static int PrintUsage()
    {
        Console.WriteLine("""
            soctl - ScreenObserver control CLI

            usage:
              soctl install [--identity <name>] [--source <dir>]
                    Copy binaries to %LocalAppData%\<id>\bin and register autostart
                    (scheduled task when elevated, Run key otherwise).
              soctl uninstall [--purge] [--identity <name>]
                    Remove autostart; --purge also deletes the data directory.
              soctl status [--identity <name>]
                    Runtime/autostart/queue/config summary as text.
              soctl ensure [--identity <name>]
                    Start the host when it is not running (guard entry point).
              soctl doctor [--out <file>] [--identity <name>]
                    Self-check report: capture, encoder, WebDAV, disk, hotkeys,
                    log tail, config summary (credentials masked).
              soctl password reset [--identity <name>]
                    Clear the master password (settings opens without gate once).
              soctl queue list|flush [--identity <name>]
                    List pending uploads / drop everything not yet uploaded.

            All commands infer the identity from the host exe beside soctl.exe
            when --identity is not given.

            exit codes: 0 ok, 1 failure, 2 usage error.
            """);
        return 0;
    }

    // ------------------------------------------------------------------ install

    private static int CmdInstall(string[] args)
    {
        var identity = "ScreenObserver";
        string? source = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--identity" or "-i" && i + 1 < args.Length) identity = args[++i];
            else if (args[i] is "--source" or "-s" && i + 1 < args.Length) source = args[++i];
            else return BadArg(args[i]);
        }
        if (string.IsNullOrWhiteSpace(identity) || identity.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            Console.Error.WriteLine("soctl: identity must be a valid file name");
            return 1;
        }

        source ??= AppContext.BaseDirectory;
        if (!Directory.Exists(source))
        {
            Console.Error.WriteLine($"soctl: source directory not found: {source}");
            return 1;
        }

        var paths = AppPaths.ForIdentity(identity);
        var binDir = paths.BinDir;
        Directory.CreateDirectory(binDir);

        // upgrade path: stop a running host of the same identity before overwriting its files
        if (!StopHost(identity))
        {
            Console.Error.WriteLine($"soctl: host '{identity}' is running and could not be stopped; close it and retry");
            return 1;
        }

        // host exe: copied under the runtime identity name (D15)
        var hostSource = FindHostExe(source);
        if (hostSource is null)
        {
            Console.Error.WriteLine($"soctl: no host exe found in {source} (expected ScreenObserver.exe)");
            return 1;
        }

        var hostDest = Path.Combine(binDir, identity + ".exe");
        File.Copy(hostSource, hostDest, overwrite: true);

        // copy the whole package (runtime DLLs, WGC/audio deps, Reviewer assets) — the source
        // is a complete publish bundle; skipping non-exe files leaves a broken self-contained layout.
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            if (string.Equals(name, "ScreenObserver.exe", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileName(hostSource), name, StringComparison.OrdinalIgnoreCase))
            {
                continue; // already copied under the identity name
            }
            if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(binDir, name), overwrite: true);
        }

        paths.EnsureDirectories();

        var elevated = IsElevated();
        var syncTask = AppPaths.SyncTaskNameFor(identity);
        var healthTask = AppPaths.HealthTaskNameFor(identity);
        var autostartOk = false;
        var healthOk = false;

        if (elevated)
        {
            autostartOk = RegisterScheduledTask(syncTask, $"\"{hostDest}\"", "ONLOGON", null);
            healthOk = RegisterScheduledTask(healthTask, $"\"{hostDest}\" --ensure", "MINUTE", 5);
        }
        else
        {
            // no elevation: logon task needs admin, so fall back to the per-user Run key.
            // the 5-minute watchdog cannot be installed without elevation.
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    key?.SetValue(syncTask, $"\"{hostDest}\"");
                }
                autostartOk = true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("soctl: run key fallback failed: " + ex.Message);
            }
        }

        Console.WriteLine($"installed identity: {identity}");
        Console.WriteLine($"bin: {binDir}");
        Console.WriteLine($"autostart: {(autostartOk ? (elevated ? "scheduled task " + syncTask : "HKCU Run") : "FAILED")}");
        Console.WriteLine($"watchdog: {(healthOk ? "scheduled task " + healthTask + " every 5 min" : "not installed (needs elevation)")}");
        return autostartOk ? 0 : 1;
    }

    private static string? FindHostExe(string source)
    {
        var direct = Path.Combine(source, "ScreenObserver.exe");
        if (File.Exists(direct)) return direct;
        // a previously-renamed host inside an existing bin dir
        var candidates = Directory.GetFiles(source, "*.exe")
            .Where(f => !FixedBinaries.Contains(Path.GetFileName(f).ToLowerInvariant()))
            .OrderByDescending(f => new FileInfo(f).Length); // host is the big WPF exe
        return candidates.FirstOrDefault();
    }

    /// <summary>Stop a running host by identity. Returns false when it could not be stopped.</summary>
    private static bool StopHost(string identity)
    {
        if (!IsHostRunning(identity)) return true;
        foreach (var p in Process.GetProcessesByName(identity))
        {
            try { p.CloseMainWindow(); } catch { }
            try { p.Kill(); p.WaitForExit(5000); } catch { }
        }
        return !IsHostRunning(identity);
    }

    private static bool RegisterScheduledTask(string name, string command, string schedule, int? everyMinutes)
    {
        try
        {
            var args = $"/Create /F /TN \"{name}\" /TR \"{command.Replace("\"", "\\\"")}\" /SC {schedule}";
            if (everyMinutes is > 0) args += $" /MO {everyMinutes}";
            var psi = new ProcessStartInfo("schtasks", args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            p.WaitForExit(15000);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- uninstall

    private static int CmdUninstall(string[] args)
    {
        var purge = args.Any(a => a is "--purge" or "-p");
        var identity = DetectIdentity();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--identity" or "-i" && i + 1 < args.Length) identity = args[++i];
            else if (args[i] is not "--purge" and not "-p") return BadArg(args[i]);
        }
        var paths = AppPaths.ForIdentity(identity);
        var elevated = IsElevated();

        var removedAny = false;
        if (elevated)
        {
            removedAny |= DeleteScheduledTask(AppPaths.SyncTaskNameFor(identity));
            removedAny |= DeleteScheduledTask(AppPaths.HealthTaskNameFor(identity));
        }
        else
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, writable: true))
                {
                    var name = AppPaths.SyncTaskNameFor(identity);
                    if (key?.GetValue(name) is not null) { key.DeleteValue(name); removedAny = true; }
                }
            }
            catch { /* best effort */ }
        }

        // stop the host if running
        if (!StopHost(identity))
        {
            Console.Error.WriteLine($"soctl: host '{identity}' is running and could not be stopped; close it and retry");
            return 1;
        }

        if (purge && Directory.Exists(paths.Root))
        {
            try { Directory.Delete(paths.Root, recursive: true); Console.WriteLine("data directory removed"); }
            catch (Exception ex) { Console.Error.WriteLine("soctl: purge failed: " + ex.Message); }
        }

        Console.WriteLine($"uninstalled identity: {identity} (autostart removed: {removedAny})");
        return 0;
    }

    private static bool DeleteScheduledTask(string name)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks", $"/Delete /F /TN \"{name}\"")
            {
                CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            p.WaitForExit(15000);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ status

    private static int CmdStatus(string[] args)
    {
        var identity = DetectIdentity();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--identity" or "-i" && i + 1 < args.Length) identity = args[++i];
            else return BadArg(args[i]);
        }
        var paths = AppPaths.ForIdentity(identity);

        Console.WriteLine($"identity:    {identity}");
        Console.WriteLine($"root:        {paths.Root}");
        Console.WriteLine($"running:     {IsHostRunning(identity)}");
        Console.WriteLine($"config:      {(File.Exists(paths.ConfigFile) ? "present" : "default")}");
        Console.WriteLine($"nxenc:       {(File.Exists(paths.EncoderPath) ? "present" : "MISSING")}");

        var elevated = IsElevated();
        if (elevated)
        {
            Console.WriteLine($"autostart:   {(TaskExists(AppPaths.SyncTaskNameFor(identity)) ? "scheduled task" : "none")}");
            Console.WriteLine($"watchdog:    {(TaskExists(AppPaths.HealthTaskNameFor(identity)) ? "scheduled task 5min" : "none")}");
        }
        else
        {
            var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey)?
                .GetValue(AppPaths.SyncTaskNameFor(identity));
            Console.WriteLine($"autostart:   {(run is not null ? "HKCU Run" : "none/unknown (run elevated to inspect tasks)")}");
        }

        var dbPath = Path.Combine(paths.DataDir, "queue.db");
        if (File.Exists(dbPath))
        {
            using var db = new QueueDb(dbPath);
            Console.WriteLine($"queue:       pending={db.CountByState(UploadState.Pending)} " +
                              $"uploading={db.CountByState(UploadState.Uploading)} " +
                              $"failed={db.CountByState(UploadState.Failed)} " +
                              $"done={db.CountByState(UploadState.Done)}");
        }
        return 0;
    }

    // ------------------------------------------------------------------ ensure

    private static int CmdEnsure(string[] args)
    {
        var identity = DetectIdentity();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--identity" or "-i" && i + 1 < args.Length) identity = args[++i];
            else return BadArg(args[i]);
        }
        if (IsHostRunning(identity))
        {
            return 0; // guard: alive, nothing to do
        }
        var host = Path.Combine(AppPaths.ForIdentity(identity).BinDir, identity + ".exe");
        if (!File.Exists(host))
        {
            Console.Error.WriteLine("soctl: host not installed");
            return 1;
        }
        Process.Start(new ProcessStartInfo(host) { UseShellExecute = false });
        return 0;
    }

    // ------------------------------------------------------------------ doctor

    private static int CmdDoctor(string[] args)
    {
        string? outFile = null;
        var identity = DetectIdentity();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--out" or "-o" && i + 1 < args.Length) outFile = args[++i];
            else if (args[i] is "--identity" or "-i" && i + 1 < args.Length) identity = args[++i];
            else return BadArg(args[i]);
        }

        var paths = AppPaths.ForIdentity(identity);
        var report = new StringBuilder();
        var anyFailure = false;
        void Section(string title) => report.AppendLine().AppendLine("== " + title + " ==");
        void Line(bool ok, string label, string value)
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"[{(ok ? "ok" : "FAIL")}] {label}: {value}");
            if (!ok) anyFailure = true;
        }

        report.AppendLine(CultureInfo.InvariantCulture,
            $"ScreenObserver doctor report {DateTime.Now:yyyy-MM-dd HH:mm:ss} (identity {identity})");

        Section("capture");
        try
        {
            var displays = MonitorEnumeration.GetDisplays();
            Line(displays.Count > 0, "displays", displays.Count.ToString(CultureInfo.InvariantCulture));
            foreach (var d in displays)
                report.AppendLine(CultureInfo.InvariantCulture,
                    $"     {d.Key} {d.Width}x{d.Height} primary={d.IsPrimary} {d.FriendlyName}");
            var wgc = WgcInterop.IsWgcSupported();
            Line(true, "wgc", wgc ? "supported" : "not supported (falls back to dda)");
        }
        catch (Exception ex) { Line(false, "capture probe", ex.Message); }

        Section("encoder");
        try
        {
            if (!File.Exists(paths.EncoderPath)) Line(false, "nxenc", "missing at " + paths.EncoderPath);
            else
            {
                var info = EncoderProbe.Get(paths.EncoderPath);
                Line(info.Available, "nxenc", info.VersionLine);
                Line(true, "video encoder", info.VideoEncoder + (info.HasOpenH264 ? " (libopenh264 present)" : ""));
            }
        }
        catch (Exception ex) { Line(false, "encoder probe", ex.Message); }

        Section("webdav");
        try
        {
            var config = new ConfigService(paths).Current;
            var upload = config.Upload;
            if (string.IsNullOrWhiteSpace(upload.Server) || upload.Mode is "off" or "")
            {
                Line(true, "upload", "not configured");
            }
            else
            {
                var secret = SecretProtector.Unprotect(upload.Auth.Secret);
                var result = DavProbe.TestAsync(upload.Server, upload.Auth.User, secret).GetAwaiter().GetResult();
                Line(result.Reachable, "webdav", $"{result.Message}");
            }
        }
        catch (Exception ex) { Line(false, "webdav probe", ex.Message); }

        Section("disk");
        try
        {
            var config = new ConfigService(paths).Current;
            var governor = new DiskGovernor(paths);
            var status = governor.CheckWatermark(config.Disk);
            Line(!status.ShouldPauseRecording, "disk watermark",
                $"data={status.TotalDataBytes / (1024.0 * 1024):F0}MB free={status.DriveFreeBytes / (1024.0 * 1024):F0}MB " +
                $"quota={config.Disk.QuotaBytes / (1024.0 * 1024):F0}MB pause={status.ShouldPauseRecording}");
        }
        catch (Exception ex) { Line(false, "disk probe", ex.Message); }

        Section("hotkeys");
        try
        {
            var config = new ConfigService(paths).Current;
            foreach (var (label, spec) in new[] { ("settings", config.Hotkeys.Settings), ("toggle", config.Hotkeys.Toggle) })
            {
                if (!HotkeySpec.TryParse(spec, out var mods, out var vk))
                {
                    Line(false, "hotkey " + label, $"spec '{spec}' unparseable");
                    continue;
                }
                var ok = NativeMethods.RegisterHotKey(nint.Zero, 0x5344, mods, vk);
                if (ok) NativeMethods.UnregisterHotKey(nint.Zero, 0x5344);
                // a running host already owns the hotkeys: that is not a real conflict
                var running = IsHostRunning(identity);
                Line(ok, "hotkey " + label,
                    ok ? spec + " free" : spec + (running ? " held by the running host (expected)" : " CONFLICTS with another app"));
            }
        }
        catch (Exception ex) { Line(false, "hotkey probe", ex.Message); }

        Section("config summary (credentials masked)");
        try
        {
            var config = new ConfigService(paths).Current;
            report.AppendLine(CultureInfo.InvariantCulture,
                $"     capture: fps={config.Capture.Fps} segment={config.Capture.SegmentMinutes}min quality={config.Capture.Quality} backend={config.Capture.Backend}");
            report.AppendLine(CultureInfo.InvariantCulture,
                $"     upload: mode={config.Upload.Mode} server={MaskServer(config.Upload.Server)} user={config.Upload.Auth.User} secret={(string.IsNullOrEmpty(config.Upload.Auth.Secret) ? "<unset>" : "***")}");
            report.AppendLine(CultureInfo.InvariantCulture,
                $"     disk: quota={config.Disk.QuotaBytes / (1024.0 * 1024):F0}MB minfree={config.Disk.MinFreeBytes / (1024.0 * 1024):F0}MB");
            report.AppendLine(CultureInfo.InvariantCulture,
                $"     schedule rules: {config.Schedule.Rules.Count(r => r.Enabled)} enabled / {config.Schedule.Rules.Count} total; exceptions: {config.Schedule.Exceptions.Count}");
            report.AppendLine(CultureInfo.InvariantCulture,
                $"     password: {(string.IsNullOrEmpty(config.Security.PasswordHash) ? "not set" : "set")}");
        }
        catch (Exception ex) { Line(false, "config read", ex.Message); }

        Section("log tail (newest)");
        try
        {
            if (!Directory.Exists(paths.LogsDir) ||
                new DirectoryInfo(paths.LogsDir).GetFiles("*.log").Length == 0)
            {
                report.AppendLine("     (no log file yet)");
            }
            else
            {
                var newest = new DirectoryInfo(paths.LogsDir)
                    .GetFiles("*.log")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .First();
                report.AppendLine(CultureInfo.InvariantCulture, $"     {newest.Name} ({newest.Length / 1024.0:F0} KB)");
                // the running host keeps the file open: read with ReadWrite share
                using (var fs = new FileStream(newest.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(fs))
                {
                    var all = reader.ReadToEnd();
                    var tail = all.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    foreach (var line in tail.TakeLast(40))
                        report.AppendLine("     " + line.TrimEnd());
                }
            }
        }
        catch (Exception ex) { Line(false, "log tail", ex.Message); }

        outFile ??= Path.Combine(paths.LogsDir, $"doctor-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
        File.WriteAllText(outFile, report.ToString());

        Console.WriteLine(report.ToString());
        Console.WriteLine("report written: " + outFile);
        return anyFailure ? 1 : 0;
    }

    private static string MaskServer(string server)
    {
        if (string.IsNullOrEmpty(server)) return "<unset>";
        try
        {
            var uri = new Uri(server);
            return uri.Scheme + "://" + uri.Host + "/…";
        }
        catch
        {
            return "<invalid>";
        }
    }

    // ---------------------------------------------------------------- password

    private static int CmdPassword(string[] args)
    {
        if (args.Length == 0 || !string.Equals(args[0], "reset", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("soctl password reset");
            return 2;
        }
        var identity = DetectIdentity();
        var paths = AppPaths.ForIdentity(identity);
        var service = new ConfigService(paths);
        service.Mutate(cfg =>
        {
            cfg.Security.PasswordHash = string.Empty;
            cfg.Security.PasswordSalt = string.Empty;
        });
        Console.WriteLine("password cleared; settings opens without gate until a new one is set");
        return 0;
    }

    // ------------------------------------------------------------------- queue

    private static int CmdQueue(string[] args)
    {
        if (args.Length == 0) { Console.Error.WriteLine("soctl queue list|flush"); return 2; }
        var identity = DetectIdentity();
        var rest = args.Skip(1).ToArray();
        for (var i = 0; i < rest.Length; i++)
        {
            if (rest[i] is "--identity" or "-i" && i + 1 < rest.Length) identity = rest[++i];
        }
        var dbPath = Path.Combine(AppPaths.ForIdentity(identity).DataDir, "queue.db");
        if (!File.Exists(dbPath))
        {
            Console.WriteLine("queue: empty (no database)");
            return 0;
        }

        if (string.Equals(args[0], "list", StringComparison.OrdinalIgnoreCase))
        {
            using var db = new QueueDb(dbPath);
            foreach (var task in db.ListPending(100))
            {
                Console.WriteLine($"{task.Id,6} {task.State,-9} {task.Bytes,12:N0}B  {task.RelativePath}");
            }
            Console.WriteLine($"pending: {db.CountByState(UploadState.Pending)}  " +
                              $"failed: {db.CountByState(UploadState.Failed)}  " +
                              $"done: {db.CountByState(UploadState.Done)}");
            return 0;
        }
        if (string.Equals(args[0], "flush", StringComparison.OrdinalIgnoreCase))
        {
            using var db = new QueueDb(dbPath);
            var removed = db.FlushPending();
            db.Compact();
            Console.WriteLine($"queue flushed: {removed} pending entries removed");
            return 0;
        }
        Console.Error.WriteLine("soctl queue list|flush");
        return 2;
    }

    // ------------------------------------------------------------------ helpers

    private static int BadArg(string arg)
    {
        Console.Error.WriteLine($"soctl: unknown argument '{arg}'");
        return 2;
    }

    /// <summary>Identity used by non-install commands: derived from the host exe
    /// sitting next to soctl.exe (its own name minus .exe), else ScreenObserver.</summary>
    private static string DetectIdentity()
    {
        try
        {
            var dir = AppContext.BaseDirectory;
            var candidates = Directory.GetFiles(dir, "*.exe")
                .Where(f => !FixedBinaries.Contains(Path.GetFileName(f).ToLowerInvariant()))
                .OrderByDescending(f => new FileInfo(f).Length);
            var host = candidates.FirstOrDefault();
            return host is null ? "ScreenObserver" : Path.GetFileNameWithoutExtension(host);
        }
        catch
        {
            return "ScreenObserver";
        }
    }

    private static bool IsHostRunning(string identity)
    {
        try
        {
            using var mutex = Mutex.OpenExisting($"Global\\{identity}Agent");
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true; // exists but owned by another integrity level
        }
        catch
        {
            return false;
        }
    }

    private static bool TaskExists(string name)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks", $"/Query /TN \"{name}\"")
            {
                CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            p.WaitForExit(10000);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
