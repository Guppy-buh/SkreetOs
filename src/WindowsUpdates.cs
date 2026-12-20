using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs;

internal static class WindowsUpdates
{
    public static async Task WatchAsync(CancellationToken stop)
    {
        var app = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (!Path.GetFileName(app).Equals("App", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(app, "SkreetOs.exe")) ||
            Environment.GetEnvironmentVariable("SKREETOS_MAIN_UPDATES") == "0") return;

        var current = MainUpdates.InstalledRevision;
        string incompatible = null;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            if (App.UpdateAvailable()) continue;
            var source = Path.Combine(app, ".source-" + Guid.NewGuid().ToString("N"));
            try
            {
                var sha = await MainUpdates.FetchAsync(source, current, stop, incompatible);
                if (sha == null || App.UpdateAvailable()) continue;
                var script = Path.Combine(source, "build.ps1");
                if (!File.ReadAllText(script).Contains("$StageFor", StringComparison.Ordinal))
                {
                    incompatible = sha;
                    continue;
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(TimeSpan.FromMinutes(30));
                var build = new ProcessStartInfo("powershell.exe") { WorkingDirectory = source };
                foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                    "-File", script, "-StageFor", app, "-Revision", sha })
                    build.ArgumentList.Add(arg);
                await MainUpdates.RunAsync(build, timeout.Token);
            }
            catch (Exception) when (!stop.IsCancellationRequested)
            {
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
        } while (await timer.WaitForNextTickAsync(stop));
    }
}
