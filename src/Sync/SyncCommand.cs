using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SkreetOs
{
    // A file that goes with a command. Its id is all the PC can ask the hub for; it never hears a path.
    internal sealed record SyncFile(string Id, string Name, long Size, string Sha256);

    // What the phone may ask of a computer (docs/SYNC.md 7.6). The hub reads it from the phone and the owner reads it from the hub, both here:
    // whatever isn't listed is refused, so there is no way to name a folder, a permission mode, CLI arguments, a setting, or "allow for this chat".
    internal sealed class SyncCommand
    {
        // How a new task whose agent couldn't start is told. It's done, for asking again would file it twice, but whoever asked has to know (OthersText.Partly).
        public const string NoAgent = " is saved, but its agent didn't start: ";
        public static bool Partly(RemoteCommand c) => c.State == "Done" && c.Command == "task.create" && c.Message?.Contains(NoAgent, StringComparison.Ordinal) == true;

        enum Is { Id, Text, Line, Provider, Priority, Column, Choice, Flag }
        sealed record Arg(string Name, Is What, bool Needed = true);
        // Life: how long it waits for its computer. Null: that has to be connected. Expects: the value you saw has to come along.
        sealed record Kind(string Name, TimeSpan? Life, string About, bool Expects, bool Files, params Arg[] Args);

        static readonly TimeSpan Week = TimeSpan.FromDays(7);
        internal static readonly TimeSpan Day = TimeSpan.FromHours(24), Now = TimeSpan.FromSeconds(60);   // how old one that needs a connected computer may get

        static readonly Dictionary<string, Kind> Kinds = new Kind[]
        {
            new("chat.send", Day, "chat", false, true, new Arg("chat", Is.Id), new Arg("text", Is.Text, false)),
            new("chat.stop", null, "chat", false, false, new Arg("chat", Is.Id), new Arg("turn", Is.Id)),
            new("chat.read", Week, "chat", false, false, new Arg("chat", Is.Id)),
            new("approval.answer", null, null, false, false, new Arg("approval", Is.Line), new Arg("choice", Is.Choice)),
            new("orchestrator.send", Day, null, false, false, new Arg("text", Is.Text)),
            new("orchestrator.clear", null, null, false, false),   // forgets its chat for good, so only while you can see what it holds
            new("task.launch", Day, "task", false, false, new Arg("task", Is.Id), new Arg("provider", Is.Provider, false),
                new Arg("startWaiting", Is.Flag, false)),   // the person saw that it waits on other tasks, and starts it anyway. Only sent then: an older version refuses what it doesn't know
            new("task.create", Week, "project", false, true, new Arg("project", Is.Id), new Arg("prompt", Is.Text), new Arg("title", Is.Line, false), new Arg("priority", Is.Priority, false),
                new Arg("provider", Is.Provider, false), new Arg("launch", Is.Flag, false), new Arg("worktree", Is.Flag, false)),
            new("task.move", Week, "task", true, false, new Arg("task", Is.Id), new Arg("to", Is.Column)),
            new("task.priority", Week, "task", true, false, new Arg("task", Is.Id), new Arg("priority", Is.Priority)),
            new("task.pin", Week, "task", true, false, new Arg("task", Is.Id), new Arg("pinned", Is.Flag)),
            new("task.rename", Week, "task", true, false, new Arg("task", Is.Id), new Arg("title", Is.Line)),
            new("need.resolve", Week, "need", false, false, new Arg("need", Is.Id)),
        }.ToDictionary(k => k.Name);

        readonly Kind kind;
        readonly Dictionary<string, string> args;

        SyncCommand(Kind kind, Dictionary<string, string> args, string expect, bool anyway, IReadOnlyList<SyncFile> files) =>
            (this.kind, this.args, Expect, Anyway, Files) = (kind, args, expect, anyway, files);

        public string Name => kind.Name;
        public string Expect { get; }
        public bool Anyway { get; }                      // the person was told that its text looks like a key, and said Send anyway
        public IReadOnlyList<SyncFile> Files { get; }
        public string this[string arg] => args.GetValueOrDefault(arg);
        public bool On(string flag) => this[flag] == "true";
        public string About => kind.About == null ? null : this[kind.About];
        public TimeSpan? Life => Name == "task.create" && On("launch") ? Day : kind.Life;
        // What the person wrote, where a key could be in it.
        public IEnumerable<string> Texts => new[] { this["text"], this["prompt"], this["title"] }.Where(t => t != null);

        // Null, and why, when anything about it isn't exactly as it should be.
        public static SyncCommand Read(string name, JsonElement given, string expect, bool anyway, IReadOnlyList<SyncFile> files, out string why)
        {
            why = null;
            if (name == null || !Kinds.TryGetValue(name, out var kind)) { why = "This SkreetOs doesn't know that command."; return null; }
            if (given.ValueKind != JsonValueKind.Object) { why = "That command isn't complete."; return null; }
            var args = new Dictionary<string, string>();
            foreach (var p in given.EnumerateObject())
            {
                if (kind.Args.FirstOrDefault(a => a.Name == p.Name) is not Arg a || args.ContainsKey(p.Name)) { why = "That command asks for something this SkreetOs doesn't allow or know."; return null; }
                if (p.Value.ValueKind == JsonValueKind.Null && !a.Needed) continue;
                if (Value(a.What, p.Value) is not string v) { why = $"That command's {a.Name} isn't right."; return null; }
                if (v == "" && !a.Needed) continue;
                args[a.Name] = v;
            }
            files ??= Array.Empty<SyncFile>();
            if (kind.Args.FirstOrDefault(a => a.Needed && string.IsNullOrWhiteSpace(args.GetValueOrDefault(a.Name))) is Arg missing) why = $"That command has no {missing.Name}.";
            else if (kind.Expects != (expect != null) || expect?.Length > 400) why = "That command doesn't say what it changes.";
            else if (files.Count > 0 && !kind.Files || files.Count > RemoteUploads.MaxPerMessage || files.Select(f => f.Id).Distinct().Count() != files.Count) why = "That command can't have those files.";
            else if (files.Any(f => !SkreetStore.IsUid(f.Id) || string.IsNullOrWhiteSpace(f.Name) || f.Name.Length > 300 || f.Size is < 0 or > RemoteUploads.MaxFile || !IsHash(f.Sha256))) why = "That command's files aren't right.";
            else if (name == "chat.send" && files.Count == 0 && string.IsNullOrWhiteSpace(args.GetValueOrDefault("text"))) why = "Write a message first.";
            else if (name == "task.create" && files.Count > 0 && args.GetValueOrDefault("launch") != "true") why = "Files can only go with a task whose agent starts now.";
            return why == null ? new SyncCommand(kind, args, expect, anyway, files) : null;
        }

        static string Value(Is what, JsonElement v)
        {
            if (what == Is.Flag) return v.ValueKind switch { JsonValueKind.True => "true", JsonValueKind.False => "false", _ => null };
            if (v.ValueKind != JsonValueKind.String) return null;
            string s;
            try { s = v.GetString(); } catch (InvalidOperationException) { return null; }   // half a character
            return what switch
            {
                Is.Id => SkreetStore.IsUid(s) ? s : null,
                Is.Text => s.Trim() is { Length: <= RemoteServer.MaxText } t ? t : null,
                Is.Line => s.Length <= 400 && !s.Any(char.IsControl) ? s.Trim() : null,
                Is.Provider => Regex.IsMatch(s, @"\A[a-z0-9\-]{0,40}\z") ? s : null,
                Is.Priority => s == "" || Domain.Priorities.Contains(s) ? s : null,
                Is.Column => Enum.GetNames<TaskState>().Contains(s) ? s : null,
                Is.Choice => s is "allow" or "deny" or "stop" ? s : null,
                _ => null
            };
        }

        internal static bool IsHash(string s) => s?.Length == 64 && s.All(char.IsAsciiHexDigitUpper);

        // For the hub's list, and for sending.
        public Dictionary<string, object> Args() => args.ToDictionary(a => a.Key, a => kind.Args.First(k => k.Name == a.Key).What == Is.Flag ? a.Value == "true" : (object)a.Value);

        // ---------------- on the wire ----------------
        // command {id, target, command, control, ttl, sent, args, expect, anyway, files}. Without args it only asks what became of that id:
        // its time is up, or its text wasn't kept.
        static readonly HashSet<string> Fields = new() { "type", "profileId", "id", "target", "command", "control", "ttl", "sent", "args", "expect", "anyway", "files" };
        static readonly HashSet<string> FileFields = new() { "id", "name", "size", "sha256" };

        public static object Wire(string profileId, CommandRow row, string args, string expect, IReadOnlyList<SyncFile> files, TimeSpan left) => args == null
            ? new { type = "command", profileId, id = row.Id, target = row.Target, command = row.Command, control = row.Control, ttl = 0L, sent = row.Created }
            : new
            {
                type = "command", profileId, id = row.Id, target = row.Target, command = row.Command, control = row.Control, ttl = Math.Max(0L, (long)left.TotalMilliseconds), sent = row.Created,
                args = JsonDocument.Parse(args).RootElement, expect, anyway = row.Live, files
            };

        public static SyncCommand FromWire(JsonElement m, out string why)
        {
            why = "That command asks for something this SkreetOs doesn't allow or know.";
            if (m.EnumerateObject().Any(p => !Fields.Contains(p.Name)) || m.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() > 1)) return null;
            var files = new List<SyncFile>();
            if (Util.Has(m, "files", out var list) && list.ValueKind != JsonValueKind.Null)
            {
                if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > RemoteUploads.MaxPerMessage) return null;
                foreach (var f in list.EnumerateArray())
                {
                    if (f.ValueKind != JsonValueKind.Object || f.EnumerateObject().Any(p => !FileFields.Contains(p.Name)) || !Util.Has(f, "size", out var size) || size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out var bytes)) return null;
                    files.Add(new SyncFile(Util.Str(f, "id"), Util.Str(f, "name"), bytes, Util.Str(f, "sha256")));
                }
            }
            if (!Util.Has(m, "args", out var args)) return null;
            return Read(Util.Str(m, "command"), args, Util.Str(m, "expect"), Util.Bool(m, "anyway"), files, out why);
        }
    }
}
