using System;
using System.Windows;
using System.Windows.Media;

namespace SkreetOs
{
    // Settings → Connections → Updates: the running version, the last check and how the automatic updates are doing.
    public partial class MainWindow
    {
        void ShowUpdateStatus()
        {
            if (!ConnectionsScroll.IsVisible) return;
            var blocker = RestartBlocker;
            var s = WindowsUpdates.Status.WithBuild(App.UpdateAvailable(), blocker);
            UpdateLabel.Text = s.Label;
            UpdateLabel.Foreground = (Brush)FindResource(s.State == UpdateState.Failed ? "Danger" : "Text");
            UpdateDetail.Text = s.State == UpdateState.Waiting ? "A new version is built. " + blocker : s.Detail;
            UpdateDetail.Visibility = UpdateDetail.Text == "" ? Visibility.Collapsed : Visibility.Visible;
            UpdateFacts.Text = $"Version {MainUpdates.InstalledVersion} · Last check: {(s.CheckedUtc is DateTime at ? Util.Ago(at) : "none yet")}";
        }
    }
}
