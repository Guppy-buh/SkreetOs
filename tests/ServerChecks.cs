using System.Text.Json;
using SkreetOs;

internal static class ServerChecks
{
    static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
    }

    public static async Task Run(string folder)
    {
        var token = StatusPipe.NewToken(_ => {});
        var chat = new ChatSession { Tool = "codex" };
        var o = new TurnOptions { Folder = folder, HookToken = token, Permission = "workspace-write" };
        var prep = ChatRunner.PrepareTurn(chat, "@Google Drive check", o);
        Check(prep.StartInfo.ArgumentList.Contains("app-server") && prep.StartInfo.ArgumentList.Contains("apps"), "Interactive provider");
        var job = ChatRunner.PrepareTurn(chat, "job", new TurnOptions { Unattended = true, Permission = "workspace-write" });
        Check(job.StartInfo.ArgumentList.Contains("exec") && job.StartInfo.ArgumentList.Contains("never") &&
            job.StartInfo.ArgumentList.Contains("read-only"), "Restricted jobs");
        var messages = new List<ChatMessage>();
        var shown = new List<ApprovalRequest>();
        void Respond(ApprovalRequest a)
        {
            shown.Add(a);
            if (shown.Count == 3) return;
            Approvals.Resolve(a.Id, shown.Count == 1 ? ApprovalChoice.AllowOnce : ApprovalChoice.Deny);
        }
        Approvals.Requested += Respond;
        try
        {
            const string protocol = """
            {"id":1,"result":{}}
            {"id":2,"result":{"thread":{"id":"thread-1234"}}}
            {"id":3,"result":{"turn":{"id":"t1"}}}
            {"method":"item/started","params":{"threadId":"thread-1234","item":{"id":"op","type":"mcpToolCall","server":"codex_apps","tool":"batch_update_spreadsheet","arguments":{"spreadsheet_id":"demo","requests":[{"updateCells":{"range":{"sheetId":3,"startRowIndex":158,"startColumnIndex":7},"rows":[{"values":[{"userEnteredValue":{"stringValue":"DEMO-123"}}]}]}}]}}}}
            {"id":"a","method":"mcpServer/elicitation/request","params":{"mode":"form","requestedSchema":{"type":"object","properties":{}},"threadId":"thread-1234","serverName":"codex_apps","message":"Update spreadsheet?","_meta":{"itemId":"op"}}}
            {"id":77,"method":"item/commandExecution/requestApproval","params":{"threadId":"thread-1234","command":"example"}}
            {"id":78,"method":"item/fileChange/requestApproval","params":{"threadId":"thread-1234"}}
            {"method":"serverRequest/resolved","params":{"requestId":78,"threadId":"thread-1234"}}
            {"id":79,"method":"mcpServer/elicitation/request","params":{"threadId":"thread-1234","mode":"url"}}
            {"method":"item/completed","params":{"threadId":"thread-1234","item":{"type":"agentMessage","id":"a1","text":"Done"}}}
            {"method":"turn/completed","params":{"threadId":"thread-1234","turn":{"id":"t1","status":"completed"}}}
            """;
            foreach (string method in new[] {"thread/start","thread/resume","thread/fork"})
            {
                o.Fork = method == "thread/fork";
                shown.Clear();
                using var writer = new StringWriter();
                var server = new CodexServer(chat,o,messages.Add,new ChatRunner.TurnActivity((_,_)=>{}),null);
                Check(await server.Run(new StringReader(protocol),writer,"test",folder)==0,"Replay");
                var sent = writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x=>JsonSerializer.Deserialize<JsonElement>(x)).ToArray();
                Check(Util.Str(sent[2],"method")==method && Util.Str(sent[2].GetProperty("params"),"approvalsReviewer")=="user","Thread options");
                Check(shown.Count==3 && shown[0].Detail.Contains("H159") && shown[0].Detail.Contains("DEMO-123"),"Cell review");
                Check(sent.Length==7 && Util.Str(sent[4],"id")=="a" && Util.Str(sent[4].GetProperty("result"),"action")=="accept","Approve MCP");
                Check(Util.Num(sent[5],"id")==77 && Util.Str(sent[5].GetProperty("result"),"decision")=="decline","Decline command");
                Check(Util.Str(sent[6].GetProperty("result"),"action")=="decline" && Approvals.Pending.Count==0,"Cancelled and unsupported prompts");
                Check(messages.Last().Text=="Done","Chat response");
            }
        }
        finally { Approvals.Requested -= Respond; StatusPipe.Release(token); }
    }
}
