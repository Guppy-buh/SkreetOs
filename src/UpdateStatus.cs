#nullable enable
using System;
using System.ComponentModel;
using System.IO;
using System.Text.Json;

namespace SkreetOs;

// Off: this copy doesn't update itself. Unknown: nothing has been checked since it started.
// Ready: built, a restart applies it. Waiting: something is still running, so the check or the switch waits.
internal enum UpdateState { Unknown, Off, UpToDate, Building, Ready, Waiting, Failed }

// Why an update failed. Only these names are kept or sent, never a tool's own output: that may hold paths, addresses or keys.
internal enum UpdateProblem { None, NoGit, GitHub, Moved, Disk, Build, TimedOut, DidNotStart, Incompatible, NoReport }

// An update step that failed for a reason worth telling apart.
internal sealed class UpdateException(UpdateProblem problem, string message) : IOException(message)
{
    public UpdateProblem Problem { get; } = problem;
}

// How the automatic updates are doing, for Settings on Windows and the hub's web page.
internal sealed record UpdateStatus(UpdateState State, DateTime? CheckedUtc = null, UpdateProblem Problem = UpdateProblem.None)
{
    const int MaxFile = 4096;

    public string Label => State switch
    {
        UpdateState.Off => "Automatic updates are off",
        UpdateState.UpToDate => "Up to date",
        UpdateState.Building => "Building an update",
        UpdateState.Ready => "Ready to restart",
        UpdateState.Waiting => "Waiting for idle",
        UpdateState.Failed => "Update failed",
        _ => Problem == UpdateProblem.NoReport ? "Update status unknown" : "Not checked yet"
    };

    // One or two sentences for the person, or "".
    public string Detail => State switch
    {
        UpdateState.Failed => Reason + (Problem is UpdateProblem.DidNotStart or UpdateProblem.Incompatible
            ? " SkreetOs tries again when there's a newer version." : " SkreetOs tries again in about five minutes."),
        UpdateState.Waiting => "Something is still running. SkreetOs checks for updates and installs them once it's idle.",
        UpdateState.Ready => "A new version is built. Restart SkreetOs to start using it.",
        UpdateState.Unknown when Problem == UpdateProblem.NoReport =>
            "The installed updater is older than this version and doesn't report how it's doing. Rebuild it and restart the service (docs/UPDATES.md).",
        _ => ""
    };

    string Reason => Problem switch
    {
        UpdateProblem.NoGit => "Git isn't installed, or SkreetOs can't find it.",
        UpdateProblem.GitHub => "SkreetOs couldn't read its code from GitHub. Check the internet connection and the GitHub access token.",
        UpdateProblem.Moved => "The code on GitHub changed during the download.",
        UpdateProblem.Disk => "The update's files couldn't be written. Check the free disk space.",
        UpdateProblem.Build => "The new version didn't build. Check that the .NET 10 SDK is installed.",
        UpdateProblem.TimedOut => "It took too long and was stopped.",
        UpdateProblem.DidNotStart => "The new version didn't start properly, so the previous one is running again.",
        UpdateProblem.Incompatible => "The version on GitHub can't be installed automatically.",
        _ => "Something went wrong."
    };

    public static UpdateProblem ProblemOf(Exception ex, bool building) => ex switch
    {
        UpdateException u => u.Problem == UpdateProblem.None ? building ? UpdateProblem.Build : UpdateProblem.GitHub : u.Problem,
        OperationCanceledException => UpdateProblem.TimedOut,
        Win32Exception => building ? UpdateProblem.Build : UpdateProblem.NoGit,
        FileNotFoundException or DirectoryNotFoundException => building ? UpdateProblem.Build : UpdateProblem.Incompatible,
        IOException or UnauthorizedAccessException => UpdateProblem.Disk,
        _ => building ? UpdateProblem.Build : UpdateProblem.GitHub
    };

    // Windows: a finished build only waits for you. blocker: why it can't restart now, or null.
    public UpdateStatus WithBuild(bool ready, string? blocker) =>
        ready ? this with { State = blocker == null ? UpdateState.Ready : UpdateState.Waiting, Problem = UpdateProblem.None }
        : State == UpdateState.Ready ? this with { State = UpdateState.Unknown } : this;   // the build was removed again

    // ---------------- the hub's file: its supervisor writes it, the hub it runs reads it ----------------
    public static string FileIn(string releases) => Path.Combine(releases, "status.json");

    // Never throws: an update must not fail because its status couldn't be written.
    public void Save(string file)
    {
        try
        {
            File.WriteAllText(file + ".new", JsonSerializer.Serialize(new { state = State.ToString(), checkedUtc = CheckedUtc, problem = Problem.ToString() }));
            File.Move(file + ".new", file, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine("Could not write the update status."); }
    }

    // null: there's none, or it can't be read. Only known names and a date are taken from it.
    public static UpdateStatus? Load(string file)
    {
        try
        {
            if (!File.Exists(file) || new FileInfo(file).Length > MaxFile) return null;
            using var json = JsonDocument.Parse(File.ReadAllText(file));
            var r = json.RootElement;
            if (!Enum.TryParse(r.GetProperty("state").GetString(), out UpdateState state) || !Enum.IsDefined(state) ||
                !Enum.TryParse(r.GetProperty("problem").GetString(), out UpdateProblem problem) || !Enum.IsDefined(problem)) return null;
            var at = r.GetProperty("checkedUtc");
            return new(state, at.ValueKind == JsonValueKind.Null ? null : at.GetDateTime().ToUniversalTime(), problem);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or
                                   System.Collections.Generic.KeyNotFoundException or FormatException) { return null; }
    }
}

// Follows one updater: remembers when it last asked GitHub while its state changes.
internal sealed class UpdateReporter(Action<UpdateStatus> to, DateTime? checkedUtc = null)
{
    UpdateState last;

    public void Checking() => checkedUtc = DateTime.UtcNow;
    public void Set(UpdateState state, UpdateProblem problem = UpdateProblem.None) => to(new(last = state, checkedUtc, problem));
    // Too busy to check. A failure stays on show until something newer is known.
    public void Busy() { if (last != UpdateState.Failed) Set(UpdateState.Waiting); }
}
