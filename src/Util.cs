using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SkreetOs
{
    public static class Util
    {
        public const int MaxText = 20000;

        // What prompts are written to a CLI's stdin in. Without it .NET uses the console's code page (OEM 437 when run
        // from a console, e.g. the tests), and Codex refuses non-UTF-8 input ("→", "—" in the orchestrator's rules).
        public static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        public static string Ago(DateTime t)
        {
            var d = DateTime.UtcNow - t.ToUniversalTime();
            if (d.TotalSeconds < 60) return "just now";
            if (d.TotalMinutes < 60) return (int)d.TotalMinutes + " min ago";
            if (d.TotalHours < 24) return (int)d.TotalHours + " h ago";
            if (d.TotalDays < 7) return (int)d.TotalDays + " d ago";
            return t.ToLocalTime().ToString("d MMM yyyy");
        }

        public static string Tokens(long n)
        {
            if (n >= 1_000_000) return (n / 1_000_000.0).ToString("0.#") + "M";
            if (n >= 1_000) return (n / 1_000.0).ToString("0.#") + "k";
            return n.ToString();
        }

        // Tokens a Claude API call held in its context: fresh + cached input, plus what it wrote.
        public static long ClaudeContext(JsonElement usage) =>
            Num(usage, "input_tokens") + Num(usage, "cache_creation_input_tokens") + Num(usage, "cache_read_input_tokens") + Num(usage, "output_tokens");

        public static string Clip(string s, int n = MaxText)
        {
            s ??= "";
            return s.Length > n ? s.Substring(0, n) + $"\n… [{s.Length - n} more characters]" : s;
        }

        public static string OneLine(string s, int n = 120)
        {
            s = Regex.Replace(s ?? "", @"\s+", " ").Trim();
            return s.Length > n ? s.Substring(0, n - 1) + "…" : s;
        }

        static readonly Regex Reminder = new Regex(@"<system-reminder>[\s\S]*?</system-reminder>", RegexOptions.Compiled);
        static readonly Regex CmdNoise = new Regex(@"<(command-message|command-args|local-command-stdout|local-command-stderr)>[\s\S]*?</\1>", RegexOptions.Compiled);
        static readonly Regex CmdName = new Regex(@"<command-name>([\s\S]*?)</command-name>", RegexOptions.Compiled);

        // CLIs also keep what a helper agent or a command you typed returned as a message from you, in one of these.
        static readonly Regex Returned = new Regex("<(task-notification|bash-stdout|bash-stderr|user_shell_command|subagent_notification)\\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        public static bool HoldsResult(string text) => Returned.IsMatch(text ?? "");

        public static string StripTags(string text)
        {
            text = Reminder.Replace(text ?? "", "");
            text = CmdNoise.Replace(text, "");
            text = CmdName.Replace(text, "$1");
            return text.Trim();
        }

        // ---- JSON helpers ----
        public static string Str(JsonElement e, string p) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        public static bool Has(JsonElement e, string p, out JsonElement v)
        {
            v = default;
            return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out v) && v.ValueKind != JsonValueKind.Null && v.ValueKind != JsonValueKind.Undefined;
        }

        public static long Num(JsonElement e, string p) =>
            Has(e, p, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

        public static bool Bool(JsonElement e, string p) =>
            Has(e, p, out var v) && v.ValueKind == JsonValueKind.True;

        public static DateTime? Date(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : (DateTime?)null;
        }

        public static DateTime? FromMs(long ms) => ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : (DateTime?)null;

        public static string Brief(JsonElement input)
        {
            switch (input.ValueKind)
            {
                case JsonValueKind.String:
                    var s = input.GetString();
                    if (s != null && s.TrimStart().StartsWith("{"))
                    {
                        try { using var d = JsonDocument.Parse(s); return Brief(d.RootElement.Clone()); } catch { }
                    }
                    return OneLine(s, 160);
                case JsonValueKind.Object:
                    foreach (var k in new[] { "command", "cmd", "file_path", "path", "pattern", "url", "query", "description", "prompt" })
                    {
                        if (Has(input, k, out var v))
                            return OneLine(v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText(), 160);
                    }
                    return OneLine(input.GetRawText(), 160);
                case JsonValueKind.Undefined:
                case JsonValueKind.Null:
                    return "";
                default:
                    return OneLine(input.GetRawText(), 160);
            }
        }

        // Read a file that another program may be writing to right now.
        public static string ReadShared(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            return sr.ReadToEnd();
        }

        public static void ForEachJsonLine(string path, Action<JsonElement> handle)
        {
            foreach (var line in ReadShared(path).Split('\n'))
            {
                if (line.Length < 2) continue;
                JsonDocument doc;
                try { doc = JsonDocument.Parse(line); } catch { continue; } // partial line while being written
                using (doc) handle(doc.RootElement);
            }
        }

        public static IEnumerable<string> Files(string root, string pattern, int depth)
        {
            if (!Directory.Exists(root)) return Array.Empty<string>();
            return Directory.EnumerateFiles(root, pattern, new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = depth });
        }
    }

    // Minimal read-only access to SQLite through winsqlite3.dll, which ships with Windows 10/11.
    public static class WinSqlite
    {
        const string Dll = "winsqlite3.dll";
        const int SQLITE_ROW = 100, SQLITE_DONE = 101, SQLITE_OPEN_READONLY = 1, SQLITE_OPEN_URI = 0x40, SQLITE_NULL = 5;

        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] static extern int sqlite3_close_v2(IntPtr db);
        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int n, out IntPtr stmt, IntPtr tail);
        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] static extern int sqlite3_step(IntPtr stmt);
        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] static extern int sqlite3_column_count(IntPtr stmt);
        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] static extern IntPtr sqlite3_column_name(IntPtr stmt, int i);
        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] static extern IntPtr sqlite3_column_text(IntPtr stmt, int i);
        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] static extern int sqlite3_column_type(IntPtr stmt, int i);
        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] static extern int sqlite3_finalize(IntPtr stmt);
        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] static extern IntPtr sqlite3_errmsg(IntPtr db);
        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)] static extern int sqlite3_busy_timeout(IntPtr db, int ms);

        static byte[] Z(string s) => Encoding.UTF8.GetBytes(s + "\0");

        public static string Quote(string s) => "'" + (s ?? "").Replace("'", "''") + "'";
        public static string QuoteName(string s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";

        // For a database another program owns and may be using: waits a moment while it's locked, and fails rather than return
        // only part of the rows. A read-only connection still creates the -wal and -shm files when they aren't there (nobody
        // has the database open), so it's read as a plain unchanging file then. That takes no locks, so only a database in WAL
        // mode is read that way (another kind has no such files), and it's read again if its owner began to write meanwhile.
        internal static Action ReadAsFile;   // tests: right after such a read
        public static List<Dictionary<string, string>> QueryForeign(string file, string sql)
        {
            var full = Path.GetFullPath(file);
            var alone = !File.Exists(full + "-wal") && !full.StartsWith(@"\\", StringComparison.Ordinal) && IsWal(full);
            if (!alone) return Query(full, sql, SQLITE_OPEN_READONLY, waitMs: 2000);
            var before = Look();
            var name = "file:///" + string.Join("/", full.Replace(Path.DirectorySeparatorChar, '/').TrimStart('/').Split('/').Select(Uri.EscapeDataString)) + "?immutable=1";
            List<Dictionary<string, string>> rows = null;
            try { rows = Query(name, sql, SQLITE_OPEN_READONLY | SQLITE_OPEN_URI, waitMs: 2000); }
            catch (Exception) when (Look() != before) { }
            ReadAsFile?.Invoke();
            return rows != null && Look() == before ? rows : Query(full, sql, SQLITE_OPEN_READONLY, waitMs: 2000);

            (bool, long, DateTime) Look() => new FileInfo(full) is { Exists: true } f ? (File.Exists(full + "-wal"), f.Length, f.LastWriteTimeUtc) : default;
        }

        // Byte 18 of a database's header: 2 = WAL.
        static bool IsWal(string file)
        {
            using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            f.Position = 18;
            return f.ReadByte() == 2;
        }

        public static List<Dictionary<string, string>> Query(string file, string sql) => Query(file, sql, SQLITE_OPEN_READONLY, waitMs: 0);

        static List<Dictionary<string, string>> Query(string file, string sql, int flags, int waitMs)
        {
            var rows = new List<Dictionary<string, string>>();
            if (sqlite3_open_v2(Z(file), out var db, flags, IntPtr.Zero) != 0)
            {
                var msg = db != IntPtr.Zero ? Marshal.PtrToStringUTF8(sqlite3_errmsg(db)) : "cannot open";
                if (db != IntPtr.Zero) sqlite3_close_v2(db);
                throw new Exception(msg);
            }
            try
            {
                if (waitMs > 0) sqlite3_busy_timeout(db, waitMs);
                if (sqlite3_prepare_v2(db, Z(sql), -1, out var stmt, IntPtr.Zero) != 0)
                    throw new Exception(Marshal.PtrToStringUTF8(sqlite3_errmsg(db)));
                try
                {
                    int n = sqlite3_column_count(stmt);
                    int step;
                    while ((step = sqlite3_step(stmt)) == SQLITE_ROW)
                    {
                        var row = new Dictionary<string, string>();
                        for (int i = 0; i < n; i++)
                        {
                            var name = Marshal.PtrToStringUTF8(sqlite3_column_name(stmt, i)) ?? ("col" + i);
                            row[name] = sqlite3_column_type(stmt, i) == SQLITE_NULL ? null : Marshal.PtrToStringUTF8(sqlite3_column_text(stmt, i));
                        }
                        rows.Add(row);
                    }
                    if (waitMs > 0 && step != SQLITE_DONE) throw new Exception(Marshal.PtrToStringUTF8(sqlite3_errmsg(db)));
                }
                finally { sqlite3_finalize(stmt); }
            }
            finally { sqlite3_close_v2(db); }
            return rows;
        }
    }
}
