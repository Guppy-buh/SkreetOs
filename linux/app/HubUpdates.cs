using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs;

internal static class HubUpdates
{
    internal const int Swap = 75;

    // The supervisor probes the actual listener while the loop holds back agents and schedules.
    public static bool Accept(string local)
    {
        Console.WriteLine("READY " + local);
        return Console.ReadLine() == "accept";
    }

    public static void Commands(MainLoop loop, WebHost host, Action swap, Action quit)
    {
        while (Console.ReadLine() is string command)
            loop.Post(() =>
            {
                // Both the final check and cancellation happen on the thread that launches turns.
                if (command == "swap" && host.IdleForUpdate) swap();
                else Console.WriteLine(host.IdleForUpdate ? "idle" : "busy");
            });
        loop.Post(quit);
    }

    internal static async Task<T> Activate<T>(string current, string next, Func<string, Task<T>> healthy, Action<string> commit,
        Func<T, Task> discard) where T : class
    {
        var trial = await healthy(next);
        if (trial == null) return await healthy(current);
        try
        {
            commit(next);
            return trial;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await discard(trial);
            return await healthy(current);
        }
    }

    static async Task<Process> Start(string exe, string[] args, CancellationToken stop)
    {
        Process child = null;
        try
        {
            var info = new ProcessStartInfo(exe) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args) info.ArgumentList.Add(arg == "--update-main" ? "--hub-worker" : arg);
            child = Process.Start(info);
            child.BeginErrorReadLine();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            while (await child.StandardOutput.ReadLineAsync(timeout.Token) is string line)
            {
                if (!line.StartsWith("READY http://127.0.0.1:", StringComparison.Ordinal)) continue;
                if (!int.TryParse(line.Substring(line.LastIndexOf(':') + 1), out int port)) break;
                using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
                if ((await http.GetStringAsync($"http://127.0.0.1:{port}/", timeout.Token)).Length == 0) break;
                if (!child.HasExited) return child;
                break;
            }
        }
        catch (Exception) { Console.Error.WriteLine("Hub health check failed."); }
        if (child != null)
        {
            if (!child.HasExited) child.Kill(true); // only an unaccepted trial, never an active worker
            await child.WaitForExitAsync();
            child.Dispose();
        }
        return null;
    }

    static async Task<string> Poll(Process child, string root, string current, string rejected, UpdateReporter report, CancellationToken stop)
    {
        async Task<bool> Idle(string command)
        {
            child.StandardInput.WriteLine(command);
            while (await child.StandardOutput.ReadLineAsync(stop) is string line)
            {
                if (line == "idle") return true;
                if (line == "busy") return false;
            }
            await child.WaitForExitAsync(stop);
            return false;
        }

        var exit = child.WaitForExitAsync(stop);
        async Task<bool> NextPoll()
        {
            if (child.HasExited) return false;
            if (await Task.WhenAny(exit, Task.Delay(TimeSpan.FromMinutes(5), stop)) == exit)
            {
                await exit;
                return false;
            }
            stop.ThrowIfCancellationRequested();
            return true;
        }

        return await Poll(root, NextPoll, Idle,
            source => MainUpdates.FetchAsync(source, current ?? MainUpdates.InstalledRevision, stop, rejected), stop, report);
    }

    internal static async Task<string> Poll(string root, Func<Task<bool>> nextPoll, Func<string, Task<bool>> Idle,
        Func<string, Task<string>> fetch, CancellationToken stop, UpdateReporter report = null, Func<string, CancellationToken, Task> build = null)
    {
        report ??= new UpdateReporter(_ => { });
        build ??= (source, token) => MainUpdates.RunAsync(
            new ProcessStartInfo("bash") { WorkingDirectory = source, ArgumentList = { "run-linux.sh", "--build" } }, token);
        string candidate = null;
        while (await nextPoll())
        {
            if (!await Idle("check")) { report.Busy(); continue; }
            if (candidate == null)
            {
                var source = Path.Combine(root, Guid.NewGuid().ToString("N"));
                bool building = false;
                try
                {
                    report.Checking();
                    var sha = await fetch(source);
                    if (sha == null) { report.Set(UpdateState.UpToDate); continue; }
                    if (!File.Exists(Path.Combine(source, "linux", "app", "HubUpdates.cs")))
                    {
                        report.Set(UpdateState.Failed, UpdateProblem.Incompatible);
                        continue;
                    }
                    if (!await Idle("check")) { report.Set(UpdateState.Waiting); continue; }
                    building = true;
                    report.Set(UpdateState.Building);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    timeout.CancelAfter(TimeSpan.FromMinutes(20));
                    await build(source, timeout.Token);
                    var release = Path.Combine(root, sha);
                    if (Directory.Exists(release)) Directory.Delete(release, true);
                    Directory.Move(Path.Combine(source, "linux", "dist"), release);
                    candidate = sha;
                }
                catch (Exception ex) when (!stop.IsCancellationRequested)
                {
                    report.Set(UpdateState.Failed, UpdateStatus.ProblemOf(ex, building));
                    Console.Error.WriteLine("Hub update preparation failed. Retrying later.");
                }
                finally
                {
                    try { if (Directory.Exists(source)) Directory.Delete(source, true); }
                    catch (Exception) { Console.Error.WriteLine("Could not clean up update source."); }
                }
            }
            if (candidate != null)
            {
                report.Set(UpdateState.Waiting);   // until the hub is idle and hands over
                await Idle("swap");
            }
        }
        return candidate;
    }

    public static async Task<int> Run(string[] args)
    {
        var root = Path.Combine(Platform.DataDir, "main-releases");
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(root)) return 2;
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var exclusive = File.Open(Path.Combine(root, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var pointer = Path.Combine(root, "current");
        string current = File.Exists(pointer) ? File.ReadAllText(pointer) : null;
        if (current != null && MainUpdates.Detect(current + "\trefs/heads/main", null) != current) return 2;

        using var stop = new CancellationTokenSource();
        void Quit(PosixSignalContext c) { c.Cancel = true; stop.Cancel(); }
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Quit);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Quit);

        Task<Process> Launch(string sha) => stop.IsCancellationRequested ? Task.FromResult<Process>(null) :
            Start(sha == null ? Environment.ProcessPath : Path.Combine(root, sha, "skreetos"), args, stop.Token);
        void Commit(string sha)
        {
            File.WriteAllText(pointer + ".new", sha);
            File.Move(pointer + ".new", pointer, true);
            current = sha;
        }

        string rejected = null;
        var statusFile = UpdateStatus.FileIn(root);
        var report = new UpdateReporter(s => s.Save(statusFile), UpdateStatus.Load(statusFile)?.CheckedUtc);
        var worker = await Launch(current);
        report.Set(UpdateState.Unknown);
        while (worker != null)
        {
            string candidate;
            using (worker)
            {
                worker.StandardInput.WriteLine("accept");
                try
                {
                    candidate = await Poll(worker, root, current, rejected, report, stop.Token);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    worker.StandardInput.Close();
                    await worker.WaitForExitAsync();
                    return 0;
                }
                if (worker.ExitCode != Swap || candidate == null) return worker.ExitCode;
            }

            var previous = current;
            worker = await Activate(current, candidate, Launch, Commit, async trial =>
            {
                trial.StandardInput.Close();
                await trial.WaitForExitAsync();
                trial.Dispose();
            });
            rejected = current == candidate ? null : candidate;
            if (rejected == null) report.Set(UpdateState.UpToDate); else report.Set(UpdateState.Failed, UpdateProblem.DidNotStart);
            if (current != candidate) Console.Error.WriteLine("Update failed. Returning to the previous hub.");
            var obsolete = current == candidate ? previous : candidate;
            if (obsolete != null)
            {
                try { Directory.Delete(Path.Combine(root, obsolete), true); }
                catch (Exception) { Console.Error.WriteLine("Could not clean up old release."); }
            }
        }
        return stop.IsCancellationRequested ? 0 : 1;
    }
}
