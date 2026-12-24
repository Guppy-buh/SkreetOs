using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace SkreetOs
{
    internal static class LocalLink
    {
        // Resolve only local drive paths. A chat can contain untrusted links, so never probe a network share or fetch anything
        // while laying out a message. target: a link's, so percent codes and file: addresses are read. line: 0 when it names none.
        public static string Resolve(string target, string project, out int line)
        {
            line = 0;
            if (string.IsNullOrWhiteSpace(target) || target.TrimStart()[0] is '#' or '?') return null;
            try
            {
                var path = target.Trim();
                if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                {
                    var at = Regex.Match(path, @"#L\d+.*$");
                    if (!Uri.TryCreate(at.Success ? path.Substring(0, at.Index) : path, UriKind.Absolute, out var uri) || !uri.IsFile || uri.IsUnc || uri.Host.Length != 0) return null;
                    path = uri.LocalPath + at.Value;
                }
                else
                {
                    var at = Regex.Match(path, @"#L\d+(?:C\d+)?(?:-L?\d+(?:C\d+)?)?$");
                    path = Uri.UnescapeDataString(path.Split('#', '?')[0]) + at.Value;
                }
                if (FileRefs.Parse(path) is FileRef f) (path, line) = (f.Path, f.Line);
                if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || path.Contains('*') || path.Contains('?')) return null;
                return FileRefs.Full(path, project);
            }
            catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException or UriFormatException)
            {
                return null;
            }
        }

        // A file named in backticks or plain text: only when it's there, so words that merely look like a path stay text. A whole
        // path may name a folder too. Relative ones count from the chat's folder, then from the worktree that's in.
        public static string Existing(FileRef f, string project)
        {
            foreach (var folder in new[] { project, WorktreeOf(project) })
                if (FileRefs.Full(f.Path, folder) is string full && FileRefs.Real(full) is string real && (File.Exists(real) || FileRefs.IsDrivePath(f.Path))) return full;
            return null;
        }

        // The same for a [link](src/Foo.cs): one that isn't in the chat's folder may be in the worktree that's in. Else as it is: a click says it's gone.
        public static string Linked(string target, string project, out int line)
        {
            var path = Resolve(target, project, out line);
            return path != null && WorktreeOf(project) is string tree && FileRefs.Real(path) == null && Resolve(target, tree, out _) is string other && FileRefs.Real(other) != null ? other : path;
        }

        // The task worktree a folder is in: <WorktreeRoot>/<repo>/<KEY>.
        static string WorktreeOf(string folder)
        {
            if (string.IsNullOrEmpty(folder) || !Git.IsSameOrUnder(folder, Git.WorktreeRoot)) return null;
            var parts = Path.GetRelativePath(Git.WorktreeRoot, folder).Split('\\', '/');
            return parts.Length > 2 ? Path.Combine(Git.WorktreeRoot, parts[0], parts[1]) : null;
        }

        public static Hyperlink Create(string path, int line, string project, Brush color, Run label = null)
        {
            var link = new Hyperlink { Foreground = color, ToolTip = line > 0 ? path + ", line " + line : path };
            if (label != null) link.Inlines.Add(label);
            link.Click += (_, _) =>
            {
                if (Window.GetWindow(link) is MainWindow main) main.OpenFileLink(path, line, project);
                else OpenChecked(Window.GetWindow(link), path, line, project);
            };
            return link;
        }

        // The task whose worktree a chat works in, or null.
        internal static TaskItem TaskOf(IEnumerable<TaskItem> tasks, string project) =>
            string.IsNullOrEmpty(project) ? null : tasks.FirstOrDefault(t => !string.IsNullOrEmpty(t.Worktree) && Git.IsSameOrUnder(project, t.Worktree));

        // The changed file a link means, as the Review page knows it (its path in the worktree), or null.
        internal static string Changed(TaskItem task, string path, IEnumerable<ChangedFile> changes)
        {
            if (!Git.IsSameOrUnder(path, task.Worktree)) return null;
            var inside = Path.GetRelativePath(task.Worktree, path).Replace('\\', '/');
            return changes.FirstOrDefault(c => c.Path.Equals(inside, StringComparison.OrdinalIgnoreCase))?.Path;
        }

        // Opens it, after asking when it's outside the chat's folders. Never through a link to a network share.
        internal static void OpenChecked(Window owner, string path, int line, params string[] folders)
        {
            var real = FileRefs.Real(path, mapped: true);
            if (real == null) { Tell(owner, "File or folder not found, or it leads to a network share:\n" + path); return; }
            if (!FileRefs.Inside(real, folders))
            {
                var text = "This is outside the chat's folder. Open it anyway?\n\n" + real;
                var answer = owner == null ? MessageBox.Show(text, "SkreetOs", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                    : MessageBox.Show(owner, text, "SkreetOs", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes) return;
            }
            Open(real, line);
        }

        static void Tell(Window owner, string text) { if (owner == null) MessageBox.Show(text, "SkreetOs"); else MessageBox.Show(owner, text, "SkreetOs"); }

        // What makes an editor open a file at a line, or null for a program that can't (or that SkreetOs doesn't know).
        internal static string[] AtLine(string program, string path, int line) => line <= 0 ? null : Path.GetFileName(program ?? "").ToLowerInvariant() switch
        {
            "code.exe" or "code - insiders.exe" or "codium.exe" or "vscodium.exe" or "cursor.exe" or "windsurf.exe" => new[] { "--goto", path + ":" + line },
            "sublime_text.exe" or "zed.exe" => new[] { path + ":" + line },
            "notepad++.exe" => new[] { "-n" + line, path },
            "rider64.exe" or "idea64.exe" or "webstorm64.exe" or "pycharm64.exe" or "clion64.exe" or "goland64.exe" or "phpstorm64.exe" or "rustrover64.exe" => new[] { "--line", line.ToString(), path },
            _ => null
        };

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        static extern int AssocQueryStringW(int flags, int what, string extension, string verb, StringBuilder text, ref int length);

        // The program Windows opens this kind of file with, or null.
        static string ProgramFor(string path)
        {
            var text = new StringBuilder(1024);
            int length = text.Capacity;
            const int IgnoreUnknown = 0x400, Executable = 2;
            return Path.GetExtension(path) is { Length: > 1 } extension && AssocQueryStringW(IgnoreUnknown, Executable, extension, "open", text, ref length) == 0 ? text.ToString() : null;
        }

        // Reveal programs, scripts, shortcuts and unknown types instead of executing them. Project files too: opening one can run its build steps.
        internal static bool OpenDirectly(string path) => Path.GetExtension(path).ToLowerInvariant() is
            ".txt" or ".md" or ".csv" or ".log" or ".json" or ".xml" or ".yaml" or ".yml" or
            ".toml" or ".cs" or ".xaml" or ".css" or ".html" or ".htm" or
            ".pdf" or ".docx" or ".xlsx" or ".pptx" or ".png" or ".jpg" or ".jpeg" or
            ".gif" or ".webp" or ".bmp" or ".mp3" or ".wav" or ".mp4";

        static void Open(string path, int line)
        {
            try
            {
                bool folder = Directory.Exists(path);
                if (!folder && !File.Exists(path))
                {
                    MessageBox.Show("File or folder not found:\n" + path, "SkreetOs");
                    return;
                }
                // An editor only shows the file, so this is fine for a script too.
                if (!folder && line > 0 && ProgramFor(path) is string program && AtLine(program, path, line) is string[] arguments)
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false });
                        return;
                    }
                    catch (Win32Exception) { /* Without the line, below. */ }
                }
                if (!folder && OpenDirectly(path))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "open" });
                        return;
                    }
                    catch (Win32Exception) { /* No associated viewer. Select the file below. */ }
                }
                var explorer = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "explorer.exe")) { UseShellExecute = false };
                if (!folder) explorer.ArgumentList.Add("/select,");
                explorer.ArgumentList.Add(path);
                Process.Start(explorer);
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                MessageBox.Show("Could not open " + path + "\n" + ex.Message, "SkreetOs");
            }
        }
    }
}
