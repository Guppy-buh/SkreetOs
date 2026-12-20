using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SkreetOs
{
    // Finds and reads a project's plan file for the Review page (MainWindow.ReviewPlan.cs).
    public static class PlanFile
    {
        static readonly string[] Names = { "PLAN.md", "IMPLEMENTATION_PLAN.md", "IMPLEMENTATION-PLAN.md" };
        static readonly string[] NamedIn = { "", "docs", ".claude" };
        static readonly string[] PlanFolders = { @"docs\plans", "plans", @".claude\plans" };
        const int MaxBytes = 512 * 1024;

        // The first folder with a plan wins: a file with a plan's name, else the newest .md in a plans folder. Null when none.
        public static string Find(IEnumerable<string> folders)
        {
            foreach (var folder in folders.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                foreach (var sub in NamedIn)
                    foreach (var name in Names)
                        if (Files(Path.Combine(folder, sub), name).FirstOrDefault() is FileInfo named) return named.FullName;
                var newest = PlanFolders.SelectMany(p => Files(Path.Combine(folder, p), "*.md")).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
                if (newest != null) return newest.FullName;
            }
            return null;
        }

        static FileInfo[] Files(string folder, string pattern)
        {
            try { return Directory.Exists(folder) ? new DirectoryInfo(folder).GetFiles(pattern) : Array.Empty<FileInfo>(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return Array.Empty<FileInfo>(); }
        }

        // The file's text, also while an agent has it open. Throws when it can't be read.
        public static string Read(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxBytes) return $"This plan is {stream.Length / 1024} KB: too large to show.";
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
}
