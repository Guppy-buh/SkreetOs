using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SkreetOs;

internal static class SyncText
{
    internal const string Hidden = "Hidden: SkreetOs couldn't check this text.";
    const string Dots = "••••••••";

    // Whether something in it was hidden, so the owner's own text probably holds a key.
    internal static bool HasHidden(string text) => text != null && (text.Contains(Dots) || text.Contains(SecretFilter.KeyHidden) || text == Hidden);

    // Text that is still growing, or stops exactly at a limit: its last word may be half a key.
    static string DropTail(string value)
    {
        int i = value.Length;
        while (i > 0 && !char.IsWhiteSpace(value[i - 1])) i--;
        return value[..i];
    }

    // Cleaning the same text again changes nothing, so a copy that is read back or passed on stays as the owner sent it.
    internal static string Clean(string text, bool growing = false, Func<string, string> scan = null)
    {
        if (string.IsNullOrEmpty(text)) return text;
        try
        {
            var safe = MaskCuts((scan ?? SecretFilter.MaskAll)(text));
            return growing ? DropTail(safe) : safe;
        }
        catch (Exception) { return Hidden; }
    }

    // Local displays can already have been through OneLine, Brief, Clip or the hook, which end what they cut with "…". Clip and the
    // hook also say how much is gone; then the last word always goes. A "…" by itself is usually someone's own, so there only a
    // word that could be the start of a key does.
    static readonly Regex Cut = new(@"(?:…|\\u2026)(?<told> \[\d+ more characters\])?", RegexOptions.CultureInvariant);

    static string MaskCuts(string text)
    {
        StringBuilder result = null;
        int done = 0;
        foreach (Match cut in Cut.Matches(text))
        {
            bool told = cut.Groups["told"].Success;
            int end = cut.Index;
            if (told) while (end > done && char.IsWhiteSpace(text[end - 1])) end--;
            int start = end;
            while (start > done && end - start < 1000 && InKey(text[start - 1])) start--;
            // The n of a \n in JSON isn't part of the word.
            if (start > 0 && start < end && text[start - 1] == '\\') start++;
            var word = text[start..end];
            if (word.Length == 0 || word.Contains('•')) continue;
            int near = Math.Max(done, start - 200);
            if (!told && !SecretFilter.MayBeCutKey(word, text[near..start])) continue;
            (result ??= new StringBuilder()).Append(text, done, start - done).Append(Dots);
            done = end;
        }
        return result == null ? text : result.Append(text, done, text.Length - done).ToString();
    }

    static bool InKey(char c) => char.IsAsciiLetterOrDigit(c) || c == '•' || "_-+/=.~!@#$%^&*:".Contains(c);

    // Task text never carries where files are on this computer: not the list of attached files, not the folder uploads go to, and
    // not a full path someone pasted. The rest of the text stays. "/health" and "</div>" aren't paths.
    const string PathHidden = "[Local path hidden]";
    const string NotInPath = @"\s""'`<>|*?";
    static readonly Regex LocalPath = new(
        @"(?:(?<![A-Za-z0-9])[A-Za-z]:[\\/](?!/)|(?<![\w\\])\\\\[\w.\-$]{1,100}\\+)(?:[^\r\n""'`<>|*?:\\/]{1,100}\\+|[^" + NotInPath + @":\\/]{1,100}/)*[^" + NotInPath + @"\\/]*" +
        @"|(?<![\w./<\\])(?:~/|/(?:home|Users|tmp|mnt|media|root|run/media|var/(?:home|folders|tmp)|private)/)[^" + NotInPath + "]+" +
        @"|\bfile:/+[^" + NotInPath + "]+", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(10));

    static string HidePaths(string text)
    {
        foreach (var added in new[] { "\n\nAttached files:", "\n\n🖼 " })
            if (text.IndexOf(added, StringComparison.Ordinal) is var at && at >= 0) text = text[..at];
        // To the end of the line: the names of uploaded files can have spaces.
        text = Regex.Replace(text, Regex.Escape(Platform.LocalDir) + @"[^\r\n""'`]*", PathHidden, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return LocalPath.Replace(text, PathHidden);
    }

    internal static string TaskText(string value, bool title = false)
    {
        if (string.IsNullOrEmpty(value)) return value;
        try
        {
            var safe = HidePaths(Clean(value, value.Length is 12000 or 20000 || title && Capped(value)));
            return title ? Util.OneLine(safe, 160) : safe;
        }
        catch (Exception) { return Hidden; }
    }

    // As long as a title gets, without the "…" of one that was cut to fit.
    static bool Capped(string title) => title.Length == 160 && !title.EndsWith('…');

    internal static string Title(string value) =>
        value == null ? null : Util.OneLine(Clean(value, Capped(value)), 160);

    internal static string Message(string value, bool growing)
    {
        var safe = Clean(value, growing);
        if (safe == null || safe.Length <= Util.MaxText) return safe;
        return safe[..(char.IsHighSurrogate(safe[Util.MaxText - 1]) ? Util.MaxText - 1 : Util.MaxText)];
    }

    internal static string Tool(string value) => Util.OneLine(Clean(value), 300);

    // What Repo below gives (host/path), as it arrives in a record.
    internal static bool IsRepo(string value) =>
        value != null && Regex.IsMatch(value, @"\A[a-zA-Z0-9][a-zA-Z0-9.\-]*(?:/[\w.\-]+)+\z") && Clean(value) == value;

    // Accept conventional network URLs or scp syntax only. Never fall back to the input.
    internal static string Repo(string remote)
    {
        if (string.IsNullOrWhiteSpace(remote) || remote.Any(char.IsWhiteSpace) || remote.Contains('\\')) return null;
        if (!remote.Contains("://"))
        {
            var scp = Regex.Match(remote, @"^(?:[\w.-]+@)?(?<host>[a-zA-Z0-9.-]{2,}):(?<path>[^:@?#]+)$");
            if (!scp.Success || scp.Groups["host"].Value is "http" or "https" or "ssh" or "file" or "git") return null;
            remote = "ssh://" + scp.Groups["host"].Value + "/" + scp.Groups["path"].Value;
        }
        if (!Uri.TryCreate(remote, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http" or "ssh" or "git") ||
            uri.HostNameType == UriHostNameType.Basic || !uri.IsWellFormedOriginalString() ||
            !Regex.IsMatch(uri.AbsolutePath, @"^/[\w.-]+(?:/[\w.-]+)*/?$")) return null;
        var repo = uri.Host + uri.AbsolutePath.TrimEnd('/');
        return Clean(repo) == repo ? repo : null;
    }
}

// The database (Store.Sync.cs) keeps ids as 32 hex digits. Records have the same ids as GUIDs, which JSON writes with hyphens.
internal static class SyncId
{
    internal static Guid FromDatabase(string uid) =>
        SkreetStore.IsUid(uid) ? Guid.ParseExact(uid, "N") : throw new FormatException("Not the id of a record.");
    internal static string ToDatabase(Guid id) => id.ToString("N");
}

// Only stored data types can be wrapped. Live state and chat text have separate lifetimes.
internal abstract record SyncData
{
    // The name each type travels under: the same one the change list uses (SkreetStore.Synced).
    internal static readonly IReadOnlyDictionary<Type, string> Types = new Dictionary<Type, string>
    {
        [typeof(SyncComputer)] = "computer", [typeof(SyncProject)] = "project", [typeof(SyncTask)] = "task", [typeof(SyncAgent)] = "agent",
        [typeof(SyncSchedule)] = "schedule", [typeof(SyncNeed)] = "need", [typeof(SyncOrchestratorMessage)] = "orchestratorMessage", [typeof(SyncChat)] = "chat",
        [typeof(SyncUsage)] = "usage"
    };
}

// Any record, whatever its type. SyncWire.cs reads and writes them.
internal interface ISyncRecord
{
    string Type { get; }
    Guid Uid { get; }
    Guid Owner { get; }
    long Rev { get; }
    Guid ChangeId { get; }
    bool Deleted { get; }
    [JsonIgnore] SyncData Body { get; }   // its Data
}

internal sealed record SyncRecord<T>(Guid Uid, Guid Owner, long Rev, Guid ChangeId, bool Deleted, T Data) : ISyncRecord where T : SyncData
{
    SyncData ISyncRecord.Body => Data;
    static readonly string Name = SyncData.Types.TryGetValue(typeof(T), out var name) ? name : throw new NotSupportedException(typeof(T).Name + " isn't a record that syncs.");

    // Follows from the data. A record that arrives under another name is refused.
    [JsonRequired, JsonPropertyOrder(-1)]
    public string Type { get; init => field = value == Name ? value : throw new JsonException("Not a record of type " + Name + "."); } = Name;
    public bool Deleted { get; } = Deleted;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public T Data { get; } = Deleted ? null : Data ?? throw new ArgumentNullException(nameof(Data));
}

internal sealed record SyncKeyBlock(int Start, int End);

internal sealed record SyncInstalledAgent(string Id, string Name)
{
    public string Id { get; } = SyncText.Clean(Id);
    public string Name { get; } = SyncText.Clean(Name);
}

internal sealed record SyncComputer(string Name, string Platform, string Version, SyncKeyBlock KeyBlock, SyncInstalledAgent[] InstalledAgents) : SyncData
{
    public string Name { get; } = SyncText.Clean(Name);
    public string Platform { get; } = SyncText.Clean(Platform);
    public string Version { get; } = SyncText.Clean(Version);
}

internal sealed record SyncProject(string Name, string Prefix, string Folder, string Repo) : SyncData
{
    public string Name { get; } = SyncText.Clean(Name);
    public string Prefix { get; } = SyncText.Clean(Prefix);
    public string Folder { get; } = SyncText.Clean(Folder);
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Repo { get; } = SyncText.IsRepo(Repo) ? Repo : SyncText.Repo(Repo);

    // From this computer's own data: remote is what git says, and anything but a network address is left out.
    internal static SyncProject From(string name, string prefix, string folder, string remote) => new(name, prefix, folder, SyncText.Repo(remote));
}

internal sealed record SyncTask(Guid ProjectUid, string Key, string Title, string Summary, string Prompt, string Status, string Priority,
    bool Pinned, string OrderKey, string Branch, string BaseBranch, bool HasWorktree, DateTime Created,
    DateTime Updated, DateTime? Closed, Guid[] WaitsOn = null) : SyncData
{
    internal const int MostWaits = 100;
    public string Key { get; } = SyncText.Clean(Key);
    public string Title { get; } = SyncText.TaskText(Title, title: true);
    public string Summary { get; } = SyncText.TaskText(Summary);
    public string Prompt { get; } = SyncText.TaskText(Prompt);
    public string Status { get; } = SyncText.Clean(Status);
    public string Priority { get; } = SyncText.Clean(Priority);
    public string OrderKey { get; } = SyncText.Clean(OrderKey);
    public string Branch { get; } = SyncText.Clean(Branch);
    public string BaseBranch { get; } = SyncText.Clean(BaseBranch);
    // The uids of the tasks it depends on, also resolved ones. Left out when there are none, as an older version does. One may name a task that
    // comes later, or never did: that's for whoever shows it (SyncShown).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid[] WaitsOn { get; } = WaitsOn is { Length: > 0 } ? WaitsOn.Distinct().Take(MostWaits).ToArray() : null;

    internal static SyncTask From(Guid projectUid, TaskItem t) =>
        new(projectUid, t.Key, t.Title, t.Summary, t.Prompt, t.Status.ToString(), t.Priority, t.Pinned,
            t.OrderKey, t.Branch, t.BaseBranch, t.Worktree != null, t.CreatedUtc, t.UpdatedUtc, t.ClosedUtc);
}

internal sealed record SyncAgent(Guid TaskUid, Guid? ChatUid, string Provider, string Model, string Effort, string PermissionMode,
    string Title, string Activity, DateTime Updated) : SyncData
{
    public string Provider { get; } = SyncText.Clean(Provider);
    public string Model { get; } = SyncText.Clean(Model);
    public string Effort { get; } = SyncText.Clean(Effort);
    public string PermissionMode { get; } = SyncText.Clean(PermissionMode);
    public string Title { get; } = SyncText.Title(Title);
    public string Activity { get; } = SyncText.Clean(Activity);
}

internal sealed record SyncSchedule(Guid TaskUid, DateTime NextTime, string Repeat, string Provider, bool Enabled) : SyncData
{
    public string Repeat { get; } = SyncText.Clean(Repeat);
    public string Provider { get; } = SyncText.Clean(Provider);
}

internal sealed record SyncNeed(Guid? TaskUid, string Agent, string Reason, string Text, DateTime Created, DateTime? Resolved) : SyncData
{
    public string Agent { get; } = SyncText.Clean(Agent);
    public string Reason { get; } = SyncText.Clean(Reason);
    public string Text { get; } = SyncText.Clean(Text, Text?.Length == 4000);
}

internal sealed record SyncOrchestratorMessage(string Role, string Text, DateTime Time) : SyncData
{
    public string Role { get; } = SyncText.Clean(Role);
    public string Text { get; } = SyncText.Clean(Text);
}

internal sealed record SyncChat(string Name, string Provider, string Model, string Title, Guid? TaskUid, Guid? ProjectUid, DateTime Created,
    DateTime LastActive, DateTime? Closed) : SyncData
{
    public string Name { get; } = SyncText.Clean(Name);
    public string Provider { get; } = SyncText.Clean(Provider);
    public string Model { get; } = SyncText.Clean(Model);
    public string Title { get; } = SyncText.Title(Title);
}

// What a computer measures about usage: the same numbers as its own GET /api/usage (UsageReport.ForPhone), so the hub can show each PC's
// (docs/SYNC.md 4.1). One record per computer, with the computer's own id as its uid. No account name or email: plan windows are a percentage and
// a time, the rest are token counts by tool, period, day and model. Lists are capped, numbers can't be negative or not a number.
internal sealed record SyncUsage(bool Available, string Reason, DateTime? Updated, SyncPlanUsage[] Plan, SyncTokenUsage[] Tokens, SyncDayUsage[] Daily,
    SyncModelUsage[] Models) : SyncData
{
    internal const int Most = 100;
    // A record with only a newer time isn't sent again until it is this much newer.
    internal static readonly TimeSpan Refresh = TimeSpan.FromMinutes(15);

    public string Reason { get; } = SyncText.Clean(Reason);
    public SyncPlanUsage[] Plan { get; } = Cap(Plan);
    public SyncTokenUsage[] Tokens { get; } = Cap(Tokens);
    public SyncDayUsage[] Daily { get; } = Cap(Daily);
    public SyncModelUsage[] Models { get; } = Cap(Models);

    static T[] Cap<T>(T[] list) where T : class => (list ?? Array.Empty<T>()).Where(x => x != null).Take(Most).ToArray();
    internal static long Count(long n) => Math.Max(0, n);

    internal static SyncUsage From(RemoteUsage u) => new(u.Available, u.Reason, u.Updated,
        u.Plan?.Select(p => new SyncPlanUsage(p.Tool, p.Name, p.UsedPercent, p.ResetsAt)).ToArray(),
        u.Tokens?.Select(t => new SyncTokenUsage(t.Tool, t.Period, t.Tokens)).ToArray(),
        u.Daily?.Select(d => new SyncDayUsage(d.Date, d.Tokens)).ToArray(),
        u.Models?.Select(m => new SyncModelUsage(m.Model, m.Tokens)).ToArray());

    internal RemoteUsage ToRemote() => new(Available, Available ? null : Reason ?? "No usage reported yet", Updated,
        Plan.Select(p => new RemotePlanUsage(p.Tool, p.Name, p.UsedPercent, p.ResetsAt)).ToList(),
        Tokens.Select(t => new RemoteTokenUsage(t.Tool, t.Period, t.Tokens)).ToList(),
        Daily.Select(d => new RemoteDayUsage(d.Date, d.Tokens)).ToList(),
        Models.Select(m => new RemoteModelUsage(m.Model, m.Tokens)).ToList());

    // Whether what was sent (JSON, as Data gives it) still says the same: the same numbers, and a time that isn't Refresh older.
    internal bool SameAs(string sent)
    {
        if (sent == null) return false;
        try
        {
            var before = JsonSerializer.Deserialize<SyncUsage>(sent, JsonSerializerOptions.Web);
            if (before == null || Updated - before.Updated >= Refresh || before.Updated - Updated >= Refresh || Updated.HasValue != before.Updated.HasValue) return false;
            return JsonSerializer.Serialize(this with { Updated = null }, JsonSerializerOptions.Web) == JsonSerializer.Serialize(before with { Updated = null }, JsonSerializerOptions.Web);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { return false; }
    }
}

internal sealed record SyncPlanUsage(string Tool, string Name, double UsedPercent, DateTime? ResetsAt)
{
    public string Tool { get; } = SyncText.Clean(Tool);
    public string Name { get; } = SyncText.Clean(Name);
    public double UsedPercent { get; } = double.IsFinite(UsedPercent) ? Math.Clamp(UsedPercent, 0, 1000) : 0;
}

internal sealed record SyncTokenUsage(string Tool, string Period, long Tokens)
{
    public string Tool { get; } = SyncText.Clean(Tool);
    public string Period { get; } = SyncText.Clean(Period);
    public long Tokens { get; } = SyncUsage.Count(Tokens);
}

internal sealed record SyncDayUsage(DateOnly Date, long Tokens)
{
    public long Tokens { get; } = SyncUsage.Count(Tokens);
}

internal sealed record SyncModelUsage(string Model, long Tokens)
{
    public string Model { get; } = SyncText.Clean(Model);
    public long Tokens { get; } = SyncUsage.Count(Tokens);
}

internal sealed record SyncMessage(string Role, string Speaker, string Text, DateTime? Time, IReadOnlyList<string> Tools)
{
    public string Role { get; } = SyncText.Clean(Role);
    public string Speaker { get; } = SyncText.Clean(Speaker);
    public string Text { get; } = SyncText.Message(Text, growing: false);
    public IReadOnlyList<string> Tools { get; } = Tools?.Select(SyncText.Tool).ToList().AsReadOnly();

    // One that is still being written goes without its unfinished last word.
    internal static SyncMessage Growing(string role, string speaker, string text, DateTime? time, IReadOnlyList<string> tools) =>
        new(role, speaker, SyncText.Message(text, growing: true), time, tools);
}

internal sealed record SyncPresence(bool Online, DateTime Since);

internal sealed record SyncChatState(Guid ChatUid, string Tone, string Activity, bool Working, Guid? TurnId, int Queued)
{
    public string Tone { get; } = SyncText.Clean(Tone);
    public string Activity { get; } = SyncText.Clean(Activity);
}

internal sealed record SyncApproval(string Id, Guid ChatUid, string Tool, string Summary, string Detail, string Folder, string Risk,
    string RiskReason, bool CanStop, DateTime Expires)
{
    public string Id { get; } = SyncText.Clean(Id);
    public string Tool { get; } = SyncText.Clean(Tool);
    public string Summary { get; } = SyncText.Clean(Summary);
    public string Detail { get; } = SyncText.Clean(Detail);
    public string Folder { get; } = SyncText.Clean(Folder);
    public string Risk { get; } = SyncText.Clean(Risk);
    public string RiskReason { get; } = SyncText.Clean(RiskReason);
}

internal sealed record SyncOrchestratorState(bool Busy, bool Watching);
