using System.Diagnostics;
using System.Text;
using SkreetOs;

// Files named in chats: what looks like one (src\FileRefs.cs), and what the web page may be shown (src\Remote\RemoteFiles.cs).
// On Windows and Linux.
internal static class FileLinkTests
{
    const string Secret = "TOP-SECRET-OUTSIDE";

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("File links: " + message);
    }

    public static void Run(string temp)
    {
        Shapes();
        Served(Path.Combine(temp, "file-links " + Guid.NewGuid().ToString("N")));
    }

    static void Shapes()
    {
        foreach (var (text, path, line) in new[]
        {
            (@"src\Foo.cs:42", @"src\Foo.cs", 42), ("src/Foo.cs:42:7", "src/Foo.cs", 42), ("src/Foo.cs:42-50", "src/Foo.cs", 42), ("src/Foo.cs#L42", "src/Foo.cs", 42), ("src/Foo.cs#L42-L50", "src/Foo.cs", 42),
            ("Foo.cs(42,7)", "Foo.cs", 42), (@"C:\My Files\a b.txt:3", @"C:\My Files\a b.txt", 3), ("/home/me/my app/x.py", "/home/me/my app/x.py", 0), ("app.js", "app.js", 0), ("Makefile", "Makefile", 0),
            ("app/[id]/page.tsx", "app/[id]/page.tsx", 0), ("~/app/a.py:5", "~/app/a.py", 5), ("src/x.cs:99999999999999", "src/x.cs", 0), (@"C:\x\New folder (2)", @"C:\x\New folder (2)", 0)
        })
            Check(FileRefs.Parse(text) is FileRef f && f.Path == path && f.Line == line, "in backticks: " + text + " gave " + FileRefs.Parse(text));
        foreach (var no in new[] { null, "", " ", "https://example.com/a.html", @"\\server\share\a.txt", "//server/a.txt", "--file=a.txt", "a\nb.txt", "src/*.cs", "main", "var x", "\"a.txt\"" })
            Check(FileRefs.Parse(no) == null, "not a file: " + no);

        static string Found(string text) => string.Join(" ", FileRefs.Find(text).Select(f => $"{f.Path}|{f.Line}"));
        foreach (var (text, want) in new[]
        {
            ("See src/Foo.cs:42.", "src/Foo.cs|42"), (@"In src\Web\app.js, and ..\b.txt!", @"src\Web\app.js|0 ..\b.txt|0"), ("(C:\\x\\y.cs:7)", "C:\\x\\y.cs|7"), ("Foo.cs:12: error", "Foo.cs|12"),
            ("Foo.cs(12,3): error", "Foo.cs|12"), ("[src/a_b.cs]", "src/a_b.cs|0"), ("/home/me/x.py", "/home/me/x.py|0"), ("docs/näme.md", "docs/näme.md|0"),
            ("Use Node.js, e.g. and/or 1.5/2 at 10:30.", ""), ("https://example.com/a/b.html", ""), (@"\\server\share\a.txt", ""), ("System.IO.File and foo.bar()", ""), ("", "")
        })
            Check(Found(text) == want, $"in text: {text} gave {Found(text)}");
        foreach (var f in FileRefs.Find("Look at src/Foo.cs:42, please")) Check("Look at src/Foo.cs:42, please".Substring(f.Start, f.Length) == "src/Foo.cs:42", "its place in the text");

        // Odd text from a model must not hang the window or the server.
        var clock = Stopwatch.StartNew();
        foreach (var odd in new[] { new string('a', 100000), string.Concat(Enumerable.Repeat("a/", 50000)), string.Concat(Enumerable.Repeat("a[", 50000)), string.Concat(Enumerable.Repeat("a.", 50000)), new string('[', 100000) })
            FileRefs.Find(odd);
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), "slow on odd text: " + clock.Elapsed);
    }

    static void Served(string temp)
    {
        string root = Path.Combine(temp, "my project"), outside = Path.Combine(temp, "outside");
        void Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
        }
        Write(Path.Combine(root, "src", "a b.cs"), "one\r\ntwo\n<script>alert(1)</script>\n");
        Write(Path.Combine(root, "app", "x.txt"), "in app\n");
        Write(Path.Combine(root, "empty.txt"), "");
        Write(Path.Combine(root, "long.txt"), string.Concat(Enumerable.Range(1, 7000).Select(i => "line " + i + "\n")));
        Write(Path.Combine(root, "wide.txt"), new string('x', 5000));
        Write(Path.Combine(root, "big.txt"), new string('x', RemoteFiles.MaxBytes + 1));
        Write(Path.Combine(root, "notes.txt"), "-----BEGIN RSA PRIVATE KEY-----\n" + Secret);
        File.WriteAllBytes(Path.Combine(root, "pic.png"), new byte[] { 0x89, 0x50, 0, 1, 2 });
        File.WriteAllBytes(Path.Combine(root, "wide-chars.txt"), Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("héllo")).ToArray());
        File.WriteAllBytes(Path.Combine(root, "old.txt"), new byte[] { (byte)'n', 0xE4, (byte)'m', (byte)'e' });
        Write(Path.Combine(outside, "plain.txt"), Secret);
        Write(Path.Combine(temp, "my project 2", "x.txt"), Secret);   // a neighbour whose name starts the same
        var hidden = new[] { ".env", ".env.local", "prod.env", ".git/config", "sub/.git/HEAD", ".ssh/config", "id_rsa", "id_ed25519.pub", "server.pem", "server.key", "cert.pfx", ".npmrc", ".netrc", ".aws/config", "credentials.json", "secrets.yaml", "auth.json", ".bash_history",
            "passwords.txt", "api_key.txt", "accessTokens.json", "my-secrets.json", "aws_credentials", "recovery-codes.txt", "prod.env.local", "server.key.bak", ".npmrc.old", ".mcp.json", "appsettings.Production.json", "repo.git/config", "secrets.py", "config/passwords.sql", "api_key.sh", "credentials.php.bak", ".dev.vars" };
        foreach (var h in hidden) Write(Path.Combine(root, h), Secret);

        try
        {
            var of = new RemoteFolders(root, null);
            (RemoteFile File, int Status, string Problem) Get(string path, int line = 0, RemoteFolders from = null)
            {
                var r = RemoteFiles.Read(from ?? of, path, line);
                Check(r.File == null || !r.File.Lines.Any(l => l.Contains(Secret)), "leaked: " + path);
                Check(r.Problem == null || !r.Problem.Contains(temp), "a refusal names no folder: " + r.Problem);
                Check((r.File != null) == (r.Status == 200), "an answer or a reason: " + path);
                return r;
            }

            Check(Get("src/a b.cs", 2).File is { First: 1, Total: 3, Line: 2, Path: "src/a b.cs" } f && f.Lines.SequenceEqual(new[] { "one", "two", "<script>alert(1)</script>" }), "a file with a space in its name");
            Check(Get(Path.Combine(root, "src", "a b.cs")).Status == 200 && Get(@"src\a b.cs").Status == 200 && Get("./src/a b.cs").Status == 200, "whole paths, and either slash");
            Check(Get("empty.txt").File is { Total: 0, Lines.Count: 0 }, "an empty file");
            Check(Get("src/a b.cs", 900).File.Line == 3 && Get("src/a b.cs", -5).File.Line == 0, "a line that isn't there");
            Check(Get("long.txt").File is { First: 1, Total: 7000, Lines.Count: RemoteFiles.MaxLines }, "a long file comes in parts");
            Check(Get("long.txt", 3500).File is { First: RemoteFiles.MaxLines + 1 } part && part.Lines[3500 - part.First] == "line 3500", "the part with the line");
            Check(Get("long.txt", 7000).File is { First: 6001, Lines.Count: 1000 }, "the last part");
            Check(Get("wide.txt").File.Lines[0].Length == RemoteFiles.MaxLineLength + 1, "a very long line is cut");
            Check(Get("wide-chars.txt").File.Lines[0] == "héllo" && Get("old.txt").File.Lines[0] == "näme", "other encodings");
            Check(Get("big.txt").Status == 413 && Get("pic.png").Status == 415, "too large, and not text");
            Check(Get("gone.txt").Status == 404 && Get("src").Status == 404, "missing, and a folder");
            Check(Get("notes.txt").Status == 403, "a private key in an ordinary file");
            foreach (var h in hidden) Check(Get(h).Status == 403 && Get(h.ToUpperInvariant()).Status == 403, "kept private: " + h);
            foreach (var fine in new[] { "src/TokenParser.cs", "src/token_parser.py", "src/Tokens.cs", "src/tokens.css", "docs/password-reset.md", "src/monkey.txt", "a~1.txt", "package.json" }) { Write(Path.Combine(root, fine), "fine"); Check(Get(fine).Status == 200, "an ordinary file: " + fine); }
            foreach (var bad in new[] { null, "", " ", "a\0b", "a\nb", new string('a', 2000) }) Check(Get(bad).Status == 400, "not a path: " + bad);

            foreach (var bad in new[] { "../outside/plain.txt", @"..\outside\plain.txt", "src/../../outside/plain.txt", "src/../src/a b.cs", "..", Path.Combine(outside, "plain.txt"), Path.Combine(temp, "my project 2", "x.txt"), "/etc/passwd", @"C:\Windows\win.ini", @"\\localhost\c$\x.txt", "//localhost/c$/x.txt" })
                Check(Get(bad).Status is 403 or 404 && Get(bad).File == null, "outside: " + bad);
            Check(Get("../outside/plain.txt").Problem == Get("../outside/nothing.txt").Problem && Get(Path.Combine(outside, "plain.txt")).Problem == Get(Path.Combine(outside, "nothing.txt")).Problem, "whether it exists isn't told");
            if (OperatingSystem.IsWindows())
                foreach (var bad in new[] { ".git./config", ".git /config", ".env.", ".env ", ".env::$DATA", "src/a b.cs:stream", ".env:x", "NUL", @"\\.\NUL", @"\\?\" + Path.Combine(root, ".env") })
                    Check(Get(bad).File == null, "another way to write it: " + bad);

            // The chat's project may be a folder of its worktree: all of that worktree, but nothing of a worktree the chat isn't in.
            var sub = new RemoteFolders(Path.Combine(root, "app"), root);
            Check(Get("x.txt", 0, sub).File.Path == "app/x.txt" && Get("src/a b.cs", 0, sub).Status == 200, "from the project's folder, then from the worktree");
            Check(Get("src/a b.cs", 0, new RemoteFolders(Path.Combine(root, "app"), null)).Status == 404 && Get(Path.Combine(outside, "plain.txt"), 0, new RemoteFolders(root, outside)).Status == 403, "only its own folder");

            // Folders with far more than a project in them.
            foreach (var wide in new[] { Platform.Home, Path.GetDirectoryName(Platform.Home), Path.GetPathRoot(root), Platform.DataDir, "relative", "", null, Path.Combine(root, "gone") })
                Check(Get("x.txt", 0, new RemoteFolders(wide, null)).Status == 403 && RemoteFiles.Openable(new RemoteFolders(wide, null), new[] { "x.txt" }).Count == 0, "too wide: " + wide);

            Links(root, outside, p => Get(p));
            Check(RemoteFiles.Openable(of, new[] { "src/a b.cs", ".env", "gone.txt", "../outside/plain.txt", "linked/plain.txt", "src", null, "empty.txt" }).SequenceEqual(new[] { "src/a b.cs", "empty.txt" }), "what can be linked");
        }
        finally
        {
            foreach (var link in new[] { "linked", "within", "wrapped" }.Select(n => Path.Combine(root, n))) if (Directory.Exists(link)) Directory.Delete(link);
            Directory.Delete(temp, true);
        }
    }

    static void Links(string root, string outside, Func<string, (RemoteFile File, int Status, string Problem)> get)
    {
        // A junction needs no special rights on Windows; a symlink there needs Developer Mode.
        void Folder(string name, string to)
        {
            var link = Path.Combine(root, name);
            if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, to); return; }
            using var p = Process.Start(new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "mklink", "/J", link, to }, CreateNoWindow = true, RedirectStandardOutput = true });
            p.WaitForExit();
            Check(Directory.Exists(link), "junction made: " + name);
        }
        Folder("linked", outside);
        Folder("within", Path.Combine(root, "src"));
        Folder("wrapped", Path.Combine(root, ".ssh"));
        Check(get("linked/plain.txt").Status == 403, "a linked folder that leads outside");
        Check(get("linked/nothing.txt") == get("linked/plain.txt") && get("linked/no/thing.txt").Status == 403, "nor whether something is there");
        Check(get("within/a b.cs").File?.Path == "src/a b.cs", "a link that stays inside shows where it leads");
        Check(get("wrapped/config").Status == 403, "a link to what's kept private");
        Check(RemoteFiles.Read(new RemoteFolders(Path.Combine(root, "linked"), null), "plain.txt", 0).File != null, "a chat whose own folder is a link works in where that leads");
        try
        {
            File.CreateSymbolicLink(Path.Combine(root, "link.txt"), Path.Combine(outside, "plain.txt"));
            File.CreateSymbolicLink(Path.Combine(root, "env.txt"), ".env");
            File.CreateSymbolicLink(Path.Combine(root, "loop.txt"), "loop.txt");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.WriteLine("  (file symlink checks skipped: this PC doesn't allow making them)"); return; }
        Check(get("link.txt").Status == 403 && get("env.txt").Status == 403, "file links to outside and to a secret");
        Check(get("loop.txt").File == null, "a link to itself");
        if (OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(root, "share.txt"), @"\\skreetos-test.invalid\share\a.txt");
            var clock = Stopwatch.StartNew();
            Check(get("share.txt").File == null && FileRefs.Real(Path.Combine(root, "share.txt")) == null && clock.Elapsed < TimeSpan.FromSeconds(2), "a link to a network share isn't followed");
        }
    }
}
