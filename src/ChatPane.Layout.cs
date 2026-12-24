using System;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace SkreetOs
{
    // The header's part in the Chat tab's layout (MainWindow.Panes.cs): press and drag it onto another pane to
    // swap the two, double-click it (or click Restore) to zoom the pane to the whole workspace and back.
    // The buttons, the status pill and the rename box keep their own mouse behaviour.
    public partial class ChatPane
    {
        public event Action<ChatPane, MouseButtonEventArgs> HeaderPressed;   // a single left press on the header's free space or title
        public event Action<ChatPane> ZoomToggleRequested;                   // header double-click or the Restore button

        public bool IsZoomed { get; private set; }

        // Shows the Restore button while the pane fills the workspace.
        public void SetZoomed(bool on)
        {
            IsZoomed = on;
            RestoreBtn.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }

        void HeaderBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!OnHeaderSurface(e.OriginalSource as DependencyObject)) return;
            if (e.ClickCount == 2)
            {
                e.Handled = true;
                ZoomToggleRequested?.Invoke(this);
            }
            else if (e.ClickCount == 1) HeaderPressed?.Invoke(this, e);
        }

        void Restore_Click(object sender, RoutedEventArgs e) => ZoomToggleRequested?.Invoke(this);

        // True when the press is on the header itself or its title, not on a button, the pill or a text box.
        bool OnHeaderSurface(DependencyObject d)
        {
            while (d != null && d != HeaderBar)
            {
                if (d is ButtonBase || d is TextBoxBase) return false;   // the status pill is a button too
                d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            }
            return d == HeaderBar;
        }
    }
}
