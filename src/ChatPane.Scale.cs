using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SkreetOs
{
    // Each pane's own size (like a browser's zoom): Ctrl+wheel over the pane makes it bigger or smaller, Ctrl+Shift+wheel
    // does every pane at once. Ctrl+0 / Ctrl+Shift+0 (and Ctrl+plus/minus) arrive from MainWindow, which knows which
    // pane you mean. The whole pane scales (header, messages, input) and keeps its place in the layout; the size is
    // saved with the pane (PaneState.Scale).
    public partial class ChatPane
    {
        public const double MinScale = 0.6, MaxScale = 2.0, ScaleStep = 0.1;

        readonly ScaleTransform scaleTransform = new ScaleTransform(1, 1);
        DispatcherTimer scaleHintTimer;

        public double TextScale { get; private set; } = 1;

        // Ctrl+Shift+wheel: every pane should take this size (MainWindow.Panes.cs applies it).
        public event Action<ChatPane, double> ScaleAllRequested;
        public event Action<ChatPane> ScaleChanged;

        void InitScale()
        {
            if (Frame.Child is FrameworkElement content) content.LayoutTransform = scaleTransform;
            PreviewMouseWheel += (s, e) =>
            {
                if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
                e.Handled = true;   // don't scroll the messages too
                var next = Clamp(TextScale + Math.Sign(e.Delta) * ScaleStep);
                if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) ScaleAllRequested?.Invoke(this, next);
                else SetScale(next);
            };
        }

        public static double Clamp(double s) => Math.Round(Math.Clamp(s, MinScale, MaxScale), 2);

        public void SetScale(double scale, bool hint = true)
        {
            scale = Clamp(scale);
            if (Math.Abs(scale - TextScale) < 0.001) { if (hint) ShowScaleHint(); return; }
            TextScale = scale;
            scaleTransform.ScaleX = scaleTransform.ScaleY = scale;
            if (hint) ShowScaleHint();
            ScaleChanged?.Invoke(this);
        }

        // "Zoom 120% · Ctrl+0 resets" in the pane's status line for a moment.
        void ShowScaleHint()
        {
            var text = $"Zoom {Math.Round(TextScale * 100)}%" + (Math.Abs(TextScale - 1) > 0.001 ? " · Ctrl+0 resets" : "");
            StatusText.Text = text;
            scaleHintTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            scaleHintTimer.Stop();
            scaleHintTimer.Tick -= ClearScaleHint;
            scaleHintTimer.Tick += ClearScaleHint;
            scaleHintTimer.Start();
        }

        void ClearScaleHint(object sender, EventArgs e)
        {
            scaleHintTimer.Stop();
            if (StatusText.Text.StartsWith("Zoom ", StringComparison.Ordinal)) StatusText.Text = "";
        }
    }
}
