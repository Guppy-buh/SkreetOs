using System;
using System.Globalization;
#if !SKREETOS_WEB
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
#endif

namespace SkreetOs
{
    // An agent's status, as one of Kairos IDE's five tones (plus Stale). Every surface that shows status
    // (pane headers, alerts, the status bar, the queue window, Overview, the tray) uses these, so one agent
    // reads the same everywhere:
    //   Working  - purple: a turn is running
    //   NeedsYou - orange: waiting on a permission prompt or a question
    //   Review   - green: a turn finished and you haven't looked at it yet
    //   Idle     - grey: finished and seen, ready for the next prompt
    //   Error    - red: stopped with an error
    //   Stale    - faint: the last reading is too old to trust
    public enum AgentTone { Working, NeedsYou, Review, Idle, Error, Stale }

    public static class Tones
    {
        public static string Label(AgentTone t) => t switch
        {
            AgentTone.Working => "Working",
            AgentTone.NeedsYou => "Needs you",
            AgentTone.Review => "Ready for review",
            AgentTone.Idle => "Idle",
            AgentTone.Error => "Error",
            _ => "Stale"
        };

        // Most urgent first: what calls for you leads any list or count.
        public static int Rank(AgentTone t) => t switch
        {
            AgentTone.Error => 0,
            AgentTone.NeedsYou => 1,
            AgentTone.Review => 2,
            AgentTone.Working => 3,
            AgentTone.Idle => 4,
            _ => 5
        };

        // True for the tones that ask something of you (they chime, badge and sort first).
        public static bool CallsForYou(AgentTone t) => t == AgentTone.Error || t == AgentTone.NeedsYou || t == AgentTone.Review;

        public static string ResourceKey(AgentTone t, bool soft = false) => "Tone" + t + (soft ? "Soft" : "");

#if !SKREETOS_WEB
        public static Brush Brush(AgentTone t, bool soft = false) =>
            Application.Current?.TryFindResource(ResourceKey(t, soft)) as Brush ?? Brushes.Gray;
#endif

        // A short age: 12s, 4m, 2h, 3d.
        public static string Age(DateTime? sinceUtc)
        {
            if (sinceUtc == null) return "";
            var t = DateTime.UtcNow - sinceUtc.Value.ToUniversalTime();
            if (t < TimeSpan.Zero) t = TimeSpan.Zero;
            return t.TotalSeconds < 60 ? $"{(int)t.TotalSeconds}s"
                 : t.TotalMinutes < 60 ? $"{(int)t.TotalMinutes}m"
                 : t.TotalHours < 24 ? $"{(int)t.TotalHours}h"
                 : $"{(int)t.TotalDays}d";
        }

        // The pill's text: "Working · 12s", or just the label when there's no time.
        public static string Pill(AgentTone t, DateTime? sinceUtc = null)
        {
            var age = Age(sinceUtc);
            return age == "" ? Label(t) : Label(t) + " · " + age;
        }
    }

#if !SKREETOS_WEB
    // XAML: Foreground="{Binding Tone, Converter={StaticResource ToneBrush}}" (or ToneSoftBrush for a pill's fill).
    public class ToneBrushConverter : IValueConverter
    {
        public bool Soft { get; set; }

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is AgentTone t ? Tones.Brush(t, Soft) : Brushes.Transparent;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
#endif
}
