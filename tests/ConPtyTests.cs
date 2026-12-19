using System.Diagnostics;
using System.Text;
using SkreetOs;

// PtySession (ConPty.cs) and Shells: real shells in real pseudo consoles, every wait bounded so nothing can hang.
static class ConPtyTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // Starts a session that collects its output and signals its exit code.
    static (PtySession Pty, StringBuilder Text, ManualResetEventSlim Done, Func<int> Code) Run(string commandLine, string dir)
    {
        var pty = PtySession.Start(commandLine, dir, 80, 25);
        var text = new StringBuilder();
        var done = new ManualResetEventSlim();
        int code = int.MinValue;
        pty.Output += (buf, n) => { lock (text) text.Append(Encoding.UTF8.GetString(buf, 0, n)); };
        pty.Exited += c => { code = c; done.Set(); };
        return (pty, text, done, () => code);
    }

    static string Read(StringBuilder text) { lock (text) return text.ToString(); }

    public static void Run(string tempDir)
    {
        var dir = Directory.CreateDirectory(Path.Combine(tempDir, "pty")).FullName;

        // A one-shot command: its output arrives and it exits cleanly.
        var echo = Run("cmd.exe /c echo hello-pty", dir);
        using (echo.Pty)
        {
            Check(echo.Done.Wait(10000), "cmd /c echo exits");
            Check(Read(echo.Text).Contains("hello-pty"), "cmd /c echo output reaches Output: " + Read(echo.Text));
            Check(echo.Code() == 0 && echo.Pty.ExitCode == 0 && echo.Pty.HasExited, "cmd /c echo exit code 0");
        }

        // An interactive shell driven through Write, with a resize along the way.
        var shell = Run("cmd.exe", dir);
        using (shell.Pty)
        {
            Check(shell.Pty.ProcessId > 0, "ProcessId is set");
            shell.Pty.Resize(120, 40);
            shell.Pty.Resize(0, -3);   // clamped, not thrown
            shell.Pty.Write("echo abc\r\n");
            var until = DateTime.UtcNow.AddSeconds(10);
            while (!Read(shell.Text).Contains("abc") && DateTime.UtcNow < until) Thread.Sleep(50);
            Check(Read(shell.Text).Contains("abc"), "Interactive echo output");
            shell.Pty.Write("exit 5\r\n");
            Check(shell.Done.Wait(10000), "Interactive cmd exits");
            Check(shell.Code() == 5 && shell.Pty.ExitCode == 5, "exit 5 gives exit code 5, got " + shell.Code());
            shell.Pty.Write("ignored after exit\r\n");
        }

        // Disposing a running shell returns at once and the process goes away.
        var running = Run("cmd.exe", dir);
        int pid = running.Pty.ProcessId;
        var proc = Process.GetProcessById(pid);
        var clock = Stopwatch.StartNew();
        running.Pty.Dispose();
        running.Pty.Dispose();   // idempotent
        Check(clock.ElapsedMilliseconds < 3000, "Dispose returns quickly");
        Check(proc.WaitForExit(3000), "Dispose kills the shell");
        running.Pty.Resize(10, 10);   // ignored after dispose
        running.Pty.Write("x");

        // Bad folders are refused.
        bool threw = false;
        try { PtySession.Start("cmd.exe", Path.Combine(dir, "missing"), 80, 25).Dispose(); }
        catch (ArgumentException) { threw = true; }
        Check(threw, "Missing working folder throws ArgumentException");

        // Shells: the default exists on disk.
        var shells = Shells.Available();
        Check(shells.Count > 0 && shells.Any(s => s.Name == "Command Prompt"), "Shells lists cmd");
        var def = Shells.Default().CommandLine;
        var exe = def.StartsWith('"') ? def.Substring(1, def.IndexOf('"', 1) - 1) : def.Split(' ')[0];
        Check(File.Exists(exe), "Default shell exists: " + exe);
    }
}
