using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SkreetOs
{
    // A saved copy of a task worktree's work, made before the worktree is removed (Git.RemoveWorktree), so removing
    // one never loses anything. One folder per archive under ~/.skreetos/archives/worktrees/<KEY>-<time>:
    //   info.json             what it was: repo, worktree, branch, base, the commit it was on, when
    //   status.txt            git status of the worktree at the time
    //   uncommitted.patch     staged and unstaged edits to tracked files (git apply --binary uncommitted.patch)
    //   staged.patch          what was staged, only when the files on disk differ from it (git apply --cached --binary)
    //   untracked/            new files git didn't know about yet (ignored files are not kept)
    //   commits/*.patch       commits not in the base branch (git am commits/*.patch)
    //   commits.bundle        the same commits, exactly (git fetch commits.bundle HEAD)
    //   files/                a plain copy, only when the folder was no longer a git worktree
    // An archive is written to <name>.partial and renamed when complete, so a finished name is always a whole archive.
    // WorktreeRestore.cs puts one back when its task is reopened.
    public static partial class WorktreeArchive
    {
        public static string Root { get => root ?? Path.Combine(AppConfig.Dir, "archives", "worktrees"); set => root = value; }   // --snapshot and tests use their own
        static string root;

        public const int DefaultRetentionDays = 30;
        const string Partial = ".partial";

        public sealed record Result(string Path, string Problem)
        {
            public bool Ok => Problem == null;
        }

        sealed class Info
        {
            public string Label { get; set; }
            public string Repo { get; set; }
            public string Worktree { get; set; }
            public string Branch { get; set; }
            public string Base { get; set; }
            public string Head { get; set; }
            public int UnmergedCommits { get; set; }
            public bool UncommittedChanges { get; set; }
            public string PatchHash { get; set; }          // SHA-256 of uncommitted.patch (archives from before restore lack it)
            public string StagedHash { get; set; }         // and of staged.patch; null = there is none
            public int UntrackedFiles { get; set; }
            public bool PlainCopy { get; set; }
            public DateTime ArchivedUtc { get; set; }
            public string BaseCommit { get; set; }         // where the work left Base (archives from before restore lack it)
            public DateTime? LastTriedUtc { get; set; }    // the last try to restore it
            public DateTime? RestoredUtc { get; set; }     // restored and verified
            public string RestoredTo { get; set; }
        }

        // Archives a worktree's uncommitted changes, new files and commits not in baseRef. Returns the archive folder,
        // or a Problem (and nothing left behind) if any part of it couldn't be saved: the caller must not delete then.
        public static Result Archive(string repo, string worktree, string branch, string baseRef, string label, DateTime? nowUtc = null)
        {
            var now = nowUtc ?? DateTime.UtcNow;
            string partial = null;
            try
            {
                var name = SafeName(label ?? (worktree != null ? Path.GetFileName(worktree.TrimEnd('\\', '/')) : null) ?? branch) + "-" + now.ToString("yyyyMMdd-HHmmss");
                var final = Path.Combine(Root, name);
                for (int n = 2; Directory.Exists(final) || Directory.Exists(final + Partial); n++) final = Path.Combine(Root, name + "-" + n);
                partial = final + Partial;
                Directory.CreateDirectory(partial);

                var info = new Info { Label = label, Repo = repo, Worktree = worktree, Branch = branch, Base = baseRef, ArchivedUtc = now };
                bool folder = Directory.Exists(worktree ?? "");
                bool isWorktree = folder && Git.RepoRoot(worktree) is string top && Git.IsSameOrUnder(top, worktree) && Git.IsSameOrUnder(worktree, top);
                string gitDir = null, tip = null;

                if (isWorktree)
                {
                    gitDir = worktree; tip = "HEAD";
                    var status = Must(Git.Run(worktree, "status", "--porcelain", "--untracked-files=all"), "git status");
                    File.WriteAllText(Path.Combine(partial, "status.txt"), status.Out);
                    if (Git.Run(worktree, "rev-parse", "--verify", "-q", "HEAD").Ok)
                    {
                        var patch = Path.Combine(partial, "uncommitted.patch");
                        Must(Git.Run(worktree, "diff", "--binary", "--no-ext-diff", "--no-textconv", "--no-color", "--submodule=short", "-U3",
                            "--src-prefix=a/", "--dst-prefix=b/", "--output=" + patch, "HEAD"), "git diff");
                        if (!File.Exists(patch)) throw new IOException("git diff didn't write " + patch);
                        if (new FileInfo(patch).Length == 0) File.Delete(patch); else { info.UncommittedChanges = true; info.PatchHash = FileHash(patch); }
                        // That patch is HEAD against the files on disk. A version that was staged and then edited again (or
                        // undone on disk) is only in the index, which goes with the worktree.
                        if (Git.Run(worktree, "diff", "--quiet").Code == 1 && Must(Git.Run(worktree, "ls-files", "-u"), "git ls-files").Out.Trim() == "")
                        {
                            var staged = Path.Combine(partial, "staged.patch");
                            Must(Git.Run(worktree, "diff", "--cached", "--binary", "--no-ext-diff", "--no-textconv", "--no-color", "--submodule=short", "-U3",
                                "--src-prefix=a/", "--dst-prefix=b/", "--output=" + staged, "HEAD"), "git diff --cached");
                            if (new FileInfo(staged).Length == 0) File.Delete(staged); else info.StagedHash = FileHash(staged);
                        }
                    }
                    var untracked = Must(Git.Run(worktree, "ls-files", "--others", "--exclude-standard", "-z"), "git ls-files");
                    foreach (var rel in untracked.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var from = Path.Combine(worktree, Platform.Native(rel));
                        // Git lists a repository inside the worktree as one folder ("nested/"). Skipping it would lose it.
                        if (Directory.Exists(from)) throw new IOException($"{rel.TrimEnd('/')} is a git repository of its own, which an archive can't hold. Move it out of the worktree first");
                        if (!File.Exists(from)) continue;   // gone since git listed it
                        var to = Path.Combine(partial, "untracked", Platform.Native(rel));
                        Directory.CreateDirectory(Path.GetDirectoryName(to));
                        File.Copy(from, to);
                        info.UntrackedFiles++;
                    }
                }
                else if (folder)
                {
                    // Files left where git has forgotten the worktree (a half-done removal): keep a plain copy.
                    CopyTree(worktree, Path.Combine(partial, "files"));
                    info.PlainCopy = true;
                }

                if (tip == null && branch != null && repo != null && Git.BranchExists(repo, branch)) { gitDir = repo; tip = "refs/heads/" + branch; }
                if (tip != null && Git.Run(gitDir, "rev-parse", "--verify", "-q", tip).Ok)
                {
                    info.Head = Git.Run(gitDir, "rev-parse", tip).Out.Trim();
                    var range = baseRef != null && Git.Run(gitDir, "rev-parse", "--verify", "-q", baseRef + "^{commit}").Ok ? baseRef + ".." + tip : tip;
                    var count = Must(Git.Run(gitDir, "rev-list", "--count", range), "git rev-list");
                    if (baseRef != null) info.BaseCommit = MergeBase(gitDir, baseRef, tip);
                    info.UnmergedCommits = int.TryParse(count.Out.Trim(), out var c) ? c : throw new IOException("git rev-list gave no count: " + count.Out);
                    if (info.UnmergedCommits > 0)
                    {
                        var commits = Path.Combine(partial, "commits");
                        Must(Git.Run(gitDir, TimeSpan.FromMinutes(5), "format-patch", "--binary", "-q", "-o", commits, range), "git format-patch");
                        var bundle = Path.Combine(partial, "commits.bundle");
                        Must(Git.Run(gitDir, TimeSpan.FromMinutes(5), "bundle", "create", "-q", bundle, range), "git bundle");
                        if (!File.Exists(bundle) || new FileInfo(bundle).Length == 0 || !Directory.EnumerateFiles(commits, "*.patch").Any())
                            throw new IOException("the commits weren't written to the archive");
                    }
                }

                File.WriteAllText(Path.Combine(partial, "info.json"), JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
                File.WriteAllText(Path.Combine(partial, "README.txt"),
                    "SkreetOs saved this before removing a task's git worktree.\r\n" +
                    $"Worktree: {worktree}\r\nBranch: {branch}\r\nRepository: {repo}\r\n\r\n" +
                    "To get the work back, in a checkout of that repository:\r\n" +
                    "  commits:      git am <this folder>\\commits\\*.patch   (or: git fetch <this folder>\\commits.bundle HEAD)\r\n" +
                    "  uncommitted:  git apply --binary <this folder>\\uncommitted.patch\r\n" +
                    "  staged:       git apply --cached --binary <this folder>\\staged.patch   (only there if what was staged differed from the files)\r\n" +
                    "  new files:    copy them from untracked\\ (or files\\ for a plain copy)\r\n");
                Directory.Move(partial, final);
                return new Result(final, null);
            }
            catch (Exception ex)
            {
                if (partial != null) DeleteTree(partial);
                return new Result(null, "Couldn't archive " + (worktree ?? branch) + ": " + ex.Message);
            }
        }

        // Deletes archives older than retentionDays (0 or less: keep them forever), and any unfinished .partial folder
        // over a day old. Only touches folders directly under Root that look like archives. Returns how many went.
        public static int Prune(int retentionDays, DateTime? nowUtc = null)
        {
            var now = nowUtc ?? DateTime.UtcNow;
            if (!Directory.Exists(Root)) return 0;
            int removed = 0;
            foreach (var dir in Directory.EnumerateDirectories(Root).ToList())
            {
                string claimed = null;
                try
                {
                    bool partial = dir.EndsWith(Partial, StringComparison.OrdinalIgnoreCase);
                    var infoFile = Path.Combine(dir, "info.json");
                    if (!partial && !File.Exists(infoFile)) continue;   // not ours
                    // Claimed from the age check to the deletion, so a restore can't start in between.
                    lock (restoring) if (!restoring.Add(Path.GetFullPath(dir))) continue;
                    claimed = Path.GetFullPath(dir);
                    var when = partial ? Directory.GetCreationTimeUtc(dir) : ArchivedUtc(infoFile) ?? Directory.GetCreationTimeUtc(dir);
                    if (!partial && ReadInfo(dir)?.LastTriedUtc is DateTime tried && tried > when) when = tried;
                    bool old = partial ? now - when > TimeSpan.FromDays(1) : retentionDays > 0 && now - when > TimeSpan.FromDays(retentionDays);
                    if (old && DeleteTree(dir)) removed++;
                }
                catch { }
                finally { if (claimed != null) lock (restoring) restoring.Remove(claimed); }
            }
            return removed;
        }

        // The archives, newest first.
        public static List<string> List() =>
            Directory.Exists(Root)
                ? Directory.EnumerateDirectories(Root).Where(d => File.Exists(Path.Combine(d, "info.json")))
                    .OrderByDescending(d => ArchivedUtc(Path.Combine(d, "info.json")) ?? DateTime.MinValue).ToList()
                : new List<string>();

        static DateTime? ArchivedUtc(string infoFile)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(infoFile));
                return doc.RootElement.TryGetProperty("ArchivedUtc", out var v) && v.TryGetDateTime(out var d) ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null;
            }
            catch { return null; }
        }

        static GitResult Must(GitResult r, string what) => r.Ok ? r : throw new IOException(what + " failed: " + r.Message);

        static void CopyTree(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var file in Directory.EnumerateFiles(from))
            {
                if (Path.GetFileName(file).Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;   // a dead worktree's pointer file
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
            }
            foreach (var dir in Directory.EnumerateDirectories(from))
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;   // don't follow junctions out of the folder
                CopyTree(dir, Path.Combine(to, Path.GetFileName(dir)));
            }
        }

        static bool DeleteTree(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return true;
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(dir, recursive: true);
                return true;
            }
            catch { return false; }
        }

        static string SafeName(string s)
        {
            var clean = new string((s ?? "worktree").Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-').ToArray()).Trim('-');
            return clean.Length == 0 ? "worktree" : clean.Length > 40 ? clean.Substring(0, 40) : clean;
        }
    }

    // Auto-clean: worktrees of finished (resolved or cancelled) tasks are archived and removed, and old archives are
    // pruned. A task is left alone for a grace period after it finished (so you can still review or merge it), while
    // anything is using its folder, and for a while after a removal failed (so a locked folder isn't archived again
    // every pass).
    public sealed class WorktreeJanitor
    {
        public static readonly TimeSpan Grace = TimeSpan.FromHours(1);
        public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(6);
        readonly Dictionary<long, DateTime> failedUntil = new();

        public sealed record Outcome(TaskItem Task, Git.RemoveResult Result);

        // Which of these tasks are due for cleaning now.
        public List<TaskItem> Due(IEnumerable<TaskItem> tasks, DateTime nowUtc, TimeSpan? grace = null)
        {
            lock (failedUntil)
                return tasks.Where(t => t.Worktree != null && t.IsClosed && !TaskWorktrees.IsMissing(t)   // gone already: stays on record, so a reopened task asks you first
                                     && (t.ClosedUtc ?? t.UpdatedUtc) <= nowUtc - (grace ?? Grace)
                                     && !(failedUntil.TryGetValue(t.Id, out var until) && until > nowUtc)).ToList();
        }

        // Archives and removes one task's worktree (blocking: call it off the UI thread). Its branch is deleted only if
        // already merged (Git.RemoveWorktree never force-deletes unmerged work). The caller clears the task's worktree
        // in the store when Result.Removed.
        public Outcome Clean(TaskItem t, DateTime nowUtc)
        {
            Git.RemoveResult r;
            try
            {
                var repo = Git.RepoRoot(t.ProjectFolder) ?? t.ProjectFolder;
                r = Git.RemoveWorktree(repo, t.Worktree, t.Branch, t.BaseBranch ?? t.BaseCommit, deleteBranch: true, label: t.Key);
            }
            catch (Exception ex) { r = new Git.RemoveResult(false, false, ex.Message); }
            lock (failedUntil) { if (r.Removed) failedUntil.Remove(t.Id); else failedUntil[t.Id] = nowUtc + RetryAfter; }
            return new Outcome(t, r);
        }

        // One whole pass, synchronously: clean every due task that inUse doesn't claim, record it in the store, then
        // prune archives. The app does the same in steps so the git work runs off the UI thread.
        public List<Outcome> RunOnce(SkreetStore store, Func<TaskItem, bool> inUse, int retentionDays, DateTime nowUtc, TimeSpan? grace = null)
        {
            var outcomes = Due(store.TasksWithWorktrees(), nowUtc, grace).Where(t => !inUse(t)).Select(t => Clean(t, nowUtc)).ToList();
            foreach (var o in outcomes.Where(o => o.Result.Removed)) store.ClearWorktree(o.Task.Id, o.Task.Worktree);
            WorktreeArchive.Prune(retentionDays, nowUtc);
            return outcomes;
        }
    }
}
