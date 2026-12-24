using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace SkreetOs
{
    // Clicking a file in a chat: a file its task changed opens on the Review page, any other one as LocalLink.cs does. Something outside
    // the chat's folder and its task's worktree is asked about first: the link came from a model.
    public partial class MainWindow
    {
        int fileLinkClick;   // only the last click counts: looking at a big repository's changes takes a moment

        // path: as LocalLink.Resolve gives it. project: the folder the chat works in, or null.
        internal async void OpenFileLink(string path, int line, string project)
        {
            int click = ++fileLinkClick;
            try
            {
                TaskItem task = null;
                SkreetStore.Try(s => task = LocalLink.TaskOf(s.TasksWithWorktrees(), project));
                if (task?.BaseCommit != null && Directory.Exists(task.Worktree))
                {
                    var changed = await Task.Run(() => LocalLink.Changed(task, path, Git.Changes(task.Worktree, task.BaseCommit)));
                    if (click != fileLinkClick) return;
                    if (changed != null) { OpenReview(task, changed, line); return; }
                }
                LocalLink.OpenChecked(this, path, line, project, task?.Worktree);
            }
            catch (Exception ex) { MessageBox.Show(this, "Could not open " + path + "\n" + ex.Message, "SkreetOs"); }
        }
    }
}
