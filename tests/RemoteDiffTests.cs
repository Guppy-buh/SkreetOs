using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using SkreetOs;

// A task's changes on the phone (src\Remote\RemoteDiffs.cs): what's listed and shown for each kind of file, and that
// nothing outside the task's own worktree and change list can be reached. A real repository in a scratch folder.
internal static class RemoteDiffTests
{
    const string Secret = "TOP-SECRET-OUTSIDE";

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static void MustGit(string folder, params string[] args)
    {
        var r = Git.Run(folder, args);
        Check(r.Ok, "git " + string.Join(" ", args) + ": " + r.Message);
    }

    public static async Task Run()
    {
        if (!Git.Available) { Console.WriteLine("Phone diff checks skipped: git isn't installed."); return; }
        var temp = Path.Combine(Path.GetTempPath(), "skreetos-phone-diffs-" + Guid.NewGuid().ToString("N"));
        var oldRoot = Git.WorktreeRoot;
        var junction = "";
        Directory.CreateDirectory(temp);
        Git.WorktreeRoot = Path.Combine(temp, "worktrees");
        try
        {
            var repo = Path.Combine(temp, "repo");
            Directory.CreateDirectory(repo);
            void Write(string folder, string path, string text)
            {
                var full = Path.Combine(folder, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full));
                File.WriteAllText(full, text);
            }
            string Many(int n, string end = "") => string.Concat(Enumerable.Range(1, n).Select(i => $"line {i}{end}\n"));

            MustGit(repo, "init", "-q", "-b", "main");
            MustGit(repo, "config", "user.name", "Test");
            MustGit(repo, "config", "user.email", "test@localhost");
            MustGit(repo, "config", "core.autocrlf", "false");
            Write(repo, "src/edit.cs", "one\ntwo\nthree\n");
            Write(repo, "app/[id].ts", "a\n");
            Write(repo, "app/i.ts", "a\n");
            Write(repo, "gone.txt", "bye\n");
            Write(repo, "old name.txt", Many(30));
            Write(repo, "pure.txt", Many(20, " pure"));
            Write(repo, "long.txt", Many(RemoteDiffs.MaxLines + 500));
            Write(repo, "huge.txt", "small\n");
            Write(repo, "untouched.txt", "same\n");
            File.WriteAllBytes(Path.Combine(repo, "pic.bin"), new byte[] { 1, 0, 2 });
            MustGit(repo, "add", "-A");
            MustGit(repo, "commit", "-q", "-m", "start");
            Write(temp, "outside/secret.txt", Secret + "\n");

            var wt = Git.CreateWorktree(repo, "PHN-001");
            var task = new TaskItem { Id = 1, Key = "PHN-001", Worktree = wt.Path, Branch = wt.Branch, BaseBranch = wt.BaseBranch, BaseCommit = wt.BaseCommit };
            var none = RemoteDiffs.List(task);
            Check(none.Files == 0 && none.Problem == null && none.Branch == "skreetos/PHN-001" && none.BaseBranch == "main", "No changes yet");

            Directory.CreateDirectory(Path.Combine(wt.Path, "docs"));
            MustGit(wt.Path, "mv", "old name.txt", "docs/new näme.txt");
            MustGit(wt.Path, "mv", "pure.txt", "moved.txt");
            File.AppendAllText(Path.Combine(wt.Path, "docs", "new näme.txt"), "one more\n");
            MustGit(wt.Path, "commit", "-q", "-am", "renames");
            Write(wt.Path, "src/edit.cs", "one\n-- 2\n<b>three</b>\n");
            Write(wt.Path, "app/[id].ts", "bracket\n");
            Write(wt.Path, "app/i.ts", "other\n");
            File.Delete(Path.Combine(wt.Path, "gone.txt"));
            Write(wt.Path, "long.txt", Many(RemoteDiffs.MaxLines + 500, "!"));
            Write(wt.Path, "huge.txt", new string('x', (int)RemoteDiffs.MaxFileBytes + 1));
            Write(wt.Path, "wide.txt", new string('w', 5000) + "\n");
            Write(wt.Path, "new big.txt", Many(100_000));
            Write(wt.Path, "empty.txt", "");
            Write(wt.Path, "fresh.txt", "hello\n");
            File.WriteAllBytes(Path.Combine(wt.Path, "pic.bin"), new byte[] { 1, 0, 3 });
            File.WriteAllBytes(Path.Combine(wt.Path, "new.bin"), new byte[] { 0, 1 });

            var list = RemoteDiffs.List(task);
            var all = list.Changes.ToDictionary(c => c.Path);
            RemoteDiff Show(string path) => RemoteDiffs.Diff(task, all[path].Id) ?? throw new InvalidOperationException("No diff: " + path);
            Check(list.Problem == null && list.Files == 14 && all.Count == 14, "Files: " + string.Join(", ", all.Keys));
            Check(list.Added == list.Changes.Sum(c => c.Added) && list.Removed == list.Changes.Sum(c => c.Removed), "Totals");
            Check(!all.ContainsKey("untouched.txt") && list.Changes.All(c => RemoteDiffs.IsId(c.Id)), "Only changed files, each with an Id");

            var edit = Show("src/edit.cs");
            Check(all["src/edit.cs"] is { Kind: "modified", Added: 2, Removed: 2, Note: null }, "Modified");
            Check(edit.Lines.Select(l => l.Kind).SequenceEqual(new[] { "hunk", "ctx", "del", "del", "add", "add" }) && edit.Lines[4].Text == "+-- 2" && edit.Note == null && !edit.More,
                "Lines and kinds: " + string.Join("|", edit.Lines));
            Check(Show("app/[id].ts").Lines.Any(l => l.Text == "+bracket") && !Show("app/[id].ts").Lines.Any(l => l.Text == "+other"), "A name with [ ] is that file, not a pattern");
            Check(all["gone.txt"].Kind == "deleted" && Show("gone.txt").Lines.Any(l => l is { Kind: "del", Text: "-bye" }), "Deleted");
            Check(all["fresh.txt"].Kind == "added" && Show("fresh.txt").Lines.Any(l => l is { Kind: "add", Text: "+hello" }), "New, not in git yet");
            var renamed = Show("docs/new näme.txt");
            Check(renamed.File is { Kind: "renamed", OldPath: "old name.txt", Added: 1, Removed: 0 } && renamed.Lines.Count(l => l.Kind == "add") == 1 && !all.ContainsKey("old name.txt"), "Renamed and edited");
            Check(Show("moved.txt") is { Lines.Count: 0, File.OldPath: "pure.txt" } pure && pure.Note.Contains("Renamed"), "Only renamed");
            Check(Git.Changes(wt.Path, wt.BaseCommit).Any(c => c is { Path: "old name.txt", Kind: "D" }), "The PC's Review page still lists both names");
            foreach (var bin in new[] { "pic.bin", "new.bin" })
                Check(all[bin].Note == "binary" && Show(bin) is { Lines.Count: 0 } b && b.Note.Contains("binary"), "Binary: " + bin);
            Check(Show("empty.txt") is { Lines.Count: 0 } e && e.Note.Contains("empty"), "Empty file");
            Check(Show("long.txt") is { More: true, Note: null } cut && cut.Lines.Count <= RemoteDiffs.MaxLines, "A long diff is cut short, and says so");
            Check(Show("huge.txt") is { Lines.Count: 0 } huge && huge.Note.Contains("too large"), "A huge changed file isn't diffed");
            Check(all["new big.txt"].Note == "large" && Show("new big.txt") is { Lines.Count: 0 } big && big.Note.Contains("too large"), "A huge new file isn't read");
            Check(Show("wide.txt").Lines.All(l => l.Text.Length <= RemoteDiffs.MaxLineLength + 1), "Very long lines are cut");

            // Not from the list: paths, other files, and Ids that stopped being true.
            foreach (var bad in new[] { null, "", "src/edit.cs", "../../outside/secret.txt", Path.Combine(temp, "outside", "secret.txt"), "0123456789abcdef", all["src/edit.cs"].Id.ToUpperInvariant(), all["src/edit.cs"].Id + "\n" })
                Check(RemoteDiffs.Diff(task, bad) == null, "Not one of the changes: " + bad);
            File.Delete(Path.Combine(wt.Path, "fresh.txt"));
            Check(RemoteDiffs.Diff(task, all["fresh.txt"].Id) == null, "No longer changed");

            // Paths that leave the worktree, also through a junction (which needs no special rights to make).
            Check(Git.SafePath(wt.Path, "src/edit.cs") == Path.Combine(wt.Path, "src", "edit.cs") && Git.SafePath(wt.Path, "not/there.txt") != null, "Paths inside");
            foreach (var bad in new[] { "..", "../x", "src/../../x", @"..\PHN-0012\x", @"C:\Windows\win.ini", "/Windows/win.ini", "", ".", null })
                Check(Git.SafePath(wt.Path, bad ?? "") == null, "Path refused: " + bad);
            junction = Path.Combine(wt.Path, "linked");
            using (var p = Process.Start(new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "mklink", "/J", junction, Path.Combine(temp, "outside") }, CreateNoWindow = true, RedirectStandardOutput = true }))
                p.WaitForExit();
            Check(File.Exists(Path.Combine(junction, "secret.txt")), "Junction made");
            Check(Git.SafePath(wt.Path, "linked/secret.txt") == null && Git.SafePath(wt.Path, "linked") == null, "Junctions aren't followed");
            bool symlink = true;
            try { File.CreateSymbolicLink(Path.Combine(wt.Path, "link.txt"), Path.Combine(temp, "outside", "secret.txt")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { symlink = false; }   // needs Developer Mode
            var linked = RemoteDiffs.List(task);
            foreach (var c in linked.Changes)
                Check(!RemoteDiffs.Diff(task, c.Id).Lines.Any(l => l.Text.Contains(Secret)), "Leaked through a link: " + c.Path);
            Check(Git.Diff(wt.Path, wt.BaseCommit, new ChangedFile("linked/secret.txt", "?", 1, 0, false)).Contains("link"), "The PC's diff doesn't follow links either");
            if (symlink) Check(linked.Changes.Any(c => c.Path == "link.txt"), "A symlink is listed, not read");

            // Looking never writes the index (an agent may be committing), and a file that was only touched isn't a change.
            var index = Git.Run(wt.Path, "rev-parse", "--path-format=absolute", "--git-path", "index").Out.Trim();
            File.SetLastWriteTimeUtc(Path.Combine(wt.Path, "untouched.txt"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            var before = File.ReadAllBytes(index);
            Check(!RemoteDiffs.List(task).Changes.Any(c => c.Path == "untouched.txt") && RemoteDiffs.Diff(task, all["src/edit.cs"].Id).Lines.Count > 0, "Only touched");
            Check(File.ReadAllBytes(index).AsSpan().SequenceEqual(before), "Reading changes leaves the index alone");

            // The worktree's own folder swapped for a link to another checkout.
            var swapped = Path.Combine(temp, "swapped");
            using (var p = Process.Start(new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "mklink", "/J", swapped, wt.Path }, CreateNoWindow = true, RedirectStandardOutput = true }))
                p.WaitForExit();
            var through = RemoteDiffs.List(new TaskItem { Id = 4, Worktree = swapped, BaseCommit = wt.BaseCommit });
            Directory.Delete(swapped);   // the link only
            Check(through.Files == 0 && through.Problem.Contains("link"), "A worktree that's a link isn't read");

            // Worktrees that can't be read say so instead of "no changes".
            TaskItem Other(string worktree, string commit) => new() { Id = 3, Worktree = worktree, BaseCommit = commit };
            Check(RemoteDiffs.List(Other(null, null)) == null && RemoteDiffs.Diff(Other(null, null), all["src/edit.cs"].Id) == null && RemoteDiffs.List(null) == null, "No worktree");
            Check(RemoteDiffs.List(Other(Path.Combine(temp, "nope"), wt.BaseCommit)).Problem.Contains("gone"), "Missing folder");
            Check(RemoteDiffs.List(Other(Path.Combine(repo, "src"), wt.BaseCommit)).Problem.Contains("isn't a git worktree"), "Never the repository above it");
            Check(RemoteDiffs.List(Other(wt.Path, new string('0', 40))).Problem.Contains("couldn't read"), "Unknown commit");

            // A second task: its files can't be had through the first one.
            var wt2 = Git.CreateWorktree(repo, "PHN-002");
            Write(wt2.Path, "only here.txt", "second\n");
            var second = new TaskItem { Id = 2, Key = "PHN-002", Worktree = wt2.Path, Branch = wt2.Branch, BaseBranch = wt2.BaseBranch, BaseCommit = wt2.BaseCommit };
            await OverHttp(task, second, all["src/edit.cs"].Id, RemoteDiffs.List(second).Changes.Single().Id);
            Check(Git.Head(repo) == wt.BaseCommit && Git.BranchExists(repo, wt.Branch) && File.Exists(Path.Combine(wt2.Path, "only here.txt")), "Nothing was merged or discarded");
        }
        finally
        {
            Git.WorktreeRoot = oldRoot;
            try
            {
                if (junction != "" && Directory.Exists(junction)) Directory.Delete(junction);   // the link, not what it points at
                foreach (var f in Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(temp, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    static async Task OverHttp(TaskItem first, TaskItem second, string file, string secondFile)
    {
        var host = new RemoteTests.FakeHost { Reviewed = { first, second } };
        var auth = new RemoteAuth();
        var server = new RemoteServer(host, auth);
        await server.StartAsync(new[] { IPAddress.Loopback }, 0, "local");
        try
        {
            var site = $"http://127.0.0.1:{server.Port}";
            using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false }) { BaseAddress = new Uri(site), Timeout = TimeSpan.FromSeconds(30) };
            var token = auth.Pair(auth.NewCode(), "Phone");
            async Task<(int Status, string Body)> Ask(string path, string cookie, HttpMethod method = null, Action<HttpRequestMessage> change = null)
            {
                var r = new HttpRequestMessage(method ?? HttpMethod.Get, path);
                if (method == HttpMethod.Post) { r.Content = new StringContent("{}", Encoding.UTF8, "application/json"); r.Headers.Add("Origin", site); }
                if (cookie != null) r.Headers.Add("Cookie", "skreetos=" + cookie);
                change?.Invoke(r);
                using var a = await http.SendAsync(r);
                return ((int)a.StatusCode, await a.Content.ReadAsStringAsync());
            }
            string list = "/api/tasks/1/changes", diff = "/api/tasks/1/diff?file=";

            foreach (var path in new[] { list, diff + file })
            {
                foreach (var cookie in new[] { null, "", new string('a', 64) }) Check((await Ask(path, cookie)).Status == 401, "Not paired: " + path);
                Check((await Ask(path, token, null, r => r.Headers.Add("Sec-Fetch-Site", "cross-site"))).Status == 403, "Another site: " + path);
                Check((await Ask(path, token, null, r => r.Headers.Host = "evil.example")).Status == 403, "Another host name: " + path);
                Check((await Ask(path, token, HttpMethod.Post)).Status == 404, "Read-only: " + path);
            }
            foreach (var action in new[] { "merge", "discard" }) Check((await Ask("/api/tasks/1/" + action, token, HttpMethod.Post)).Status == 404, "No " + action + " from the phone");

            var got = await Ask(list, token);
            using (var d = JsonDocument.Parse(got.Body))
            {
                var c = d.RootElement.GetProperty("changes").EnumerateArray().Single(c => c.GetProperty("path").GetString() == "src/edit.cs");
                Check(got.Status == 200 && c.GetProperty("id").GetString() == file && c.GetProperty("added").GetInt32() == 2 && c.GetProperty("kind").GetString() == "modified", "List as JSON");
            }
            got = await Ask(diff + file, token);
            using (var d = JsonDocument.Parse(got.Body))
                Check(got.Status == 200 && d.RootElement.GetProperty("lines").EnumerateArray().Any(l => l.GetProperty("text").GetString() == "+<b>three</b>" && l.GetProperty("kind").GetString() == "add"), "Diff as JSON");

            foreach (var bad in new[] { "", "src/edit.cs", "..%2F..%2Foutside%2Fsecret.txt", "..%5C..%5Coutside%5Csecret.txt", "C%3A%5CWindows%5Cwin.ini", file + "%00", file + "&file=" + file })
            {
                var a = await Ask(diff + bad, token);
                Check(a.Status == 400 && !a.Body.Contains(Secret), $"A path isn't an Id: {bad} gave {a.Status}");
            }
            Check((await Ask(diff + secondFile, token)).Status == 404 && (await Ask("/api/tasks/2/diff?file=" + file, token)).Status == 404, "Another task's file");
            Check((await Ask("/api/tasks/2/diff?file=" + secondFile, token)).Status == 200, "Its own file");
            foreach (var id in new[] { "99", "-1", "x", "..%2F1" }) Check((await Ask($"/api/tasks/{id}/changes", token)).Status == 404 && (await Ask($"/api/tasks/{id}/diff?file={file}", token)).Status == 404, "Unknown task " + id);

            auth.Remove(auth.Check(token));
            Check((await Ask(list, token)).Status == 401 && (await Ask(diff + file, token)).Status == 401, "A removed phone");
        }
        finally { await server.StopAsync(); }
    }
}
