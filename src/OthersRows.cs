using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace SkreetOs
{
    // Colours by what the records say in words. The brushes follow the theme by themselves (App.xaml).
    internal static class OthersLook
    {
        public static Brush Res(string key) => (Brush)Application.Current.FindResource(key);

        // Not connected, or not open there: no tone at all, so faint.
        public static Brush Tone(string tone, bool soft = false) =>
            Enum.TryParse<AgentTone>(tone, out var t) && Enum.IsDefined(t) ? Tones.Brush(t, soft) : soft ? Res("Sunken") : Res("Faint");

        public static Brush Status(string status) => status switch
        {
            "InProgress" => Tones.Brush(AgentTone.Working),
            "Qa" => Tones.Brush(AgentTone.Review),
            "Resolved" => Res("Good"),
            "Cancelled" => Res("Faint"),
            _ => Res("Muted")
        };

        public static (Brush Ink, Brush Fill) Priority(string priority) => priority switch
        {
            "critical" => (Res("Danger"), Res("DangerSoft")),
            "high" => (Res("Warning"), Res("WarningSoft")),
            "low" => (Res("Faint"), Res("Sunken")),
            _ => (Res("Muted"), Res("Hover"))
        };

        public static (Brush Ink, Brush Fill, string Text) Risk(RemoteOtherApproval a) => a.Risk switch
        {
            "High" => (Res("Danger"), Res("DangerSoft"), "High risk"),
            "Medium" => (Res("Warning"), Res("WarningSoft"), "Check"),
            _ => (Res("Good"), Res("AccentSoft"), "Low risk")
        };
    }

    // A row of the page's list. It stays the same object while its record changes, so the list keeps its place, its selection and the keyboard.
    internal abstract class OthersRow : INotifyPropertyChanged
    {
        public string Uid { get; init; }
        public object Data { get; private set; }
        public event PropertyChangedEventHandler PropertyChanged;

        public void Take(object data)
        {
            if (ReferenceEquals(data, Data)) return;
            Data = data;
            Refresh();
        }

        public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));   // everything: also its ages and colours
        public virtual bool CanPick => true;
        public abstract string Spoken { get; }
        public override string ToString() => Spoken;   // what a screen reader falls back to, and typing in the list looks for
    }

    internal sealed class OthersHead : OthersRow
    {
        public string Text => Data as string;
        public override bool CanPick => false;
        public override string Spoken => Text;
    }

    internal sealed class OthersTask : OthersRow
    {
        public sealed record Line(string Text, Brush Ink);

        RemoteOtherTask T => (RemoteOtherTask)Data;
        public string Key => T.Key;
        public string Title => T.Title;
        public string Status => OthersText.Status(T.Status);
        public Brush StatusInk => OthersLook.Status(T.Status);
        public string Priority => OthersText.Title(T.Priority ?? "medium");
        public Brush PriorityInk => OthersLook.Priority(T.Priority).Ink;
        public Brush PriorityFill => OthersLook.Priority(T.Priority).Fill;
        public bool Pinned => T.Pinned;
        public IReadOnlyList<Line> Agents => Lines(T);
        public string More => T.Agents?.Count > 3 ? $"+{T.Agents.Count - 3} more agents" : null;
        public string Branch => T.Branch == null ? null : "⎇ " + T.Branch;
        public string Waits => T.Waits?.Text;
        public Brush WaitsInk => OthersLook.Res(T.Waits?.Attention == true ? "Warning" : "Muted");
        public string Schedule => T.Schedule == null ? null : "⏱ " + T.Schedule;
        public override string Spoken => Say(T);

        // The ones that are doing something first, as on this PC's cards.
        internal static IReadOnlyList<Line> Lines(RemoteOtherTask t) =>
            (t.Agents ?? Array.Empty<RemoteOtherAgent>()).Reverse().OrderByDescending(a => a.Tone != null).Take(3).Select(a => new Line(a.Text, OthersLook.Tone(a.Tone))).ToList();

        internal static string Say(RemoteOtherTask t) =>
            $"{t.Key}, {t.Title}, {OthersText.Status(t.Status)}, {t.Priority ?? "medium"} priority{(t.Pinned ? ", pinned" : "")}{(t.Waits == null ? "" : ", " + t.Waits.Text)}" + string.Concat((t.Agents ?? Array.Empty<RemoteOtherAgent>()).TakeLast(3).Select(a => ", " + a.Text));
    }

    internal sealed class OthersChat : OthersRow
    {
        RemoteOtherChat C => (RemoteOtherChat)Data;
        public string Name => C.Name;
        public string Title => string.IsNullOrWhiteSpace(C.Title) || C.Title == C.Name ? null : C.Title;
        public string State => C.State;
        public Brush Ink => OthersLook.Tone(C.Tone);
        public string Tool => C.Tool;
        public string Key => C.TaskKey;
        public string Activity => !string.IsNullOrWhiteSpace(C.Activity) ? C.Activity : C.Tone == null ? "Used " + OthersText.Ago(C.LastActiveUtc, DateTime.UtcNow) : null;
        public override string Spoken => $"{C.Name}, {C.State}{(C.TaskKey != null ? ", " + C.TaskKey : "")}{(Title != null ? ", " + Title : "")}";
    }

    // A question, or a permission request.
    internal sealed class OthersWait : OthersRow
    {
        RemoteOtherNeed Need => Data as RemoteOtherNeed;
        RemoteOtherApproval Asks => Data as RemoteOtherApproval;
        public string Who => Asks != null ? Asks.Agent + " asks" : OthersText.Title(string.IsNullOrWhiteSpace(Need.Reason) ? "decision" : Need.Reason);
        public string Key => Need?.TaskKey;
        public string Text => Asks != null ? (Asks.Summary ?? Asks.Tool ?? "").Replace("`", "") : Need.Text;
        public string Side => Asks != null ? OthersLook.Risk(Asks).Text : OthersText.When(Need.AtUtc);
        public Brush SideInk => Asks != null ? OthersLook.Risk(Asks).Ink : OthersLook.Res("Faint");
        public override string Spoken => Asks != null ? $"Permission request: {Who}, {Text}, {Side}" : $"{Who}{(Key != null ? ", " + Key : "")}, {Text}";
    }

    // The page's list. A few changed rows are changed one by one; anything bigger swaps the whole list at once.
    internal sealed class OthersList : ObservableCollection<OthersRow>
    {
        const int Few = 40;

        // want: every row's id, what kind it is and its record. True when the whole list was swapped, so its place has to be put back.
        public bool Show(IReadOnlyList<(string Uid, Type Kind, object Data)> want)
        {
            int start = 0, end = 0, both = Math.Min(Count, want.Count);
            bool Fits(OthersRow r, (string Uid, Type Kind, object Data) w) => r.Uid == w.Uid && r.GetType() == w.Kind;
            while (start < both && Fits(this[start], want[start])) { this[start].Take(want[start].Data); start++; }
            while (end < both - start && Fits(this[Count - 1 - end], want[want.Count - 1 - end])) { this[Count - 1 - end].Take(want[want.Count - 1 - end].Data); end++; }
            int gone = Count - start - end, fresh = want.Count - start - end;
            if (gone == 0 && fresh == 0) return false;

            var old = new Dictionary<(string, Type), OthersRow>();
            for (int i = start; i < Count - end; i++) old[(this[i].Uid, this[i].GetType())] = this[i];
            OthersRow Row((string Uid, Type Kind, object Data) w)
            {
                if (!old.Remove((w.Uid, w.Kind), out var r)) r = w.Kind == typeof(OthersTask) ? new OthersTask { Uid = w.Uid } : w.Kind == typeof(OthersChat) ? new OthersChat { Uid = w.Uid } : w.Kind == typeof(OthersWait) ? new OthersWait { Uid = w.Uid } : new OthersHead { Uid = w.Uid };
                r.Take(w.Data);
                return r;
            }

            if (gone + fresh > Few)
            {
                var rows = new List<OthersRow>(want.Count);
                for (int i = 0; i < want.Count; i++) rows.Add(i < start ? this[i] : i >= want.Count - end ? this[Count - (want.Count - i)] : Row(want[i]));
                Items.Clear();
                foreach (var r in rows) Items.Add(r);
                OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
                OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
                OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
                return true;
            }
            for (int i = start; i < want.Count - end; i++)
            {
                if (i < Count - end && Fits(this[i], want[i])) { old.Remove((want[i].Uid, want[i].Kind)); this[i].Take(want[i].Data); continue; }
                var row = Row(want[i]);
                int at = IndexOf(row);
                if (at >= 0) Move(at, i); else Insert(i, row);
            }
            while (Count > want.Count) RemoveAt(want.Count - end);
            return false;
        }
    }

    // A message as the page draws it. Its files are on another computer, so nothing in it opens here (MarkdownView.Elsewhere).
    internal sealed class OthersMessage : ChatMessage
    {
        public string Head { get; init; }
        public string FilesText { get; init; }   // the names of what went with it: their folder over there means nothing here
        public bool HasFiles => FilesText != null;
        public string Spoken => Head + ": " + Util.Clip(Text ?? ToolsText, 200);

        public static OthersMessage From(RemoteMessage m)
        {
            bool mine = m.Role == "user";
            string text = m.Text, files = null;
            if (mine && text != null && System.Text.RegularExpressions.Regex.Match(text, @"\A([\s\S]*?)(?:\n\n|\A)Attached files:\n((?:- .+(?:\n|\z))+)\z") is { Success: true } with)
            {
                text = with.Groups[1].Value;
                files = string.Join("\n", with.Groups[2].Value.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(f => "📎 " + f.Substring(2).Split('/', '\\').LastOrDefault(p => p != "")));
            }
            var who = !string.IsNullOrWhiteSpace(m.Who) ? m.Who : mine ? "You" : "Agent";
            return new OthersMessage
            {
                Role = mine ? "user" : "assistant", Speaker = who, Text = text, Ts = m.AtUtc, FilesText = files, Tools = (m.Tools ?? Array.Empty<string>()).Select(t => new ToolCall { Name = t }).ToList(),
                Head = who + (m.AtUtc is DateTime at ? "  " + at.ToLocalTime().ToString("ddd d MMM, HH:mm", CultureInfo.CurrentCulture) : "")
            };
        }

        public bool Same(OthersMessage o) => Text == o.Text && Head == o.Head && FilesText == o.FilesText && Tools.Select(t => t.Name).SequenceEqual(o.Tools.Select(t => t.Name));
    }
}
