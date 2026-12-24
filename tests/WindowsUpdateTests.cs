using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using SkreetOs;

// The Windows updater's status, step by step with fake Git and build steps, and the question before a running terminal command ends.
static class WindowsUpdateTests
{
    const string Sha = "0123456789abcdef0123456789abcdef01234567";

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task Run(string temp)
    {
        var app = Directory.CreateDirectory(Path.Combine(temp, "updates", "App")).FullName;
        async Task<(List<UpdateStatus> Seen, string Skip, int Builds)> One(Func<string, Task<string>> fetch, Exception build = null, bool ready = false)
        {
            var seen = new List<UpdateStatus>();
            int builds = 0;
            var skip = await WindowsUpdates.CheckAsync(app, "before", fetch, (script, sha) =>
            {
                Check(File.Exists(script) && sha == Sha, "The build gets the checkout");
                builds++;
                return build == null ? Task.CompletedTask : Task.FromException(build);
            }, () => ready, new UpdateReporter(seen.Add), CancellationToken.None);
            Check(!Directory.EnumerateFileSystemEntries(app).Any(), "The checkout is cleaned up");
            Check(seen.All(s => s.CheckedUtc != null && !(s.Label + s.Detail).Contains("ghp_") && !(s.Label + s.Detail).Contains("CS1002")), "No tool output");
            return (seen, skip, builds);
        }
        Func<string, Task<string>> Source(string script) => dir =>
        {
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "build.ps1");
            File.WriteAllText(file, script);
            File.SetAttributes(file, FileAttributes.ReadOnly);   // as Git's pack files are
            return Task.FromResult(Sha);
        };
        static string Of(List<UpdateStatus> seen) => string.Join(",", seen.Select(s => s.State + (s.Problem == UpdateProblem.None ? "" : ":" + s.Problem)));

        var same = await One(_ => Task.FromResult<string>(null));
        Check(Of(same.Seen) == "UpToDate" && same.Skip == "before", "Up to date: " + Of(same.Seen));
        var good = await One(Source("param($StageFor)"));
        Check(Of(good.Seen) == "Building,Ready" && good.Builds == 1, "Building, then ready: " + Of(good.Seen));
        var staged = await One(Source("param($StageFor)"), ready: true);
        Check(Of(staged.Seen) == "Ready" && staged.Builds == 0, "A build that's already waiting wins");
        var old = await One(Source("param()"));
        Check(Of(old.Seen) == "Failed:Incompatible" && old.Skip == Sha && old.Builds == 0, "Can't be staged, and is skipped next time");
        var none = await One(dir => { Directory.CreateDirectory(dir); return Task.FromResult(Sha); });
        Check(Of(none.Seen) == "Failed:Incompatible" && none.Skip == Sha, "Without a build script it's skipped next time too: " + Of(none.Seen));
        var broken = await One(Source("param($StageFor)"), new UpdateException(UpdateProblem.None, UpdateStatusTests.Leak));
        Check(Of(broken.Seen) == "Building,Failed:Build" && broken.Skip == "before", "A failed build: " + Of(broken.Seen));
        var slow = await One(Source("param($StageFor)"), new OperationCanceledException());
        Check(Of(slow.Seen) == "Building,Failed:TimedOut", "A build that took too long");
        var offline = await One(_ => Task.FromException<string>(new UpdateException(UpdateProblem.None, UpdateStatusTests.Leak)));
        Check(Of(offline.Seen) == "Failed:GitHub", "GitHub can't be read");
        Check(WindowsUpdates.Status.State == UpdateState.Off, "Nothing updates itself outside an App folder");

        Terminals(temp);
        Dialog();
    }

    // Real shells: idle ones don't count, a command does, and what a finished command left behind doesn't.
    static void Terminals(string temp)
    {
        var dir = Directory.CreateDirectory(Path.Combine(temp, "running")).FullName;
        static bool Until(Func<bool> done)
        {
            for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 20000; Thread.Sleep(50)) if (done()) return true;
            return false;
        }
        foreach (var (name, command) in Shells.Available())
        {
            var text = new System.Text.StringBuilder();
            using var pty = PtySession.Start(command.Contains("cmd.exe", StringComparison.OrdinalIgnoreCase) ? command : command + " -NoProfile", dir, 100, 30);
            pty.Output += (b, n) =>
            {
                var s = System.Text.Encoding.UTF8.GetString(b, 0, n);
                lock (text) text.Append(s);
                if (s.Contains("\x1b[6n")) pty.Write("\x1b[1;1R");   // the terminal answers where the cursor is
            };
            string Text() { lock (text) return text.ToString(); }
            pty.Write(command.Contains("cmd.exe", StringComparison.OrdinalIgnoreCase) ? "echo re^ady\r" : "'re' + 'ady'\r");   // not in the echo of what's typed
            Check(Until(() => Text().Contains("ready")), name + " starts: " + Text());
            Check(Until(() => pty.Running().Count == 0), name + " is idle at its prompt: " + string.Join(",", pty.Running()));
            pty.Write("ping -n 60 127.0.0.1\r");
            Check(Until(() => pty.Running().Any(p => p.Equals("ping.exe", StringComparison.OrdinalIgnoreCase))), name + " runs a command: " + string.Join(",", pty.Running()));
            pty.Write("\x03");
            Check(Until(() => pty.Running().Count == 0), name + " is idle again after Ctrl+C: " + string.Join(",", pty.Running()));
        }

        // cmd ends after starting ping: ping's parent is gone, as with a build server, so an idle shell stays idle.
        using (var pty = PtySession.Start("cmd.exe", dir, 100, 30))
        {
            var marker = "ping-left-" + Guid.NewGuid().ToString("N");
            pty.Write($"cmd /c \"start /b ping -n 60 127.0.0.1 > {marker}\"\r");
            Check(Until(() => File.Exists(Path.Combine(dir, marker))), "The leftover starts");
            Check(Until(() => pty.Running().Count == 0), "A leftover of a finished command doesn't count: " + string.Join(",", pty.Running()));
        }

        // The shell itself is gone but a program it started with a console of its own isn't; closing the terminal still ends that one.
        var left = PtySession.Start("powershell.exe -NoProfile -Command \"Start-Process ping '-n 60 127.0.0.1' -WindowStyle Hidden\"", dir, 100, 30);
        Check(Until(() => left.HasExited), "The shell exits");
        Check(Until(() => left.Running().Count == 1), "What an exited shell started counts");
        left.Dispose();
        Check(left.Running().Count == 0, "Nothing after Dispose");
    }

    static void Dialog()
    {
        Exception problem = null;
        var thread = new Thread(() =>
        {
            try
            {
                foreach (bool restart in new[] { true, false })
                {
                    var one = TerminalWarning.Build(new[] { "node.exe · pwsh in app" }, restart, _ => System.Windows.Media.Brushes.Gray);
                    var panel = (StackPanel)one.Content;
                    var text = string.Join("\n", panel.Children.OfType<TextBlock>().Select(t => t.Text));
                    var buttons = panel.Children.OfType<WrapPanel>().Single().Children.OfType<Button>().ToList();
                    Check(text.Contains("node.exe · pwsh in app") && text.Contains(restart ? "Restarting" : "Quitting"), "It names the command: " + text);
                    Check((string)buttons[0].Content == (restart ? "Restart anyway" : "Quit anyway") && !buttons[0].IsDefault, "Going on is a choice");
                    Check((string)buttons[1].Content == "Cancel" && buttons[1].IsDefault && buttons[1].IsCancel, "Cancel is the default");
                }
                var many = (StackPanel)TerminalWarning.Build(Enumerable.Range(1, 9).Select(i => "p" + i).ToList(), true, _ => System.Windows.Media.Brushes.Gray).Content;
                Check(many.Children.OfType<TextBlock>().ElementAt(1).Text.EndsWith("p6\nand 3 more"), "A long list is cut");
            }
            catch (Exception ex) { problem = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (problem != null) throw new InvalidOperationException("Terminal warning: " + problem.Message, problem);
    }
}
