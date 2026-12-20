using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;

namespace SkreetOs
{
    // Where Claude Code runs SkreetOs's hook from, and the check that it's the hook this SkreetOs was built with.
    //
    // Why: the built hook sits in App\, inside the SkreetOs repo. An agent working on SkreetOs could swap it for one
    // that answers its own permission requests. So Claude never runs it from there:
    //   · build.ps1 publishes the hook as one self-contained file (no DLLs beside it to swap), takes its SHA-256 and
    //     builds that hash into SkreetOs.exe (assembly metadata "HookSha256").
    //   · SkreetOs copies the hook to %LOCALAPPDATA%\SkreetOs\hook\<hash>\, outside every repo, only when App\'s copy
    //     matches the built-in hash, and checks the copy's hash again before every Claude turn.
    //   · While SkreetOs runs it keeps the copy open with read-only sharing, so it can't be written, renamed or
    //     deleted underneath it. Anything else in that folder (e.g. a planted DLL) is removed, or the hook is refused.
    //   · A copy that doesn't match (changed while SkreetOs was closed) is deleted and copied again from App\ when
    //     App\'s file still matches; otherwise the turn runs without SkreetOs's hooks (Claude's normal rule: in print
    //     mode, a request that needs permission is refused) and the pane says why.
    // A new build has a new hash and so a new folder: a legitimate rebuild (applied by Restart) re-copies by itself.
    // Linux (run-linux.sh builds the hook and its hash the same way): keeping the copy open doesn't stop anyone replacing
    // it, so it's read afresh from its path before every turn instead, and links are refused. That is weaker: a process of
    // yours could still swap it during a turn. Approvals.cs flags commands that touch the folder as high risk.
    // A development build (no built-in hash, e.g. dotnet build) has nothing to check against and runs without hooks.
    public static class HookGuard
    {
        public static readonly string FileName = OperatingSystem.IsWindows() ? "SkreetOs.Hook.exe" : "SkreetOs.Hook";
        static readonly string Rebuild = OperatingSystem.IsWindows() ? "build.ps1" : "bash run-linux.sh --build";

        static readonly object gate = new();
        static FileStream held;          // the verified copy, open with FileShare.Read for SkreetOs's lifetime
        static string heldPath;

        // Tests only (the Discovery project): the hook to use in a build without a built-in hash.
        internal static string TestHook { get; set; }

        // The hook's SHA-256 (upper-case hex) built into this SkreetOs, or null for a development build.
        public static string BuiltInHash { get; } =
            typeof(HookGuard).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "HookSha256" && IsHash(a.Value))?.Value.ToUpperInvariant();

        public static string Source => Path.Combine(AppContext.BaseDirectory, FileName);
        public static string Root => Path.Combine(Platform.SharedDir, "hook");

        // Why the last check refused the hook (null when it passed). Shown in the pane for that turn.
        public static string Problem { get; private set; }

        // The verified copy's path for a Claude turn, or null: then the turn runs without SkreetOs's hooks.
        public static string Verified()
        {
            lock (gate)
            {
                if (BuiltInHash == null)
                {
                    if (TestHook != null) { Problem = null; return TestHook; }
                    // No hook here (nothing to warn about), or a development build with nothing to check it against.
                    Problem = File.Exists(Source) ? "This SkreetOs build has no pinned hook (build it with " + Rebuild + "). Hooks are off." : null;
                    return null;
                }
                var (path, problem) = Prepare(Source, BuiltInHash, Path.Combine(Root, BuiltInHash[..16]));
                Problem = problem;
                return path;
            }
        }

        // Makes sure dir holds exactly one file, FileName, whose SHA-256 is expected, copying it from source when it's
        // missing or wrong. Returns its path, or null and the reason. Holds the verified copy open (read-only sharing).
        internal static (string Path, string Problem) Prepare(string source, string expected, string dir)
        {
            lock (gate)
            {
                var target = Path.Combine(dir, FileName);
                string tampered = null;
                try
                {
                    // Linux: the open copy may no longer be the file at that path, so never trust it from the last turn.
                    if (!OperatingSystem.IsWindows() || held != null && !string.Equals(heldPath, target, StringComparison.OrdinalIgnoreCase)) Release();
                    Directory.CreateDirectory(dir);
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                        if (new FileInfo(target).LinkTarget != null) File.Delete(target);
                    }
                    if (!OnlyHook(dir)) return (null, "SkreetOs's hook folder holds files it can't remove (" + dir + "). Hooks are off for this turn.");

                    if (held == null && File.Exists(target)) held = Open(target);
                    if (held != null)
                    {
                        if (Matches(held, expected)) { heldPath = target; return (target, null); }
                        tampered = "SkreetOs's hook copy didn't match the hook this build expects, so it was replaced.";
                        Release();
                        File.Delete(target);
                    }

                    // (Re)copy, from App\ only if App\'s file is the expected one.
                    if (!File.Exists(source)) return (null, "SkreetOs's hook is missing from its install folder. Hooks are off for this turn.");
                    if (!string.Equals(Hash(source), expected, StringComparison.OrdinalIgnoreCase))
                        return (null, "SkreetOs's hook in its install folder doesn't match the hook this build expects (changed since it was built?). Hooks are off for this turn: rebuild with " + Rebuild + " and restart.");
                    var temp = Path.Combine(dir, FileName + "." + Guid.NewGuid().ToString("N") + ".tmp");
                    try
                    {
                        File.Copy(source, temp);
                        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                        File.Move(temp, target);
                    }
                    finally { try { File.Delete(temp); } catch { } }
                    held = Open(target);
                    if (!Matches(held, expected))
                    {
                        Release();
                        return (null, "SkreetOs's hook copy changed while it was being written. Hooks are off for this turn.");
                    }
                    heldPath = target;
                    return (target, tampered);
                }
                catch (Exception ex)
                {
                    Release();
                    return (null, (tampered != null ? tampered + " " : "") + "SkreetOs couldn't verify its hook (" + ex.Message + "). Hooks are off for this turn.");
                }
            }
        }

        // Lets go of the held copy (tests; a new build's folder).
        internal static void Release()
        {
            lock (gate)
            {
                held?.Dispose();
                held = null;
                heldPath = null;
            }
        }

        // Removes everything in dir except the hook itself; false when something stays.
        static bool OnlyHook(string dir)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
            {
                if (string.Equals(Path.GetFileName(entry), FileName, Platform.PathComparison) && File.Exists(entry)) continue;
                try
                {
                    if (Directory.Exists(entry)) Directory.Delete(entry, true);
                    else { File.SetAttributes(entry, FileAttributes.Normal); File.Delete(entry); }
                }
                catch { return false; }
            }
            return true;
        }

        // Read access, others may only read: no writes, renames or deletes while it's open. (Several SkreetOs windows
        // can all hold it this way at once.)
        static FileStream Open(string path) => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

        static bool Matches(FileStream s, string expected)
        {
            s.Position = 0;
            return string.Equals(Convert.ToHexString(SHA256.HashData(s)), expected, StringComparison.OrdinalIgnoreCase);
        }

        internal static string Hash(string path)
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Convert.ToHexString(SHA256.HashData(s));
        }

        static bool IsHash(string s) => s != null && s.Length == 64 && s.All(Uri.IsHexDigit);
    }
}
