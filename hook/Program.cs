using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;

// SkreetOs status reporter. Claude Code runs this for each hook event in a SkreetOs chat pane:
//   SkreetOs.Hook.exe <EventName>    with the hook's JSON on stdin.
// It sends a short summary to SkreetOs over a local named pipe (one JSON line) and exits.
// Rules: always exit 0, never throw, connect within 250 ms. Every event but PermissionRequest prints nothing,
// so it can never change what Claude does. A PermissionRequest waits for your answer in SkreetOs (Approvals.cs)
// and prints Claude's decision JSON; on timeout, a closed pipe or a bad reply it prints nothing (Claude's normal rule).
static class Program
{
    // Larger input (e.g. a big file write) is cut off: the event is still reported, just without its details.
    const int MaxInput = 1024 * 1024;
    const int MaxToolInput = 8 * 1024, MaxSuggestions = 16 * 1024, MaxReply = 64 * 1024;

    static int Main(string[] args)
    {
        try { Report(args.Length > 0 ? args[0] : null); } catch { }
        return 0;
    }

    static void Report(string eventArg)
    {
        var pipe = Environment.GetEnvironmentVariable("SKREETOS_PIPE");
        var token = Environment.GetEnvironmentVariable("SKREETOS_HOOK_TOKEN");
        if (string.IsNullOrEmpty(pipe) || string.IsNullOrEmpty(token) || !Path.GetFileName(pipe).StartsWith("skreetos-status-", StringComparison.Ordinal)) return;

        string input;
        using (var stdin = Console.OpenStandardInput())
        using (var reader = new StreamReader(stdin, Encoding.UTF8))
        {
            var buf = new char[MaxInput];
            int total = 0, n;
            while (total < buf.Length && (n = reader.Read(buf, total, buf.Length - total)) > 0) total += n;
            input = new string(buf, 0, total);
        }

        var seconds = ApprovalSeconds();
        bool wait = false;
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            string ev = eventArg, tool = null, nt = null, agent = null, sid = null, detail = null, cwd = null;
            JsonDocument doc = null;
            JsonElement toolInput = default, suggestions = default;
            try
            {
                doc = JsonDocument.Parse(input);
                var r = doc.RootElement;
                ev = Str(r, "hook_event_name") ?? ev;
                tool = Str(r, "tool_name");
                nt = Str(r, "notification_type");
                agent = Str(r, "agent_type");
                sid = Str(r, "session_id");
                cwd = Str(r, "cwd");
                if (r.TryGetProperty("tool_input", out var ti) && ti.ValueKind == JsonValueKind.Object)
                {
                    toolInput = ti;
                    var target = Str(ti, "file_path") ?? Str(ti, "notebook_path") ?? Str(ti, "path");
                    detail = target != null ? Path.GetFileName(target.TrimEnd('\\', '/')) : Str(ti, "description") ?? Str(ti, "command") ?? Str(ti, "pattern") ?? Str(ti, "url");
                }
                else if (ev == "Notification") detail = Str(r, "message");
                if (r.TryGetProperty("permission_suggestions", out var ps) && ps.ValueKind == JsonValueKind.Array) suggestions = ps;
            }
            catch (JsonException) { }
            if (string.IsNullOrEmpty(ev)) { doc?.Dispose(); return; }
            wait = ev == "PermissionRequest" && tool != null;

            w.WriteStartObject();
            w.WriteString("token", token);
            w.WriteString("event", ev);
            if (tool != null) w.WriteString("tool", Short(tool, 80));
            if (nt != null) w.WriteString("nt", Short(nt, 40));
            if (agent != null) w.WriteString("agent", Short(agent, 80));
            if (sid != null) w.WriteString("sid", Short(sid, 80));
            if (detail != null) w.WriteString("detail", Short(detail, 200));
            if (wait)
            {
                // What SkreetOs shows you: the full tool input (big strings cut), the folder, and Claude's "always" rules.
                w.WriteBoolean("wait", true);
                w.WriteNumber("seconds", seconds);
                if (cwd != null) w.WriteString("cwd", cwd.Length > 1024 ? cwd.Substring(0, 1024) : cwd);
                if (toolInput.ValueKind == JsonValueKind.Object)
                {
                    // Sheet values can be nested more than eight levels deep. Preserve complete
                    // MCP arguments or fail closed instead of asking about a partial operation.
                    var mcp = tool.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase);
                    var payload = mcp ? toolInput.GetRawText() : CappedInput(toolInput);
                    if (mcp && Encoding.UTF8.GetByteCount(payload) > 32 * 1024) return;
                    w.WritePropertyName("input");
                    w.WriteRawValue(payload, skipInputValidation: true);
                }
                if (suggestions.ValueKind == JsonValueKind.Array && suggestions.GetRawText().Length <= MaxSuggestions) { w.WritePropertyName("suggestions"); suggestions.WriteTo(w); }
            }
            w.WriteEndObject();
            doc?.Dispose();
        }
        ms.WriteByte((byte)'\n');   // one message = one JSON line (the writer never emits a raw newline)

        using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        client.Connect(250);
        client.Write(ms.GetBuffer(), 0, (int)ms.Length);
        client.Flush();
        if (!wait) return;

        // Wait for one reply line on the same connection, then print Claude's decision.
        var reply = ReadLine(client, TimeSpan.FromSeconds(seconds));
        var decision = reply == null ? null : Decision(reply);
        if (decision == null) return;
        using var stdout = Console.OpenStandardOutput();
        stdout.Write(decision, 0, decision.Length);
        stdout.Flush();
    }

    // How long a permission request waits for you: SKREETOS_APPROVAL_SECONDS (10–580), default 280.
    // (Claude's hook timeout for it is 600 s; past that Claude discards the output.)
    static int ApprovalSeconds()
    {
        var s = Environment.GetEnvironmentVariable("SKREETOS_APPROVAL_SECONDS");
        return int.TryParse(s, out var n) ? Math.Clamp(n, 10, 580) : 280;
    }

    // One line from the pipe, or null on timeout, a closed pipe or an oversized reply.
    static string ReadLine(NamedPipeClientStream client, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var buffer = new byte[MaxReply];
        int total = 0;
        try
        {
            while (total < buffer.Length)
            {
                int n = client.ReadAsync(buffer.AsMemory(total), cts.Token).AsTask().GetAwaiter().GetResult();
                if (n <= 0) return null;   // SkreetOs closed it: no answer
                int end = Array.IndexOf(buffer, (byte)'\n', total, n);
                total += n;
                if (end >= 0) return Encoding.UTF8.GetString(buffer, 0, end);
            }
        }
        catch { }
        return null;
    }

    // The reply is {"behavior":"allow","updatedPermissions":[…]} or {"behavior":"deny","message":"…","interrupt":bool}.
    // Only those fields are passed on, wrapped the way Claude reads a PermissionRequest decision.
    static byte[] Decision(string reply)
    {
        try
        {
            using var doc = JsonDocument.Parse(reply);
            var r = doc.RootElement;
            var behavior = Str(r, "behavior");
            if (behavior != "allow" && behavior != "deny") return null;
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteStartObject("hookSpecificOutput");
                w.WriteString("hookEventName", "PermissionRequest");
                w.WriteStartObject("decision");
                w.WriteString("behavior", behavior);
                if (behavior == "allow" && r.TryGetProperty("updatedPermissions", out var up) && up.ValueKind == JsonValueKind.Array && up.GetArrayLength() > 0)
                {
                    w.WritePropertyName("updatedPermissions");
                    up.WriteTo(w);
                }
                if (behavior == "deny")
                {
                    w.WriteString("message", Str(r, "message") ?? "Denied in SkreetOs.");
                    w.WriteBoolean("interrupt", r.TryGetProperty("interrupt", out var i) && i.ValueKind == JsonValueKind.True);
                }
                w.WriteEndObject();
                w.WriteEndObject();
                w.WriteEndObject();
            }
            return ms.ToArray();
        }
        catch { return null; }
    }

    // tool_input re-serialised within MaxToolInput: long strings (file content, old/new text) are cut, harder until it fits.
    static string CappedInput(JsonElement input)
    {
        foreach (var limit in new[] { 4000, 1000, 250, 60 })
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms)) WriteCapped(w, input, limit, 0);
            if (ms.Length <= MaxToolInput) return Encoding.UTF8.GetString(ms.ToArray());
        }
        return "{}";
    }

    static void WriteCapped(Utf8JsonWriter w, JsonElement e, int limit, int depth)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object when depth < 8:
                w.WriteStartObject();
                foreach (var p in e.EnumerateObject()) { w.WritePropertyName(p.Name); WriteCapped(w, p.Value, limit, depth + 1); }
                w.WriteEndObject();
                break;
            case JsonValueKind.Array when depth < 8:
                w.WriteStartArray();
                int count = 0;
                foreach (var item in e.EnumerateArray()) { if (++count > 50) break; WriteCapped(w, item, limit, depth + 1); }
                w.WriteEndArray();
                break;
            case JsonValueKind.Object or JsonValueKind.Array:
                w.WriteNullValue();
                break;
            case JsonValueKind.String:
                var s = e.GetString();
                if (s.Length > limit)
                {
                    int cut = char.IsHighSurrogate(s[limit - 1]) ? limit - 1 : limit;
                    s = s.Substring(0, cut) + $"… [{s.Length - cut} more characters]";
                }
                w.WriteStringValue(s);
                break;
            default:
                e.WriteTo(w);
                break;
        }
    }

    static string Str(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static string Short(string s, int n)
    {
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length > n ? s.Substring(0, n) : s;
    }
}
