using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace SkreetOs
{
    internal static class LocalLink
    {
        public static bool IsDrivePath(string path) => path?.Length >= 3 &&
            char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '/' or '\\';

        // Resolve only local drive paths. A chat can contain untrusted links, so never
        // probe a network share or fetch anything while laying out a message.
        public static string Resolve(string target, string project, bool literal = false)
        {
            if (string.IsNullOrWhiteSpace(target)) return null;
            try
            {
                var path = target.Trim();
                if (!literal)
                {
                    if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!Uri.TryCreate(path, UriKind.Absolute, out var uri) || !uri.IsFile ||
                            uri.IsUnc || uri.Host.Length != 0) return null;
                        path = uri.LocalPath;
                    }
                    else
                    {
                        path = Uri.UnescapeDataString(path.Split('#', '?')[0]);
                        if (path.StartsWith('/') && IsDrivePath(path.Substring(1))) path = path.Substring(1);
                    }
                }
                // Editor references such as MainWindow.xaml:42:5 open the underlying file.
                path = Regex.Replace(path, @":\d+(?::\d+)?$", "");
                if (string.IsNullOrWhiteSpace(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
                    path.Contains('*') || path.Contains('?')) return null;
                if (!IsDrivePath(path))
                {
                    if (Path.IsPathRooted(path) || path.Contains(':') || !IsDrivePath(project)) return null;
                    path = Path.Combine(project, path);
                }
                if (path.IndexOf(':', 2) >= 0) return null;
                return Path.GetFullPath(path);
            }
            catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException or UriFormatException)
            {
                return null;
            }
        }

        public static Hyperlink Create(string path, Brush color, Run label = null)
        {
            var link = new Hyperlink { Foreground = color, ToolTip = path };
            if (label != null) link.Inlines.Add(label);
            link.Click += (_, _) => Open(path);
            return link;
        }

        // Reveal programs, scripts, shortcuts and unknown types instead of executing them.
        internal static bool OpenDirectly(string path) => Path.GetExtension(path).ToLowerInvariant() is
            ".txt" or ".md" or ".csv" or ".log" or ".json" or ".xml" or ".yaml" or ".yml" or
            ".toml" or ".cs" or ".xaml" or ".csproj" or ".css" or ".html" or ".htm" or
            ".pdf" or ".docx" or ".xlsx" or ".pptx" or ".png" or ".jpg" or ".jpeg" or
            ".gif" or ".webp" or ".bmp" or ".mp3" or ".wav" or ".mp4";

        static void Open(string path)
        {
            try
            {
                bool folder = Directory.Exists(path);
                if (!folder && !File.Exists(path))
                {
                    MessageBox.Show("File or folder not found:\n" + path, "SkreetOs");
                    return;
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
