using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SkreetOs
{
    internal static class InstalledPlugins
    {
        public static List<(string dir, string where, int depth)> Claude(string home, string folder)
        {
            var root = Path.Combine(home, ".claude");
            var plugins = Path.Combine(root, "plugins");
            var places = new List<(string dir, string where, int depth)>
            {
                (Path.Combine(root, folder), "Claude Code (yours)", folder == "agents" ? 1 : 2)
            };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string path, string label)
            {
                if (!Path.IsPathFullyQualified(path)) return;
                var dir = Path.Combine(path, folder);
                if (Directory.Exists(dir) && seen.Add(dir)) places.Add((dir, label, 2));
            }

            void Install(string name, JsonElement entry)
            {
                var path = Util.Str(entry, "installPath");
                if (string.IsNullOrWhiteSpace(path)) return;
                var project = Util.Str(entry, "projectPath");
                Add(path, "Plugin: " + name + (string.IsNullOrEmpty(project) ? "" : " · " + project));
            }

            try
            {
                using var doc = JsonDocument.Parse(Util.ReadShared(Path.Combine(plugins, "installed_plugins.json")));
                if (Util.Has(doc.RootElement, "plugins", out var entries) && entries.ValueKind == JsonValueKind.Object)
                {
                    foreach (var plugin in entries.EnumerateObject())
                    {
                        if (plugin.Value.ValueKind == JsonValueKind.Array)
                            foreach (var item in plugin.Value.EnumerateArray()) Install(plugin.Name, item);
                        else Install(plugin.Name, plugin.Value);
                    }
                    // An empty install list is authoritative, even if old versions remain cached.
                    return places;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }

            // Older layouts may lack a registry. Only consider cache/<market>/<plugin>/<version>.
            // Never walk marketplace clones or nested documentation and adapter directories.
            foreach (var market in Children(Path.Combine(plugins, "cache")))
                foreach (var plugin in Children(market))
                    foreach (var version in Children(plugin).OrderByDescending(Directory.GetLastWriteTimeUtc))
                        Add(version, "Cached: " + Path.GetFileName(plugin) + "@" + Path.GetFileName(market));
            return places;
        }

        static string[] Children(string dir)
        {
            try { return Directory.GetDirectories(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
        }
    }
}
