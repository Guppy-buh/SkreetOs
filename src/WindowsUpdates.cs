using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs;

internal static class WindowsUpdates
{
    static volatile UpdateStatus status = new(UpdateState.Off);
    // What the last check found (Settings, Connections, Updates). A build that's ready is App.UpdateAvailable's to say.
    public static UpdateStatus Status => status;

    public static async Task WatchAsync(CancellationToken stop)
    {
        var app = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (!Path.GetFileName(app).Equals("App", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(app, "SkreetOs.exe")) ||
            Environment.GetEnvironmentVariable("SKREETOS_MAIN_UPDATES") == "0") return;

        status = new(UpdateState.Unknown);
        var current = MainUpdates.InstalledRevision;
        string incompatible = null;
        var report = new UpdateReporter(s => status = s);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            if (App.UpdateAvailable()) continue;
            incompatible = await CheckAsync(app, incompatible,
                source => MainUpdates.FetchAsync(source, current, stop, incompatible, UpdateProblem.Incompatible),
                async (script, sha) =>
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    timeout.CancelAfter(TimeSpan.FromMinutes(30));
                    var build = new ProcessStartInfo("powershell.exe") { WorkingDirectory = Path.GetDirectoryName(script) };
                    foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                        "-File", script, "-StageFor", app, "-Revision", sha })
                        build.ArgumentList.Add(arg);
                    await MainUpdates.RunAsync(build, timeout.Token);
                }, App.UpdateAvailable, report, stop);
        } while (await timer.WaitForNextTickAsync(stop));
    }

    // One check, with a build when main has something new. The revision that can't be staged, to skip next time.
    internal static async Task<string> CheckAsync(string app, string incompatible, Func<string, Task<string>> fetch,
        Func<string, string, Task> build, Func<bool> ready, UpdateReporter report, CancellationToken stop)
    {
        var source = Path.Combine(app, ".source-" + Guid.NewGuid().ToString("N"));
        bool building = false;
        try
        {
            report.Checking();
            var sha = await fetch(source);
            if (sha == null) { report.Set(UpdateState.UpToDate); return incompatible; }
            if (ready()) { report.Set(UpdateState.Ready); return incompatible; }
            var script = Path.Combine(source, "build.ps1");
            if (!File.Exists(script) || !File.ReadAllText(script).Contains("$StageFor", StringComparison.Ordinal))
            {
                report.Set(UpdateState.Failed, UpdateProblem.Incompatible);
                return sha;
            }
            building = true;
            report.Set(UpdateState.Building);
            await build(script, sha);
            report.Set(UpdateState.Ready);
        }
        catch (Exception ex) when (!stop.IsCancellationRequested)
        {
            report.Set(UpdateState.Failed, UpdateStatus.ProblemOf(ex, building));
            Trace.TraceWarning("Main update check or build failed. Will retry in five minutes.");
        }
        finally
        {
            try
            {
                if (Directory.Exists(source))
                {
                    // Git pack files are read-only on Windows.
                    foreach (var file in Directory.EnumerateFiles(source, "*", new EnumerationOptions
                        { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                        File.SetAttributes(file, FileAttributes.Normal);
                    Directory.Delete(source, true);
                }
            }
            catch (Exception) { Trace.TraceWarning("Could not remove temporary update source."); }
        }
        return incompatible;
    }
}
