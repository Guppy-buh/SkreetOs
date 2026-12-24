using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    // Live permission approvals (after Kairos IDE's approvals; ideas only). A Claude turn's PermissionRequest hook
    // (hook\Program.cs) sends the request over the status pipe and keeps the connection open; StatusPipe hands it here
    // when its token belongs to a live turn. The request waits until you answer (Resolve), the turn ends
    // (CancelForToken), the hook goes away, or it expires shortly before the hook gives up. Answers go back over the
    // same connection as one JSON line; the hook turns it into Claude's decision. No answer = Claude's normal rule.
    public static class Approvals
    {
        public const string DefaultDenyMessage = "The user denied this in SkreetOs.";

        // A new request (raised on a pipe thread: the UI marshals).
        public static event Action<ApprovalRequest> Requested;
        // A request ended: id and your choice, or null when it expired, was cancelled or the hook went away.
        public static event Action<string, ApprovalChoice?> Ended;

        sealed class Waiting
        {
            public ApprovalRequest Request;
            public PipeStream Pipe;
            public TaskCompletionSource<ApprovalChoice?> Decision;
            public string Suggestions;   // the raw permission_suggestions array (JSON), or null
            public Timer Expiry;
        }

        static readonly ConcurrentDictionary<string, Waiting> waiting = new();

        public static IReadOnlyList<ApprovalRequest> Pending => waiting.Values.Select(w => w.Request).OrderBy(r => r.AtUtc).ToList();

        internal static Task<ApprovalChoice?> Ask(ApprovalRequest request)
        {
            var w = new Waiting { Request = request, Decision = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            w.Expiry = new Timer(_ => Finish(w, null, null), null, Timeout.Infinite, Timeout.Infinite);
            waiting[request.Id] = w;
            try
            {
                if (!StatusPipe.IsLive(request.Token)) Finish(w, null, null);
                else
                {
                    w.Expiry.Change(request.ExpiresUtc - DateTime.UtcNow, Timeout.InfiniteTimeSpan);
                    Requested?.Invoke(request);
                }
            }
            catch { Finish(w, null, null); }
            return w.Decision.Task;
        }

        internal static void Withdraw(string id)
        {
            if (waiting.TryGetValue(id, out var w) && w.Decision != null) Finish(w, null, null);
        }

        // Answers a waiting request. False when it's gone (answered, expired, cancelled, or the hook quit).
        public static bool Resolve(string id, ApprovalChoice choice, string message = null)
        {
            if (id == null || !waiting.TryGetValue(id, out var w)) return false;
            if (w.Decision != null) return choice != ApprovalChoice.AllowSession && Finish(w, choice, null);
            // The write can wait up to 2 s on a stuck hook: never on the caller's (UI) thread.
            var reply = Reply(choice, message, w.Suggestions);
            if (!Claim(w)) return false;   // claimed here, so a second answer is refused at once
            _ = Task.Run(() => Complete(w, choice, reply));
            return true;
        }

        // The turn ended or was stopped: its requests end without an answer.
        public static void CancelForToken(string token)
        {
            foreach (var w in waiting.Values.Where(w => w.Request.Token == token).ToList()) Finish(w, null, null);
        }

        // Takes over a waiting PermissionRequest's connection (StatusPipe has checked its token). False = not taken.
        internal static bool Begin(PipeStream pipe, JsonElement r)
        {
            var token = Util.Str(r, "token");
            var tool = Util.Str(r, "tool");
            if (token == null || tool == null) return false;
            var input = r.TryGetProperty("input", out var i) && i.ValueKind == JsonValueKind.Object ? i : default;
            var folder = Util.Str(r, "cwd");
            var seconds = r.TryGetProperty("seconds", out var s) && s.TryGetInt32(out var n) ? Math.Clamp(n, 10, 580) : 280;
            string rawSuggestions = r.TryGetProperty("suggestions", out var sg) && sg.ValueKind == JsonValueKind.Array && sg.GetArrayLength() > 0 ? sg.GetRawText() : null;

            var (summary, detail) = Describe(tool, input);
            if (tool.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase) && input.ValueKind == JsonValueKind.Object)
                detail = ApprovalReview.Format(input);
            var risk = Classify(tool, detail, folder, out var reason);
            var now = DateTime.UtcNow;
            var request = new ApprovalRequest(Guid.NewGuid().ToString("N"), token, Util.Str(r, "sid"), tool, summary, detail, folder,
                                              SuggestionLabels(sg), risk, reason, now, now.AddSeconds(seconds - 5));
            var w = new Waiting { Request = request, Pipe = pipe, Suggestions = rawSuggestions };
            waiting[request.Id] = w;
            w.Expiry = new Timer(_ => Finish(w, null, null), null, request.ExpiresUtc - now, Timeout.InfiniteTimeSpan);
            if (!StatusPipe.IsLive(token)) { Finish(w, null, null); return true; }   // the turn ended meanwhile
            // Announced before the disconnect watch starts, so its Ended can't overtake it on the way to the UI.
            try { Requested?.Invoke(request); } catch { }
            _ = Task.Run(() => WatchHook(w));
            return true;
        }

        // The hook never writes after its request: a read that ends means it quit (Claude cancelled or timed out).
        static async Task WatchHook(Waiting w)
        {
            var buffer = new byte[64];
            try { while (await w.Pipe.ReadAsync(buffer) > 0) { } } catch { }
            Finish(w, null, null);
            try { w.Pipe.Dispose(); } catch { }
        }

        // Ends a request once (whoever removes it first wins). With a reply: write it, and the hook closes the pipe
        // after reading it (WatchHook disposes it then; a fallback closes it after 10 s). Without: close the pipe now.
        static bool Finish(Waiting w, ApprovalChoice? choice, byte[] reply) => Claim(w) && Complete(w, choice, reply);

        // Takes the request out of the waiting list; only one caller (answer, expiry, cancel, disconnect) wins.
        static bool Claim(Waiting w)
        {
            if (!waiting.TryRemove(new KeyValuePair<string, Waiting>(w.Request.Id, w))) return false;
            try { w.Expiry?.Dispose(); } catch { }
            return true;
        }

        static bool Complete(Waiting w, ApprovalChoice? choice, byte[] reply)
        {
            if (w.Decision != null)
            {
                w.Decision.TrySetResult(choice);
                try { Ended?.Invoke(w.Request.Id, choice); } catch { }
                return true;
            }
            bool sent = false;
            if (reply != null)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    w.Pipe.WriteAsync(reply, cts.Token).AsTask().GetAwaiter().GetResult();
                    w.Pipe.Flush();
                    sent = true;
                }
                catch { }
            }
            if (sent) _ = Task.Delay(10000).ContinueWith(_ => { try { w.Pipe.Dispose(); } catch { } });
            else try { w.Pipe.Dispose(); } catch { }
            try { Ended?.Invoke(w.Request.Id, sent ? choice : null); } catch { }
            return sent;
        }

        // The reply line: {"behavior":"allow"[,"updatedPermissions":[…]]} or {"behavior":"deny","message":…,"interrupt":…}.
        // "Always" sends Claude's own suggestions back, kept for this chat session only.
        static byte[] Reply(ApprovalChoice choice, string message, string suggestions)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                if (choice is ApprovalChoice.AllowOnce or ApprovalChoice.AllowSession)
                {
                    w.WriteString("behavior", "allow");
                    if (choice == ApprovalChoice.AllowSession && suggestions != null)
                    {
                        using var doc = JsonDocument.Parse(suggestions);
                        w.WriteStartArray("updatedPermissions");
                        foreach (var entry in doc.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object))
                        {
                            w.WriteStartObject();
                            foreach (var p in entry.EnumerateObject().Where(p => p.Name != "destination")) p.WriteTo(w);
                            w.WriteString("destination", "session");
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                    }
                }
                else
                {
                    w.WriteString("behavior", "deny");
                    w.WriteString("message", string.IsNullOrWhiteSpace(message) ? DefaultDenyMessage : message);
                    w.WriteBoolean("interrupt", choice == ApprovalChoice.DenyAndStop);
                }
                w.WriteEndObject();
            }
            ms.WriteByte((byte)'\n');
            return ms.ToArray();
        }

        // "Bash(npm test)", "Edit", "mode: acceptEdits", "folder: C:\src" — what Always would add, for display.
        static IReadOnlyList<string> SuggestionLabels(JsonElement suggestions)
        {
            var labels = new List<string>();
            if (suggestions.ValueKind != JsonValueKind.Array) return labels;
            foreach (var s in suggestions.EnumerateArray())
            {
                if (s.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Array)
                    foreach (var rule in rules.EnumerateArray())
                    {
                        var name = Util.Str(rule, "toolName");
                        var content = Util.Str(rule, "ruleContent");
                        if (name != null) labels.Add(content != null ? $"{name}({content})" : name);
                    }
                if (Util.Str(s, "mode") is string mode) labels.Add("mode: " + mode);
                if (s.TryGetProperty("directories", out var dirs) && dirs.ValueKind == JsonValueKind.Array)
                    labels.AddRange(dirs.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.String).Select(d => "folder: " + d.GetString()));
            }
            return labels;
        }

        // ---- What it is: a one-line summary and the full detail (first line = the command, path or URL) ----

        const int MaxDetail = 4000;

        internal static (string Summary, string Detail) Describe(string tool, JsonElement input)
        {
            string Get(string p) => Util.Str(input, p);
            var path = Get("file_path") ?? Get("notebook_path") ?? Get("path");
            var name = path != null ? Path.GetFileName(path.TrimEnd('\\', '/')) : null;
            switch (tool)
            {
                case "Bash" or "PowerShell" when Get("command") is string command:
                    return ($"Run `{Util.OneLine(command, 70)}`", Util.Clip(command, MaxDetail));   // exactly the command: Classify reads it
                case "Write" when path != null:
                    return ($"Write {name}", Util.Clip(path + "\n\n" + Get("content"), MaxDetail));
                case "Edit" or "MultiEdit" or "NotebookEdit" when path != null:
                    var change = Get("old_string") is string old ? "\n\n- " + old + "\n+ " + Get("new_string") : Get("new_source") is string src ? "\n\n" + src : "";
                    return ($"Edit {name}", Util.Clip(path + change, MaxDetail));
                case "Read" when path != null:
                    return ($"Read {name}", path);
                case "Grep" or "Glob" when Get("pattern") is string pattern:
                    return ($"Search for `{Util.OneLine(pattern, 60)}`", pattern + (path != null ? "\nin " + path : ""));
                case "WebFetch" when Get("url") is string url:
                    return ($"Fetch {ShortUrl(url)}", Util.Clip(url + (Get("prompt") is string p ? "\n\n" + p : ""), MaxDetail));
                case "WebSearch" when Get("query") is string query:
                    return ($"Search the web for `{Util.OneLine(query, 60)}`", query);
                default:
                    var raw = input.ValueKind == JsonValueKind.Object ? input.GetRawText() : "";
                    return ($"Use {Util.OneLine(tool, 80)}", Util.Clip(raw, MaxDetail));
            }
        }

        // github.com/… : the host, plus an ellipsis when there's more.
        static string ShortUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return Util.OneLine(url, 60);
            var host = u.Host.StartsWith("www.") ? u.Host.Substring(4) : u.Host;
            return u.PathAndQuery.Length > 1 ? host + "/…" : host;
        }

        // ---- How risky: a table of shell patterns, then a few checks on paths ----

        static Regex Rx(string pattern) => new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // High risk, checked first, whatever else the command does.
        static readonly (Regex Pattern, string Reason)[] HighCommands =
        {
            (Rx(@"\brm\s+(-\S+\s+)*-[a-z]*[rf]|\brm\s+.*--(recursive|force)\b"), "deletes files"),
            (Rx(@"\b(remove-item|ri|rm|del|rmdir|rd)\b[^|;&]*\s-r(ecurse)?\b"), "deletes files"),
            (Rx(@"\b(del|erase|rd|rmdir)\b[^|;&]*\s/s\b"), "deletes files"),
            (Rx(@"\bgit\s+push\b.*(\s--force(-with-lease)?\b|\s-f\b|\s\+\S)"), "force-pushes"),
            (Rx(@"\bgit\s+reset\b.*--hard\b"), "discards changes"),
            (Rx(@"\bgit\s+clean\b.*\s-[a-z]*f"), "deletes untracked files"),
            (Rx(@"\bgit\s+(checkout|restore)\s+(--\s+)?\.(\s|$)|\bgit\s+branch\s+-D\b"), "discards changes"),
            (Rx(@"\bformat(-volume)?\b\s+\S*[a-z]:|\bformat-volume\b"), "formats a disk"),
            (Rx(@"\b(diskpart|mkfs(\.\w+)?|fdisk|parted|clear-disk|initialize-disk|bcdedit|vssadmin)\b|\bdd\s+.*\bof="), "disk tool"),
            (Rx(@"\breg(\.exe)?\s+(add|delete|import|load|restore)\b|\bregedit\b|\b(set|new|remove|rename)-itemproperty\b|\b(set|new|remove)-item\b[^|;]*\bhk(lm|cu|cr|u):"), "edits the registry"),
            (Rx(@"\b(curl|wget|iwr|irm|invoke-webrequest|invoke-restmethod)\b[^|]*\|\s*(sudo\s+)?(sh|bash|zsh|iex|invoke-expression|python3?|pwsh|powershell|node)\b"), "downloads and runs code"),
            (Rx(@"\b(iex|invoke-expression)\b.*\b(iwr|irm|downloadstring|invoke-webrequest|invoke-restmethod)\b"), "downloads and runs code"),
            (Rx(@"(^|[\s'""/\\=])(\.env(\.\w+)?|id_rsa|id_ed25519|id_ecdsa|\.npmrc|\.pypirc|\.netrc|\.git-credentials|credentials(\.json)?|[\w-]+\.(pem|pfx|p12|key))(['""\s]|$)|[\\/]\.(ssh|aws|azure|kube|gnupg)([\\/]|\s|$)"), "touches credentials"),
            (Rx(@"\b(sudo|runas|doas)\b|start-process\b.*-verb\s+runas"), "runs as administrator"),
            (Rx(@"\b(shutdown|reboot|stop-computer|restart-computer)\b"), "shuts the computer down"),
            (Rx(@"\bchmod\s+(-R\s+)?[0-7]*777\b|\bchown\s+-R\b|\btakeown\b|\bicacls\b.*/(grant|reset|setowner)"), "changes permissions"),
            (Rx(@"\b(set-executionpolicy|netsh|schtasks\s+/create|sc(\.exe)?\s+(create|delete|config))\b"), "changes system settings"),
        };

        // Medium: the network, packages, remotes and git history. Checked after read-only (Low) commands.
        static readonly (Regex Pattern, string Reason)[] MediumCommands =
        {
            (Rx(@"\b(npm|pnpm|yarn|bun)\s+(i|install|add|ci|update|upgrade)\b|\bpip3?\s+install\b|\buv\s+(add|pip)\b|\bdotnet\s+(add|tool\s+install|workload)\b|\bcargo\s+(install|add)\b|\bgo\s+(get|install)\b|\b(gem|brew|winget|choco|scoop)\s+(install|upgrade)\b|\bapt(-get)?\s+install\b|\binstall-(module|package)\b|\bnpx\b"), "installs packages"),
            (Rx(@"\bgit\s+push\b"), "pushes to a remote"),
            (Rx(@"\b(rm|del|erase|remove-item|ri|unlink|rmdir|rd)\b"), "deletes files"),
            (Rx(@"\b(curl|wget|iwr|irm|invoke-webrequest|invoke-restmethod|ssh|scp|sftp|rsync|ftp|nc|telnet)\b|\bgit\s+(clone|fetch|pull)\b|\bgh\s+\w+"), "uses the network"),
            (Rx(@"\bgit\s+(commit|merge|rebase|cherry-pick|revert|stash|tag|checkout|switch|branch|am|apply)\b"), "changes git history"),
        };

        // Low: read-only commands, tests and builds. Every part of a pipeline/chain must be one, with no redirect into a file.
        static readonly Regex ReadOnlyCommand = new Regex(@"^(
            ls|dir|cat|type|head|tail|less|more|pwd|cd|echo|grep|rg|findstr|where|which|wc|sort|uniq|tree|stat|file|du|df|whoami|date|
            get-childitem|gci|get-content|gc|get-item|select-string|sls|get-location|test-path|resolve-path|measure-object|select-object|where-object|format-\w+|out-string|get-command|get-process|
            find(?!.*\s-(delete|exec|execdir|ok)\b)|
            git\s+(status|diff|log|show|blame|rev-parse|ls-files|describe|shortlog|remote(\s+-v)?$|branch(\s+(-a|-r|-v|--list|--show-current))*$|config\s+--get)|
            dotnet\s+(test|build|--version|--info|--list-sdks|list|restore)|
            (npm|pnpm|yarn|bun)\s+(test|run\s+(test|build|lint|check|typecheck)|ls|list|--version|outdated)|
            pytest|python3?\s+(-m\s+(pytest|unittest)|--version)|cargo\s+(test|build|check|clippy)|go\s+(test|build|vet)|tsc|node\s+--version|make(\s+(test|check|build))?$|mvn\s+(test|verify)|gradle\s+test
            )(\s|$)", RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace | RegexOptions.Compiled);

        static readonly Regex Separators = new Regex(@"&&|\|\||[;|\n]", RegexOptions.Compiled);
        static readonly Regex FileRedirect = new Regex(@"(?<![2&])>{1,2}\s*(?!&|\s*(nul|\$null|/dev/null)\b)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        static readonly Regex SystemFolder = Rx(@"(^|[\s'""=])([a-z]:[\\/](windows|program files( \(x86\))?|programdata)\b|%(windir|systemroot|programfiles)%|\$env:(windir|systemroot|programfiles)|/(etc|usr|bin|sbin|boot|system|library|var)/)");

        // Never "read-only": a lone & (cmd's command separator), command substitution, backticks, script blocks and
        // process substitution can hide any command behind a harmless first word.
        static readonly Regex Hidden = new Regex(@"(?<![&>])&(?![&>])|\$\(|`|\{|<\(", RegexOptions.Compiled);   // (2>&1 and &> are redirects, not separators)

        static bool IsReadOnly(string command) =>
            !FileRedirect.IsMatch(command) && !Hidden.IsMatch(command) &&
            Separators.Split(command).Select(p => p.Trim()).Where(p => p != "").All(p => ReadOnlyCommand.IsMatch(p));

        static readonly string[] ShellTools = { "Bash", "PowerShell" };
        static readonly string[] WriteTools = { "Write", "Edit", "MultiEdit", "NotebookEdit" };
        static readonly string[] ReadTools = { "Read", "Grep", "Glob", "LS", "NotebookRead" };
        static readonly Regex Truncated = new Regex(@"… \[\d+ more characters\]$", RegexOptions.Compiled);

        // detail: the command (shell tools) or a detail whose first line is the path or URL (see Describe).
        public static ApprovalRisk Classify(string tool, string detail, string folder, out string reason)
        {
            detail ??= "";
            var target = detail.Split('\n')[0].Trim();
            if (ShellTools.Contains(tool))
            {
                var command = detail.Trim();
                if (Truncated.IsMatch(command)) { reason = "too long to check in full"; return ApprovalRisk.High; }   // cut by the hook or Describe
                foreach (var (pattern, why) in HighCommands)
                    if (pattern.IsMatch(command)) { reason = why; return ApprovalRisk.High; }
                if (HookFiles.IsMatch(command)) { reason = HookReason; return ApprovalRisk.High; }
                if (IsReadOnly(command)) { reason = "read-only"; return ApprovalRisk.Low; }
                if (SystemFolder.IsMatch(command)) { reason = "touches a system folder"; return ApprovalRisk.High; }
                foreach (var (pattern, why) in MediumCommands)
                    if (pattern.IsMatch(command)) { reason = why; return ApprovalRisk.Medium; }
                reason = FileRedirect.IsMatch(command) ? "writes files" : "runs a command";
                return ApprovalRisk.Medium;
            }
            if (WriteTools.Contains(tool) || ReadTools.Contains(tool))
            {
                bool writes = WriteTools.Contains(tool);
                if (target != "" && Credential(target)) { reason = writes ? "writes a credential file" : "reads a credential file"; return ApprovalRisk.High; }
                if (!writes) { reason = "read-only"; return ApprovalRisk.Low; }
                if (target != "" && TouchesHook(target)) { reason = HookReason; return ApprovalRisk.High; }
                if (SystemFolder.IsMatch(target)) { reason = "writes a system folder"; return ApprovalRisk.High; }
                if (Outside(target, folder)) { reason = "outside the project"; return ApprovalRisk.High; }
                reason = "changes a file in the project";
                return ApprovalRisk.Medium;
            }
            if (tool is "WebFetch" or "WebSearch") { reason = "uses the network"; return ApprovalRisk.Medium; }
            if (tool != null && tool.StartsWith("mcp__")) { reason = "uses an MCP tool"; return ApprovalRisk.Medium; }
            reason = "unfamiliar tool";
            return ApprovalRisk.Medium;
        }

        // SkreetOs's own permission hook: the built exe (App\) and the verified copy Claude runs (HookGuard.cs). Changing
        // either is how an agent would answer its own permission requests, so it's always flagged.
        const string HookReason = "changes SkreetOs's permission hook";
        static readonly Regex HookFiles = Rx((OperatingSystem.IsWindows() ? "" : @"SkreetOs\.Hook(?![\w.])|(\.local/+share|XDG_DATA_HOME\}?)/+skreetos(-install)?/+hook\b|") + @"SkreetOs\.Hook\.(exe|dll)\b|SkreetOs[\\/]+hook[\\/]+[0-9a-f]{16}\b|(AppData[\\/]+Local|LOCALAPPDATA%?)[\\/]+SkreetOs[\\/]+hook\b");

        static bool TouchesHook(string path)
        {
            if (HookFiles.IsMatch(path)) return true;
            try
            {
                var full = Path.GetFullPath(path);
                return full.StartsWith(Platform.TrimEnd(HookGuard.Root) + Path.DirectorySeparatorChar, Platform.PathComparison);
            }
            catch { return false; }
        }

        static readonly Regex CredentialName = Rx(@"^(\.env(\..+)?|id_(rsa|ed25519|ecdsa|dsa)(\.pub)?|\.npmrc|\.pypirc|\.netrc|\.git-credentials|credentials(\.json)?|.+\.(pem|pfx|p12|key|keystore))$");
        static readonly Regex CredentialFolder = Rx(@"[\\/]\.(ssh|aws|azure|kube|gnupg|docker)[\\/]");

        internal static bool Credential(string path) =>
            CredentialName.IsMatch(Path.GetFileName(path.TrimEnd('\\', '/'))) || CredentialFolder.IsMatch(path);

        // A path outside the turn's folder (relative paths count from the folder).
        static bool Outside(string path, string folder)
        {
            if (string.IsNullOrEmpty(folder)) return false;
            try
            {
                var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(folder, path));
                return !full.StartsWith(root, Platform.PathComparison) && !string.Equals(full + Path.DirectorySeparatorChar, root, Platform.PathComparison);
            }
            catch { return true; }
        }
    }
}
