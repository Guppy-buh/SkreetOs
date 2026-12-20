using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    // One status report from a Claude Code hook (hook\Program.cs → this pipe).
    public record HookEvent(string Event, string Tool, string NotificationType, string AgentType, string SessionId, string Detail);

    // Receives status reports from Claude Code's hooks while a pane's turn runs (after Kairos IDE's hook observations).
    //   · Local only: a Windows named pipe (\\.\pipe\skreetos-status-<pid>) that only your Windows account can open.
    //     No network port, no web server. On Linux it's a Unix socket in $XDG_RUNTIME_DIR (Platform.PipeName).
    //   · Each turn gets a random token; a report without a live token is dropped.
    //   · A message is one JSON line (or the whole stream up to EOF, as older hook builds send it).
    //   · Hooks report and print nothing, except a PermissionRequest: it carries "wait":true, keeps the connection open
    //     and waits for your answer (Approvals.cs), which goes back as one JSON line. The hook program always exits 0,
    //     and SkreetOs's hooks are added next to your own (verified: --settings hooks merge, they don't replace).
    public static class StatusPipe
    {
        public const string PipeVariable = "SKREETOS_PIPE", TokenVariable = "SKREETOS_HOOK_TOKEN";
        public static string PipeName { get; } = Platform.PipeName("skreetos-status-" + Environment.ProcessId);
        // The hook as built, in App\. Claude never runs this one: it runs HookGuard's verified copy outside the repo.
        public static string HookExe => HookGuard.Source;
        public static bool Running { get; private set; }

        // The events SkreetOs listens to. (SessionStart and SessionEnd are left out: SessionStart output would reach
        // Claude as context, and SessionEnd hooks share a 1.5-second budget.)
        public static readonly string[] Events =
        {
            "UserPromptSubmit", "PreToolUse", "PostToolUse", "PostToolUseFailure", "PermissionRequest", "PermissionDenied",
            "Notification", "SubagentStart", "SubagentStop", "Stop", "StopFailure"
        };

        // Frequent events run in the background ("async": Claude doesn't wait for them), so tool calls aren't slowed.
        // Permission requests and stops stay in step, so they're reported before the turn moves on or ends.
        static readonly string[] Background = { "UserPromptSubmit", "PreToolUse", "PostToolUse", "PostToolUseFailure", "SubagentStart", "SubagentStop", "Notification" };

        static readonly ConcurrentDictionary<string, Action<HookEvent>> listeners = new();
        static string settings, settingsExe;
        const int MaxMessage = 16 * 1024, MaxApprovalMessage = 64 * 1024;   // approval requests carry the tool input

        public static void Start()
        {
            if (Running) return;
            Running = true;
            for (int i = 0; i < 4; i++) Task.Run(Listen);   // hooks for one event run in parallel
        }

        // A token for one turn: reports carrying it go to onEvent (on a pipe thread) until Release.
        public static string NewToken(Action<HookEvent> onEvent)
        {
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            listeners[token] = onEvent;
            return token;
        }

        // Ends the turn's reports; its permission requests still waiting end too (the hook gets no answer).
        public static void Release(string token)
        {
            if (token == null) return;
            listeners.TryRemove(token, out _);
            Approvals.CancelForToken(token);
        }

        internal static bool IsLive(string token) => token != null && listeners.ContainsKey(token);

        // The --settings value that adds SkreetOs's hooks to a Claude turn, or null when hooks can't work here
        // (pipe not running, the hook program isn't next to SkreetOs.exe, or its copy failed HookGuard's check).
        // The command is HookGuard's verified copy outside the repo, checked again on every call.
        // Exec form (command + args): no shell runs, so paths with spaces are safe.
        public static string ClaudeHookSettings()
        {
            if (!Running) return null;
            return HookGuard.Verified() is string exe ? HookSettings(exe) : null;
        }

        internal static string HookSettings(string exe)
        {
            if (settings != null && settingsExe == exe) return settings;
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteStartObject("hooks");
                foreach (var e in Events)
                {
                    w.WriteStartArray(e);
                    w.WriteStartObject();
                    w.WriteStartArray("hooks");
                    w.WriteStartObject();
                    w.WriteString("type", "command");
                    w.WriteString("command", exe);
                    w.WriteStartArray("args"); w.WriteStringValue(e); w.WriteEndArray();
                    // A permission request waits for you (up to the hook's approval timeout, at most 580 s).
                    w.WriteNumber("timeout", e == "PermissionRequest" ? 600 : 5);
                    if (Background.Contains(e)) w.WriteBoolean("async", true);
                    w.WriteEndObject();
                    w.WriteEndArray();
                    w.WriteEndObject();
                    w.WriteEndArray();
                }
                w.WriteEndObject();
                w.WriteEndObject();
            }
            settingsExe = exe;
            return settings = Encoding.UTF8.GetString(ms.ToArray());
        }

        static async Task Listen()
        {
            while (true)
            {
                NamedPipeServerStream server = null;
                bool handedOver = false;
                try
                {
                    server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                                                       PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync();
                    var (message, size) = await ReadMessage(server);
                    handedOver = Receive(server, message, size);
                }
                catch (OperationCanceledException) { }
                catch (Exception)
                {
                    try { await Task.Delay(500); } catch { }
                }
                finally
                {
                    if (!handedOver) server?.Dispose();
                }
            }
        }

        // One message: up to the first newline, or EOF. The sender has 2 seconds.
        static async Task<(string, int)> ReadMessage(NamedPipeServerStream server)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var buffer = new byte[MaxApprovalMessage];
            int total = 0, n;
            while (total < buffer.Length && (n = await server.ReadAsync(buffer.AsMemory(total), cts.Token)) > 0)
            {
                int end = Array.IndexOf(buffer, (byte)'\n', total, n);
                total += n;
                if (end >= 0) return (Encoding.UTF8.GetString(buffer, 0, end), end);
            }
            return (Encoding.UTF8.GetString(buffer, 0, total), total);
        }

        // Dispatches one message; a waiting permission request from a live turn is then handed to Approvals with its
        // connection (true: Approvals owns the pipe now). Anything else is answered by closing the connection.
        static bool Receive(NamedPipeServerStream server, string message, int size)
        {
            try
            {
                using var doc = JsonDocument.Parse(message.Trim());
                var r = doc.RootElement;
                bool approval = r.ValueKind == JsonValueKind.Object && r.TryGetProperty("wait", out var w) && w.ValueKind == JsonValueKind.True
                                && Util.Str(r, "event") == "PermissionRequest";
                if (!approval && size > MaxMessage) return false;
                if (!Dispatch(r)) return false;
                return approval && Approvals.Begin(server, r);
            }
            catch { return false; }
        }

        // Parses one report and hands it to the turn that owns its token. Returns false when it was dropped.
        internal static bool Dispatch(string message)
        {
            try
            {
                using var doc = JsonDocument.Parse(message.Trim());
                return Dispatch(doc.RootElement);
            }
            catch { return false; }
        }

        static bool Dispatch(JsonElement r)
        {
            try
            {
                if (Util.Str(r, "token") is not string token || !listeners.TryGetValue(token, out var listener)) return false;
                var ev = Util.Str(r, "event");
                if (ev == null || !Events.Contains(ev)) return false;
                listener(new HookEvent(ev, Clean(Util.Str(r, "tool"), 80), Clean(Util.Str(r, "nt"), 40), Clean(Util.Str(r, "agent"), 80),
                                       Clean(Util.Str(r, "sid"), 80), Clean(Util.Str(r, "detail"), 200)));
                return true;
            }
            catch { return false; }
        }

        static string Clean(string s, int n) => string.IsNullOrWhiteSpace(s) ? null : Util.OneLine(s, n);

        // What a hook report means for the run (RunTracker): a proposed state and a short description.
        public static (RunState State, string Activity)? Reading(HookEvent e) => e.Event switch
        {
            "PermissionRequest" => (RunState.WaitingApproval, "Asking permission: " + Describe(e)),
            "Notification" when e.NotificationType == "permission_prompt" => (RunState.WaitingApproval, "Asking permission"),
            "Notification" when e.NotificationType is "idle_prompt" or "agent_needs_input" => (RunState.WaitingInput, "Waiting for you"),
            "PreToolUse" => (RunState.Running, Describe(e)),
            "PostToolUse" or "PostToolUseFailure" or "PermissionDenied" or "UserPromptSubmit" => (RunState.Running, null),
            "SubagentStart" => (RunState.Running, "Subagent started" + (e.AgentType != null ? ": " + e.AgentType : "")),
            "SubagentStop" => (RunState.Running, "Subagent finished" + (e.AgentType != null ? ": " + e.AgentType : "")),
            "Stop" => (RunState.WaitingInput, null),
            "StopFailure" => (RunState.Blocked, "Stopped on an error"),
            _ => null
        };

        static string Describe(HookEvent e) =>
            string.Join(" · ", new[] { e.Tool, e.Detail }.Where(x => !string.IsNullOrEmpty(x))) is var s && s != "" ? s : "a tool";
    }
}
