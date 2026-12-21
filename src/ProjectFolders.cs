using System;
using System.IO;

namespace SkreetOs
{
    // New, empty project folders made from the phone (New agent → Add project). They all go in one place, and the phone
    // only sends a name: it never says where. TaskSettings.Projects remembers them, so agents can be started there.
    internal static class ProjectFolders
    {
        // ~/projects, unless the settings say otherwise. Work on Windows shares your home folder with Personal: there it's
        // Work's own folder instead (Platform.StartFolder has why).
        public static string Root(TaskSettings settings) =>
            !string.IsNullOrWhiteSpace(settings.ProjectsFolder) ? settings.ProjectsFolder
            : OperatingSystem.IsWindows() && Profiles.Current == Profile.Work ? Platform.StartFolder
            : Path.Combine(Platform.Home, "projects");

        // The folder, now in settings.Projects (the caller saves them), or why it couldn't be made.
        public static (string Folder, string Problem) Create(TaskSettings settings, string name)
        {
            name = name?.Trim() ?? "";
            if (name == "") return (null, "Give the project a name.");
            if (name[0] is '.' or '-' || RemoteUploads.SafeName(name) != name)
                return (null, "That name can't be a folder. Use up to 80 letters, numbers, spaces, dashes and underscores.");
            try
            {
                var folder = Path.Combine(Path.GetFullPath(Root(settings)), name);
                if (Directory.Exists(folder) || File.Exists(folder)) return (null, $"There's already a \"{name}\" in {Path.GetDirectoryName(folder)}. Pick another name.");
                Directory.CreateDirectory(folder);
                settings.Projects.RemoveAll(f => !Directory.Exists(f));
                settings.Projects.Add(folder);
                return (folder, null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return (null, "The folder couldn't be made: " + ex.Message); }
        }
    }
}
