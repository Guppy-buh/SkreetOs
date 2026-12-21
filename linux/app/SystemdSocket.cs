using System;
using System.Runtime.InteropServices;

namespace SkreetOs
{
    // A port that systemd opened as root and hands to the hub (linux/skreetos@personal.socket, docs/SYNC.md 5.2). It stays taken while
    // the hub is down, so a program of the other Linux user can't listen there instead.
    internal static class SystemdSocket
    {
        const int First = 3, SetFlags = 2, CloseOnExec = 1;   // SD_LISTEN_FDS_START, F_SETFD, FD_CLOEXEC

        [DllImport("libc")] static extern int getppid();
        [DllImport("libc", SetLastError = true)] static extern int fcntl(int fd, int command, int argument);

        // The named socket, or null when systemd gave none. Call it once, before anything else is started: from then on no agent or
        // other program started here gets the socket or hears about it.
        public static ulong? Take(string name)
        {
            if (!OperatingSystem.IsLinux()) return null;
            string Read(string variable) => Environment.GetEnvironmentVariable(variable);
            var (count, index) = Find(Read("LISTEN_PID"), Read("LISTEN_FDS"), Read("LISTEN_FDNAMES"), Environment.ProcessId, getppid(), name);
            foreach (var variable in new[] { "LISTEN_PID", "LISTEN_FDS", "LISTEN_FDNAMES" }) Environment.SetEnvironmentVariable(variable, null);
            for (int i = 0; i < count; i++) fcntl(First + i, SetFlags, CloseOnExec);
            return index < 0 ? null : (ulong)(First + index);
        }

        // systemd names the process it started, which is the updater (HubUpdates.cs); the hub itself is its child and inherits the
        // sockets. Meant for anyone else: not ours.
        internal static (int Count, int Index) Find(string pid, string count, string names, int self, int parent, string name)
        {
            if (!int.TryParse(pid, out var to) || to != self && to != parent || !int.TryParse(count, out var n) || n is < 1 or > 16) return (0, -1);
            var all = (names ?? "").Split(':');
            return (n, all.Length == n ? Array.IndexOf(all, name) : -1);
        }
    }
}
