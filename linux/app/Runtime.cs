using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    // The settings the shared engine asks for as App.Config (in the Windows app, App.xaml.cs has it).
    internal static class App
    {
        public static AppConfig Config { get; set; } = new();
    }

    // The one thread that owns agents, tasks and settings, like the window's thread in the Windows app: web requests,
    // CLI output and timers all come here, so nothing below needs locks.
    internal sealed class MainLoop : SynchronizationContext
    {
        readonly BlockingCollection<(SendOrPostCallback Run, object State)> work = new();

        public override void Post(SendOrPostCallback d, object state)
        {
            try { work.Add((d, state)); } catch (InvalidOperationException) { }   // shutting down
        }

        public override void Send(SendOrPostCallback d, object state)
        {
            if (Current == this) { d(state); return; }
            Do(() => { d(state); return true; }).GetAwaiter().GetResult();
        }

        public void Post(Action run) => Post(_ => run(), null);

        public Task<T> Do<T>(Func<T> run) => Do(() => Task.FromResult(run()));

        public Task<T> Do<T>(Func<Task<T>> run)
        {
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(async _ =>
            {
                try { done.TrySetResult(await run()); }
                catch (Exception ex) { done.TrySetException(ex); }
            }, null);
            return done.Task;
        }

        // Runs on the calling thread until stop.
        public void Run(CancellationToken stop)
        {
            var before = Current;
            SetSynchronizationContext(this);
            try
            {
                foreach (var (run, state) in work.GetConsumingEnumerable(stop))
                    try { run(state); }
                    catch (Exception ex) { Console.Error.WriteLine("SkreetOs: " + ex); }
            }
            catch (OperationCanceledException) { }
            finally { SetSynchronizationContext(before); }
        }
    }

    // The engine's SQLite calls name winsqlite3.dll, which only Windows has. Elsewhere they go to the SQLite that comes
    // with this app (the SQLitePCLRaw.lib.e_sqlite3 package), else to the system's.
    internal static class SqliteLibrary
    {
#pragma warning disable CA2255   // a module initializer in an app: it must be in place before the first call
        [ModuleInitializer]
#pragma warning restore CA2255
        internal static void Register() => NativeLibrary.SetDllImportResolver(typeof(SqliteDb).Assembly, (name, assembly, _) =>
        {
            if (name != "winsqlite3.dll" || OperatingSystem.IsWindows()) return IntPtr.Zero;
            foreach (var library in new[] { "e_sqlite3", "libsqlite3.so.0", "libsqlite3.so" })
                if (NativeLibrary.TryLoad(library, assembly, null, out var handle)) return handle;
            return IntPtr.Zero;
        });
    }

    internal static class Browser
    {
        // Opens the page in $SKREETOS_BROWSER, else the desktop's default browser. False when there's nothing to open it with.
        public static bool Open(string url)
        {
            try
            {
                if (OperatingSystem.IsWindows()) { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); return true; }
                var chosen = Environment.GetEnvironmentVariable("SKREETOS_BROWSER");
                var program = string.IsNullOrWhiteSpace(chosen) ? CliLauncher.Find("xdg-open") : Path.IsPathRooted(chosen) ? chosen : CliLauncher.Find(chosen);
                if (program == null) return false;
                Process.Start(new ProcessStartInfo(program) { ArgumentList = { url }, UseShellExecute = false })?.Dispose();
                return true;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return false; }
        }
    }

    // Starting SkreetOs while it runs asks the running one to open its window again, instead of starting a second.
    internal static class RunningCopy
    {
        static string Name => Platform.PipeName("skreetos-open-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Platform.DataDir))).Substring(0, 12));

        // The running copy's answer (its address), or null when there is none.
        public static string Ask(string command)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", Name, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                pipe.Connect(300);
                pipe.Write(Encoding.UTF8.GetBytes(command + "\n"));
                pipe.Flush();
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                return ReadLine(pipe, limit.Token).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or OperationCanceledException) { return null; }
        }

        public static async Task Listen(Func<string, Task<string>> answer, CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await using var pipe = new NamedPipeServerStream(Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(stop);
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    limit.CancelAfter(TimeSpan.FromSeconds(5));
                    var reply = await answer(await ReadLine(pipe, limit.Token));
                    await pipe.WriteAsync(Encoding.UTF8.GetBytes(reply + "\n"), limit.Token);
                    await pipe.FlushAsync(limit.Token);
                    _ = await pipe.ReadAsync(new byte[1], limit.Token);   // until the other side has read it and hung up
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    try { await Task.Delay(500, stop); } catch (OperationCanceledException) { }
                }
            }
        }

        static async Task<string> ReadLine(PipeStream pipe, CancellationToken stop)
        {
            var buffer = new byte[1024];
            int total = 0, n;
            while (total < buffer.Length && (n = await pipe.ReadAsync(buffer.AsMemory(total), stop)) > 0)
            {
                total += n;
                int end = Array.IndexOf(buffer, (byte)'\n', 0, total);
                if (end >= 0) return Encoding.UTF8.GetString(buffer, 0, end);
            }
            return null;
        }
    }
}
