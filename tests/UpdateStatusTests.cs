using System.ComponentModel;
using SkreetOs;

// UpdateStatus.cs: what Settings and the hub's page say about automatic updates. Runs in both suites.
static class UpdateStatusTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // Looks like what Git or a build could print. None of it may come through.
    internal const string Leak = "https://x-access-token:ghp_NotARealToken@github.com/a/b.git CS1002 C:\\Users\\someone";

    public static void Run(string temp)
    {
        // Every state and reason reads as words, and a failure always says why.
        var labels = Enum.GetValues<UpdateState>().Select(s => new UpdateStatus(s).Label).ToList();
        Check(labels.All(l => l.Length > 0) && labels.Distinct().Count() == labels.Count, "Each state has its own label");
        var reasons = Enum.GetValues<UpdateProblem>().Where(p => p is not (UpdateProblem.None or UpdateProblem.NoReport)).Select(p => new UpdateStatus(UpdateState.Failed, null, p).Detail).ToList();
        Check(reasons.Distinct().Count() == reasons.Count && reasons.All(r => r.Length is > 20 and < 200), "Each reason is short and its own");
        Check(new UpdateStatus(UpdateState.UpToDate).Detail == "" && new UpdateStatus(UpdateState.Unknown, null, UpdateProblem.NoReport).Detail.Contains("older"), "Details");

        // Only the kind of failure is kept.
        UpdateProblem Of(Exception ex, bool building) => UpdateStatus.ProblemOf(ex, building);
        var tool = new UpdateException(UpdateProblem.None, Leak);
        Check(Of(tool, false) == UpdateProblem.GitHub && Of(tool, true) == UpdateProblem.Build, "A tool that failed");
        Check(Of(new Win32Exception(2, Leak), false) == UpdateProblem.NoGit && Of(new Win32Exception(2, Leak), true) == UpdateProblem.Build, "A tool that's missing");
        Check(Of(new TaskCanceledException(Leak), true) == UpdateProblem.TimedOut && Of(new IOException(Leak), false) == UpdateProblem.Disk, "Time and disk");
        Check(Of(new UpdateException(UpdateProblem.Moved, Leak), false) == UpdateProblem.Moved, "A known reason");

        // A build that's ready beats what the last check said; what's still running makes it wait.
        var failed = new UpdateStatus(UpdateState.Failed, DateTime.UtcNow, UpdateProblem.GitHub);
        Check(failed.WithBuild(false, "busy") == failed, "No build: unchanged");
        Check(failed.WithBuild(true, null) is { State: UpdateState.Ready, Problem: UpdateProblem.None } r && r.CheckedUtc == failed.CheckedUtc, "Ready to restart");
        Check(failed.WithBuild(true, "busy").State == UpdateState.Waiting, "Waiting for idle");

        Check(new UpdateStatus(UpdateState.Ready).WithBuild(false, null).State == UpdateState.Unknown, "A build that was removed isn't ready");
        Check(Of(new FileNotFoundException(Leak), false) == UpdateProblem.Incompatible, "A checkout without a build script");

        // The hub's file, every state and reason there and back.
        var folder = Directory.CreateDirectory(Path.Combine(temp, "update-status")).FullName;
        var file = UpdateStatus.FileIn(folder);
        Check(UpdateStatus.Load(file) == null, "No file");
        var at = new DateTime(2026, 12, 23, 10, 11, 12, DateTimeKind.Utc);
        foreach (var state in Enum.GetValues<UpdateState>())
            foreach (var problem in Enum.GetValues<UpdateProblem>())
            {
                var s = new UpdateStatus(state, problem == UpdateProblem.None ? null : at, problem);
                s.Save(file);
                Check(UpdateStatus.Load(file) == s, "Round trip " + s);
            }
        Check(Directory.GetFiles(folder).Length == 1, "No half-written file stays");
        foreach (var bad in new[] { "", "{", "[]", "3", "null", "{}", "{\"state\":\"" + Leak.Replace("\\", "/") + "\",\"checkedUtc\":null,\"problem\":\"None\"}", "{\"state\":\"99\",\"checkedUtc\":null,\"problem\":\"None\"}",
            "{\"state\":\"Failed\",\"checkedUtc\":\"soon\",\"problem\":\"Build\"}", "{\"state\":\"Failed\",\"checkedUtc\":5,\"problem\":\"Build\"}", new string(' ', 5000) + "{\"state\":\"Off\",\"checkedUtc\":null,\"problem\":\"None\"}" })
        {
            File.WriteAllText(file, bad);
            Check(UpdateStatus.Load(file) == null, "Refused: " + bad.Trim());
        }
        new UpdateStatus(UpdateState.UpToDate).Save(Path.Combine(folder, "missing", "status.json"));   // must not throw

        // The reporter: when it last asked, and a failure that a busy hub doesn't hide.
        var seen = new List<UpdateStatus>();
        var report = new UpdateReporter(seen.Add, at);
        report.Busy();
        Check(seen[^1] == new UpdateStatus(UpdateState.Waiting, at), "The earlier check is remembered");
        report.Checking();
        report.Set(UpdateState.Failed, UpdateProblem.Build);
        Check(seen[^1].CheckedUtc > at && seen[^1].Problem == UpdateProblem.Build, "A failed check counts as a check");
        report.Busy();
        Check(seen.Count == 2, "Busy doesn't hide a failure");
        report.Set(UpdateState.UpToDate);
        report.Busy();
        Check(seen[^1].State == UpdateState.Waiting, "but does show after a success");

        var sha = "f64ecc3" + new string('0', 33);
        Check(MainUpdates.VersionText("1.0.0+" + sha) == "1.0.0 (f64ecc3)" && MainUpdates.VersionText("1.0.0") == "1.0.0" &&
              MainUpdates.VersionText("1.0.0+local") == "1.0.0" && MainUpdates.VersionText(null) == "unknown", "Version text");
    }
}
