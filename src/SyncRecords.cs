using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SkreetOs;

public static partial class SecretFilter
{
    // Scan the original once per rule. A password assignment can overlap a known key format.
    internal static string MaskAll(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var result = new StringBuilder();
        int end = 0;
        foreach (var hit in Hits(text).OrderBy(h => h.Index).ThenByDescending(h => h.Length))
        {
            if (hit.Index >= end)
            {
                result.Append(text, end, hit.Index - end);
                result.Append(hit.Masked);
            }
            end = Math.Max(end, hit.Index + hit.Length);
            // Find reports just the PEM header. Never copy the body, even without a footer.
            if (hit.Masked.StartsWith("-----BEGIN ", StringComparison.Ordinal))
            {
                var footer = text.IndexOf("-----END ", end, StringComparison.Ordinal);
                var last = footer < 0 ? -1 : text.IndexOf("PRIVATE KEY-----", footer, StringComparison.Ordinal);
                end = last < 0 ? text.Length : last + "PRIVATE KEY-----".Length;
            }
        }
        return end == 0 ? text : result.Append(text, end, text.Length - end).ToString();
    }
}

internal static class SyncText
{
    internal const string Hidden = "Hidden: SkreetOs couldn't check this text.";

    // Local displays can already have been through OneLine, Brief, Clip or the hook.
    // Discard the word before each cut, including inside a formatted approval or JSON.
    static string DropTail(string value)
    {
        int i = value.Length;
        while (i > 0 && !char.IsWhiteSpace(value[i - 1])) i--;
        return value[..i];
    }

    internal static string Clean(string text, bool growing = false, Func<string, string> scan = null)
    {
        if (string.IsNullOrEmpty(text)) return text;
        try
        {
            var safe = (scan ?? SecretFilter.MaskAll)(text);
            if (safe.Contains("…") || safe.Contains(@"\u2026"))
            {
                var parts = safe.Replace(@"\u2026", "…").Split('…');
                for (int i = 0; i < parts.Length - 1; i++)
                    parts[i] = DropTail(parts[i].TrimEnd());
                safe = string.Join("…", parts);
            }
            return growing ? DropTail(safe) : safe;
        }
        catch (Exception) { return Hidden; }
    }

    // Uploads travel separately. Also withhold task prose containing a pasted local
    // absolute path (including paths with spaces), without guessing where it ends.
    static readonly Regex LocalPath = new(@"[a-zA-Z]:[\\/](?!/)|\\\\|(?<![\w:/])(?:~/|/)[^\s/]");

    internal static string TaskText(string value, bool title = false)
    {
        if (value == null) return null;
        var safe = title ? Title(value) : Clean(value, value.Length is 12000 or 20000);
        return LocalPath.IsMatch(value) ? "[Local path hidden]" : safe;
    }

    internal static string Title(string value) =>
        value == null ? null : Util.OneLine(Clean(value, value.Length == 160), 160);

    internal static string Message(string value, bool growing)
    {
        var safe = Clean(value, growing);
        if (safe == null || safe.Length <= Util.MaxText) return safe;
        return safe[..(char.IsHighSurrogate(safe[Util.MaxText - 1]) ? Util.MaxText - 1 : Util.MaxText)];
    }

    internal static string Tool(string value) => Util.OneLine(Clean(value), 300);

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

// Only stored data types can be wrapped. Live state and chat text have separate lifetimes.
internal abstract record SyncData;
internal sealed record SyncRecord<T>(string Type, Guid Uid, Guid Owner, long Rev, Guid ChangeId, bool Deleted,
    T Data) where T : SyncData
{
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
    public string Repo { get; } = SyncText.Repo(Repo);
}

internal sealed record SyncTask(Guid ProjectUid, string Key, string Title, string Summary, string Prompt, string Status, string Priority,
    bool Pinned, string OrderKey, string Branch, string BaseBranch, bool HasWorktree, DateTime Created,
    DateTime Updated, DateTime? Closed) : SyncData
{
    public string Key { get; } = SyncText.Clean(Key);
    public string Title { get; } = SyncText.TaskText(Title, title: true);
    public string Summary { get; } = SyncText.TaskText(Summary);
    public string Prompt { get; } = SyncText.TaskText(Prompt);
    public string Status { get; } = SyncText.Clean(Status);
    public string Priority { get; } = SyncText.Clean(Priority);
    public string OrderKey { get; } = SyncText.Clean(OrderKey);
    public string Branch { get; } = SyncText.Clean(Branch);
    public string BaseBranch { get; } = SyncText.Clean(BaseBranch);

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

internal sealed class SyncMessage(string Role, string Speaker, string Text, DateTime? Time, string[] Tools, bool growing = false)
{
    public DateTime? Time { get; } = Time;
    public string Role { get; } = SyncText.Clean(Role);
    public string Speaker { get; } = SyncText.Clean(Speaker);
    public string Text { get; } = SyncText.Message(Text, growing);
    public IReadOnlyList<string> Tools { get; } = Tools?.Select(SyncText.Tool).ToList().AsReadOnly();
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
