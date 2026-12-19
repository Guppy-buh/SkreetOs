using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace SkreetOs
{
    // Hands the keyboard back after an overlay (Ctrl+K palette, New Task sheet) closes. The element that had it before may
    // since have gone out of sight: the task rail, page sidebar and title bar slide shut to zero width/height without being
    // Collapsed, so IsVisible stays true and Space/Enter would press a button nobody can see. Only an element that is
    // really on screen gets focus back; otherwise the window's fallback (the active pane) does.
    static class FocusRestore
    {
        // Set by MainWindow: puts the keyboard somewhere sensible and visible (the active pane's input). True if it did.
        public static Func<bool> Fallback { get; set; }

        public static void Restore(IInputElement target, Window window)
        {
            if (target is UIElement u && IsReallyFocusable(u) && u.Focus()) return;
            if (target is ContentElement c && c.Focusable && c.IsEnabled
                && FindHost(c) is UIElement host && IsReallyFocusable(host, needFocusable: false) && Keyboard.Focus(c) == c) return;
            try { if (Fallback?.Invoke() == true) return; } catch { }
            // Nothing to go back to: keep the keyboard in the window so shortcuts still work.
            window?.Focus();
        }

        // Visible, enabled, focusable, laid out with a real size, and no ancestor shrunk to nothing or hidden.
        public static bool IsReallyFocusable(UIElement e, bool needFocusable = true)
        {
            if (e == null || !e.IsVisible || !e.IsEnabled || (needFocusable && !e.Focusable)) return false;
            if (PresentationSource.FromVisual(e) == null) return false;   // not in a window any more
            for (DependencyObject d = e; d != null; d = Parent(d))
            {
                if (d is Window) break;
                if (d is UIElement el)
                {
                    if (el.Visibility != Visibility.Visible || el.Opacity <= 0.01) return false;
                    var size = el.RenderSize;
                    if (size.Width < 1 || size.Height < 1) return false;
                }
            }
            return true;
        }

        static DependencyObject Parent(DependencyObject d) =>
            d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d)
                                                                       : LogicalTreeHelper.GetParent(d);

        static UIElement FindHost(ContentElement c)
        {
            for (DependencyObject d = c; d != null; d = LogicalTreeHelper.GetParent(d))
                if (d is UIElement u) return u;
            return null;
        }
    }
}
