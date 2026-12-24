using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace SkreetOs
{
    // One shell running in a Windows pseudo console (ConPTY). Bytes typed go in through Write; the VT stream the
    // console renders comes out through Output on a background reader thread. The shell runs in a kill-on-close Job
    // Object, so it and everything it started die with the session or with SkreetOs. Output that arrives before anyone
    // subscribes is held (up to a cap) and handed to the first subscriber, so a fast command's output is never lost.
    public sealed class PtySession : IDisposable
    {
        const int PendingCap = 1 << 20;

        readonly object writeLock = new object();
        readonly object pcLock = new object();
        readonly object eventLock = new object();

        IntPtr pseudoConsole;
        int pcClosed;
        FileStream input;
        FileStream output;
        SafeProcessHandle process;
        SafeJobHandle job;
        Thread reader;
        volatile bool exited;
        volatile bool disposed;
        int? exitCode;
        bool exitRaised;

        Action<byte[], int> outputHandlers;
        Action<int> exitedHandlers;
        List<byte[]> pending = new List<byte[]>();
        int pendingBytes;

        public int ProcessId { get; private set; }
        public bool HasExited => exited;
        public int? ExitCode => exitCode;

        public event Action<byte[], int> Output
        {
            add
            {
                lock (eventLock)
                {
                    outputHandlers += value;
                    // The first subscriber gets whatever arrived before it.
                    if (pending != null && value != null)
                    {
                        var held = pending;
                        pending = null;
                        foreach (var chunk in held) value(chunk, chunk.Length);
                    }
                }
            }
            remove { lock (eventLock) outputHandlers -= value; }
        }

        public event Action<int> Exited
        {
            add
            {
                bool late;
                int code;
                lock (eventLock)
                {
                    late = exitRaised;
                    code = exitCode ?? -1;
                    if (!late) exitedHandlers += value;
                }
                // Subscribing after the exit was announced still hears about it.
                if (late) value?.Invoke(code);
            }
            remove { lock (eventLock) exitedHandlers -= value; }
        }

        PtySession() { }

        public static PtySession Start(string commandLine, string workingDir, int cols, int rows, IDictionary<string, string> env = null)
        {
            if (string.IsNullOrWhiteSpace(commandLine)) throw new ArgumentException("No command line to run.", nameof(commandLine));
            if (string.IsNullOrEmpty(workingDir) || !Directory.Exists(workingDir))
                throw new ArgumentException($"The working folder does not exist: {workingDir}", nameof(workingDir));

            var s = new PtySession();
            try
            {
                s.Launch(commandLine, Path.GetFullPath(workingDir), Math.Max(1, cols), Math.Max(1, rows), env);
                return s;
            }
            catch
            {
                s.Dispose();
                throw;
            }
        }

        void Launch(string commandLine, string workingDir, int cols, int rows, IDictionary<string, string> env)
        {
            // Two pipes: we write inWrite, the console reads inRead; the console writes outWrite, we read outRead.
            if (!Native.CreatePipe(out var inRead, out var inWrite, IntPtr.Zero, 0)) throw Fail("CreatePipe");
            if (!Native.CreatePipe(out var outRead, out var outWrite, IntPtr.Zero, 0))
            {
                inRead.Dispose();
                inWrite.Dispose();
                throw Fail("CreatePipe");
            }

            IntPtr attrList = IntPtr.Zero;
            IntPtr envBlock = IntPtr.Zero;
            try
            {
                int hr = Native.CreatePseudoConsole(new Native.COORD((short)Math.Min(cols, short.MaxValue), (short)Math.Min(rows, short.MaxValue)),
                    inRead, outWrite, 0, out pseudoConsole);
                if (hr != 0) throw new InvalidOperationException($"Could not create a pseudo console (0x{hr:X8}). ConPTY needs Windows 10 1809 or later.");

                input = new FileStream(inWrite, FileAccess.Write, 0, false);
                output = new FileStream(outRead, FileAccess.Read, 0, false);

                // The attribute list that attaches the child to the pseudo console.
                IntPtr size = IntPtr.Zero;
                Native.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
                attrList = Marshal.AllocHGlobal(size);
                if (!Native.InitializeProcThreadAttributeList(attrList, 1, 0, ref size))
                {
                    Marshal.FreeHGlobal(attrList);
                    attrList = IntPtr.Zero;
                    throw Fail("InitializeProcThreadAttributeList");
                }
                if (!Native.UpdateProcThreadAttribute(attrList, 0, (IntPtr)Native.PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                        pseudoConsole, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                    throw Fail("UpdateProcThreadAttribute");

                // STARTF_USESTDHANDLES with null handles and no inheritance: the child must not get our std handles,
                // or its output would bypass the pseudo console.
                var si = new Native.STARTUPINFOEX();
                si.StartupInfo.cb = Marshal.SizeOf<Native.STARTUPINFOEX>();
                si.StartupInfo.dwFlags = Native.STARTF_USESTDHANDLES;
                si.lpAttributeList = attrList;

                envBlock = Marshal.StringToHGlobalUni(BuildEnvironment(env));
                var cmd = new StringBuilder(commandLine, commandLine.Length + 1);   // CreateProcessW may write to it
                uint flags = Native.EXTENDED_STARTUPINFO_PRESENT | Native.CREATE_UNICODE_ENVIRONMENT | Native.CREATE_SUSPENDED;
                if (!Native.CreateProcessW(null, cmd, IntPtr.Zero, IntPtr.Zero, false, flags, envBlock, workingDir, ref si, out var pi))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new InvalidOperationException($"Could not start \"{commandLine}\": {new Win32Exception(err).Message}");
                }

                process = new SafeProcessHandle(pi.hProcess, true);
                ProcessId = pi.dwProcessId;

                // Into the job before the first instruction runs, so nothing it starts escapes.
                job = CreateKillOnCloseJob();
                if (job != null && !Native.AssignProcessToJobObject(job, pi.hProcess))
                {
                    job.Dispose();
                    job = null;
                }
                Native.ResumeThread(pi.hThread);
                Native.CloseHandle(pi.hThread);
            }
            finally
            {
                if (attrList != IntPtr.Zero)
                {
                    Native.DeleteProcThreadAttributeList(attrList);
                    Marshal.FreeHGlobal(attrList);
                }
                if (envBlock != IntPtr.Zero) Marshal.FreeHGlobal(envBlock);
                // The console has its own copies of these ends now.
                inRead.Dispose();
                outWrite.Dispose();
            }

            reader = new Thread(ReadLoop) { IsBackground = true, Name = "PtySession reader" };
            reader.Start();
            new Thread(WaitForExit) { IsBackground = true, Name = "PtySession exit" }.Start();
        }

        // The current environment, plus env, plus the terminal variables, as a sorted double-null-terminated block.
        static string BuildEnvironment(IDictionary<string, string> env)
        {
            var vars = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
                if (e.Key is string k && k.Length > 0) vars[k] = e.Value as string ?? "";
            if (env != null)
                foreach (var kv in env)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    if (kv.Value == null) vars.Remove(kv.Key);
                    else vars[kv.Key] = kv.Value;
                }
            vars["TERM"] = "xterm-256color";
            vars["COLORTERM"] = "truecolor";

            var sb = new StringBuilder();
            foreach (var kv in vars) sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
            sb.Append('\0');
            return sb.ToString();
        }

        static SafeJobHandle CreateKillOnCloseJob()
        {
            var h = Native.CreateJobObjectW(IntPtr.Zero, null);
            if (h.IsInvalid) return null;
            var info = new Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = Native.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            int len = Marshal.SizeOf<Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr p = Marshal.AllocHGlobal(len);
            try
            {
                Marshal.StructureToPtr(info, p, false);
                if (!Native.SetInformationJobObject(h, Native.JobObjectExtendedLimitInformation, p, (uint)len))
                {
                    h.Dispose();
                    return null;
                }
            }
            finally { Marshal.FreeHGlobal(p); }
            return h;
        }

        void ReadLoop()
        {
            var buffer = new byte[16 * 1024];
            try
            {
                while (true)
                {
                    int n;
                    try { n = output.Read(buffer, 0, buffer.Length); }
                    catch (IOException) { break; }
                    catch (ObjectDisposedException) { break; }
                    if (n <= 0) break;
                    Deliver(buffer, n);
                }
            }
            finally
            {
                try { output.Dispose(); } catch { }
            }
        }

        void Deliver(byte[] buffer, int n)
        {
            lock (eventLock)
            {
                if (pending != null)
                {
                    // Nobody listening yet: keep a copy (bounded), the first subscriber gets it.
                    if (pendingBytes + n <= PendingCap)
                    {
                        pending.Add(buffer.AsSpan(0, n).ToArray());
                        pendingBytes += n;
                    }
                    return;
                }
                try { outputHandlers?.Invoke(buffer, n); }
                catch { }   // a faulty handler must not kill the reader
            }
        }

        void WaitForExit()
        {
            int code = -1;
            try
            {
                Native.WaitForSingleObject(process, Native.INFINITE);
                if (Native.GetExitCodeProcess(process, out uint c)) code = unchecked((int)c);
            }
            catch { }
            exitCode = code;
            exited = true;
            try { inbox.CompleteAdding(); } catch { }   // ends the writer thread

            // Closing the console flushes its last frame and breaks the output pipe, which ends the reader.
            ClosePseudoConsole();
            reader?.Join(5000);

            lock (writeLock)
            {
                try { input?.Dispose(); } catch { }
            }
            try { process?.Dispose(); } catch { }

            Action<int> handlers;
            lock (eventLock)
            {
                exitRaised = true;
                handlers = exitedHandlers;
                exitedHandlers = null;
            }
            try { handlers?.Invoke(code); } catch { }
        }

        // Once only. Can block until the output pipe is drained, so never call it on the UI thread.
        void ClosePseudoConsole()
        {
            if (Interlocked.Exchange(ref pcClosed, 1) != 0) return;
            IntPtr pc;
            lock (pcLock)
            {
                pc = pseudoConsole;
                pseudoConsole = IntPtr.Zero;
            }
            if (pc != IntPtr.Zero) Native.ClosePseudoConsole(pc);
        }

        public void Write(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var bytes = Encoding.UTF8.GetBytes(text);
            Write(bytes, 0, bytes.Length);
        }

        // Input is queued and written by its own thread: the pipe holds only a few KB, so writing a big paste straight
        // from the UI thread would freeze the app until a busy shell reads it.
        readonly System.Collections.Concurrent.BlockingCollection<byte[]> inbox = new();
        int writerStarted;

        public void Write(byte[] data, int offset, int count)
        {
            if (data == null || count <= 0 || exited || disposed) return;
            var copy = new byte[count];
            System.Buffer.BlockCopy(data, offset, copy, 0, count);
            try { inbox.Add(copy); } catch (InvalidOperationException) { return; }   // completed: the session is over
            if (Interlocked.Exchange(ref writerStarted, 1) == 0)
                new Thread(WriteLoop) { IsBackground = true, Name = "PtySession writer" }.Start();
        }

        void WriteLoop()
        {
            try
            {
                foreach (var chunk in inbox.GetConsumingEnumerable())
                {
                    lock (writeLock)
                    {
                        if (exited || disposed || input == null) return;
                        try
                        {
                            input.Write(chunk, 0, chunk.Length);
                            input.Flush();
                        }
                        catch (IOException) { return; }
                        catch (ObjectDisposedException) { return; }
                    }
                }
            }
            catch (ObjectDisposedException) { }
        }

        public void Resize(int cols, int rows)
        {
            if (disposed) return;
            var size = new Native.COORD((short)Math.Clamp(cols, 1, short.MaxValue), (short)Math.Clamp(rows, 1, short.MaxValue));
            lock (pcLock)
            {
                if (pseudoConsole != IntPtr.Zero) Native.ResizePseudoConsole(pseudoConsole, size);
            }
        }

        // The names of the programs the shell itself started that are still running, like "node.exe". Empty at a prompt.
        // Only direct children: a command the shell waits for always is one, while what a finished command left behind (a
        // compiler's build server, Git's file watcher) isn't. They must also be in the job, which rules out a stranger whose
        // long-gone parent had this shell's id. When Windows won't say, there may be something, so it counts.
        public IReadOnlyList<string> Running()
        {
            if (disposed || ProcessId == 0 || (job == null && exited)) return Array.Empty<string>();
            using var all = Native.CreateToolhelp32Snapshot(Native.TH32CS_SNAPPROCESS, 0);
            var entry = new Native.PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<Native.PROCESSENTRY32W>() };
            if (all.IsInvalid || !Native.Process32FirstW(all, ref entry)) return new[] { "a program" };
            var names = new List<string>();
            do
            {
                if (entry.th32ParentProcessID != (uint)ProcessId || entry.cntThreads == 0 || IsConsoleHost(entry.szExeFile)) continue;
                if (IsMine(entry.th32ProcessID)) names.Add(entry.szExeFile);
            } while (Native.Process32NextW(all, ref entry));
            return names;
        }

        static bool IsConsoleHost(string exe) =>
            exe.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase) || exe.Equals("OpenConsole.exe", StringComparison.OrdinalIgnoreCase);

        bool IsMine(uint pid)
        {
            using var p = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION | Native.SYNCHRONIZE, false, pid);
            if (p.IsInvalid) return Marshal.GetLastWin32Error() != Native.ERROR_INVALID_PARAMETER;   // that one means it just ended
            if (Native.WaitForSingleObject(p, 0) == 0) return false;
            return job == null || !Native.IsProcessInJob(p, job, out bool inside) || inside;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { inbox.CompleteAdding(); } catch { }

            // Kill the shell and everything it started; the exit thread then closes the console and raises Exited.
            if (job != null)
            {
                Native.TerminateJobObject(job, 1);
                job.Dispose();
            }
            if (!exited && process != null && !process.IsClosed)
            {
                try { Native.TerminateProcess(process, 1); } catch { }
            }

            if (process == null)
            {
                // Start failed before the process existed: tidy up here (still off the caller's thread).
                lock (writeLock)
                {
                    try { input?.Dispose(); } catch { }
                }
                Task.Run(() =>
                {
                    ClosePseudoConsole();
                    try { output?.Dispose(); } catch { }
                });
                return;
            }

            // In case the process somehow lingers, close the console anyway so the reader ends.
            Task.Run(ClosePseudoConsole);
        }

        static InvalidOperationException Fail(string what) =>
            new InvalidOperationException($"{what} failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");

        sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public SafeJobHandle() : base(true) { }
            protected override bool ReleaseHandle() => Native.CloseHandle(handle);
        }

        static class Native
        {
            public const int PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;
            public const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
            public const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
            public const uint CREATE_SUSPENDED = 0x00000004;
            public const int STARTF_USESTDHANDLES = 0x00000100;
            public const uint INFINITE = 0xFFFFFFFF;
            public const int JobObjectExtendedLimitInformation = 9;
            public const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

            [StructLayout(LayoutKind.Sequential)]
            public struct COORD
            {
                public short X;
                public short Y;
                public COORD(short x, short y) { X = x; Y = y; }
            }

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            public struct STARTUPINFO
            {
                public int cb;
                public string lpReserved;
                public string lpDesktop;
                public string lpTitle;
                public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
                public short wShowWindow, cbReserved2;
                public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct STARTUPINFOEX
            {
                public STARTUPINFO StartupInfo;
                public IntPtr lpAttributeList;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct PROCESS_INFORMATION
            {
                public IntPtr hProcess;
                public IntPtr hThread;
                public int dwProcessId;
                public int dwThreadId;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                public long PerProcessUserTimeLimit;
                public long PerJobUserTimeLimit;
                public uint LimitFlags;
                public UIntPtr MinimumWorkingSetSize;
                public UIntPtr MaximumWorkingSetSize;
                public uint ActiveProcessLimit;
                public UIntPtr Affinity;
                public uint PriorityClass;
                public uint SchedulingClass;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct IO_COUNTERS
            {
                public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
                public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
            }

            [StructLayout(LayoutKind.Sequential)]
            public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
                public IO_COUNTERS IoInfo;
                public UIntPtr ProcessMemoryLimit;
                public UIntPtr JobMemoryLimit;
                public UIntPtr PeakProcessMemoryUsed;
                public UIntPtr PeakJobMemoryUsed;
            }

            public const uint TH32CS_SNAPPROCESS = 2;
            public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, SYNCHRONIZE = 0x00100000;
            public const int ERROR_INVALID_PARAMETER = 87;

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            public struct PROCESSENTRY32W
            {
                public uint dwSize, cntUsage, th32ProcessID;
                public UIntPtr th32DefaultHeapID;
                public uint th32ModuleID, cntThreads, th32ParentProcessID;
                public int pcPriClassBase;
                public uint dwFlags;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
            }

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern SafeFileHandle CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            public static extern bool Process32FirstW(SafeFileHandle hSnapshot, ref PROCESSENTRY32W lppe);

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            public static extern bool Process32NextW(SafeFileHandle hSnapshot, ref PROCESSENTRY32W lppe);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool IsProcessInJob(SafeProcessHandle hProcess, SafeJobHandle hJob, out bool result);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, IntPtr lpPipeAttributes, int nSize);

            [DllImport("kernel32.dll")]
            public static extern int CreatePseudoConsole(COORD size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);

            [DllImport("kernel32.dll")]
            public static extern int ResizePseudoConsole(IntPtr hPC, COORD size);

            [DllImport("kernel32.dll")]
            public static extern void ClosePseudoConsole(IntPtr hPC);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue,
                IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

            [DllImport("kernel32.dll")]
            public static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            public static extern bool CreateProcessW(string lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes,
                IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string lpCurrentDirectory,
                ref STARTUPINFOEX lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern uint ResumeThread(IntPtr hThread);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool CloseHandle(IntPtr hObject);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern uint WaitForSingleObject(SafeProcessHandle hHandle, uint dwMilliseconds);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool GetExitCodeProcess(SafeProcessHandle hProcess, out uint lpExitCode);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool TerminateProcess(SafeProcessHandle hProcess, uint uExitCode);

            [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            public static extern SafeJobHandle CreateJobObjectW(IntPtr lpJobAttributes, string lpName);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool SetInformationJobObject(SafeJobHandle hJob, int infoClass, IntPtr lpInfo, uint cbInfoLength);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool AssignProcessToJobObject(SafeJobHandle hJob, IntPtr hProcess);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool TerminateJobObject(SafeJobHandle hJob, uint uExitCode);
        }
    }

    // The shells this PC can run in a terminal, best first. Command lines use full quoted paths so they work
    // whatever PATH the session ends up with.
    public static class Shells
    {
        public static IReadOnlyList<(string Name, string CommandLine)> Available()
        {
            var list = new List<(string, string)>();
            var pwsh = FindPwsh();
            if (pwsh != null) list.Add(("PowerShell 7", $"\"{pwsh}\" -NoLogo"));

            var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var winPs = Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (File.Exists(winPs)) list.Add(("Windows PowerShell", $"\"{winPs}\" -NoLogo"));

            var cmd = Environment.GetEnvironmentVariable("ComSpec");
            if (string.IsNullOrEmpty(cmd) || !File.Exists(cmd)) cmd = Path.Combine(system, "cmd.exe");
            list.Add(("Command Prompt", $"\"{cmd}\""));
            return list;
        }

        public static (string Name, string CommandLine) Default() => Available()[0];

        // pwsh.exe on PATH first (that's the one the user chose), then the newest under Program Files\PowerShell.
        static string FindPwsh()
        {
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    var p = Path.Combine(dir.Trim().Trim('"'), "pwsh.exe");
                    if (File.Exists(p)) return Path.GetFullPath(p);
                }
                catch (ArgumentException) { }
            }
            foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetEnvironmentVariable("ProgramW6432") })
            {
                if (string.IsNullOrEmpty(root)) continue;
                var ps = Path.Combine(root, "PowerShell");
                if (!Directory.Exists(ps)) continue;
                var best = Directory.GetDirectories(ps)
                    .Select(d => (Dir: d, Ver: FolderVersion(Path.GetFileName(d))))
                    .Where(x => File.Exists(Path.Combine(x.Dir, "pwsh.exe")))
                    .OrderByDescending(x => x.Ver)
                    .FirstOrDefault();
                if (best.Dir != null) return Path.Combine(best.Dir, "pwsh.exe");
            }
            return null;
        }

        // "7", "7.4" or "7-preview" -> a comparable version; anything else sorts last.
        static Version FolderVersion(string name)
        {
            var s = name.Split('-')[0];
            if (int.TryParse(s, out int major)) return new Version(major, 0);
            return Version.TryParse(s, out var v) ? v : new Version(0, 0);
        }
    }
}
