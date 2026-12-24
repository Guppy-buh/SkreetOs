using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace SkreetOs
{
    public sealed record GitResult(int Code, string Out, string Err)
    {
        public bool Ok => Code == 0;
        public string Message => (Err ?? "").Trim() is var e && e != "" ? e : (Out ?? "").Trim();
    }

    // One changed file in a worktree, against the commit it branched from. Kind: M modified, A added, D deleted,
    // ? new and not yet added to git, R renamed from OldPath (only when renames are asked for).
    public sealed record ChangedFile(string Path, string Kind, int Added, int Removed, bool Binary, string OldPath = null);

    // One line of a diff, for the Review page's diff list. Kind: add · del · hunk · meta · ctx.
    public sealed record DiffLine(string Text, string Kind);

    // Git for the Review page and task worktrees (after Kairos IDE): a task can work in its own worktree on its own
    // branch, so agents never touch your checkout; you review the diff and merge it, or throw it away.
    // Runs git directly (no shell) with arguments as a list. Blocking: call it off the UI thread.
    public static class Git
    {
        static string exe;
        public static string Exe => exe ??= FindExe();

        static string FindExe()
        {
            if (!OperatingSystem.IsWindows()) return CliLauncher.Find("git");
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try { var p = System.IO.Path.Combine(dir.Trim().Trim('"'), "git.exe"); if (File.Exists(p)) return p; } catch { }
            }
            var pf = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe");
            return File.Exists(pf) ? pf : null;
        }

        public static bool Available => Exe != null;

        // Where task worktrees live: ~/.skreetos/worktrees/<repo>-<hash>/<KEY>.
        public static string WorktreeRoot { get => worktreeRoot ?? System.IO.Path.Combine(AppConfig.Dir, "worktrees"); set => worktreeRoot = value; }   // --snapshot and tests use their own
        static string worktreeRoot;

        public static GitResult Run(string dir, params string[] args) => Run(dir, TimeSpan.FromSeconds(60), args);

        public static GitResult Run(string dir, TimeSpan timeout, params string[] args)
        {
            if (Exe == null) return new GitResult(-1, "", "Git isn't installed (git was not found on PATH).");
            var psi = new ProcessStartInfo(Exe)
            {
                WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            psi.Environment["GIT_TERMINAL_PROMPT"] = "0";   // never wait for a password prompt nobody can see
            psi.Environment["GIT_EDITOR"] = "true";
            psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";   // git status never takes the index lock from an agent working there
            foreach (var a in new[] { "-c", "core.quotepath=off", "-c", "color.ui=false" }.Concat(args)) psi.ArgumentList.Add(a);
            try
            {
                using var p = Process.Start(psi);
                p.StandardInput.Close();
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit((int)timeout.TotalMilliseconds))
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                    return new GitResult(-1, "", "git " + string.Join(" ", args.Take(2)) + " took too long and was stopped.");
                }
                p.WaitForExit();
                return new GitResult(p.ExitCode, outTask.Result, errTask.Result);
            }
            catch (Exception ex) { return new GitResult(-1, "", ex.Message); }
        }

        static string Line(GitResult r) => r.Ok ? (r.Out ?? "").Trim() : null;

        static string Norm(string path) => string.IsNullOrEmpty(path) ? null : Platform.TrimEnd(System.IO.Path.GetFullPath(Platform.Native(path)));

        // The repository a folder belongs to, or null.
        public static string RepoRoot(string folder) =>
            Directory.Exists(folder ?? "") && Line(Run(folder, "rev-parse", "--show-toplevel")) is string top && top != "" ? Norm(top) : null;

        // Whether the folder is part of the last commit, so a new worktree would have it. null: git couldn't say.
        public static bool? InLastCommit(string folder) => Run(folder, "ls-tree", "-d", "HEAD", "./") is { Ok: true } ? Run(folder, "rev-parse", "--verify", "--quiet", "HEAD:./").Code switch { 0 => true, 1 => false, _ => null } : null;

        public static string CurrentBranch(string repo) => Line(Run(repo, "symbolic-ref", "--short", "-q", "HEAD")) is string b && b != "" ? b : null;
        public static string Head(string repo) => Line(Run(repo, "rev-parse", "HEAD"));
        public static bool BranchExists(string repo, string branch) => Run(repo, "show-ref", "--verify", "--quiet", "refs/heads/" + branch).Ok;

        // Whether a remote has the branch, as of the last fetch: pushed from another computer, perhaps for a task with the same key.
        // A remote's name may hold slashes too, so only the end is compared; case is ignored, as Windows folders do.
        public static bool RemoteBranchExists(string repo, string branch)
        {
            var refs = Run(repo, "for-each-ref", "--format=%(refname)", "refs/remotes");
            if (!refs.Ok) throw new InvalidOperationException("git couldn't list the remote branches: " + refs.Message);
            return Lines(refs).Any(r => r.EndsWith("/" + branch, StringComparison.OrdinalIgnoreCase));
        }

        public static string BranchFor(string key) => "skreetos/" + key;

        static string Hash(string s)
        {
            var bytes = SHA1.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? s.ToLowerInvariant() : s));
            return Convert.ToHexString(bytes, 0, 4).ToLowerInvariant();
        }

        static string SafeName(string s)
        {
            var clean = new string((s ?? "repo").Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-').ToArray()).Trim('-');
            return clean.Length == 0 ? "repo" : clean.Length > 40 ? clean.Substring(0, 40) : clean;
        }

        public static string WorktreePath(string repo, string name) =>
            System.IO.Path.Combine(WorktreeRoot, SafeName(System.IO.Path.GetFileName(repo)) + "-" + Hash(repo), name);

        // Makes a worktree for a task on a new branch from the repository's current commit. Your uncommitted changes
        // stay in your checkout; the worktree starts from the last commit.
        public static (string Path, string Branch, string BaseBranch, string BaseCommit) CreateWorktree(string repo, string key)
        {
            var head = Head(repo) ?? throw new InvalidOperationException("This repository has no commits yet, so there's nothing to branch from.");
            var baseBranch = CurrentBranch(repo);
            var branch = BranchFor(key);
            for (int n = 2; BranchExists(repo, branch) || RemoteBranchExists(repo, branch); n++) branch = BranchFor(key) + "-" + n;
            var path = WorktreePath(repo, branch.Substring("skreetos/".Length));
            if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
                throw new InvalidOperationException("The worktree folder already exists: " + path);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            var r = Run(repo, TimeSpan.FromMinutes(5), "worktree", "add", "-b", branch, path, head);
            if (!r.Ok) throw new InvalidOperationException("git worktree add failed: " + r.Message);
            return (Norm(path), branch, baseBranch, head);
        }

        // git diff otherwise rewrites the index of touched files, and an agent's git add or commit at that moment fails. Files
        // only touched are then in --name-status, but not in --numstat, which decides what Changes lists.
        static readonly string[] NoIndexWrite = { "-c", "diff.autoRefreshIndex=false" };

        // What changed in a worktree since baseCommit: commits made there, uncommitted edits and new files.
        // renames: a renamed file is one entry (R), not a deleted and an added one. Git only sees a rename once the new
        // file is added or committed. strict: throws when git fails, instead of leaving out what it couldn't read.
        public static List<ChangedFile> Changes(string worktree, string baseCommit, bool renames = false, bool strict = false)
        {
            // -z: names as they are, each ended by a NUL.
            string[] Read(params string[] args)
            {
                var r = Run(worktree, NoIndexWrite.Concat(args).ToArray());
                if (strict && !r.Ok) throw new InvalidOperationException("git " + args[0] + " failed: " + r.Message);
                return r.Ok ? r.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
            }
            var list = new List<ChangedFile>();
            var kinds = new Dictionary<string, string>();
            var find = renames ? "-M" : "--no-renames";
            var names = Read("diff", "--name-status", "-z", find, baseCommit);   // kind, path (renamed: kind, old path, path)
            for (int i = 0; i + 1 < names.Length; i += 2)
            {
                var kind = names[i].Substring(0, 1);
                if (kind == "R") i++;
                kinds[names[i + 1]] = kind;
            }
            var counts = Read("diff", "--numstat", "-z", find, baseCommit);   // "1<tab>2<tab>path" (renamed: "1<tab>2<tab>", old path, path)
            for (int i = 0; i < counts.Length; i++)
            {
                var parts = counts[i].Split('\t', 3);
                if (parts.Length < 3) continue;
                bool binary = parts[0] == "-";
                int.TryParse(parts[0], out var add); int.TryParse(parts[1], out var del);
                string path = parts[2], old = null;
                if (path == "") { old = counts[i + 1]; path = counts[i + 2]; i += 2; }
                list.Add(new ChangedFile(path, kinds.TryGetValue(path, out var k) ? k : "M", add, del, binary, old));
            }
            foreach (var path in Read("ls-files", "-z", "--others", "--exclude-standard"))
            {
                var (lines, binary) = CountLines(SafePath(worktree, path));
                list.Add(new ChangedFile(path, "?", lines, 0, binary));
            }
            return list.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // The full path of a file in a worktree, or null when it's outside, is a link, or is reached through one (a
        // symlink or junction an agent made could point at any file on this PC).
        public static string SafePath(string worktree, string path)
        {
            try
            {
                var root = Norm(worktree);
                var full = Platform.TrimEnd(System.IO.Path.GetFullPath(System.IO.Path.Combine(root, Platform.Native(path))));
                if (!IsSameOrUnder(full, root) || full.Length <= root.Length) return null;
                for (var at = full; at.Length > root.Length; at = System.IO.Path.GetDirectoryName(at))
                    if ((Directory.Exists(at) ? new DirectoryInfo(at) : (FileSystemInfo)new FileInfo(at)) is { Exists: true, LinkTarget: not null }) return null;
                return full;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException) { return null; }
        }

        static IEnumerable<string> Lines(GitResult r) =>
            r.Ok ? r.Out.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0) : Enumerable.Empty<string>();

        public const int MaxPreviewBytes = 512 * 1024;

        static (int Lines, bool Binary) CountLines(string file)
        {
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.Length > MaxPreviewBytes) return (0, info.Exists);
                var bytes = File.ReadAllBytes(file);
                if (bytes.Take(8000).Contains((byte)0)) return (0, true);
                var text = Encoding.UTF8.GetString(bytes);
                return (text.Length == 0 ? 0 : text.Count(c => c == '\n') + (text.EndsWith('\n') ? 0 : 1), false);
            }
            catch { return (0, false); }
        }

        // A unified diff of one file against baseCommit. New untracked files are shown as all added.
        public static string Diff(string worktree, string baseCommit, ChangedFile f)
        {
            if (f.Kind == "?")
            {
                var full = SafePath(worktree, f.Path);
                if (full == null) return "A link to another file or folder: its contents aren't shown.";
                if (f.Binary) return "Binary file (new)";
                try
                {
                    var info = new FileInfo(full);
                    if (info.Length > MaxPreviewBytes) return $"New file, {info.Length / 1024} KB: too large to show.";
                    var lines = File.ReadAllText(full).Replace("\r\n", "\n").Split('\n');
                    if (lines.Length > 0 && lines[^1] == "") lines = lines[..^1];
                    return $"new file {f.Path}\n@@ -0,0 +1,{lines.Length} @@\n" + string.Join("\n", lines.Select(l => "+" + l));
                }
                catch (Exception ex) { return "Couldn't read the file: " + ex.Message; }
            }
            // Literal names: "[id].ts" is a file, not a pattern. And git's own diff, not a tool from someone's settings.
            var args = new List<string>(NoIndexWrite) { "--literal-pathspecs", "diff", "--no-ext-diff", "--no-textconv", f.OldPath != null ? "-M" : "--no-renames", "-U3", baseCommit, "--" };
            if (f.OldPath != null) args.Add(f.OldPath);
            args.Add(f.Path);
            var r = Run(worktree, args.ToArray());
            return r.Ok ? r.Out : "git diff failed: " + r.Message;
        }

        // Says what each line of a diff is. Everything from "diff" up to the first @@ is git's header.
        public static IEnumerable<DiffLine> DiffLines(IEnumerable<string> lines)
        {
            bool inHeader = true;
            foreach (var l in lines)
            {
                if (l.StartsWith("@@", StringComparison.Ordinal)) { inHeader = false; yield return new DiffLine(l, "hunk"); continue; }
                if (l.StartsWith("diff ", StringComparison.Ordinal)) inHeader = true;
                yield return new DiffLine(l, inHeader || l.StartsWith('\\') ? "meta" : l.StartsWith('+') ? "add" : l.StartsWith('-') ? "del" : "ctx");
            }
        }

        // Where line of the new file is in its diff: that row, the next one the diff shows, or its last. -1 when it shows none.
        public static int DiffRow(IReadOnlyList<DiffLine> rows, int line)
        {
            int at = 0, last = -1;
            bool counting = false;
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i].Kind == "hunk")
                {
                    var m = System.Text.RegularExpressions.Regex.Match(rows[i].Text, @"^@@ -\S+ \+(\d+)");
                    counting = m.Success && int.TryParse(m.Groups[1].Value, out at) && at > 0;   // +0,0: the file is gone
                }
                else if (counting && rows[i].Kind is "add" or "ctx")
                {
                    last = i;
                    if (at++ >= line) return i;
                }
            }
            return last;
        }

        // Commits everything in a worktree (new files too). Returns null when done or there was nothing to commit.
        public static string CommitAll(string worktree, string message)
        {
            var add = Run(worktree, "add", "-A");
            if (!add.Ok) return "git add failed: " + add.Message;
            if (Run(worktree, "diff", "--cached", "--quiet").Ok) return null;   // nothing staged
            var commit = Run(worktree, "commit", "-m", message);
            return commit.Ok ? null : "git commit failed: " + commit.Message;
        }

        // True when path is folder itself or anywhere inside it (normalised, trailing separators ignored; on Windows
        // also case-insensitive and / or \). C:\wt\GIT-1 is not inside C:\wt\GIT-10.
        public static bool IsSameOrUnder(string path, string folder)
        {
            string p, f;
            try { p = Norm(path); f = Norm(folder); } catch { return false; }
            if (p == null || f == null) return false;
            return p.Equals(f, Platform.PathComparison) || p.StartsWith(f.EndsWith(System.IO.Path.DirectorySeparatorChar) ? f : f + System.IO.Path.DirectorySeparatorChar, Platform.PathComparison);
        }

        // True when every commit on branch is already in into (so deleting branch loses nothing).
        public static bool IsMergedInto(string repo, string branch, string into) =>
            !string.IsNullOrEmpty(into) && Run(repo, "merge-base", "--is-ancestor", "refs/heads/" + branch, into).Ok;

        // Tracked files with uncommitted (staged or unstaged) changes in a checkout. Untracked files don't count:
        // git merge refuses by itself to overwrite them. Null when clean, else a short description.
        public static string UncommittedChanges(string repo)
        {
            var r = Run(repo, "status", "--porcelain", "--untracked-files=no");
            if (!r.Ok) return "git status failed: " + r.Message;
            var files = Lines(r).Select(l => l.Length > 3 ? l.Substring(3) : l).ToList();
            if (files.Count == 0) return null;
            return string.Join(", ", files.Take(5)) + (files.Count > 5 ? $" and {files.Count - 5} more" : "");
        }

        // Merges a task's branch into baseBranch in your checkout. Your checkout must be on baseBranch, with no
        // uncommitted changes; a conflict is undone (git merge --abort) so nothing is left half-merged. Returns null on
        // success, else what went wrong.
        public static string Merge(string repo, string branch, string baseBranch, string message)
        {
            if (baseBranch == null) return "The task started from a detached HEAD, so there's no branch to merge into. Merge " + branch + " yourself.";
            var current = CurrentBranch(repo);
            if (current != baseBranch) return $"Your checkout is on {current ?? "a detached HEAD"}, not {baseBranch}. Switch it to {baseBranch} first.";
            if (UncommittedChanges(repo) is string dirty)
                return $"Your checkout ({repo}) has uncommitted changes: {dirty}. Commit or stash them, then merge again.";
            var r = Run(repo, TimeSpan.FromMinutes(5), "merge", "--no-ff", "-m", message, branch);
            if (r.Ok) return IsMergedInto(repo, branch, baseBranch) ? null : $"git merge finished, but {branch} still isn't part of {baseBranch}.";
            Run(repo, "merge", "--abort");
            return "The merge stopped and was undone: " + r.Message;
        }

        // What merging a task did. Merged: its work is now in the base branch. Removed: the worktree is gone and git
        // no longer lists it. Problem: what went wrong, or null.
        public sealed record MergeResult(bool Merged, bool Removed, string Problem);

        // Review page Merge: checks the worktree is still on the task's branch and your checkout is on baseBranch and
        // clean, commits everything in the worktree, merges, then removes the worktree and (only if the merge really
        // contains it) the branch. Nothing is committed or merged unless all the checks pass first.
        public static MergeResult MergeTask(string repo, string worktree, string branch, string baseBranch, string commitMessage, string mergeMessage, string label = null)
        {
            if (baseBranch == null) return new(false, false, "The task started from a detached HEAD, so there's no branch to merge into. Merge " + branch + " yourself.");
            if (!Directory.Exists(worktree ?? "")) return new(false, false, "The task's worktree folder is missing: " + worktree);
            var onBranch = CurrentBranch(worktree);
            if (onBranch != branch)
                return new(false, false, $"The worktree is on {(onBranch == null ? "a detached HEAD" : "branch " + onBranch)}, not the task's branch {branch}, " +
                    $"so merging {branch} wouldn't include its work. Nothing was merged. Switch the worktree back to {branch} (or merge {onBranch ?? "it"} yourself), then merge again.");
            var current = CurrentBranch(repo);
            if (current != baseBranch) return new(false, false, $"Your checkout is on {current ?? "a detached HEAD"}, not {baseBranch}. Switch it to {baseBranch} first.");
            if (UncommittedChanges(repo) is string dirty)
                return new(false, false, $"Your checkout ({repo}) has uncommitted changes: {dirty}. Commit or stash them, then merge again.");

            var problem = CommitAll(worktree, commitMessage) ?? Merge(repo, branch, baseBranch, mergeMessage);
            if (problem != null) return new(false, false, problem);

            var removed = RemoveWorktree(repo, worktree, branch, baseBranch, deleteBranch: true, label: label);
            return new(true, removed.Removed, removed.Problem);
        }

        // What removing a worktree did. Removed: the folder is gone and git no longer lists it. BranchDeleted: the
        // task's branch was deleted. Problem: what went wrong or was kept back, or null.
        // Archive: where its work was saved first (WorktreeArchive), or null when there was nothing left to save.
        public sealed record RemoveResult(bool Removed, bool BranchDeleted, string Problem, string Archive = null);

        // Removes a task's worktree folder and, if asked, its branch. First its uncommitted changes, new files and
        // commits not in mergedInto are archived (WorktreeArchive); if that fails, nothing at all is removed. The
        // branch is only deleted when the worktree is fully gone and every commit on it is already in mergedInto (the
        // base branch); otherwise it's kept and the result says so. A removal that fails halfway (on Windows, a
        // program open in the folder) is pruned from git where possible and reported, never treated as success.
        public static RemoveResult RemoveWorktree(string repo, string path, string branch, string mergedInto, bool deleteBranch, string label = null)
        {
            string archive = null;
            if (Directory.Exists(path ?? "") || (branch != null && BranchExists(repo, branch)))
            {
                var saved = WorktreeArchive.Archive(repo, path, branch, mergedInto, label);
                if (!saved.Ok) return new RemoveResult(false, false, saved.Problem + ". Nothing was removed, so no work is lost.");
                archive = saved.Path;
            }
            var result = RemoveWorktreeNow(repo, path, branch, mergedInto, deleteBranch);
            return result with { Archive = archive };
        }

        // Without archiving first: only for RemoveWorktree, and for a half-made restore (WorktreeRestore.cs).
        internal static RemoveResult RemoveWorktreeNow(string repo, string path, string branch, string mergedInto, bool deleteBranch)
        {
            string problem = null;
            if (Directory.Exists(path ?? ""))
            {
                var r = Run(repo, TimeSpan.FromMinutes(2), "worktree", "remove", "--force", path);
                if (!r.Ok) problem = "git worktree remove failed: " + r.Message;
            }
            Run(repo, "worktree", "prune");   // forgets a worktree whose folder (or its .git file) is gone, e.g. after a half-done remove
            bool registered = path != null && IsRegisteredWorktree(repo, path);
            // Git has forgotten it but files are left (a half-done remove): they're no longer a worktree, so finish
            // deleting them, but only inside SkreetOs's own worktree folder.
            if (!registered && Directory.Exists(path ?? "") && IsSameOrUnder(path, WorktreeRoot) && !IsSameOrUnder(WorktreeRoot, path))
            {
                try
                {
                    foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                    Directory.Delete(path, recursive: true);
                }
                catch (Exception ex) { problem ??= "Couldn't delete the leftover folder: " + ex.Message; }
            }
            bool folderLeft = Directory.Exists(path ?? "");
            bool removed = !folderLeft && !registered;
            if (!removed)
            {
                var what = registered ? $"The worktree {path} is still registered with git" : $"Some files were left in {path}";
                problem = what + ". Close any terminal, editor or program using that folder (or a folder inside it) and try again." +
                    (problem != null ? " (" + problem + ")" : "");
            }
            else problem = null;   // git complained, but the folder is gone and git has forgotten it: done

            bool branchDeleted = false;
            if (deleteBranch && branch != null && BranchExists(repo, branch))
            {
                if (!removed) problem += $" The branch {branch} was kept.";
                else if (!IsMergedInto(repo, branch, mergedInto))
                    problem = Join(problem, $"The branch {branch} has commits that aren't in {mergedInto ?? "the base branch"}, so it was kept. Delete it yourself with: git branch -D {branch}");
                else
                {
                    var d = Run(repo, "branch", "-D", branch);   // safe: checked above that it's contained in mergedInto
                    if (d.Ok) branchDeleted = true;
                    else problem = Join(problem, "git branch -D failed: " + d.Message);
                }
            }
            return new RemoveResult(removed, branchDeleted, problem);
        }

        static string Join(string a, string b) => a == null ? b : a + " " + b;

        // Whether some checkout of repo (the main one or a worktree) is on branch.
        public static bool IsCheckedOut(string repo, string branch) =>
            Lines(Run(repo, "worktree", "list", "--porcelain")).Any(l => l == "branch refs/heads/" + branch);

        // Whether git still lists path as one of repo's worktrees.
        public static bool IsRegisteredWorktree(string repo, string path)
        {
            var target = Norm(path);
            return Lines(Run(repo, "worktree", "list", "--porcelain"))
                .Where(l => l.StartsWith("worktree "))
                .Any(l => string.Equals(Norm(l.Substring("worktree ".Length)), target, Platform.PathComparison));
        }
    }
}
