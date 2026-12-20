using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace SkreetOs
{
    // A task's changes for the phone: the Review page's files and diffs, read-only. The phone never sends a path. It
    // sends a file's Id from the list, which is looked up in a fresh list of that task's own worktree, so only a file
    // git says has changed there can be shown. Blocking: call it off the UI thread.
    public static class RemoteDiffs
    {
        public const int MaxFiles = 500, MaxLines = 3000, MaxLineLength = 1000, MaxText = 400_000;
        public const long MaxFileBytes = 4 * 1024 * 1024;   // a bigger file isn't diffed at all
        static readonly SemaphoreSlim reading = new(2, 2);   // however often phones ask, only this many at once
        static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(20);   // then the phone is told to try again, so waiting requests don't pile up

        // Null: the task has no worktree.
        public static RemoteChanges List(TaskItem task)
        {
            if (task?.Worktree == null) return null;
            RemoteChanges Result(IReadOnlyList<ChangedFile> files, string problem) => new(task.Branch, task.BaseBranch, files.Count,
                files.Sum(f => f.Added), files.Sum(f => f.Removed), files.Take(MaxFiles).Select(f => Describe(task.Worktree, f)).ToList(), problem);
            var found = Read(task, out var problem);
            return Result(found, problem);
        }

        // Null: no worktree, or no changed file with that Id in it.
        public static RemoteDiff Diff(TaskItem task, string fileId)
        {
            if (task?.Worktree == null || !IsId(fileId)) return null;
            var file = Read(task, out _).FirstOrDefault(f => Id(f) == fileId);
            if (file == null) return null;
            var about = Describe(task.Worktree, file);
            RemoteDiff Only(string note) => new(about, Array.Empty<DiffLine>(), false, note);

            var full = Git.SafePath(task.Worktree, file.Path);
            if (full == null) return Only("This is a link, or is reached through one, so its contents aren't shown.");
            if (Directory.Exists(full)) return Only("This is a folder with its own git repository.");
            if (about.Note == "large") return Only("This file is too large to show here. Review it on the PC.");
            if (about.Note == "binary") return Only("This is a binary file, so there's no text to compare.");
            if (file.Kind != "?" && (Size(full) > MaxFileBytes || BaseSize(task, file) > MaxFileBytes)) return Only("This file is too large to show here. Review it on the PC.");

            string diff;
            if (!reading.Wait(MaxWait)) return Only("SkreetOs is busy reading other changes. Try again in a moment.");
            try { diff = Git.Diff(task.Worktree, task.BaseCommit, file); }
            finally { reading.Release(); }
            if (diff != "" && !diff.StartsWith("diff ", StringComparison.Ordinal) && !diff.StartsWith("new file ", StringComparison.Ordinal))
                return Only("SkreetOs couldn't read this file's changes. Go back and try again.");

            // Git's headers are left out: the phone shows the file's name and what happened to it above the lines.
            var lines = new List<DiffLine>();
            int text = 0;
            bool more = false;
            foreach (var l in Git.DiffLines(diff.Replace("\r\n", "\n").TrimEnd('\n').Split('\n')))
            {
                if (l.Kind == "meta" && !l.Text.StartsWith('\\')) continue;
                if (lines.Count == MaxLines || text > MaxText) { more = true; break; }
                var line = l.Text.Length > MaxLineLength ? l with { Text = l.Text.Substring(0, MaxLineLength) + "…" } : l;
                text += line.Text.Length;
                lines.Add(line);
            }
            if (!lines.Any(l => l.Kind is "add" or "del"))
                return Only(file.Kind == "R" ? "Renamed, with no changes inside." : file.Kind == "M" ? "No text changed (only its type or permissions)." : "This file is empty.");
            return new RemoteDiff(about, lines, more, null);
        }

        static List<ChangedFile> Read(TaskItem task, out string problem)
        {
            problem = null;
            // Without its .git file, git would look for a repository in the folders above instead.
            if (!Directory.Exists(task.Worktree)) problem = "The task's worktree folder is gone.";
            else if (task.BaseCommit == null || !Path.Exists(Path.Combine(task.Worktree, ".git"))) problem = "The task's folder isn't a git worktree any more.";
            // Swapped for a link, it could show another folder's private files.
            else if (new DirectoryInfo(task.Worktree).LinkTarget != null) problem = "The task's worktree folder is a link to another folder, so its changes aren't shown.";
            if (problem != null) return new();
            if (!reading.Wait(MaxWait)) { problem = "SkreetOs is busy reading other changes. Try again in a moment."; return new(); }
            try
            {
                // A file in a merge conflict is listed twice: the last one has its counts.
                return Git.Changes(task.Worktree, task.BaseCommit, renames: true, strict: true).GroupBy(f => f.Path).Select(g => g.Last()).ToList();
            }
            catch (InvalidOperationException)
            {
                problem = "SkreetOs couldn't read this worktree's changes. Check it on the PC.";
                return new();
            }
            finally { reading.Release(); }
        }

        static string Id(ChangedFile f) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(f.Path)), 0, 8).ToLowerInvariant();
        public static bool IsId(string s) => s?.Length == 16 && s.All(char.IsAsciiHexDigitLower);

        // Git.Changes doesn't read a big new file, and calls it binary.
        static RemoteChange Describe(string worktree, ChangedFile f) => new(Id(f), f.Path, f.OldPath,
            f.Kind switch { "A" or "?" => "added", "D" => "deleted", "R" => "renamed", _ => "modified" }, f.Added, f.Removed,
            !f.Binary ? null : f.Kind == "?" && Size(Git.SafePath(worktree, f.Path)) > Git.MaxPreviewBytes ? "large" : "binary");

        static long Size(string file)
        {
            try { return file != null && new FileInfo(file) is { Exists: true } i ? i.Length : 0; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
        }

        static long BaseSize(TaskItem task, ChangedFile f) =>
            f.Kind != "A" && long.TryParse(Git.Run(task.Worktree, "cat-file", "-s", task.BaseCommit + ":" + (f.OldPath ?? f.Path)).Out, out var n) ? n : 0;
    }
}
