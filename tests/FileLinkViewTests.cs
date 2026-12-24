using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Documents;
using SkreetOs;

// Files named in a chat, on Windows: which become links in a message (MarkdownView.cs, LocalLink.cs) and where they open.
// Then the web server's side over HTTP: who may ask.
internal static class FileLinkViewTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("File links: " + message);
    }

    static string Files(string temp)
    {
        var root = Path.Combine(temp, "link view");
        Directory.CreateDirectory(Path.Combine(root, "src", "my folder"));
        Directory.CreateDirectory(Path.Combine(root, "src", ".github"));
        foreach (var name in new[] { @"src\Foo.cs", @"src\a_b_c.cs", @"src\my folder\x y.txt", @"src\.github\_a.yml", "app.js", ".env" }) File.WriteAllText(Path.Combine(root, name), "one\ntwo\n");
        return root;
    }

    public static async Task Run(string temp)
    {
        var root = Files(temp);
        Targets(root);
        await OverHttp(root);
    }

    static void Targets(string root)
    {
        string To(string target, out int line) => LocalLink.Resolve(target, root, out line);
        var foo = Path.Combine(root, "src", "Foo.cs");
        foreach (var (target, line) in new[] { ("src/Foo.cs", 0), (@"src\Foo.cs:42", 42), ("src/Foo.cs#L7", 7), ("src/Foo.cs#L7-L9", 7), ("src/Foo.cs#top", 0), (foo + ":3:1", 3), ("/" + foo.Replace('\\', '/') + ":5", 5), (new Uri(foo).AbsoluteUri + "#L6", 6) })
            Check(To(target, out var n) == foo && n == line, $"link {target}: {To(target, out _)}, line {n}");
        Check(To("src/my%20folder/x%20y.txt", out _) == Path.Combine(root, "src", "my folder", "x y.txt"), "percent codes");
        foreach (var no in new[] { @"\\server\share\a.txt", "//server/share/a.txt", "file://server/share/a.txt", @"\\?\C:\a.txt", @"C:\a.txt:stream", "/etc/passwd", "https://example.com/a.txt", "mailto:a@b.c", "#L4", "", null, "a*.txt" })
            Check(To(no, out _) == null, "never a file here: " + no);
        Check(To(@"C:\x\New folder (2)", out var none) == @"C:\x\New folder (2)" && none == 0, "a number that belongs to the name");
        Check(LocalLink.Resolve("src/Foo.cs", null, out _) == null, "a relative path needs the chat's folder");
        foreach (var program in new[] { "a.exe", "a.cmd", "a.bat", "a.ps1", "a.lnk", "a.js", "a.vbs", "a.msi", "a.csproj", "a" }) Check(!LocalLink.OpenDirectly(program), "programs aren't run: " + program);

        // A chat in a project in a subfolder of its task's worktree: links count from the worktree too, as names in the text do.
        var trees = Git.WorktreeRoot;
        try
        {
            Git.WorktreeRoot = Path.Combine(root, "trees");
            var tree = Path.Combine(Git.WorktreeRoot, "repo", "AGE-001");
            var app = Directory.CreateDirectory(Path.Combine(tree, "app", "src")).Parent.FullName;
            Directory.CreateDirectory(Path.Combine(tree, "src"));
            foreach (var name in new[] { @"src\Both.cs", @"app\src\Both.cs", @"src\Top.cs" }) File.WriteAllText(Path.Combine(tree, name), "x\n");
            Check(LocalLink.Linked("src/Top.cs#L4", app, out var four) == Path.Combine(tree, "src", "Top.cs") && four == 4, "in the worktree");
            Check(LocalLink.Linked("src/Both.cs", app, out _) == Path.Combine(app, "src", "Both.cs"), "the chat's own folder first");
            Check(LocalLink.Linked("src/Gone.cs", app, out _) == Path.Combine(app, "src", "Gone.cs") && LocalLink.Linked("src/Foo.cs", root, out _) == foo && LocalLink.Linked("https://example.com", app, out _) == null, "others as before");
        }
        finally { Git.WorktreeRoot = trees; }

        // Its line, for an editor that can go there.
        Check(LocalLink.AtLine(@"C:\x\Code.exe", foo, 4).SequenceEqual(new[] { "--goto", foo + ":4" }) && LocalLink.AtLine(@"C:\x\notepad++.exe", foo, 4).SequenceEqual(new[] { "-n4", foo }) &&
              LocalLink.AtLine(@"C:\x\rider64.exe", foo, 4).SequenceEqual(new[] { "--line", "4", foo }), "editors");
        Check(LocalLink.AtLine(@"C:\x\Code.exe", foo, 0) == null && LocalLink.AtLine(@"C:\Windows\notepad.exe", foo, 4) == null && LocalLink.AtLine(null, foo, 4) == null, "others open as before");

        // A task's own changes go to Review.
        var task = new TaskItem { Id = 1, Worktree = root };
        var changes = new[] { new ChangedFile("src/Foo.cs", "M", 1, 0, false) };
        Check(LocalLink.TaskOf(new[] { task }, Path.Combine(root, "src")) == task && LocalLink.TaskOf(new[] { task }, root + "2") == null && LocalLink.TaskOf(new[] { task }, null) == null, "the chat's task");
        Check(LocalLink.Changed(task, foo, changes) == "src/Foo.cs" && LocalLink.Changed(task, foo.ToUpperInvariant(), changes) == "src/Foo.cs" && LocalLink.Changed(task, Path.Combine(root, "app.js"), changes) == null &&
              LocalLink.Changed(task, @"C:\elsewhere\src\Foo.cs", changes) == null, "a changed file");
        Check(FileRefs.Inside(FileRefs.Real(foo), root, null) && !FileRefs.Inside(FileRefs.Real(foo), Path.Combine(root, "src", "my folder"), null) && !FileRefs.Inside(FileRefs.Real(foo), (string)null), "outside the chat's folder is asked about");

        var rows = Git.DiffLines(new[] { "diff --git a/x b/x", "@@ -1,2 +1,3 @@", " a", "-b", "+c", "+d", "@@ -50,2 +51,2 @@", " y", " z" }).ToList();
        Check(Git.DiffRow(rows, 1) == 2 && Git.DiffRow(rows, 2) == 4 && Git.DiffRow(rows, 3) == 5 && Git.DiffRow(rows, 20) == 7 && Git.DiffRow(rows, 52) == 8 && Git.DiffRow(rows, 900) == 8 && Git.DiffRow(rows.Take(1).ToList(), 1) == -1 && Git.DiffRow(Git.DiffLines(new[] { "@@ -1,2 +0,0 @@", "-a", "-b", "" }).ToList(), 2) == -1, "a line's place in its diff");
    }

    // On the WPF application's own thread: see ChatPaneIdTests.
    public static void Messages(string temp)
    {
        var root = Files(temp);
        static IEnumerable<Hyperlink> Links(DependencyObject o) =>
            LogicalTreeHelper.GetChildren(o).OfType<DependencyObject>().SelectMany(c => (c is Hyperlink h ? new[] { h } : Array.Empty<Hyperlink>()).Concat(Links(c)));
        string Shown(string text, bool elsewhere = false, string folder = null, string role = "assistant")
        {
            var view = new MarkdownView { Elsewhere = elsewhere, DataContext = new ChatMessage { Role = role, Speaker = role == "user" ? "You" : "Claude", Text = text, ProjectFolder = folder ?? root } };
            var all = new TextRange(view.Document.ContentStart, view.Document.ContentEnd).Text;
            Check(all.Contains("Foo.cs") == text.Contains("Foo.cs") || text.Contains("](src"), "the text itself stays: " + all);
            return string.Join(" ", Links(view.Document).Select(h => new TextRange(h.ContentStart, h.ContentEnd).Text + "→" + h.ToolTip.ToString().Replace(root + "\\", "")));
        }

        foreach (var (text, want) in new[]
        {
            (@"Changed `src\Foo.cs:42`.", @"src\Foo.cs:42→src\Foo.cs, line 42"), ("Changed src/Foo.cs:42.", @"src/Foo.cs:42→src\Foo.cs, line 42"), ("In **src/Foo.cs** too", @"src/Foo.cs→src\Foo.cs"),
            ("See src/a_b_c.cs, please", @"src/a_b_c.cs→src\a_b_c.cs"), ("`src/my folder/x y.txt`", @"src/my folder/x y.txt→src\my folder\x y.txt"), ("`app.js` has it", "app.js→app.js"),
            ("At `" + Path.Combine(root, "app.js") + ":2`", Path.Combine(root, "app.js") + ":2→app.js, line 2"), ("[here](src/Foo.cs#L3)", @"here→src\Foo.cs, line 3"),
            ("`src/Gone.cs:4` and src/Gone.cs", ""), ("`src` and `git status` and Node.js, app.js and/or e.g.", ""), ("```\nsrc/Foo.cs:1\n```", ""), (@"`\\server\share\Foo.cs`", "")
        })
            Check(Shown(text) == want, $"{text} gave {Shown(text)}");
        // Markdown reads \. and \_ as an escape. In a file's name it's a folder's end; anywhere else the backslash goes, as before.
        Check(Shown(@"See src\.github\_a.yml:2 now") == @"src\.github\_a.yml:2→src\.github\_a.yml, line 2", "a folder with a dot: " + Shown(@"See src\.github\_a.yml:2 now"));
        var plain = new MarkdownView { DataContext = new ChatMessage { Role = "assistant", Speaker = "Claude", Text = @"Not \*bold\*, src\.gone\x.cs", ProjectFolder = root } };
        Check(new TextRange(plain.Document.ContentStart, plain.Document.ContentEnd).Text.Trim() == @"Not *bold*, src.gone\x.cs", "escapes elsewhere: " + new TextRange(plain.Document.ContentStart, plain.Document.ContentEnd).Text);
        Check(Shown("`src/Foo.cs`", elsewhere: true) == "" && Shown("src/Foo.cs", folder: @"\\server\share") == "" && Shown("src/Foo.cs", role: "user") == "", "not another computer's files, a share's or your own message");
    }

    static async Task OverHttp(string root)
    {
        var host = new RemoteTests.FakeHost { Folders = { ["a-1"] = new RemoteFolders(root, null), ["a-2"] = new RemoteFolders(Path.Combine(root, "src"), null) } };
        var auth = new RemoteAuth();
        var server = new RemoteServer(host, auth);
        await server.StartAsync(new[] { IPAddress.Loopback }, 0, "local");
        try
        {
            var site = $"http://127.0.0.1:{server.Port}";
            using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false }) { BaseAddress = new Uri(site), Timeout = TimeSpan.FromSeconds(30) };
            var token = auth.Pair(auth.NewCode(), "Phone");
            async Task<(int Status, string Body)> Ask(string path, string cookie, object body = null, Action<HttpRequestMessage> change = null)
            {
                var r = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, "/api/agents/" + path);
                if (body != null) { r.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"); r.Headers.Add("Origin", site); }
                if (cookie != null) r.Headers.Add("Cookie", "skreetos=" + cookie);
                change?.Invoke(r);
                using var a = await http.SendAsync(r);
                Check(a.Headers.CacheControl?.NoStore == true && a.Content.Headers.ContentType.MediaType == "application/json" || (int)a.StatusCode == 403, "never kept, never a page of its own: " + path);
                return ((int)a.StatusCode, await a.Content.ReadAsStringAsync());
            }
            const string file = "a-1/file?path=src%2FFoo.cs&line=2";
            var paths = new { paths = new[] { "src/Foo.cs", ".env", "gone.cs" } };
            foreach (var cookie in new[] { null, "", new string('a', 64) }) Check((await Ask(file, cookie)).Status == 401 && (await Ask("a-1/links", cookie, paths)).Status == 401, "not without pairing");
            Check((await Ask(file, token, null, r => r.Headers.Add("Sec-Fetch-Site", "cross-site"))).Status == 403 && (await Ask(file, token, null, r => r.Headers.Host = "evil.example")).Status == 403, "not from another site");
            Check((await Ask("a-1/links", token, paths, r => { r.Headers.Remove("Origin"); r.Headers.Add("Origin", "http://evil.example"); })).Status == 403, "links not from another site either");
            Check((await Ask(file, token, new { })).Status == 404, "read-only");

            var got = await Ask(file, token);
            using (var d = JsonDocument.Parse(got.Body))
                Check(got.Status == 200 && d.RootElement.GetProperty("path").GetString() == "src/Foo.cs" && d.RootElement.GetProperty("line").GetInt32() == 2 && d.RootElement.GetProperty("lines")[1].GetString() == "two", "the file: " + got.Body);
            using (var d = JsonDocument.Parse((await Ask("a-1/links", token, paths)).Body))
                Check(d.RootElement.GetProperty("paths").EnumerateArray().Select(p => p.GetString()).SequenceEqual(new[] { "src/Foo.cs" }), "links");
            Check((await Ask("a-1/links", token, new { paths = new object[] { 1, null, "app.js" } })).Status == 200 && (await Ask("a-1/links", token, new { })).Status == 200, "odd lists");

            foreach (var (path, status) in new[] { ("..%2Fx", 403), ("..%5Cx", 403), ("%2e%2e%2fx", 403), (".env", 403), (".git%2Fconfig", 403), ("C%3A%5CWindows%5Cwin.ini", 403), ("", 400), ("a%00b", 400), ("src%2FFoo.cs&path=.env", 0), ("gone.cs", 404) })
            {
                var a = await Ask("a-1/file?path=" + path, token);
                Check((status == 0 ? a.Status != 200 : a.Status == status) && !a.Body.Contains(root.Replace("\\", "\\\\")), $"{path}: {a.Status} {a.Body}");
            }
            Check((await Ask("a-1/file", token)).Status == 400, "no path");
            Check((await Ask("a-2/file?path=" + Uri.EscapeDataString(Path.Combine(root, "app.js")), token)).Status == 403, "another chat's file");
            foreach (var id in new[] { "a-9", "x", new string('0', 32) }) Check((await Ask(id + "/file?path=app.js", token)).Status == 404 && (await Ask(id + "/links", token, paths)).Status == 404, "no such chat here: " + id);
            auth.Remove(auth.Check(token));
            Check((await Ask(file, token)).Status == 401, "a removed phone");
        }
        finally { await server.StopAsync(); }
    }
}
