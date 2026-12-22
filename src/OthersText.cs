using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SkreetOs
{
    // What the app says about the hub and the profile's other PCs (OthersPage.xaml, MainWindow.Others.cs, NewTaskSheet.xaml.cs). The same words as
    // on the phone (Web\commands.js, app.js) where it shows the same thing. No WPF in here, so the tests can read it.
    internal static class OthersText
    {
        public const string OnlyLook = "Only to look at from here. Your phone can control it.";
        public const string HubAway = "The hub can't be reached, so nothing can be sent to it. Nothing you do here is kept to send later: try again when it's back.";
        public static string NotAllowed => $"This PC may not control the hub yet. Allow {Environment.MachineName} once on the hub's page on your phone: Tasks, then PCs that may control this hub. Until then you can only look.";
        public const string HubTooOld = "SkreetOs on the hub is too old to be used from here. Update it there; until then you can only look.";
        public const string NotSure = "It isn't known yet whether this PC may control the hub. Until then you can only look.";

        // Only the hub, only while it's there, and only after the yes on it. Everything that has a button asks this.
        public static bool Usable(RemoteComputer c) => c is { Hub: true, Online: true, Control: "on" };

        // Why it can't be used from here, or null when it can.
        public static string Problem(RemoteComputer c) =>
            c == null ? "That computer isn't in this profile any more." :
            !c.Hub ? OnlyLook :
            !c.Online ? HubAway :
            c.Control switch
            {
                "on" => null,
                "off" => NotAllowed,
                "update" => string.IsNullOrWhiteSpace(c.Notice) ? HubTooOld : c.Notice,
                _ => NotSure
            };

        // The same with what the computer's own notice adds: what to update there, or that the hub can't say how it is. Null when there's nothing to say.
        public static string Note(RemoteComputer c)
        {
            var (why, more) = (Problem(c), Notice(c));
            return why == null || more == null || why.Contains(more, StringComparison.Ordinal) ? why ?? more : why + " " + more;
        }

        public static string Notice(RemoteComputer c) => string.IsNullOrWhiteSpace(c?.Notice) ? null : c.Notice.Trim();

        public const string AskedAlready = "It isn't known yet whether this was done already. SkreetOs asks the hub what became of it; until it's known the same can't be asked twice.";
        public const string FiledAlready = "The hub has this one already. Press Create again only if you want another.";
        public static string LongTitle(string title) => $"The title is too long: {title.Length:N0} characters, and the most is {NewTaskSheet.MostTitle}.";
        public const string KeepsTask = "The hub also keeps this text in the task, because its agent starts from it.";
        public const string AskChats = "Your other PCs can't show this PC's chat messages yet: that wasn't asked when you turned copying them on. Choose in Settings → Connections → SkreetOs hub.";

        public static string Kind(RemoteComputer c) => c.Hub ? "Hub" : "PC";

        // "Online", or when it was last there.
        public static string Presence(RemoteComputer c, DateTime now) =>
            c.Online ? "Online" : c.LastSeenUtc is DateTime seen ? "Last seen " + Ago(seen, now) : "Not connected yet";

        // How old what's shown is.
        public static string Copied(RemoteComputer c, DateTime now) =>
            c.CopiedUtc is DateTime at ? "copied " + Ago(at, now) : c.Online ? "first copy on its way" : "nothing copied yet";

        public static string Ago(DateTime utc, DateTime now)
        {
            var s = Math.Max(0, (now - utc.ToUniversalTime()).TotalSeconds);
            return s < 60 ? "just now" : s < 3600 ? $"{(int)(s / 60)} min ago" : s < 86400 ? $"{(int)(s / 3600)} h ago" : s < 172800 ? "yesterday" : $"{(int)(s / 86400)} days ago";
        }

        public static string When(DateTime? utc)
        {
            if (utc is not DateTime at) return "";
            var local = at.ToLocalTime();
            return local.Date == DateTime.Today ? local.ToString("HH:mm", CultureInfo.CurrentCulture) : local.ToString("ddd d MMM, HH:mm", CultureInfo.CurrentCulture);
        }

        public static string Left(DateTime untilUtc, DateTime now)
        {
            var left = untilUtc.ToUniversalTime() - now;
            return left <= TimeSpan.Zero ? "ended" : left.TotalSeconds >= 60 ? $"{(int)left.TotalMinutes}:{left.Seconds:00} left" : $"{(int)left.TotalSeconds}s left";
        }

        // A compact line: what's going on there. Null when nothing is.
        public static string Doing(int working, int waiting)
        {
            var parts = new List<string>();
            if (working > 0) parts.Add(working == 1 ? "1 chat working" : working + " chats working");
            if (waiting > 0) parts.Add(waiting == 1 ? "1 thing waits for you" : waiting + " things wait for you");
            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }

        public static string Status(string status) => Enum.TryParse<TaskState>(status, out var s) && Enum.IsDefined(s) ? TaskRules.StatusName(s) : status;
        public static bool Closed(string status) => status is "Resolved" or "Cancelled";
        public static string Title(string word) => string.IsNullOrEmpty(word) ? word : char.ToUpperInvariant(word[0]) + word.Substring(1);
        public static bool Running(string tone) => tone is "Working" or "NeedsYou";

        // ---------------- what was asked for ----------------
        public static string Name(string command) => command switch
        {
            "chat.send" => "Message", "chat.stop" => "Stop", "approval.answer" => "Answer to a request", "task.launch" => "Start an agent", "task.create" => "New task",
            "task.move" => "Move a task", "task.priority" => "Change priority", "task.pin" => "Pin or unpin", "task.rename" => "Rename a task", "need.resolve" => "Mark as done",
            _ => "Command"
        };

        public static bool OnItsWay(RemoteCommand c) => c.State is "Waiting" or "Delivered";
        // The answer got lost on the way, so it may have been done. SkreetOs asks the hub what became of it; until then it's neither done nor failed,
        // and nothing sends it again by itself.
        public static bool Lost(RemoteCommand c) => c.State == "Unknown" && c.EndedUtc == null;
        public static bool Taken(RemoteCommand c) => OnItsWay(c) || c.State == "Done";
        // Nobody can cancel these from a PC, so a cancelled one wasn't done either: the yes was taken back while it waited.
        public static bool Bad(RemoteCommand c) => !Taken(c) && !Lost(c);

        // The task is filed, but nothing works on it. That stays on the list until you put it away.
        public static bool Partly(RemoteCommand c) => c.State == "Done" && c.Command == "task.create" && c.Message?.Contains(SyncCommand.NoAgent, StringComparison.Ordinal) == true;

        // How far it is, in words.
        public static string Said(RemoteCommand c, string name)
        {
            var why = string.IsNullOrWhiteSpace(c.Message) ? "." : ": " + c.Message;
            return c.State switch
            {
                "Waiting" => $"On its way to {name}.",
                "Delivered" => c.Command == "chat.send" ? $"On its way: {name} has it, and it goes out when the agent is free." : $"On its way: {name} is on it.",
                "Done" => string.IsNullOrWhiteSpace(c.Message) ? "Done" : c.Message,
                "Refused" => "Refused" + why,
                "NotSent" => "Not sent" + why,
                "Expired" => "Too late" + why,
                "Cancelled" => string.IsNullOrWhiteSpace(c.Message) ? "Cancelled" : c.Message,
                _ when Lost(c) => string.IsNullOrWhiteSpace(c.Message) ? $"Not known yet if {name} did this. SkreetOs asks what became of it." : "Not known yet: " + c.Message,
                _ => "Not known if this was done" + why
            };
        }
    }
}
