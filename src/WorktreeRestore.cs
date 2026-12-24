using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SkreetOs
{
    // The way back from WorktreeArchive.Archive: gives a reopened task its worktree again, with its commits, uncommitted
    // edits and new files. It only ever makes new things: a folder that didn't exist, and a branch that didn't exist (or
    // the task's own branch, if it's still exactly where it was archived). If any step or check fails, what it made is
    // taken away again, and the archive stays as it was. A verified restore marks the archive as restored (so it isn't
    // offered twice) and leaves it for the usual retention to delete.
    public static partial class WorktreeArchive
    {
        // What an archive holds, for the offer.
        public sealed record Summary(string Path, string Key, string Repo, int Commits, bool Edits, int NewFiles, bool PlainCopy, DateTime ArchivedUtc)
        {
            public bool HasWork => Commits > 0 || Edits || NewFiles > 0 || PlainCopy;

            // "2 commits, uncommitted edits and 1 new file"
            public string Contents
            {
                get
                {
                    var parts = new List<string>();
                    if (Commits > 0) parts.Add(Commits == 1 ? "1 commit" : Commits + " commits");
                    if (Edits) parts.Add("uncommitted edits");
                    if (NewFiles > 0) parts.Add(NewFiles == 1 ? "1 new file" : NewFiles + " new files");
                    if (PlainCopy) parts.Add("a copy of its files");
                    return parts.Count < 2 ? parts.FirstOrDefault() ?? "nothing" : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];
                }
            }
        }

        // Problem: why nothing was restored (then the rest is null), or null.
        public sealed record RestoreResult(string Worktree, string Branch, string BaseBranch, string BaseCommit, string Problem)
        {
            public bool Ok => Problem == null;
        }

        // The archive to offer when task key is reopened: its newest, if that holds work that hasn't been restored yet.
        // Older ones aren't offered: their work was merged, restored or superseded since.
        public static Summary Find(string key, string projectFolder)
        {
            if (string.IsNullOrEmpty(key) || projectFolder == null) return null;
            var mine = List().Select(dir => (Dir: dir, Info: ReadInfo(dir)))
                .Where(a => a.Info != null && string.Equals(a.Info.Label, key, StringComparison.OrdinalIgnoreCase) && Git.IsSameOrUnder(projectFolder, a.Info.Repo)).ToList();
            if (mine.Count == 0) return null;
            var pick = mine[0];
            // A plain copy is what a half-done removal left behind. The full archive made before that removal has it all.
            if (pick.Info.PlainCopy && mine.Skip(1).FirstOrDefault(a => !a.Info.PlainCopy && SamePath(a.Info.Worktree, pick.Info.Worktree)
                                                                     && a.Info.Head != null && a.Info.Head == pick.Info.Head) is { Dir: not null } full) pick = full;
            var i = pick.Info;
            var found = new Summary(pick.Dir, i.Label, i.Repo, i.UnmergedCommits, i.UncommittedChanges || i.StagedHash != null, i.UntrackedFiles, i.PlainCopy, i.ArchivedUtc);
            return found.HasWork && i.RestoredUtc == null && i.Head != null ? found : null;
        }

        // Restores an archive for a task and records the worktree on it (blocking: call it off the UI thread). A task that
        // has a worktree by then (one whose folder is there) keeps it, and nothing is left of this one.
        public static RestoreResult RestoreTask(SkreetStore store, TaskItem task, string archive, Action<string> step = null)
        {
            if (store.GetTask(task.Id) is not TaskItem now) return Failed("That task isn't in the database any more.");
            if (now.Worktree != null && !TaskWorktrees.IsMissing(now)) return Failed($"{now.Key} already has a worktree: {now.Worktree}");
            return Restore(archive, Git.RepoRoot(now.ProjectFolder), r =>
            {
                if (!store.SwapWorktree(now.Id, now.Worktree, r.Worktree, r.Branch, r.BaseBranch, r.BaseCommit))
                    throw new InvalidOperationException($"{now.Key} was given another worktree meanwhile");
            }, step);
        }

        static RestoreResult Failed(string problem) => new(null, null, null, null, problem);

        // Archives being restored (or checked by Prune) right now: Prune leaves them alone, and a second restore of the same one is refused.
        static readonly HashSet<string> restoring = new(StringComparer.OrdinalIgnoreCase);

        // save: records the result once it's verified; if it throws, the restore is undone like any other failure.
        // step: told each step as it starts (tests make it throw, to fail halfway).
        public static RestoreResult Restore(string archive, string repo, Action<RestoreResult> save = null, Action<string> step = null)
        {
            if (repo == null) return Failed("The task's folder isn't in a git repository any more, so its worktree can't be restored. The archive is kept in " + archive + ".");
            var claim = Path.GetFullPath(archive);
            lock (restoring) if (!restoring.Add(claim)) return Failed("That worktree is already being restored, or its archive is being checked. Try again in a moment.");
            string path = null, branch = null, head = null;
            bool madeBranch = false, madeFolder = false;
            try
            {
                step?.Invoke("check");
                var info = ReadInfo(archive) ?? throw new IOException("the archive's info.json can't be read");
                // From here on it's kept for a full retention period more, so a failed try never runs out of time.
                UpdateInfo(archive, i => i.LastTriedUtc = DateTime.UtcNow);
                if (!SamePath(info.Repo, repo)) throw new IOException($"the archive is from another repository ({info.Repo})");
                head = info.Head ?? throw new IOException("the archive doesn't say which commit it was on");
                var patch = Path.Combine(archive, "uncommitted.patch");
                if (File.Exists(patch) != info.UncommittedChanges) throw new IOException("the archive's uncommitted edits are missing");
                if (info.PatchHash != null && FileHash(patch) != info.PatchHash) throw new IOException("the archive's uncommitted edits are damaged");
                var staged = Path.Combine(archive, "staged.patch");
                if (info.StagedHash != null && (!File.Exists(staged) || FileHash(staged) != info.StagedHash)) throw new IOException("the archive's staged edits are missing or damaged");
                var newFiles = FilesUnder(Path.Combine(archive, "untracked"));
                if (newFiles.Count != info.UntrackedFiles) throw new IOException($"the archive should hold {info.UntrackedFiles} new files but has {newFiles.Count}");
                var plainDir = Path.Combine(archive, "files");
                if (info.PlainCopy && !Directory.Exists(plainDir)) throw new IOException("the archive's copy of the files is missing");

                // The commits go back into the repository as objects only: no branch, tag or checkout changes.
                step?.Invoke("commits");
                var bundle = Path.Combine(archive, "commits.bundle");
                if (info.UnmergedCommits > 0)
                {
                    var r = File.Exists(bundle) ? Git.Run(repo, Slow, "bundle", "unbundle", bundle) : new GitResult(-1, "", "commits.bundle is missing");
                    if (!r.Ok && !HasCommit(repo, head)) throw new IOException("its commits couldn't be read back: " + r.Message);
                }
                if (!HasCommit(repo, head)) throw new IOException($"the commit it was on ({Short(head)}) isn't in the repository any more");
                if (info.BaseCommit != null && HasCommit(repo, info.BaseCommit))
                    Must(Git.Run(repo, Slow, "rev-list", "--objects", "--quiet", info.BaseCommit + ".." + head), "checking its commits");

                // The task's own branch if it's still at that commit and free; otherwise a new one, and the old is left be.
                step?.Invoke("branch");
                var wanted = info.Branch ?? Git.BranchFor(info.Label ?? "restored");
                branch = wanted;
                for (int n = 2; ; n++)
                {
                    if (!Git.BranchExists(repo, branch))
                    {
                        Must(Git.Run(repo, "update-ref", "refs/heads/" + branch, head, new string('0', head.Length)), "making the branch " + branch);   // fails if it appeared meanwhile
                        madeBranch = true;
                        break;
                    }
                    if (Git.Run(repo, "rev-parse", "refs/heads/" + branch).Out.Trim() == head && !Git.IsCheckedOut(repo, branch)) break;
                    branch = wanted + "-" + n;
                }

                step?.Invoke("folder");
                var name = branch.StartsWith("skreetos/") ? branch.Substring("skreetos/".Length) : SafeName(branch);
                path = Git.WorktreePath(repo, name);
                for (int n = 2; Directory.Exists(path) || File.Exists(path) || Git.IsRegisteredWorktree(repo, path); n++) path = Git.WorktreePath(repo, name + "-" + n);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                step?.Invoke("add");
                var add = Git.Run(repo, Slow, "worktree", "add", path, branch);
                // A failed add can still leave a worktree (a hook failed). It's only ours, to take away again, if it's on the branch made above.
                madeFolder = add.Ok || madeBranch && Git.IsRegisteredWorktree(repo, path) && Git.CurrentBranch(path) == branch;
                Must(add, "git worktree add");

                // --index: refuses a patch that doesn't fit exactly, and records what each file must now contain.
                step?.Invoke("edits");
                if (info.UncommittedChanges)
                {
                    Must(Git.Run(path, Slow, "apply", "--index", "--binary", "--whitespace=nowarn", patch), "putting back the uncommitted edits");
                    if (Git.Run(path, "diff", "--cached", "--quiet", "HEAD").Code != 1) throw new IOException("the uncommitted edits didn't change anything");
                }

                step?.Invoke("files");
                foreach (var (from, rel) in newFiles) CopyInto(from, path, rel, overwrite: false);
                // Over the fresh checkout: whatever the half-done removal had already deleted comes from the commit.
                var plain = info.PlainCopy ? FilesUnder(plainDir) : new();
                foreach (var (from, rel) in plain) CopyInto(from, path, rel, overwrite: true);

                step?.Invoke("verify");
                if (Git.Head(path) != head || Git.CurrentBranch(path) != branch) throw new IOException("the new worktree isn't on the archived commit");
                if (!info.PlainCopy) Must(Git.Run(path, Slow, "diff", "--quiet"), "checking the edited files");   // files on disk = what the patch recorded
                foreach (var (from, rel) in newFiles.Concat(plain))
                    if (!SameContent(from, Path.Combine(path, rel))) throw new IOException(rel + " doesn't match its archived copy");
                if (info.StagedHash == null) Git.Run(path, "reset", "-q", "-N");   // edits show as edits again, not as staged; files that were added stay known to git
                else
                {
                    Must(Git.Run(path, "reset", "-q"), "git reset");
                    Must(Git.Run(path, Slow, "apply", "--cached", "--binary", "--whitespace=nowarn", staged), "putting back what was staged");
                }

                var baseBranch = info.Base != null && Git.BranchExists(repo, info.Base) ? info.Base : null;
                var baseCommit = info.BaseCommit != null && HasCommit(repo, info.BaseCommit) ? info.BaseCommit
                               : info.Base != null && MergeBase(repo, info.Base, head) is string mb ? mb : head;
                var result = new RestoreResult(Path.GetFullPath(path), branch, baseBranch, baseCommit, null);
                step?.Invoke("save");
                save?.Invoke(result);
                UpdateInfo(archive, i => { i.RestoredUtc = DateTime.UtcNow; i.RestoredTo = result.Worktree; });
                return result;
            }
            catch (Exception ex)
            {
                var left = "";
                try { left = TakeBack(repo, path, madeFolder, branch, madeBranch, head); }
                catch (Exception undo) { left = " Cleaning up also failed: " + undo.Message; }
                return Failed($"Couldn't restore the worktree: {ex.Message.TrimEnd('.')}. The archive is kept in {archive}.{left}");
            }
            finally { lock (restoring) restoring.Remove(claim); }
        }

        // Removes what a failed restore made, and only that. Returns what couldn't be removed, or "".
        static string TakeBack(string repo, string path, bool madeFolder, string branch, bool madeBranch, string head)
        {
            if (madeFolder && Git.RemoveWorktreeNow(repo, path, null, null, deleteBranch: false) is { Removed: false })
                return $" Its half-restored copy couldn't be removed from {path}; nothing uses it, so you can delete it.";
            // Only while it still points where this restore put it.
            if (madeBranch && !Git.Run(repo, "update-ref", "-d", "refs/heads/" + branch, head).Ok) return $" The branch {branch} was left behind.";
            return "";
        }

        static readonly TimeSpan Slow = TimeSpan.FromMinutes(5);

        static string Short(string commit) => commit.Length > 10 ? commit.Substring(0, 10) : commit;

        static bool SamePath(string a, string b) => Git.IsSameOrUnder(a, b) && Git.IsSameOrUnder(b, a);

        static bool HasCommit(string repo, string commit) => Git.Run(repo, "cat-file", "-e", commit + "^{commit}").Ok;

        static string MergeBase(string repo, string a, string b) =>
            Git.Run(repo, "merge-base", a, b) is { Ok: true } r && r.Out.Trim() is { Length: > 0 } c ? c.Split('\n')[0].Trim() : null;

        static List<(string From, string Rel)> FilesUnder(string dir) =>
            Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Select(f => (f, Path.GetRelativePath(dir, f))).ToList() : new();

        static void CopyInto(string from, string worktree, string rel, bool overwrite)
        {
            // The commit can hold a link where the archive has a folder: copying through it would write outside the worktree.
            var to = Git.SafePath(worktree, rel) ?? throw new IOException(rel + " would be written through a link to another folder");
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            File.Copy(from, to, overwrite);
        }

        static string FileHash(string file)
        {
            using var f = File.OpenRead(file);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f));
        }

        static bool SameContent(string a, string b)
        {
            using var x = File.OpenRead(a);
            using var y = File.OpenRead(b);
            if (x.Length != y.Length) return false;
            byte[] p = new byte[81920], q = new byte[81920];
            while (true)
            {
                int n = x.ReadAtLeast(p, p.Length, throwOnEndOfStream: false), m = y.ReadAtLeast(q, q.Length, throwOnEndOfStream: false);
                if (n != m || !p.AsSpan(0, n).SequenceEqual(q.AsSpan(0, m))) return false;
                if (n == 0) return true;
            }
        }

        static Info ReadInfo(string dir)
        {
            try { return JsonSerializer.Deserialize<Info>(File.ReadAllText(Path.Combine(dir, "info.json"))); }
            catch { return null; }
        }

        // Notes on an archive. A nicety: an archive that can't be written to is still restored from.
        static void UpdateInfo(string dir, Action<Info> change)
        {
            var file = Path.Combine(dir, "info.json");
            try
            {
                if (ReadInfo(dir) is not Info info) return;
                change(info);
                File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(file + ".tmp", file, overwrite: true);
            }
            catch { }
        }
    }
}
