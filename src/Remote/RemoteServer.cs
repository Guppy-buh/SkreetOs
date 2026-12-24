using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace SkreetOs
{
    // The phone web app's server, run by SkreetOs for Linux and the hub (linux/app/Program.cs). Kestrel inside SkreetOs:
    // the page from src\Web, a small JSON API over IRemoteHost, and /api/events, a server-sent event stream.
    // Every request passes, in order:
    //   · the caller's address (never a public one), no Tailscale Funnel, and a Host name this PC goes by
    //   · for /api: not from another site, and a change (POST) needs a matching Origin and a JSON body (a file: its bytes)
    //   · for everything but /api/session and /api/pair: a paired device's token (RemoteAuth.cs). On this PC it's in a cookie. A hub takes it
    //     from the Authorization header only: its two profiles share an address, and cookies don't look at the port (docs/PROFILES.md)
    // A hub also has /api/v2: the same live updates, plus what its PCs sent it, and the way to ask them for something (IRemoteComputers).
    // There is no request log, so codes, tokens and chats aren't written anywhere.
    public sealed class RemoteServer
    {
        public const int MaxBody = 128 * 1024, MaxText = 20000, MaxStreams = 16, MaxUploads = 4;
        const string FunnelHeader = "Tailscale-Funnel-Request";
        static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        static readonly Lazy<Dictionary<string, (byte[] Body, string Type, string ETag)>> Assets = new(LoadAssets);

        readonly IRemoteHost host;
        readonly RemoteAuth auth;
        readonly RemoteUploads uploads;
        readonly SemaphoreSlim reading = new(1, 1);
        WebApplication app;
        CancellationTokenSource stopping;
        string mode = "tailscale";
        int streams, uploading;

        Dictionary<string, string> sections;   // the last state read, one JSON text per part
        long sectionsAt, sectionsVersion = -1, version;
        TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TailscaleInfo Tailscale { get; set; } = TailscaleInfo.None;   // for the Host check
        // The hub's PCs. null: this isn't a hub, or its sync isn't running (yet).
        public IRemoteComputers Others
        {
            get => others;
            set
            {
                if (others != null) others.Changed -= Look;
                others = value;
                if (others != null) others.Changed += Look;
                Look();
            }
        }
        volatile IRemoteComputers others;
        bool Hub => hubProfile != null || others != null;
        (RemoteOthers Of, Dictionary<string, string> Json) otherParts;
        static readonly TimeSpan BetweenUpdates = TimeSpan.FromMilliseconds(100);   // a PC's chats can change many times a second
        public TimeSpan Tick { get; init; } = TimeSpan.FromSeconds(1);       // how often open streams look for changes
        // An upload that goes silent for this long is let go. Kestrel's own limit looks at the average speed, so a phone that
        // vanished after a few MB would keep its place among MaxUploads for hours. Shorter than the phone's wait (uploads.js).
        public TimeSpan QuietUpload { get; init; } = TimeSpan.FromSeconds(15);
        public bool Running => app != null;
        public int Port { get; private set; }

        // uploadFolder: where files from phones go, null = the usual place (RemoteUploads.cs).
        public RemoteServer(IRemoteHost host, RemoteAuth auth, string uploadFolder = null, string profile = null)
        {
            hubProfile = profile;
            cookieSuffix = profile switch
            {
                null => Profiles.Current == Profile.Work ? "-work" : "",
                "personal" or "work" => "-" + profile,
                _ => throw new ArgumentException("Expected personal or work.", nameof(profile))
            };
            this.host = host;
            this.auth = auth;
            uploads = new RemoteUploads(uploadFolder);
        }

        readonly string cookieSuffix;
        readonly string hubProfile;

        // Each profile keeps an address of its own as well, so a page of one can never be the page of the other with another port.
        public string HubHost => hubProfile switch
        {
            "personal" => Tailscale.Addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?.ToString(),
            "work" => Tailscale.DnsName,
            _ => null
        };

        // on: the addresses to listen on, null = every interface. Throws IOException when the port is taken.
        public Task StartAsync(IReadOnlyList<IPAddress> on, int port, string mode) => Start(mode, port, k =>
        {
            if (on == null) k.ListenAnyIP(port);
            else foreach (var a in on) k.Listen(a, port);
        });

        // A port systemd opened and handed over (linux/app/SystemdSocket.cs).
        public Task StartAsync(ulong socket, int port, string mode) => Start(mode, port, k => k.ListenHandle(socket));

        async Task Start(string mode, int port, Action<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions> listen)
        {
            await StopAsync();
            this.mode = mode;
            // Empty builder: no appsettings.json, environment variables or logging from wherever SkreetOs was started.
            var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
            builder.WebHost.UseKestrelCore().ConfigureKestrel(k =>
            {
                k.AddServerHeader = false;
                k.Limits.MaxRequestBodySize = MaxBody;
                k.Limits.MaxConcurrentConnections = 100;
                listen(k);
            });
            var next = builder.Build();
            ((IApplicationBuilder)next).Run(Handle);
            stopping = new CancellationTokenSource();
            try { await next.StartAsync(); }
            catch { await next.DisposeAsync(); throw; }
            app = next;
            Port = port != 0 ? port : new Uri(next.Urls.First().Replace("[::]", "localhost")).Port;
        }

        public async Task StopAsync()
        {
            if (app == null) return;
            var old = app;
            app = null;
            stopping.Cancel();   // ends the open streams, which would otherwise hold up the stop
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await old.StopAsync(limit.Token); } catch (OperationCanceledException) { }
            await old.DisposeAsync();
        }

        // ---------------- one request ----------------
        async Task Handle(HttpContext c)
        {
            var h = c.Response.Headers;
            h["Content-Security-Policy"] = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' blob:; connect-src 'self'; " +
                                           "manifest-src 'self'; worker-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            h["X-Content-Type-Options"] = "nosniff";
            h["X-Frame-Options"] = "DENY";
            h["Referrer-Policy"] = "no-referrer";
            h["Cross-Origin-Resource-Policy"] = "same-origin";
            try
            {
                if (!RemoteNetwork.CallerAllowed(c.Connection.RemoteIpAddress, mode) || c.Request.Headers.ContainsKey(FunnelHeader) ||
                    !RemoteNetwork.HostAllowed(c.Request.Host.Host, Tailscale, Environment.MachineName))
                    await Error(c, 403, "SkreetOs doesn't accept connections from here.");
                else
                {
                    if (hubProfile != null) DropCookies(c);
                    if (c.Request.Path.StartsWithSegments("/api")) await Api(c);
                    else await Asset(c);
                }
            }
            catch (OperationCanceledException) { }
            catch (BadHttpRequestException ex) when (!c.Response.HasStarted) { await Error(c, ex.StatusCode, "That request is too large or malformed."); }
            catch (JsonException) when (!c.Response.HasStarted) { await Error(c, 400, "That request isn't valid JSON."); }
            catch (IOException) { }   // the phone went away
            catch (Exception) when (!c.Response.HasStarted) { await Error(c, 500, "SkreetOs couldn't do that."); }
        }

        static async Task Asset(HttpContext c)
        {
            var path = c.Request.Path.Value is "/" or "" ? "/index.html" : c.Request.Path.Value;
            bool get = HttpMethods.IsGet(c.Request.Method);
            if (!get && !HttpMethods.IsHead(c.Request.Method)) { await Error(c, 405, "Not allowed."); return; }
            if (!Assets.Value.TryGetValue(path, out var a)) { await Error(c, 404, "Not found."); return; }
            c.Response.Headers.CacheControl = "no-cache";   // checked each time, so an update shows at once
            c.Response.Headers.ETag = a.ETag;
            if (c.Request.Headers.IfNoneMatch == a.ETag) { c.Response.StatusCode = 304; return; }
            c.Response.ContentType = a.Type;
            c.Response.ContentLength = a.Body.Length;
            if (get) await c.Response.Body.WriteAsync(a.Body, c.RequestAborted);
        }

        async Task Api(HttpContext c)
        {
            c.Response.Headers.CacheControl = "no-store";
            if (hubProfile != null && mode == "tailscale" &&
                !c.Request.Host.Host.Equals(HubHost, StringComparison.OrdinalIgnoreCase))
            { await Error(c, 403, "Use this profile's pairing address."); return; }
            var site = c.Request.Headers["Sec-Fetch-Site"].ToString();
            if (site is not ("" or "same-origin" or "none")) { await Error(c, 403, "Cross-site request refused."); return; }
            bool post = HttpMethods.IsPost(c.Request.Method);
            if (!post && !HttpMethods.IsGet(c.Request.Method)) { await Error(c, 405, "Not allowed."); return; }
            if (post && !SameOrigin(c)) { await Error(c, 403, "Cross-site request refused."); return; }

            // "/api/tasks/12/move" → route "POST tasks * move", id "12"
            var path = c.Request.Path.Value.Split('/', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
            bool second = path.FirstOrDefault() == "v2";   // "/api/v2/tasks/<uid>" → "GET v2 tasks *"
            if (second) path = path.Skip(1).ToArray();
            var route = (post ? "POST " : "GET ") + (second ? "v2 " : "") + string.Join(" ", path.Select((p, i) => i == 1 ? "*" : p));
            bool forHub = route == "POST v2 chats * files" && others != null;   // the hub keeps those until the command they go with is done
            bool upload = route == "POST agents * files" || forHub;
            if (post && c.Request.ContentType?.Split(';')[0].Trim() != (upload ? "application/octet-stream" : "application/json"))
            { await Error(c, 415, upload ? "Send the file's bytes." : "Send JSON."); return; }
            var token = hubProfile != null ? Bearer(c) : c.Request.Cookies[CookieName(c)];
            var device = auth.Check(token);

            if (route == "GET session")
            {
                if (device != null && hubProfile == null) SetCookie(c, token);   // keeps a phone in use signed in
                await Send(c, 200, new { paired = device != null, profile = Profiles.Name(Profiles.Current), header = hubProfile != null, computers = Hub });
                return;
            }
            if (device == null && route != "POST pair") { await Error(c, 401, "Pair this phone first."); return; }
            if (upload) { await Receive(c, device, Uri.UnescapeDataString(path[1]), forHub ? others : null); return; }
            JsonElement body = default;
            if (post)
            {
                using var doc = await JsonDocument.ParseAsync(c.Request.Body, default, c.RequestAborted);
                body = doc.RootElement.Clone();
                if (body.ValueKind != JsonValueKind.Object) { await Error(c, 400, "Send a JSON object."); return; }
            }
            if (route == "POST pair")
            {
                if (auth.Pair(Util.Str(body, "code"), Util.Str(body, "name")) is not string fresh)
                { await Error(c, 403, "That code is wrong or has expired. Make a new one in SkreetOs under Settings → Connections."); return; }
                if (hubProfile != null) { await Send(c, 200, new { paired = true, token = fresh }); return; }   // the page keeps it (src\Web\signin.js)
                SetCookie(c, fresh);
                await Send(c, 200, new { paired = true });
                return;
            }

            var id = path.Length > 1 ? Uri.UnescapeDataString(path[1]) : null;
            long number = long.TryParse(id, out var n) ? n : -1;
            string text = Util.Str(body, "text")?.Trim(), prompt = Util.Str(body, "prompt")?.Trim();
            if (text?.Length > MaxText || prompt?.Length > MaxText) { await Error(c, 400, $"Keep it under {MaxText:N0} characters."); return; }
            var files = route is "POST agents * messages" or "POST tasks" ? Strings(body, "files") : new List<string>();   // IDs from "agents * files"
            if (files.Count > RemoteUploads.MaxPerMessage) { await Error(c, 400, $"Send up to {RemoteUploads.MaxPerMessage} files at a time."); return; }
            if (route is "POST orchestrator" or "POST agents * messages" && string.IsNullOrEmpty(text) && files.Count == 0) { await Error(c, 400, "Write a message first."); return; }
            if (route == "POST tasks" && string.IsNullOrEmpty(prompt)) { await Error(c, 400, "Write what the task is about."); return; }
            var draft = Util.Str(body, "draft");   // the ID a new agent's files were uploaded under
            if (route == "POST tasks" && files.Count > 0 && !(RemoteUploads.IsDraft(draft) && Util.Bool(body, "launch"))) { await Error(c, 400, "Files can only go with a task whose agent starts now."); return; }
            // Looks like a key: the phone asks Edit or Send anyway, and only the second sends it again with sendAnyway.
            // The answer carries the masked form only. A launch without a prompt sends the one the task was saved with.
            var saved = route == "POST tasks * launch" && string.IsNullOrEmpty(prompt) ? (await host.TaskDetail(number))?.Prompt : null;
            if (route is "POST orchestrator" or "POST agents * messages" or "POST tasks" or "POST tasks * launch" && !Util.Bool(body, "sendAnyway") &&
                (SecretFilter.Find(text) ?? SecretFilter.Find(prompt) ?? SecretFilter.Find(saved) ?? SecretFilter.Find(Util.Str(body, "title"))) is SecretHit hit)
            {
                await Send(c, 422, new { error = hit.Message + " It wasn't sent.", secret = new { message = hit.Message, advice = SecretFilter.Advice } });
                return;
            }

            switch (route)
            {
                case "GET events": await Events(c, device, false); break;
                case "GET v2 events" when Hub: await Events(c, device, true); break;
                case "GET v2 state" when others is IRemoteComputers o:
                    c.Response.ContentType = "application/json; charset=utf-8";
                    await c.Response.WriteAsync("{" + string.Join(",", OtherParts(o).Select(s => $"\"{s.Key}\":{s.Value}")) + "}", c.RequestAborted);
                    break;
                case "GET v2 tasks *" when others is IRemoteComputers o: await Copied(c, o.Task(id)); break;
                case "GET v2 chats * messages" when others is IRemoteComputers o:   // ?before= the number of the first message the phone has
                    await Copied(c, o.Messages(id, long.TryParse(c.Request.Query["before"], out var before) ? before : null));
                    break;
                case "GET v2 computers * orchestrator" when others is IRemoteComputers o: await Copied(c, o.Orchestrator(id)); break;
                case "GET v2 tasks * orchestrator" when others is IRemoteComputers o:   // what its computer's orchestrator said about it
                    await Copied(c, o.State().Tasks.FirstOrDefault(t => t.Uid == id) is RemoteOtherTask about && o.Orchestrator(about.Owner) is { } said
                        ? TaskChats.About(about.Key, said) : null);
                    break;
                case "GET v2 usage" when others is IRemoteComputers o: await Send(c, 200, o.AllUsage()); break;
                case "GET v2 computers * usage" when others is IRemoteComputers o: await Copied(c, o.Usage(id)); break;
                case "GET v2 tasks * changes" when others is IRemoteComputers o: await Passed(c, await o.TaskChanges(id)); break;
                case "GET v2 tasks * diff" when others is IRemoteComputers o:
                    if (!RemoteDiffs.IsId(c.Request.Query["file"])) await Error(c, 400, "Pick a file from the task's changes.");
                    else await Passed(c, await o.TaskDiff(id, c.Request.Query["file"]));
                    break;
                case "POST v2 commands" when others is IRemoteComputers o: await Ordered(c, o, device, body); break;
                case "POST v2 commands * cancel" when others is IRemoteComputers o:
                    if (o.Cancel(id)) await Send(c, 200, new { message = "Cancelled" });
                    else await Error(c, 409, "It's too late to cancel that: its computer has it already.");
                    break;
                case "POST v2 computers * allow" when others is IRemoteComputers o:   // {on}: whether that PC may control this hub. Only a phone's page asks this
                    if (!Util.Has(body, "on", out var on) || on.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { await Error(c, 400, "Say whether that PC may control the hub."); break; }
                    try
                    {
                        if (o.Allow(id, on.GetBoolean()) is string why) await Error(c, 404, why);
                        else { Wake(); await Send(c, 200, new { message = on.GetBoolean() ? "That PC can control this hub now" : "That PC can't control this hub any more" }); }
                    }
                    catch (InvalidOperationException) { await Error(c, 503, "The hub's database was busy, so nothing was changed. Try again."); }
                    break;
                case "POST v2 chats * discard" when others is IRemoteComputers o:
                    o.Files.Discard(device, id, Util.Str(body, "file"));
                    await Send(c, 200, new { message = "Removed" });
                    break;
                case "GET state":
                    c.Response.ContentType = "application/json; charset=utf-8";
                    await c.Response.WriteAsync("{" + string.Join(",", (await Sections()).Select(s => $"\"{s.Key}\":{s.Value}")) + "}", c.RequestAborted);
                    break;
                case "GET usage": await Send(c, 200, await host.Usage()); break;
                case "GET tasks *": await Found(c, await host.TaskDetail(number)); break;
                case "GET tasks * changes": await Found(c, await host.TaskChanges(number)); break;
                case "GET tasks * diff":   // ?file= an Id from that list, never a path
                    var file = c.Request.Query["file"].ToString();
                    if (!RemoteDiffs.IsId(file)) await Error(c, 400, "Pick a file from the task's changes.");
                    else if (await host.TaskDiff(number, file) is RemoteDiff diff) await Send(c, 200, diff);
                    else await Error(c, 404, "That file isn't one of the task's changes any more.");
                    break;
                case "GET tasks * chats": await Found(c, await host.TaskChats(number)); break;   // its earlier chats (TaskChats.cs)
                case "GET tasks * transcript":   // ?chat= an Id from that list, never a path or a session
                    var past = c.Request.Query["chat"].ToString();
                    if (!TaskChats.IsId(past)) await Error(c, 400, "Pick a chat from the task's list.");
                    else if (await host.TaskTranscript(number, past) is RemoteTranscript transcript) await Send(c, 200, transcript);
                    else await Error(c, 404, "That chat isn't one of the task's any more.");
                    break;
                case "GET agents * messages": await Found(c, await host.AgentMessages(id)); break;
                case "GET agents * file":   // ?path= as its chat named it, &line=. What may be shown: RemoteFiles.cs
                case "POST agents * links":   // {paths}: which of them can be shown
                    if (await host.AgentFolders(id) is not RemoteFolders of) { await Found(c, null); break; }
                    if (post) { var named = Strings(body, "paths"); await Send(c, 200, new { paths = await Task.Run(() => RemoteFiles.Openable(of, named)) }); break; }
                    int.TryParse(c.Request.Query["line"], out var line);
                    string wanted = c.Request.Query["path"];
                    var (shown, status, problem) = await Task.Run(() => RemoteFiles.Read(of, wanted, line));
                    if (shown != null) await Send(c, 200, shown); else await Error(c, status, problem);
                    break;
                case "POST unpair":
                    auth.Remove(device);
                    if (hubProfile == null) c.Response.Cookies.Delete(CookieName(c), Cookie(c));
                    await Send(c, 200, new { paired = false });
                    break;
                case "POST tasks":
                    await WithFiles(c, device, draft, files, paths => host.CreateTask(new RemoteNewTask(Util.Str(body, "title"), prompt, Util.Str(body, "folder"), Util.Str(body, "priority"),
                                                                          Util.Str(body, "provider"), Util.Bool(body, "launch"), Util.Has(body, "worktree", out var own) && own.ValueKind is JsonValueKind.True or JsonValueKind.False ? own.GetBoolean() : null, paths)));
                    break;
                case "POST projects": await Done(c, await host.CreateProject(Util.Str(body, "name"))); break;
                case "POST tasks * move": await Done(c, await host.MoveTask(number, Util.Str(body, "to"))); break;
                case "POST tasks * worktree": await Done(c, await host.FixWorktree(number, Util.Str(body, "use"))); break;
                case "GET worktree": await Send(c, 200, await host.WorktreeFor(c.Request.Query["folder"].ToString())); break;   // ?folder= one a new task may go in
                case "POST tasks * launch": await Done(c, await host.LaunchTask(number, Util.Str(body, "provider"), prompt, Util.Bool(body, "startWaiting"))); break;
                case "POST agents * messages":
                    await WithFiles(c, device, id, files, paths => host.SendToAgent(id, text ?? "", paths));
                    break;
                case "POST agents * discard":
                    uploads.Discard(device, id, Util.Str(body, "file"));
                    await Send(c, 200, new { message = "Removed" });
                    break;
                case "POST agents * stop": await Done(c, await host.StopAgent(id)); break;
                case "POST orchestrator": await Done(c, await host.SendToOrchestrator(text)); break;
                case "POST orchestrator *" when id == "clear": await Done(c, await host.ClearOrchestrator()); break;
                case "POST needs * done": await Done(c, await host.ResolveNeed(number)); break;
                case "POST approvals *":
                    ApprovalChoice? choice = Util.Str(body, "choice") switch
                    {
                        "allow" => ApprovalChoice.AllowOnce, "deny" => ApprovalChoice.Deny, "stop" => ApprovalChoice.DenyAndStop, _ => null
                    };
                    if (choice == null) await Error(c, 400, "Choose allow, deny or stop.");
                    else await Done(c, await host.AnswerApproval(id, choice.Value));
                    break;
                default: await Error(c, 404, "Not found."); break;
            }
        }

        // ---------------- for another computer ----------------
        // {id, target, command, args, expect, sendAnyway, files, draft} → the command and how far it is. What there is and what may be in it is
        // decided by the hub's list (Sync\SyncCommand.cs). 422: its text looks like a key, as with a message to an agent here.
        static readonly HashSet<string> OrderFields = new() { "id", "target", "command", "args", "expect", "sendAnyway", "files", "draft" };

        async Task Ordered(HttpContext c, IRemoteComputers o, string device, JsonElement body)
        {
            if (body.EnumerateObject().Any(p => !OrderFields.Contains(p.Name)) || !Util.Has(body, "args", out var args)) { await Error(c, 400, "SkreetOs doesn't know that request."); return; }
            var r = await o.Order(new RemoteOrder(Util.Str(body, "id"), Util.Str(body, "target"), Util.Str(body, "command"), args, Util.Str(body, "expect"), Util.Bool(body, "sendAnyway"), Strings(body, "files"), Util.Str(body, "draft"), device));
            if (r.Secret is SecretHit hit) await Send(c, 422, new { error = hit.Message + " It wasn't sent.", secret = new { message = hit.Message, advice = SecretFilter.Advice } });
            else if (r.Command == null) await Error(c, r.Status, r.Problem);
            else { Wake(); await Send(c, 200, r.Command); }
        }

        static Task Passed<T>(HttpContext c, (T Answer, string Problem) r) where T : class => r.Answer == null ? Error(c, 409, r.Problem) : Send(c, 200, r.Answer);

        // ---------------- files from the phone ----------------
        // Does something with the files a request names, and answers. They can be sent again if it didn't work.
        async Task WithFiles(HttpContext c, string device, string agent, IReadOnlyList<string> ids, Func<IReadOnlyList<string>, Task<RemoteResult>> send)
        {
            if (uploads.Take(device, agent, ids) is not { } taken)
            { await Error(c, 409, "An attached file was already sent or isn't on the PC any more. Remove it, or add it again."); return; }
            bool sent = false;
            try
            {
                var r = await send(taken.Select(u => u.Path).ToList());
                sent = r.Ok;
                if (!sent) uploads.Return(taken);   // before the answer, so the phone can try again at once
                await Done(c, r);
            }
            catch when (!sent) { uploads.Return(taken); throw; }
        }

        // POST agents/<id>/files?name=IMG_1.jpeg with the file as the body, streamed to disk. Answers the ID to send it with.
        // hub: for a chat of any of its computers, kept there; else null.
        async Task Receive(HttpContext c, string device, string agent, IRemoteComputers hub)
        {
            if (c.Request.ContentLength is not long size) { await Error(c, 411, "The file's size is missing."); return; }
            if (size > RemoteUploads.MaxFile) { await Error(c, 413, "That file is over 2 GB."); return; }
            // This request only, and before anything is refused: with the usual limit the connection is cut instead of the rest
            // being read, and the phone never sees why.
            c.Features.Get<IHttpMaxRequestBodySizeFeature>().MaxRequestBodySize = RemoteUploads.MaxFile;
            var uploads = hub?.Files ?? this.uploads;
            if (!RemoteUploads.IsDraft(agent) && (hub != null ? !hub.TakesFiles(agent) : await host.AgentMessages(agent) == null)) { await Error(c, 404, "That agent isn't open in SkreetOs any more."); return; }
            if (!uploads.HasRoom(size)) { await Error(c, 507, "The PC is too low on disk space for that file."); return; }
            if (Interlocked.Increment(ref uploading) > MaxUploads)
            {
                Interlocked.Decrement(ref uploading);
                await Error(c, 503, "Other files are still uploading. Try again in a moment.");
                return;
            }
            try
            {
                using var ended = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted, stopping.Token);
                var saved = await uploads.Save(device, agent, c.Request.Query["name"].ToString(), c.Request.Body, size, QuietUpload, ended.Token);
                if (saved == null) await Error(c, 400, "The file didn't arrive complete. Try again.");
                else await Send(c, 200, new { id = saved.Id, name = Path.GetFileName(saved.Path) });
            }
            catch (Exception ex) when (ex is TimeoutException or BadHttpRequestException { StatusCode: 408 } && !c.Response.HasStarted) { await Error(c, 408, "The upload stopped partway."); }
            catch (Exception ex) when (ex is IOException and not BadHttpRequestException or UnauthorizedAccessException && !c.RequestAborted.IsCancellationRequested && !c.Response.HasStarted)
            { await Error(c, 507, "The PC couldn't save that file."); }
            finally { Interlocked.Decrement(ref uploading); }
        }

        static List<string> Strings(JsonElement body, string name) =>
            body.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).ToList() : new();

        // ---------------- live updates ----------------
        // One named event per part of the state (tasks, agents, needs…): all of them on connecting, then only what changed.
        // A ping every 15 s lets the phone notice a dead connection and reconnect (src\Web\app.js).
        async Task Events(HttpContext c, string device, bool all)
        {
            if (Interlocked.Increment(ref streams) > MaxStreams)
            {
                Interlocked.Decrement(ref streams);
                await Error(c, 503, "Too many open connections.");
                return;
            }
            try
            {
                using var ended = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted, stopping.Token);
                c.Response.ContentType = "text/event-stream; charset=utf-8";
                var sent = new Dictionary<string, string>();
                var lastWrite = Environment.TickCount64;
                await c.Response.WriteAsync("retry: 2000\n\n", ended.Token);
                while (auth.IsPaired(device))
                {
                    var wake = Volatile.Read(ref changed).Task;   // taken before reading, so a change meanwhile isn't missed
                    var text = new StringBuilder();
                    IEnumerable<KeyValuePair<string, string>> parts = await Sections();
                    if (all && others is IRemoteComputers o) parts = parts.Concat(OtherParts(o));   // from the moment its sync runs
                    foreach (var (name, json) in parts)
                        if (!sent.TryGetValue(name, out var had) || had != json)
                        {
                            sent[name] = json;
                            text.Append("event: ").Append(name).Append("\ndata: ").Append(json).Append("\n\n");
                        }
                    if (text.Length == 0 && Environment.TickCount64 - lastWrite > 15000) text.Append("event: ping\ndata: {}\n\n");
                    if (text.Length > 0)
                    {
                        await c.Response.WriteAsync(text.ToString(), ended.Token);
                        await c.Response.Body.FlushAsync(ended.Token);
                        lastWrite = Environment.TickCount64;
                    }
                    if (all) await Task.Delay(BetweenUpdates, ended.Token);
                    await Task.WhenAny(wake, Task.Delay(Tick, ended.Token));
                    ended.Token.ThrowIfCancellationRequested();
                }
            }
            finally { Interlocked.Decrement(ref streams); }
        }

        // The state as JSON, read from the host at most once per tick however many phones are connected.
        async Task<Dictionary<string, string>> Sections()
        {
            await reading.WaitAsync();
            try
            {
                var v = Volatile.Read(ref version);
                if (sections != null && sectionsVersion == v && Environment.TickCount64 - sectionsAt < Tick.TotalMilliseconds * 0.9) return sections;
                var s = await host.State();
                string J(object o) => JsonSerializer.Serialize(o, Json);
                sections = new Dictionary<string, string>
                {
                    ["tasks"] = J(s.Tasks), ["agents"] = J(s.Agents), ["needs"] = J(s.Needs), ["approvals"] = J(s.Approvals),
                    ["orchestrator"] = J(s.Orchestrator), ["update"] = J(s.Update), ["options"] = J(s.Options)
                };
                sectionsAt = Environment.TickCount64;
                sectionsVersion = v;
                return sections;
            }
            finally { reading.Release(); }
        }

        // What the other computers sent, as JSON. The same answer again is only written out once.
        Dictionary<string, string> OtherParts(IRemoteComputers from)
        {
            var s = from.State();
            lock (reading)
            {
                if (ReferenceEquals(otherParts.Of, s)) return otherParts.Json;
                string J(object o) => JsonSerializer.Serialize(o, Json);
                otherParts = (s, new Dictionary<string, string>
                {
                    ["computers"] = J(s.Computers), ["otherTasks"] = J(s.Tasks), ["otherChats"] = J(s.Chats), ["otherNeeds"] = J(s.Needs), ["otherApprovals"] = J(s.Approvals), ["commands"] = J(s.Commands)
                });
                return otherParts.Json;
            }
        }

        // Something was just done: open streams look now instead of on their next tick.
        void Wake()
        {
            Interlocked.Increment(ref version);
            Look();
        }

        // Something came from another computer: what's shown of this one is still right.
        void Look()
        {
            Interlocked.Exchange(ref changed, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }

        // ---------------- helpers ----------------
        static bool SameOrigin(HttpContext c) =>
            Uri.TryCreate(c.Request.Headers.Origin.ToString(), UriKind.Absolute, out var o) && o.Scheme is "http" or "https" &&
            string.Equals(o.Authority, c.Request.Host.Value, StringComparison.OrdinalIgnoreCase);

        // `tailscale serve` ends HTTPS and connects from this PC; nobody else's word is taken for it.
        static bool IsHttps(HttpContext c) =>
            c.Request.IsHttps || c.Connection.RemoteIpAddress is IPAddress a && IPAddress.IsLoopback(a) && c.Request.Headers["X-Forwarded-Proto"] == "https";

        // Two names: a browser won't let an http page replace a Secure cookie of the same name.
        string CookieName(HttpContext c) => (IsHttps(c) ? "__Host-skreetos" : "skreetos") + cookieSuffix;
        static CookieOptions Cookie(HttpContext c) =>
            new() { HttpOnly = true, Secure = IsHttps(c), SameSite = SameSiteMode.Strict, Path = "/", MaxAge = RemoteAuth.IdleLife };
        void SetCookie(HttpContext c, string token) => c.Response.Cookies.Append(CookieName(c), token, Cookie(c));

        // "Authorization: Bearer <token>", once.
        static string Bearer(HttpContext c) =>
            c.Request.Headers.Authorization is { Count: 1 } a && a[0].StartsWith("Bearer ", StringComparison.Ordinal) && a[0].Length <= 200 ? a[0].Substring(7) : null;

        // What a hub gave out before it took tokens from the header only. Of both profiles: either hub at this address gets the other's cookie too.
        static readonly string[] OldCookies = { "skreetos", "__Host-skreetos", "skreetos-personal", "skreetos-work", "__Host-skreetos-personal", "__Host-skreetos-work" };
        static void DropCookies(HttpContext c)
        {
            foreach (var name in OldCookies.Where(c.Request.Cookies.ContainsKey))
                c.Response.Cookies.Delete(name, new CookieOptions { HttpOnly = true, Secure = IsHttps(c), SameSite = SameSiteMode.Strict, Path = "/" });
        }

        static Task Send(HttpContext c, int status, object o)
        {
            c.Response.StatusCode = status;
            c.Response.ContentType = "application/json; charset=utf-8";
            return c.Response.WriteAsync(JsonSerializer.Serialize(o, Json), c.RequestAborted);
        }
        static Task Error(HttpContext c, int status, string error) => Send(c, status, new { error });
        static Task Found(HttpContext c, object o) => o == null ? Error(c, 404, "That isn't open in SkreetOs any more.") : Send(c, 200, o);
        static Task Copied(HttpContext c, object o) => o == null ? Error(c, 404, "The hub has no copy of that any more.") : Send(c, 200, o);
        Task Done(HttpContext c, RemoteResult r)
        {
            Wake();
            return r.Ok ? Send(c, 200, new { message = r.Message, agentId = r.AgentId, folder = r.Folder }) : r.Waiting ? Send(c, 409, new { error = r.Message, waiting = true }) : Error(c, 409, r.Message);
        }

        // src\Web, embedded as "web/<file>". The service worker gets a hash of all of them as its cache's version.
        static Dictionary<string, (byte[], string, string)> LoadAssets()
        {
            var asm = typeof(RemoteServer).Assembly;
            var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith("web/", StringComparison.Ordinal)))
            {
                using var s = asm.GetManifestResourceStream(name);
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                files["/" + name.Substring(4)] = ms.ToArray();
            }
            static string Hash(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).Substring(0, 16);
            var build = Hash(files.Values.SelectMany(SHA256.HashData).ToArray());
            if (files.TryGetValue("/sw.js", out var sw)) files["/sw.js"] = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(sw).Replace("__BUILD__", build));
            return files.ToDictionary(f => f.Key, f => (f.Value, Path.GetExtension(f.Key) switch
            {
                ".html" => "text/html; charset=utf-8", ".js" => "text/javascript; charset=utf-8", ".css" => "text/css; charset=utf-8",
                ".webmanifest" => "application/manifest+json", ".png" => "image/png", _ => "application/octet-stream"
            }, "\"" + Hash(f.Value) + "\""));
        }
    }
}
