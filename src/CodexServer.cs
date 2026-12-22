using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace SkreetOs;

// One stdio server per interactive turn. Only this loop writes to the transport.
// Keep reading while cards are pending so cancellation and concurrent requests work.
internal sealed class CodexServer(ChatSession chat, TurnOptions options, Action<ChatMessage> emit,
    ChatRunner.TurnActivity activity, Action onLine)
{
    record Pending(string Card, Task<ApprovalChoice?> Answer, JsonElement Id, string Method, JsonElement Params);
    readonly Dictionary<string, Pending> pending = new();
    readonly Dictionary<string, JsonElement> calls = new();
    const string Mcp = "mcpServer/elicitation/request";
    const string Permissions = "item/permissions/requestApproval";
    const string Command = "item/commandExecution/requestApproval";
    const string Files = "item/fileChange/requestApproval";
    string cwd, thread, turn;

    internal async Task<int> Run(TextReader output, TextWriter input, string prompt, string folder)
    {
        cwd = folder;
        async Task Send(object msg)
        {
            await input.WriteLineAsync(JsonSerializer.Serialize(msg));
            await input.FlushAsync();
        }
        Task Call(int id, string method, object args) => Send(new { id, method, @params = args });
        var resume = ChatRunner.IsSessionId(chat.SessionId);
        // "Can edit in folder" (Personal and Work alike): Codex's own requests are allowed without a card (PRO-5012).
        var folderMode = options.Permission == "workspace-write";
        var roots = new[] { cwd }.Concat((options.AddDirs ?? new()).Where(d =>
            Path.IsPathFullyQualified(d ?? "") && Directory.Exists(d))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var model = ChatRunner.IsModelId(options.Model?.Trim()) ? options.Model.Trim() : ChatRunner.DefaultCodexModel;
        string effort = options.Effort?.Trim();
        if (string.IsNullOrEmpty(effort) || effort.Length > 16 || effort.Any(c => c < 'a' || c > 'z')) effort = ChatRunner.DefaultCodexEffort;
        await Call(1, "initialize", new { clientInfo = new { name = "skreetos", version = "1.0" },
            capabilities = new { experimentalApi = true } });
        var read = output.ReadLineAsync();
        int expected = 1;
        try
        {
            while (true)
            {
                if (pending.Count != 0)
                {
                    var ready = await Task.WhenAny(pending.Values.Select(x => (Task)x.Answer).Append(read));
                    if (ready != read)
                    {
                        var request = pending.Values.First(x => x.Answer == ready);
                        pending.Remove(request.Id.GetRawText());
                        var choice = await request.Answer;
                        await Send(new { id = request.Id, result = Decision(request.Method, request.Params, choice) });
                        continue;
                    }
                }
                var line = await read ?? throw new IOException("Server closed before turn completion.");
                using var doc = JsonDocument.Parse(line);
                var msg = doc.RootElement;
                var method = Util.Str(msg, "method");
                Util.Has(msg, "params", out var p);
                if (method != "item/agentMessage/delta" && method != "item/commandExecution/outputDelta") onLine?.Invoke();
                if (method == null)
                {
                    if (Util.Num(msg, "id") != expected || expected > 3) continue;
                    if (Util.Has(msg, "error", out var err)) throw new IOException(Util.Str(err, "message") ?? "Request failed.");
                    var result = msg.GetProperty("result");
                    switch (expected++)
                    {
                        case 1:
                            await Send(new { method = "initialized" });
                            var args = new Dictionary<string, object> {
                                ["cwd"] = cwd, ["model"] = model, ["approvalPolicy"] = "on-request",
                                ["approvalsReviewer"] = "user", ["runtimeWorkspaceRoots"] = roots,
                                ["sandbox"] = folderMode ? "workspace-write" : "read-only"
                            };
                            if (resume) { args["threadId"] = chat.SessionId; args["excludeTurns"] = true; }
                            await Call(2, !resume ? "thread/start" : options.Fork ? "thread/fork" : "thread/resume", args);
                            break;
                        case 2:
                            thread = result.GetProperty("thread").GetProperty("id").GetString();
                            if (!ChatRunner.IsSessionId(thread)) throw new IOException("Invalid thread identifier.");
                            chat.SessionId = thread;
                            if (folderMode && Util.Has(result,"sandbox",out var sandbox) &&
                                Util.Str(sandbox,"type") == "readOnly")
                                Notice("Codex reported read-only folder access for this turn. Check the workspace permissions if file edits fail.");
                            var items = new List<object> { new { type = "text", text = prompt } };
                            foreach (var path in options.Images ?? new())
                                if (Path.IsPathFullyQualified(path ?? "") && File.Exists(path)) items.Add(new { type = "localImage", path });
                            await Call(3, "turn/start", new { threadId = thread, input = items, model, effort });
                            break;
                        case 3:
                            turn = Util.Str(result.GetProperty("turn"), "id");
                            chat.Activity = "Thinking";
                            break;
                    }
                }
                else if (Util.Has(msg, "id", out var id))
                {
                    if (method is not (Command or Files or Permissions or Mcp))
                        await Send(new { id, error = new { code = -32601, message = "Unsupported client request" } });
                    else if (thread == null || Util.Str(p, "threadId") != thread ||
                        (turn != null && Util.Str(p, "turnId") is string tid && tid != turn) ||
                        (method == Mcp && !CanConfirm(p)))
                    {
                        await Send(new { id, result = Decision(method, p, ApprovalChoice.Deny) });
                        Notice("Declined a request that could not be verified or requires additional input.");
                    }
                    // Can edit in folder: no card in the chat or in Agents; the request is allowed as asked.
                    else if (folderMode)
                        await Send(new { id, result = Decision(method, p, ApprovalChoice.AllowOnce) });
                    else Ask(id, method, p);
                }
                else if (method == "serverRequest/resolved" && Util.Has(p, "requestId", out var rid))
                {
                    if (pending.Remove(rid.GetRawText(), out var gone)) Approvals.Withdraw(gone.Card);
                }
                else if (thread != null && Util.Str(p, "threadId") == thread)
                {
                    if (method == "turn/completed")
                    {
                        var t = p.GetProperty("turn");
                        if (turn == null || Util.Str(t, "id") == turn)
                        {
                            if (Util.Str(t, "status") == "completed") return 0;
                            Notice(Util.Has(t, "error", out var error) ? Util.Str(error, "message") : "Turn interrupted.");
                            return 1;
                        }
                    }
                    else if (method is "item/started" or "item/completed") Item(method, p.GetProperty("item"));
                    else if (method == "turn/plan/updated")
                        chat.Plan = p.GetProperty("plan").EnumerateArray().Select(x => new PlanStep(Util.Str(x,"step"),
                            Util.Str(x,"status") == "inProgress" ? "in_progress" : Util.Str(x,"status"))).ToList();
                    else if (method == "thread/tokenUsage/updated" && Util.Has(p,"tokenUsage",out var usage))
                    {
                        var total = usage.GetProperty("total");
                        chat.TokensIn = Util.Num(total,"inputTokens");
                        chat.TokensOut = Util.Num(total,"outputTokens");
                        chat.ContextTokens = Util.Num(usage.GetProperty("last"),"totalTokens");
                    }
                }
                read = output.ReadLineAsync();
            }
        }
        finally { foreach (var x in pending.Values) Approvals.Withdraw(x.Card); }
    }

    void Notice(string message) => emit(new ChatMessage { Role = "assistant", Speaker = "SkreetOs", Text = message, Ts = DateTime.UtcNow });

    // Never invent a form answer, complete an authentication challenge or grant session-wide permission.
    static bool CanConfirm(JsonElement p) =>
        Util.Str(p, "mode") == "form" && Util.Has(p,"requestedSchema",out var schema) &&
        (!Util.Has(schema,"required",out var required) || required.GetArrayLength() == 0);

    internal static object Decision(string method, JsonElement p, ApprovalChoice? choice)
    {
        bool yes = choice == ApprovalChoice.AllowOnce;
        if (method == Mcp)
            return new { action = yes ? "accept" : "decline", content = yes ? new { } : null };
        if (method == Permissions)
            return new { permissions = yes ? (object)p.GetProperty("permissions") : new { }, scope = "turn" };
        return new { decision = yes ? "accept" : "decline" };
    }

    void Ask(JsonElement id, string method, JsonElement p)
    {
        string itemId = Util.Str(p, "itemId");
        if (Util.Has(p, "_meta", out var meta)) itemId ??= Util.Str(meta, "itemId") ?? Util.Str(meta, "call_id") ?? Util.Str(meta, "callId");
        calls.TryGetValue(itemId ?? "", out var item);
        var tool = Util.Str(item,"tool") ?? Util.Str(p,"serverName") ?? method;
        var summary = method switch {
            Command => "Run " + Util.OneLine(Util.Str(p,"command") ?? "command",100),
            Files => "Apply file changes",
            Permissions => "Grant the listed permissions for this turn",
            _ => Util.OneLine(Util.Str(p,"message") ?? "Use " + tool,160)
        };
        var detail = ApprovalReview.Format(p);
        if (item.ValueKind == JsonValueKind.Object) detail += "\n\nTool request\n" + ApprovalReview.Format(item);
        else if (method == Mcp && itemId == null)
        {
            var active = calls.Values.Where(x => Util.Str(x, "server") == Util.Str(p,"serverName")).ToList();
            if (active.Count == 1)
                detail += "\n\nActive call on this server (request ID not supplied, verify the match)\n" + ApprovalReview.Format(active[0]);
            else if (active.Count > 1)
                detail += "\n\nSeveral calls are active. Decline if you cannot identify this request.";
        }
        var now = DateTime.UtcNow;
        var card = new ApprovalRequest(Guid.NewGuid().ToString("N"), options.HookToken, thread, tool, summary,
            detail, cwd, Array.Empty<string>(), ApprovalRisk.Medium, method == Permissions ? "This turn" : "One request",
            now, now.AddMinutes(5));
        pending.Add(id.GetRawText(), new(card.Id, Approvals.Ask(card), id.Clone(), method, p.Clone()));
    }

    void Item(string method, JsonElement item)
    {
        var kind = Util.Str(item,"type") switch {
            "agentMessage" => "agent_message", "commandExecution" => "command_execution",
            "fileChange" => "file_change", "mcpToolCall" => "mcp_tool_call",
            "webSearch" => "web_search", "reasoning" => "reasoning",
            "collabAgentToolCall" => "collab_tool_call", _ => null
        };
        if (kind == null) return;
        bool done = method == "item/completed";
        string id = Util.Str(item,"id");
        if (id != null)
        {
            if (done) calls.Remove(id);
            else if (kind is "file_change" or "mcp_tool_call" or "command_execution") calls[id] = item.Clone();
        }
        var obj = JsonSerializer.SerializeToNode(item).AsObject();
        obj["type"] = kind;
        if (obj["aggregatedOutput"] != null) obj["aggregated_output"] = obj["aggregatedOutput"].DeepClone();
        if (obj["exitCode"] != null) obj["exit_code"] = obj["exitCode"].DeepClone();
        if (obj["changes"] is JsonArray changes)
            foreach (var change in changes) if (change["kind"] is JsonObject k) change["kind"] = k["type"]?.DeepClone();
        ChatRunner.HandleCodex(JsonSerializer.SerializeToElement(new { type = done ? "item.completed" : "item.started", item = obj }), chat, emit, activity);
    }
}
