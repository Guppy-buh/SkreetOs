using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace SkreetOs
{
    // Where an agent works. Worktree: its task's, when it has one: Folder may be a project in a folder of that.
    public sealed record RemoteFolders(string Folder, string Worktree);
    // Part of a text file: Lines are number First and on, of Total. Path is inside the chat's folder. Line: the one asked for, or 0.
    public sealed record RemoteFile(string Path, int First, int Total, int Line, IReadOnlyList<string> Lines);

    // A file an agent named in its chat, for the web page: read-only text from that chat's own folder or worktree, and nothing else.
    // Unlike RemoteDiffs.cs this takes a path from the page, so every rule is checked here, on where the file really is:
    //   · no "..", nothing outside the folder, also not through a link or junction, and not the other profile's data
    //   · no .git, nothing that usually holds a password or key, no binaries, nothing very large
    //   · nothing at all when the folder is as wide as your home folder
    // What's refused is said without telling whether it exists. Blocking: call it off the main loop.
    public static class RemoteFiles
    {
        public const int MaxBytes = 1024 * 1024, MaxLines = 3000, MaxLineLength = 2000, MaxPath = 1024, MaxPaths = 200;
        static readonly SemaphoreSlim reading = new(4, 4);

        const string Outside = "That file is outside this chat's folder, so it isn't shown here.";
        const string Private = "That file may hold passwords or keys, or belongs to git, so it isn't shown here.";
        const string Missing = "There's no such file in this chat's folder any more.";

        const RegexOptions Any = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        static readonly Regex SecretName = new(@"^(\.env.*|.*\.env(\..*)?|_?\.?netrc|\.pgpass|\.htpasswd|\.dockercfg|\.vault-token|\.yarnrc\.yml|\.my\.cnf|\.s3cfg|\.boto|\.terraformrc|rclone\.conf|kubeconfig|" +
            @"auth\.json|\.mcp\.json|\.claude\.json|appsettings\..+\.json|local\.settings\.json|wp-config\.php|.*_history|(client_secret|service[-_]?account).*\.json|id_(rsa|dsa|ecdsa|ed25519).*|" +
            @".*\.(ppk|jks|kdbx?|gpg|asc|ovpn|tfvars|tfstate|p8|der|crt|cer|publishsettings))$", Any);
        // A word for a secret in a file's name, unless it's source code or a page about one: TokenParser.cs, password-reset.md.
        static readonly Regex SecretWord = new(@"(^|[^a-z])(secrets?|credentials?|passwords?|passwd|api[-_ ]?keys?|((access|auth|refresh|bearer)[-_ ]?)?tokens?|(private|secret)[-_ ]?keys?|recovery[-_ ]?codes?)([^a-z]|$)", Any);
        static readonly Regex SourceCode = new(@"\.(cs|csproj|xaml|razor|cshtml|[cm]?[jt]sx?|vue|svelte|css|scss|less|html?|py|rb|go|rs|java|kt|swift|c|h|cc|cpp|hpp|php|lua|sql|sh|ps1|md|mdx|rst)$", Any);
        // Except when that word is all of it: secrets.py and passwords.sql hold them.
        static readonly Regex SecretScript = new(@"^[._-]*(secrets?|credentials?|passwords?|passwd|api[-_]?keys?|tokens?|(private|secret)[-_]?keys?)\.(py|rb|php|[cm]?[jt]s|sh|ps1|sql|lua)$|^\.dev\.vars$|^\.secret[-_]key$", Any);
        static readonly Regex CopyEnding = new(@"(\.(bak|old|orig|save|copy|backup|local|swp|tmp)|~)+$", Any);   // server.key.bak
        static readonly HashSet<string> SecretFolders = new(StringComparer.OrdinalIgnoreCase) { ".git", ".ssh", ".gnupg", ".aws", ".azure", ".kube", ".docker", ".gcloud", ".password-store", ".secrets", "secrets" };
        static readonly Regex PrivateKey = new("-----BEGIN [A-Z0-9 ]*PRIVATE KEY", RegexOptions.CultureInvariant);
        static readonly Regex ShortName = new(@"~\d", RegexOptions.CultureInvariant);   // GIT~1 is .git

        // Which of these files, as the chat named them, can be opened. The page links only those.
        public static List<string> Openable(RemoteFolders of, IEnumerable<string> paths)
        {
            if (Root(of) is not string root) return new();
            return paths.Take(MaxPaths).Where(p => Locate(of, root, p).Real != null).ToList();
        }

        // Status: the HTTP status that goes with Problem.
        public static (RemoteFile File, int Status, string Problem) Read(RemoteFolders of, string path, int line)
        {
            if (Root(of) is not string root) return (null, 403, "This chat doesn't work in a project folder of its own, so its files aren't shown here.");
            var (real, status, problem) = Locate(of, root, path);
            if (real == null) return (null, status, problem);
            byte[] bytes;
            if (!reading.Wait(TimeSpan.FromSeconds(10))) return (null, 503, "SkreetOs is busy reading other files. Try again in a moment.");
            try
            {
                var size = new FileInfo(real).Length;
                if (size > MaxBytes) return (null, 413, "That file is too large to show here. Open it on the computer itself.");
                bytes = size == 0 ? Array.Empty<byte>() : Load(real);   // a pipe or device says 0 too, and could wait for ever
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, 409, "SkreetOs couldn't read that file. Try again."); }
            finally { reading.Release(); }
            if (bytes == null) return (null, 413, "That file is too large to show here. Open it on the computer itself.");
            if (Text(bytes) is not string text) return (null, 415, "That isn't a text file, so it can't be shown here.");
            if (PrivateKey.IsMatch(text)) return (null, 403, Private);

            var lines = text.Replace("\r\n", "\n").Split('\n');
            int total = lines[^1] == "" ? lines.Length - 1 : lines.Length;
            line = Math.Clamp(line, 0, total);
            int first = line == 0 ? 0 : (line - 1) / MaxLines * MaxLines;   // the page of the file the line is on
            var shown = lines.Take(total).Skip(first).Take(MaxLines).Select(l => l.Length > MaxLineLength ? l.Substring(0, MaxLineLength) + "…" : l).ToList();
            return (new RemoteFile(Path.GetRelativePath(root, real).Replace('\\', '/'), first + 1, total, line, shown), 200, null);
        }

        // The real folder whose files may be shown. null: there is none, or it's too wide: your home folder, SkreetOs's own data or anything
        // around them has far more in it than a project.
        static string Root(RemoteFolders of)
        {
            if (string.IsNullOrEmpty(of?.Folder) || !Path.IsPathFullyQualified(of.Folder)) return null;
            var root = FileRefs.Real(!string.IsNullOrEmpty(of.Worktree) && Git.IsSameOrUnder(of.Folder, of.Worktree) ? of.Worktree : of.Folder);
            if (root == null || !Directory.Exists(root) || root == Path.GetPathRoot(root) || root.Split('/', '\\').Any(SecretFolders.Contains) || Profiles.Refusal(root) != null) return null;
            return new[] { Platform.Home, Platform.DataDir, Platform.ConfigDir }.Any(d => Git.IsSameOrUnder(FileRefs.Real(d) ?? d, root)) ? null : root;
        }

        static (string Real, int Status, string Problem) Locate(RemoteFolders of, string root, string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > MaxPath || path.Any(char.IsControl)) return (null, 400, "That isn't a file's path.");
            var parts = path.Split('/', '\\');
            if (parts.Contains("..")) return (null, 403, Outside);
            // Other ways Windows has to write a name, which would get past the checks on it.
            if (OperatingSystem.IsWindows() && parts.Any(p => p.Length > 1 && p[^1] is '.' or ' ')) return (null, 403, Outside);
            if (IsPrivate(path)) return (null, 403, Private);

            bool inside = false;
            foreach (var folder in new[] { of.Folder, of.Worktree, root }.Where(f => !string.IsNullOrEmpty(f)).Distinct(Platform.PathComparer))
            {
                if (FileRefs.Full(path, folder) is not string full || !Git.IsSameOrUnder(full, root) && !Git.IsSameOrUnder(full, of.Folder) && !(of.Worktree != null && Git.IsSameOrUnder(full, of.Worktree))) continue;
                inside = true;
                if (FileRefs.Real(full) is not string real)
                {
                    // Behind a link that leads outside, whether it's there isn't told either.
                    var above = Path.GetDirectoryName(full);
                    while (above != null && FileRefs.Real(above) == null) above = Path.GetDirectoryName(above);
                    if (above == null || Git.IsSameOrUnder(above, folder) && !Git.IsSameOrUnder(FileRefs.Real(above) ?? "", root)) return (null, 403, Outside);
                    continue;
                }
                if (!Git.IsSameOrUnder(real, root) || Profiles.Refusal(real) != null) return (null, 403, Outside);
                var within = Path.GetRelativePath(root, real);
                if (IsPrivate(within) || OperatingSystem.IsWindows() && IsShort(root, within)) return (null, 403, Private);
                if (File.Exists(real)) return (real, 200, null);
            }
            return inside ? (null, 404, Missing) : (null, 403, Outside);
        }

        // Whether part of it is a short name (GIT~1), and not simply what it's called.
        static bool IsShort(string root, string within)
        {
            foreach (var part in within.Split('\\'))
            {
                if (ShortName.IsMatch(part) && !Directory.EnumerateFileSystemEntries(root).Any(e => Path.GetFileName(e).Equals(part, StringComparison.OrdinalIgnoreCase))) return true;
                root = Path.Combine(root, part);
            }
            return false;
        }

        // Something that usually holds a sign-in, or git's own files. Of a path: any folder in it counts.
        internal static bool IsPrivate(string path)
        {
            var parts = path.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Any(p => SecretFolders.Contains(p) || p.EndsWith(".git", StringComparison.OrdinalIgnoreCase))) return true;
            if (parts.Length == 0) return false;
            string name = parts[^1], plain = CopyEnding.Replace(name, "");
            return new[] { name, plain }.Any(n => SecretName.IsMatch(n) || SecretScript.IsMatch(n) || Approvals.Credential(n)) || SecretWord.IsMatch(plain) && !SourceCode.IsMatch(plain);
        }

        // Also while an agent has it open. null: it grew past the limit meanwhile.
        static byte[] Load(string file)
        {
            using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[MaxBytes + 1];
            int n = s.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            return n > MaxBytes ? null : bytes.AsSpan(0, n).ToArray();
        }

        // null: not text. UTF-8, UTF-16 with its mark, or an old one-byte encoding without control characters.
        static string Text(byte[] b)
        {
            if (b.Length >= 2 && (b[0], b[1]) is (0xFF, 0xFE) or (0xFE, 0xFF))
            {
                var wide = (b[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(b, 2, b.Length - 2);
                return wide.Contains('\0') ? null : wide;
            }
            if (b.Any(x => x < 32 && x is not (9 or 10 or 12 or 13 or 27))) return null;
            int skip = b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF ? 3 : 0;
            try { return new UTF8Encoding(false, true).GetString(b, skip, b.Length - skip); }
            catch (DecoderFallbackException) { return Encoding.Latin1.GetString(b); }
        }
    }
}
