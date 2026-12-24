# SkreetOs sync: design

**Status: all six steps of [section 14](#14-order-of-work) are built: the groundwork, pairing a PC with a hub while refusing the wrong
profile, read-only copies of projects, tasks and chat details, and on the hub's phone page the live state and, after you say yes once,
the messages of a PC's chats. After another yes on that PC, the phone can also use it: message, start and stop agents, answer
approvals, and change tasks. The Windows app shows the hub and the profile's other PCs, and can use the hub, and only the hub, once you
allow that PC on the hub's phone page.** Sections [15](#15-what-step-2-built), [16](#16-what-step-3-built), [17](#17-what-step-4-built),
[18](#18-what-step-5-built) and [19](#19-what-step-6-built) say where that stops short of this design. The checks on the real machines
([12.5](#125-on-the-real-machines)) that nobody has done yet are listed in section 19. It describes how a Windows PC, the always-on Linux hub (the Steam
Machine) and the phone share one profile's tasks and chats. A later wave implements it. Choices that belong to you are
marked **D1** to **D10** and collected in [section 13](#13-decisions), which also records the ones you've settled.

**Since PRO-5011 the Windows app has no phone access of its own.** The phone reaches a Windows PC only through the hub. Where this
document says phone access straight to a Windows PC stays as it is, that part has since been removed. Straight access to SkreetOs
for Linux, and to the hub, is unchanged.

"Must" marks a rule the implementation and its tests have to enforce. Numbers such as timeouts are starting values.

## 1. The short version

- **Each record has one owner: the computer it lives on.** Only the owner changes it. Every other device holds a read-only
  copy and asks the owner to make changes. So there are no merges and no sync conflicts.
- **Agents run on the computer that owns the chat.** The hub relays; it never runs a PC's chat.
- **Personal and Work are two separate hubs on one machine**: two Linux users, two processes, two databases, two ports,
  two keys. No process ever handles both.
- **A PC is paired to exactly one profile.** Both the PC and the hub check it. If either is unsure, it refuses and says why.
- **Sync is optional.** A PC that isn't paired, or can't reach the hub, works exactly as it does today.
- **CLI sign-ins and keys never sync. Code moves through git only.**

```
 Home PC (Windows, Personal) ──┐                    ┌── hub instance "Personal" (Linux user A) ──┐
                               ├── Tailscale ───────┤        nothing is shared between them       ├── Tailscale ── phone
 Work PC (Windows, Work) ──────┘                    └── hub instance "Work"     (Linux user B) ──┘     (one profile
                                                              Steam Machine                             at a time)
```

The Home PC only ever connects to the Personal instance, and the Work PC only to the Work instance.

## 2. Words used here

| Word | Meaning |
|---|---|
| Profile | `Personal` or `Work`. Has a **kind** (that word) and a **profileId** (a random GUID made once by its hub instance) |
| Hub instance | The SkreetOs process of one profile on the Steam Machine. Also an ordinary computer: it owns the chats and tasks started on it |
| Computer | Something that owns records and runs agents: a PC or a hub instance. Has a random **deviceId** |
| Viewer | Something that owns no records: the phone |
| Owner | The computer a record lives on |
| Replica | A read-only copy of another computer's records |
| Command | A request to the owner to do something: send a message, move a task, answer an approval |

## 3. What this builds on

| Today | Consequence for sync |
|---|---|
| `SkreetStore` (`src/Store*.cs`) holds projects, tasks, agents, runs, events, schedules, orchestrator messages and NEEDS-YOU items, with local integer ids | Two computers both have a task 12, so synced records need their own global id |
| Task keys (`SKR-024`) and branches (`skreetos/SKR-024`) are numbered per project (`projects.next_number`), while a key must be unique in the whole database | Two computers can hand out the same key and push the same branch name. Two projects with the same prefix (`app`, `apple`) can already collide on one computer. See [6.3](#63-task-keys) |
| `projects.folder` is a path on one computer | The same repository has different folders on different computers. Paths are never used to match records |
| Chat text isn't in the database. It's in memory and in each CLI's own transcript files | Chats need their own sync lane ([7.4](#74-chat-text)) |
| A phone's agent id (`launchId-number`) changes at every launch | Chats need a lasting id |
| `config.json` mixes settings, open panes and paired phones' token hashes | It must never be sent as a whole |
| `RemoteServer` sends state by server-sent events, and `IRemoteHost` is implemented by both the Windows and the Linux app. Its ids are local integers, `CreateTask` takes a folder path, and a result is only ok plus a message | Enough for one computer, not for a hub showing several. The hub's phone page needs a second version of the interface ([7.8](#78-the-phones-interface)) |
| `RemoteAuth` has one-time codes (10 minutes, 5 tries) and stores token hashes only | Pairing a PC reuses these rules |
| `Approvals` end by themselves when the turn ends or the hook's time runs out | An approval is live only and is never queued |
| `SecretFilter` recognises text that looks like a key | It's used again on everything that leaves a computer |

### What this needs from the other Wave 1 tasks

| Task | Contract |
|---|---|
| Profile identity | A lasting `kind` (`Personal`, `Work` or *not set*) and a `deviceId`, readable before any network code starts. The kind is also stamped in `skreetos.db`, so a database restored from the other profile is noticed. *Not set* is a real state, not a default |
| Linux hub service | One process per Linux user, each with its own home (mode 0700), data folder and `XDG_RUNTIME_DIR`. Its phone and sync ports are opened by root-owned systemd sockets and handed to it, so the other user can't take them while it's down ([5.2](#52-taking-over-a-port)). A way for that user to run a command such as `--pair-pc` |
| GitHub updater | Updates programs only, never data. Can update the hub before the PCs. Both sides may be on different versions for a while ([7.7](#77-versions)) |

If one of these turns out differently, adjust this document first, then the code.

## 4. What syncs and what never does

**The rule is an allowlist.** Each record type below is its own small type with exactly the listed fields, as in
`RemoteTypes.cs`. Database rows and `AppConfig` must never be serialised directly. A new column or setting therefore stays
private until someone adds it here.

### 4.1 Stored records

Every record travels in the same envelope:

```
type        "task"
uid         global id (GUID), made by the owner, never reused
owner       deviceId of the owner
rev         the owner's change number; only ever goes up
changeId    random id of this change (see 7.3)
deleted     true = remove it; no data
data        the fields below
```

| Type | Fields in `data` | Comes from |
|---|---|---|
| `computer` | name, platform, SkreetOs version, key block ([6.3](#63-task-keys)), installed agents (id and name only) | the app |
| `project` | name, prefix, folder (for display only), repo (host and path of the git remote, e.g. `github.com/me/app`) | `projects` |
| `task` | project uid, key, title, summary, prompt, status, priority, pinned, order key, branch, base branch, has a worktree (yes/no), created, updated, closed, waits on (the uids of the tasks it depends on; left out when there are none, [section 21](#21-tasks-that-wait-on-other-tasks)) | `tasks`, `task_dependencies` |
| `agent` | task uid, chat uid, provider, model, effort, permission mode, title, activity, updated | `agents` |
| `schedule` | task uid, next time, repeat, provider, enabled. For display: a replica never starts anything | `schedules` |
| `need` | task uid, agent, reason, text, created, resolved | `needs_you` |
| `orchestratorMessage` | role, text, time | `orchestrator_messages` |
| `chat` | name, provider, model, title, task uid, project uid, created, last active, closed | a new `chats` table, kept up to date from the open panes (`PaneState`, `Agent`) |
| `usage` | available, reason, updated, plan windows (tool, window name, used percent, resets at), tokens (tool, period, count), tokens per day, top models (model, count). Its uid is the computer's own deviceId | the app's last scan, as its own `GET /api/usage` gives it ([section 20](#20-usage-per-pc)) |

`repo` must have any user name, password or token removed. If it can't be parsed, it's left out.

### 4.2 Chat text

The messages of chats held in SkreetOs (a Windows chat pane, or an agent on the hub): role, speaker, text, time, and tool
calls as one line each. The limits are the phone's today: 20,000 characters a message, 300 a tool call. The hub keeps the
newest 500 messages of each chat that was active in the last 30 days (**D4**).

Chats from terminals, IDEs and the desktop apps, which Windows shows in its session browser, don't sync (**D4**).

**Only after a yes.** A PC copies no chat messages until you click *Also copy chat messages* on its SkreetOs hub card. It asks once
for each pairing ([section 17](#17-what-step-4-built)). Whether the profile's other PCs may show them too is part of that question since
step 6, and a PC that said yes before is asked again for that part ([section 19](#19-what-step-6-built)).

### 4.3 Live only

Sent while connected, held in memory, never written to a replica, gone when the connection ends:

- whether a computer is online, and since when
- each chat's uid, tone, activity phrase, whether it's working, the running turn's id, and how many messages are queued
- waiting approvals: approval id, chat uid, tool, summary, detail, folder, risk and its reason, whether it can stop the
  agent, when it expires
- whether the orchestrator is busy or watching

The hub passes these on to the profile's other PCs too, and tells them the same about itself. There they're also only in memory. The
detail of an approval goes only to a PC that can answer it.

### 4.4 Never

| Never syncs | Why |
|---|---|
| `~/.claude`, `~/.codex`, `~/.gemini`, `~/.local/share/opencode`, `~/.claude.json`, git credentials, SSH keys, environment variables, MCP settings | Sign-ins and keys. You sign in on each computer yourself |
| Account names, emails and plan names | They identify an account. Usage numbers do sync, as the `usage` record ([section 20](#20-usage-per-pc)): counts, percentages and times only |
| Hook tokens, device tokens, token hashes, paired device lists, private keys | Access to SkreetOs itself |
| `config.json` as a whole, and every setting in it | Paths, windows, permission modes and devices belong to one computer (**D5**) |
| Repository files, worktrees, patches, worktree archives, and diffs as stored data | Code moves through git only. The one exception is viewing a task's changes on the phone, or the hub's own on a PC you allowed, passed through live and never stored ([7.9](#79-viewing-a-tasks-changes), **D6**) |
| CLI transcript files and CLI session ids | Transcripts hold full tool output. Only the fields in 4.2 leave the computer |
| `runs`, `events`, logs, database files and backups | Local history and diagnostics |
| Context facts (`context/*.md`), agent definitions, plugins, automations and their output | Not in the first version (**D5**) |
| Anything belonging to the other profile | The first rule of this design |

### 4.5 Secrets inside text

You or an agent may write a key into a chat. Before a title, prompt, summary, message, tool line, approval or any other
free text leaves its owner, it goes through `SecretFilter`:

- Each hit is replaced by its masked form. The owner's copy isn't changed.
- The check runs on the full text, **before** it's shortened, at every place that shortens it. Today text is cut in several
  places before sync would see it: the hook (4,000 characters), `Approvals.Describe`, `Util.Brief` and `OneLine` for tool
  lines, 160 for titles. Each of those needs the check first, or must drop a cut-off tail that could be part of a key. A key
  cut in half may no longer look like one.
- Text that is still growing is sent without its unfinished last word, which goes out once it's complete.
- If the check fails, the text isn't sent. The copy says "Hidden: SkreetOs couldn't check this text."
- Commands are checked where they're typed, and ask *Edit or Send anyway* as they do now. **A command sent anyway is never
  stored**: not in an outbox, not on the hub. It's passed on live, and refused if the owner is offline: "This looks like a
  key, so SkreetOs only sends it while the PC is online." The hub deletes the text of every other command once it's
  finished.

The filter recognises patterns and can miss a key. It's a safety net. What keeps sign-ins out is the allowlist.
`SecretFilter.Find` returns only the first hit today, so the implementation needs a variant that masks them all.

## 5. Keeping profiles apart

Each layer must hold without the others:

1. **Operating system.** Each instance has its own Linux user, home (0700), systemd service, database, port, key and
   backup. There's no shared data folder. Neither user may have passwordless `sudo` or be able to read the other's home,
   because agents run as that user.
2. **Network.** Two ports for two instances, each with its own guards. SkreetOs doesn't need Tailscale access rules for
   this (**D9**).
3. **Hub key.** The PC remembers its instance's public key and won't talk to any other
   ([8](#8-pairing-a-pc-to-one-profile)).
4. **Token.** Each instance knows only its own devices. The other instance's token means nothing to it.
5. **Profile check.** Both sides state kind and profileId at the start of each session, and every message carries the
   profileId.
6. **Storage.** `replica.db` is stamped with its profileId. A file with another stamp isn't opened.

Both instances may run from the same installed program, which must be read-only to both. An administrator of the Steam
Machine can read both profiles: the separation is between accounts, not from the machine's owner.

### 5.1 The phone

The phone may hold access to both profiles, but shows one at a time and never mixes them:

- Each instance is its own address. Switching profile opens the other address. There's no combined list, search, count or
  notification, and no request that returns both profiles.
- The page always shows `Personal` or `Work` in its header, and the pairing screen names the profile before you type a code.
- Each instance knows the other's address for the switch link, and nothing else about it.

> **A trap in today's code.** Browsers share cookies between ports of one host name. `RemoteServer` always names its cookie
> `skreetos` (or `__Host-skreetos`). With Personal on `hub:8377` and Work on `hub:8378`, pairing one would sign the
> phone out of the other, and **each instance would receive the other's token**. Different cookie names fix only the
> first half.

A phone token must never reach the other instance. **The design: no cookie on the hub.** It needs no Tailscale setup,
which follows your choice of ease in **D9**:

- The page keeps its token in the browser's storage for its own address (IndexedDB). Browsers keep that storage apart
  for each port, so Personal's page can't read Work's token, and the other way round. A home-screen app on the phone gets its
  own storage the same way.
- Every request sends the token in an `Authorization` header. `EventSource` can't send headers, so the live stream
  becomes a streaming `fetch` of the same `/api/events`.
- A hub instance never sets a cookie and **ignores any cookie it receives**. A phone that paired with the earlier Linux
  version may still hold a `skreetos` cookie for the Steam Machine, and the browser would send it to both ports. The
  instance answers with a header that deletes it.
- The cost: a script that got into the page could read the token, where an HttpOnly cookie would hide it. The strict
  content policy (`script-src 'self'`, no inline scripts) is what stops such a script.
- Phone access straight to a Windows PC keeps its HttpOnly cookie. Only one profile ever runs there.

**Alternative, if you'd rather keep a cookie:** give each instance its own name with Tailscale Services
(`tailscale serve --service=svc:skreetos-personal …`). Each service gets its own MagicDNS name and address, so browsers keep
the cookies apart. But the Steam Machine would have to become a *tagged* device instead of one signed in with your
account, each service needs approving in the Tailscale admin console, and Tailscale's documentation doesn't say whether one machine
can serve two services. That's more setup and an unconfirmed fit, so it isn't the design. See
[Tailscale Services](https://tailscale.com/docs/features/tailscale-services) and
[`tailscale serve`](https://tailscale.com/docs/reference/tailscale-cli/serve).

### 5.2 Taking over a port

While one instance is stopped, any program of the other Linux user, including an agent, could listen on its port. A PC
would notice, because it checks the hub's key ([7.1](#71-connection)). A phone wouldn't, and would send that program its
token. Host names don't help, because a name still leads to a port.

So each instance's ports **must** be opened by root-owned systemd socket units and handed to the instance when it starts.
The port then stays taken while the instance is down, and the other user can't open it. The sync port gets the same
treatment, so the key check isn't the only protection.

## 6. Who owns what

### 6.1 The rule

| Record | Owner | Who may ask for changes |
|---|---|---|
| `computer` | that computer | nobody |
| `project`, `task`, `schedule` | the computer whose folder the work happens in | any device of the profile, by command |
| `agent`, `chat`, chat text, approvals | the computer running the CLI | any device of the profile, by command |
| `need`, `orchestratorMessage` | the computer whose orchestrator or agent raised it | any device of the profile, by command |
| Command | The hub keeps its state once it has accepted it; the target decides the result | the sender may cancel it until it's delivered |
| Device list, revocation | the hub instance | you, on the Steam Machine |
| Profile of a PC | that PC | nobody remotely |

A command can ask only for what's listed in [7.6](#76-commands). Projects and schedules are view-only from other devices in
the first version.

Consequences:

- **A PC that is switched off still owns its tasks.** You can read them from the phone. Changes wait until it's back.
- **The hub's copy is never promoted.** If the Home PC is lost, the hub has a readable copy, not a working chat.
- **Work doesn't change owner in the first version** (**D3**). To continue on the Steam Machine, push the branch with git
  and create a task there. A CLI session can't move anyway: it belongs to that computer's CLI and sign-in.
- Each computer's orchestrator sees and acts on its own computer's tasks only.

### 6.2 Where copies live

- The owner's data stays in `skreetos.db` and the CLI transcripts, as now.
- Copies go in a separate `sync/replica.db` in the data folder. They **must not** be put in `skreetos.db`: `ClaimDue`
  would start another computer's schedules, `TaskNamedIn` would route prompts to another computer's task, and the worktree
  cleaner would look for folders that aren't there.
- `replica.db` is disposable. Deleting it costs a new copy from the owners and nothing else. The hub's command list is not
  disposable, so it's kept in the hub's `skreetos.db`.
- The hub holds a replica of each of its PCs. A PC holds a replica of the hub's own records, and of any other PC in
  the same profile, through the hub.

### 6.3 Task keys

Without a rule, the PC and the hub both create `SKR-025` for the same repository, and both push `skreetos/SKR-025`.

- **Numbers are counted per prefix, not per project.** Today two projects named `app` and `apple` both get `APP`, keep
  separate counters, and the second one's next task fails on the database's unique key. Because the failure rolls back,
  every later try fails the same way. `CreateTask` must take the next number for the prefix across the whole database and
  skip keys that are already used. This also fixes the problem without sync.
- At pairing the hub gives each computer a block of numbers: the first PC 1–4999, the hub itself 5001–9999, the next PC
  10001–14999, and so on. Blocks apply to every prefix. A block is never reused, even after a PC is removed.
- When pairing, the PC reports its current block and its highest number for each prefix. The hub hands out new blocks
  above everything any computer has reported, and moves its own block there too if needed. That keeps blocks unique even
  after *Replace hub*, when the new hub doesn't know the old blocks.
- Before naming a branch, `Git.CreateWorktree` checks remote branches (`refs/remotes`) as well as local ones, and picks
  the next free number if the name is taken.
- A prefix's counter moves to the start of the block if it's outside it. **Existing tasks keep their keys**; only new ones
  use the block.
- The format stays the same, so prompts that name `SKR-5001` work unchanged. A PC asks for another block 100 numbers before
  the end of its own. If it runs out while offline, new tasks in that project have to wait, with the reason shown.
- Keys that already collide are shown with the computer's name: `SKR-012 · Steam Machine`.
- Commands always use the uid, never the key.

See **D7**.

### 6.4 Same repository on two computers

Projects with the same `repo` are shown together under one heading. That's all: folders, tasks and settings stay separate.
A project without a `repo` stands alone.

## 7. How it works

### 7.1 Connection

- The PC always connects to the hub. The Windows app opens no new port for sync.
- One WebSocket per PC over TLS 1.3, served by the hub instance itself on its own **sync port**, which is separate from
  the phone's port. `tailscale serve` isn't used for it: that ends TLS for the whole machine, so the PC couldn't tell
  which Linux user is answering.
- The instance has a self-signed certificate. The PC accepts only the public key it stored at pairing. This
  matters because any program on the Steam Machine could take the port while the real instance is down.
- **Tried on Windows (2026-12-20)** with the same small setup `RemoteServer` uses (`CreateEmptyBuilder`, `UseKestrelCore`):
  - Kestrel serves HTTPS from a certificate made in code (ECDSA P-256), with TLS 1.3 only, through
    `ListenOptions.UseHttps(HttpsConnectionAdapterOptions)`. No `appsettings` or extra HTTPS setup is needed.
  - A WebSocket works with `app.UseWebSockets()` and no extra service registration.
  - On the PC, `ClientWebSocket` with `RemoteCertificateValidationCallback` compares the SHA-256 of the key (its
    `SubjectPublicKeyInfo`). The right instance is accepted. A server with another key is refused during TLS, before any HTTP
    request, so it never sees the token or `hello`.
  - Saved as PKCS#12 and loaded again, the key gives the same fingerprint, so it survives a restart. On Windows a
    certificate made in code must go through PKCS#12 once before Kestrel can use its private key.
  - **The server side works on Linux too** (OpenSSL instead of Windows' TLS). That's where the hub runs, so `linux/tests` has the
    same check (`SyncPairingTests`). It passed on the Steam Machine on 2026-12-21, as both `skreetos-personal` and `skreetos-work`.
- The sync port uses the same guards as `RemoteServer`: tailnet addresses only, no Funnel, a known host name, size limits.
- Messages are JSON, at most 1 MB each. Attachments use HTTPS requests on the same port.

### 7.2 Starting a session

```
PC                                                   Hub instance
 │ 1. is my profile set, and does the database match?    │   no → stay offline, say why
 │ 2. TLS; compare the hub's key with the stored one ───►│   differs → hang up, send nothing
 │ 3. device token in the request ──────────────────────►│   unknown → 401
 │ 4. hello {protocol, kind, profileId, deviceId, app} ─►│   checks in section 9
 │◄──── welcome {protocol, kind, profileId, hubDeviceId, sessionId}
 │ 5. PC checks kind, profileId and hubDeviceId          │   differs → hang up
 │ 6. ready ────────────────────────────────────────────►│
 │◄─── have {owner, rev, changeId} for each owner ──────►│   where each side's copy ends
 │ 7. changes, live state and commands flow both ways    │
```

No record, title or count is sent before step 6, when both sides have passed their checks.

### 7.3 Records

Owner side:

1. A change to a synced table and its line in `sync_changes(rev, change_id, type, uid, deleted)` are written in **one
   transaction**. Database triggers are recommended, because they also catch writes that a caller forgot.
2. The sender reads changes after the receiver's `rev`, builds the records as they are **now**, filters the text and sends
   `changes {owner, from, to, records[]}`: at most 200 records or 256 KB. Ten changes to one task go out as one record.
3. The receiver writes the records and the new position in one transaction, then answers `ack {owner, rev, changeId}`.
4. The next batch goes out after the ack.

**Catching up or starting over.** A position is the pair (`rev`, `changeId`). If the owner still has exactly that pair, it
continues from there. If not, it sends a **snapshot**: `snapshot.begin`, all records, `snapshot.end`. The owner takes its
current position **before** reading the first record and sends it in `snapshot.begin`. Changes made while the snapshot is
being sent come afterwards as ordinary changes from that position, so nothing changed or deleted in the meantime is
skipped. That position is a line made for this snapshot, so no two snapshots end at the same one ([section 21](#21-tasks-that-wait-on-other-tasks) says
why). The receiver builds the snapshot on the side and swaps it in at the end, so a broken snapshot leaves the old copy
in place. This one rule covers a first
sync, a long absence, a pruned change list, and a `skreetos.db` restored from a backup. In the last case `rev` alone would
look valid while the history behind it differs.

Records go out as they are when they're read, so they can be newer than the position they're sent with. The sender therefore also says
which change was its newest by then (`seen`), the receiver keeps that too, and going on needs both to be in the owner's list. Otherwise a
backup from between the two would look like the same history, and the copy would keep what the owner no longer has.

**Relaying.** The hub saves the change lines it receives next to the replica, and passes one PC's records to another by the
same rule. After a snapshot from the owner, the old lines are gone, so the next PC gets a snapshot too.

Change lines older than 30 days are pruned, except the newest one. A receiver that was away longer gets a snapshot.

Implementation notes:

- `Migrate()` splits scripts at every `;`, which breaks a trigger body. It needs another way to run those.
- Triggers are created when a confirmed pairing first connects, not by the migration, so an unpaired app has none.
- **The insert trigger gives a new row its `uid`** (`lower(hex(randomblob(16)))`) and logs it, so every line in
  `sync_changes` names a row, even when the row is deleted before it's sent. At pairing, existing rows get a `uid` first,
  and then the snapshot goes out. The triggers are in the database, so they also fire when a previous version writes.
- Migration numbers are one shared sequence. Agree on the numbers with the other tasks before merging.
- Migrations may only add things, so the previous version can still open the database.
- `Prune` and *Clear orchestrator chat* delete rows. Those deletions sync as `deleted`.

### 7.4 Chat text

A chat's messages have no lasting number: live messages and the same chat reloaded from its transcript can differ slightly.

- When the owner opens or reloads a chat, it gives it a new random `load` id and numbers its messages from 0.
- The receiver reports `{chat, load, next}`: the number of the message it expects next. Holding the newest 500 of 2,000
  messages, that's 2,000, not 500. Same `load`: the owner sends from `next`. Another one: it sends the newest 500
  messages, which replace the copy in one step.
- Today a message is added whole. If a provider's text is later shown while it's being written, the owner resends that
  message as a whole at most every 500 ms, and once when it's finished. A resend replaces the message with the same number,
  so a repeated one does no harm. After a reconnect the last message the receiver has is always sent again.
- Compaction or a new session in the same chat gives a new `load`. The chat's `uid` stays and is saved with the
  pane, so it survives restarts.
- **Text written while the hub is away.** Messages live in memory, and a pane may be closed or SkreetOs restarted before the
  hub is back. So the `chats` table keeps, for each chat, the `load` and `next` the hub last acknowledged. On reconnect,
  every chat of the last 30 days whose text the hub hasn't fully received is reloaded from its CLI transcript, even if its
  pane is closed, and sent as a new `load`. A chat whose transcript is gone keeps what the hub already has.

### 7.5 Live updates

- The owner sends live state when it changes, at most four times a second for each chat. Only the newest counts. After
  connecting it sends all of it once.
- The hub passes it to the other computers and wakes the phone's event stream (`Wake()` in `RemoteServer`), instead of
  waiting for the one-second tick.
- Order of importance on a busy connection: commands and approvals, live state, records, chat text, snapshots. A large
  first sync must not hold up an approval.
- Targets on a normal tailnet: a status change or approval on the phone within 1 second, new text within 2.

### 7.6 Commands

```
phone or PC          hub                         owner
   │ command {id} ───►│ save: Waiting              │
   │◄── accepted ─────│── command {id, ttl} ──────►│ finished this id before? → repeat the old answer
   │                  │                            │ check, save "started", do it, save the result
   │◄── result ───────│◄── result {id, ...} ───────│
   │                  │ save: Done / Refused       │
```

A command has `id` (GUID), `target` (deviceId), `type`, `args`, `expect`, `from` and a lifetime. A command for the hub's own
records takes the same path without the network. While a PC is offline, its own commands wait in an outbox in its
`skreetos.db`; that waiting time counts towards the lifetime.

**State**, shown to the sender: Waiting → Delivered → Done, Refused, Not sent, Expired, Cancelled or Unknown.

**Control has to be allowed.** A PC does nothing the hub asks until you click **Allow control from my phone** on its hub card
([18](#18-what-step-5-built)). The PC checks that itself, for every command. The hub does nothing a PC asks until you allow that PC on
the hub's phone page, and passes nothing on from one PC to another ([19](#19-what-step-6-built)).

**At most once.** The owner keeps every started id and its result for 30 days, which is longer than any command lives, and
such an id never runs twice. Changes to the database are saved together with their result. Starting or messaging an agent
can't be, so if SkreetOs stops between "started" and the result, the answer is **Unknown**: "SkreetOs closed while sending
this. Check the chat before you send it again." It's never retried automatically.

**Messages behind a running turn.** The owner's queue stays in memory, as now, but each queued item keeps its command id.
Such a message stays *Delivered* and is marked "started" only when its turn begins. Today a queued message can also end
without running: on Windows, *Stop* or a failed turn puts queued text back in the input box (`RecallQueued`); on Linux it's
dropped with a note. Either way the owner saves the final result **Not sent**, with the reason, so the hub won't deliver it
again. If SkreetOs closes while the message is still queued, no result has been saved, and the hub delivers it again.

**Lifetime.** It counts until the command is delivered. The hub measures it on its own clock and sends the time remaining,
so a wrong clock on a PC doesn't matter. After delivery only the owner decides: it refuses a command whose time ran out
before it could start, and its result always replaces whatever the hub showed, including Expired.

| Command | If the owner is offline | Notes |
|---|---|---|
| `chat.send` (text, attachments) | waits up to 24 h (**D1**) | Queued behind a running turn, as now |
| `task.launch` | waits up to 24 h (**D1**) | Uses the **owner's** saved model and permission mode. Refused while the task's worktree folder is missing, and while the task waits on others, unless it carries `startWaiting` ([21](#21-tasks-that-wait-on-other-tasks)) |
| `orchestrator.send` | waits up to 24 h (**D1**) | Refused if it's busy, as now |
| `orchestrator.clear` | refused at once | Deletes its chat for good. Refused if it's busy |
| `chat.stop` | refused at once | Stopping something hours later would hit another turn. Carries the turn's id |
| `approval.answer` | refused at once | Allow once, deny, or deny and stop. Valid until the approval ends |
| `task.create` | waits up to 7 days | Names a project uid, never a path. With "start an agent" ticked: 24 h, like `task.launch` |
| `task.move`, `task.priority`, `task.pin`, `task.rename` | waits up to 7 days | `expect` holds the value you saw |
| `need.resolve`, `chat.read` | waits up to 7 days | Harmless to repeat |

**Changed in the meantime.** If `expect` no longer matches, the owner refuses: "SKR-024 moved to Resolved since you
saw it." Nothing is overwritten silently. `Domain.CanMove` still decides which moves are allowed.

**What a command can't do.** It can't name a folder path, set a permission mode, pass CLI arguments, change settings, or
give "allow for this chat". So someone who got hold of the hub could message agents, but not loosen their permissions. They
could still do a lot with that: an agent in auto mode acts on its messages.

**Attachments.** The hub receives the file as `RemoteUploads` does now. The command carries its id, size and SHA-256. The PC
downloads it over the sync port, checks it, and only then passes it on. The hub deletes it after the result,
or when the command expires or is cancelled. Files aren't checked for secrets.

### 7.7 Versions

The hub and the PCs update at different times.

- `protocol` is `major.minor`. A higher minor only adds things; unknown fields and types in records are ignored. A command
  with an unknown type or field is refused.
- The hub supports its own major and the one before. Update the hub first.
- If there's no common major, sync stops and says which side to update. Local work goes on.

### 7.8 The phone's interface

`IRemoteHost` fits one computer. The hub's phone page uses a second version, `/api/v2`, next to it:

- Tasks, chats, needs and approvals are named by `uid`, with their owner. The server never reads them as integers.
- `State` adds each computer: name, online, last seen, and the age of its copy.
- Creating a task names a project uid instead of a folder. A folder is typed only for the hub's own projects, under the
  rules that apply now.
- An action answers with the command id and its state (section [7.6](#76-commands)). The page can follow the command, and
  cancel it while it waits.

Phone access straight to a Windows PC, and to the hub before it's paired with anything, keeps today's interface unchanged.

### 7.9 Viewing a task's changes

The phone can show which files a PC task changed, and each file's diff, as it does today when connected straight to the PC
(`RemoteDiffs`). Through the hub it works like this:

- The phone asks the hub for `changes` or `diff` of a task uid. The hub passes the request to the owner over the sync
  connection, and passes the answer back to the phone.
- **Nothing is stored.** The hub keeps the answer only in memory while passing it on, and never writes it to `replica.db`,
  its database, a log or a cache. It isn't a record and isn't part of a snapshot.
- **Only while the owner is online.** If it isn't: "Home PC is offline, so its changes can't be shown." Requests aren't
  queued.
- The owner answers with today's limits: changed files are named by id, never by a path the phone sends, and large or
  binary files are only described. A diff isn't run through `SecretFilter`, because masking would change the code; it is
  only ever shown, never kept.
- These are view requests, not commands: they change nothing, so they don't need a command id or a result to remember.
- The PC answers at most 4 at a time and refuses any that ask for more than the size limits in `RemoteDiffs`, so a busy hub
  can't slow the PC down.

## 8. Pairing a PC to one profile

### 8.1 Steps

1. The PC's profile is set (profile identity task). If not, *Pair with hub* is off and says: "Choose Personal or Work for this
   PC first."
2. On the Steam Machine, signed in as that profile's Linux user, you run `skreetos --pair-pc`. It prints the
   profile's name and a **pairing link** that works once, for 10 minutes. It holds the address, kind, profileId, the
   hub's key fingerprint and a one-time code.
3. You enter the link in the Windows app under **Settings → Connections**. The link is a temporary secret: it goes there,
   never into a chat, and SkreetOs doesn't save or log it.
4. **The PC checks the kind before it connects.** A Work link in a Personal PC is refused there, and nothing is sent.
5. The PC connects, checks the hub's key against the link, and sends the code, its kind, deviceId and name.
6. The hub checks the kind first, then the code. It creates a 256-bit device token, stores only its hash, and assigns a key
   block. Both sides save the pairing as **unconfirmed**.
7. The PC shows what will be copied: "This copies 14 projects, 212 tasks and 9 chats to your **Personal** hub." No record
   is sent until you confirm. Neither side sends `ready` ([7.2](#72-starting-a-session)) for an unconfirmed pairing, so a
   crash at this point can't start syncing. If you cancel, or the PC restarts first, it unpairs.

Wrong codes follow `RemoteAuth`: five tries, then a new link is needed.

### 8.2 What's stored

| Where | What |
|---|---|
| PC, `skreetos.db` | The binding, in a table with at most one row: profileId, kind, hub deviceId, hub key fingerprint, address, confirmed yes/no. This is the record that counts |
| PC, `config.json` | A copy of the same, for reading. If it differs from the database, or is missing while the database has a binding, sync doesn't start and says why. A corrupt `config.json` that falls back to defaults, or an older build that saves without it, can't lose the binding that way |
| PC, Windows Credential Manager | The device token. Only the credential's name appears in files |
| Hub, `skreetos.db` | Paired computers: deviceId, name, token hash, key block, confirmed, last seen. Separate from the phones' list: a phone's token doesn't open the sync port, or the other way round |
| Hub, a file only that Linux user can read (0600) | The instance's private key. It must stay the same across restarts, and an always-on service has no unlocked keyring (**D8**) |

### 8.3 Exactly one

- Once you confirm the pairing, the PC is **bound** to that profileId. Unpairing later removes the token and the copies but
  keeps the binding.
- Pairing a bound PC again works only with the same profileId.
- **Replacing the hub** (new installation, new profileId): the PC refuses until you choose *Replace hub* in Windows. The
  kind must be the same. Copies are deleted and made again.
- **Changing a PC from Personal to Work isn't offered.** Its database, chats and CLI sign-ins belong to the old profile.
  Use a separate Windows account instead (**D10**).
- Two SkreetOs installations can't share one pairing. If two copies of a PC (a cloned disk) keep replacing each other's
  connection, 5 times in 5 minutes, the hub pauses that device and asks you to pair one of them again.

The two instances share nothing, so neither can notice that a PC was also paired with the other. The guarantee comes from
the PC's own profile and binding, plus the need for a link from each instance. A modified app could ignore the first two,
but it would still need a pairing link made on the Steam Machine by the other profile's Linux user.

### 8.4 Removing a PC

On the hub, *Remove* ends the connection at once, revokes the token, cancels waiting commands and deletes that PC's copies
there (**D4**). On the PC, *Unpair* deletes the token and the copies it holds, also when the hub can't be reached. The PC's
own tasks and chats are never touched. For a lost PC: remove it on the hub **and** in Tailscale, and sign its CLIs out from
their providers' websites.

## 9. How the hub rejects the wrong profile

The checks run in this order, and the first failure ends the connection. A missing value counts as wrong. The hub never
guesses, falls back to a default, or passes a PC on to the other instance.

| # | Check | Code | What you see on the PC |
|---|---|---|---|
| 1 | The hub knows its own profile, and its database carries the same one | `HUB_PROFILE_UNSET` | "The hub doesn't know which profile it is, so it isn't accepting computers. Set it up on the Steam Machine." |
| 2 | The caller is on the tailnet, and the host name is right | `NOT_ALLOWED` | "The hub doesn't accept connections from here." |
| 3 | The device token is known (or a pairing is under way) | `UNPAIRED` | "This PC isn't paired with the hub any more. Pair it again." |
| 4 | There's a common protocol | `VERSION` | "Update SkreetOs on this PC to sync again." Or "on the hub", if that's the older one |
| 5 | The PC states a kind | `PROFILE_UNSET` | "This PC has no profile yet. Choose Personal or Work first." |
| 6 | Same kind | `PROFILE_MISMATCH` | "This PC is set to Work, and this is the Personal hub. Nothing was synced." |
| 7 | Same profileId (after pairing) | `PROFILE_REPLACED` | "This is a different Personal hub from the one this PC was paired with." |
| 8 | The deviceId belongs to that token | `DEVICE_MISMATCH` | "This PC's identity doesn't match its pairing. Pair it again." |

During pairing, the code is checked after these. During the session, **every** message is checked:

| Check | Code | Result |
|---|---|---|
| Its profileId is the session's | `PROFILE_MISMATCH` | The message is dropped, the session ends, and sync stays off until you look at it |
| Each record's `owner` is the sending device | `NOT_OWNER` | The whole batch is dropped and the session ends. A PC can't write another computer's records, or the hub's |
| A command's target is a computer of this instance | `NO_TARGET` | That command is refused |

The PC does the same checks on the hub ([7.2](#72-starting-a-session)). One difference: it accepts records of any owner the
hub lists for this profile, because the hub relays other PCs. It never accepts records that claim to be its own.

Rules for refusing:

- The answer holds the code and the sentence. It never holds an account, title, folder, deviceId or count.
- While pairing, the kind is checked before the code, and the answer doesn't say whether the code was right. A mismatch
  doesn't use up the link.
- `PROFILE_*`, `DEVICE_MISMATCH`, `NOT_OWNER` and a wrong hub key **aren't retried**. The app shows them until you act. Only
  network errors are retried by themselves.
- Both sides log time, code and deviceId. Never content, tokens or codes.

**Example.** The Work PC is given the Personal hub's address by mistake, with its existing pairing. The key doesn't match at
TLS, so the PC hangs up before sending its token: "This isn't the hub this PC is paired with." The Personal instance saw an
unfinished connection and nothing about Work.

## 10. Offline and reconnecting

**The PC can't reach the hub.** Everything local works as it does today. Changes collect in `sync_changes`. The status bar
shows "Hub offline, last synced 14:02". Copies of other computers stay readable, marked with their age. Changes to them go
into the outbox, or are refused, according to [7.6](#76-commands).

**The hub can't reach a PC.** The phone shows its tasks and chats with "Home PC is offline, last seen 14:02". An agent that
was working is shown as "was working", not as working. Waiting approvals disappear from the phone, because it can't answer
them. If the PC is still running, they stay open on its own screen.

**Noticing it.** A ping every 15 seconds; 45 seconds of silence ends the session. The PC retries after 1, 2, 4, 8 and so on
up to 60 seconds, with a random part, and at once when Windows wakes or the network changes. A new session of the same PC
replaces the old one.

**After reconnecting:** session start, live state, waiting commands, records, chat text. Commands needn't wait for the
records, because the owner checks them against its own current data.

| What goes wrong | What happens |
|---|---|
| Connection breaks in the middle of a batch | The batch wasn't acknowledged, so it's sent again. Writing a record twice gives the same result |
| Connection breaks after a command ran, before its result arrived | The hub sends the command again; the PC repeats its saved answer |
| The PC crashes while starting an agent | Unknown ([7.6](#76-commands)); no second agent |
| Connection breaks in the middle of a snapshot | The old copy stays. The snapshot starts again |
| `skreetos.db` was restored from a backup | The position isn't recognised, so a snapshot follows. Tasks made after the backup disappear from the hub's copy too, because the owner no longer has them. The hub first tells the PC the highest key it has seen for each prefix, so new tasks don't reuse one. Tasks made before that reconnect can still repeat a key |
| `skreetos.db` came from the other profile | Its stamp doesn't match. The PC doesn't connect, and says why |
| `replica.db` is damaged or missing | It's deleted and fetched again |
| The hub's disk is full | The hub doesn't acknowledge, and says so. PCs keep working and their changes wait |
| The hub is reinstalled | PCs send their copies again after *Replace hub*. The hub's **own** tasks and chats return only from its backup |
| Hub and PC clocks differ | Nothing is ordered or expired by comparing clocks. Times shown may be off; over 5 minutes, the app mentions it |
| Phone loses its connection | As now: the event stream reconnects and sends everything once |
| You sent a message from the phone, then used the PC | The message arrives after the PC's current turn, marked as sent from the phone, with its time |

## 11. Keeping today's Windows features

- Without a pairing, no sync code runs: no connection, no port, no trigger that can make a write fail.
- Phone access straight to a Windows PC stays as it is, with its current pairing. Through the hub is an addition.
- Other computers' tasks and chats appear in Windows in their own group, labelled with the computer. They
  never count towards the agent limit, schedules, worktree cleanup, alerts for your own panes or prompt routing.
- Sync runs off the window's thread. A slow or broken hub can't freeze the window. If sync fails, it turns itself off and
  says so.
- `skreetos.db` gets a verified backup (`DbBackup`) before the sync migration runs for the first time.

## 12. Test plan

Tests use made-up data and temporary folders (`Platform.UseFolder`), never real settings, chats or sign-ins. Windows tests
go in `tests/`, hub tests in `linux/tests/`. Shared sync code runs in both. A fake clock and a fake connection that can
drop, delay and repeat messages avoid waiting in real time.

### 12.1 Profiles (these block a release)

| # | Test | Expected |
|---|---|---|
| P1 | Personal and Work instances and PCs on one test machine. Each record, chat and command contains a marker word for its profile | After a full run, neither the other side's files nor its recorded traffic contain the marker |
| P2 | Each row of both tables in section 9, one at a time | That code, that sentence, the listed result, nothing stored, no retry where none is allowed |
| P3 | Kind missing, empty, unknown, or in different letter case | Refused. Never treated as Personal |
| P4 | Work link in a Personal PC | Refused before any connection is opened |
| P5 | Bound PC: second pairing, same kind with another profileId, edited `config.json` | Refused |
| P6 | A program without the right key takes the hub's port | The PC sends neither token nor `hello` |
| P7 | A valid session sends a record with another owner, or another profileId | Whole batch dropped, session ended |
| P8 | `skreetos.db` or `replica.db` from the other profile put in place | Not opened for sync; says why |
| P9 | One browser paired with both instances, also holding an old `skreetos` cookie from the earlier Linux version | Neither instance ever receives the other's token, both stay signed in, and the old cookie is deleted and never accepted |
| P10 | A phone token on the sync port, and a PC token on the phone's port | Both refused |
| P11 | Stop one instance; a program of the other Linux user tries to listen on its phone and sync ports | It can't. The phone sends its token nowhere |
| P12 | Binding in `skreetos.db` and `config.json` differ, or `config.json` is missing or reset | Sync doesn't start, and says why |
| P13 | Stop the process after pairing step 6, before you confirm | No record is sent; next start, the PC is unpaired |

### 12.2 What leaves a computer

| # | Test | Expected |
|---|---|---|
| S1 | Compare the fields of every sync type with the lists in section 4 | A field that isn't listed fails the test |
| S2 | Fill every setting, hook token, account field and excluded table with marker words, then sync | No marker in traffic, replica or logs |
| S3 | Made-up keys in titles, prompts, messages, tool lines and approvals, several in one text, and one across the 20,000 limit | Only masked forms leave |
| S4 | `SecretFilter` throws | The text is withheld, the rest syncs |
| S6 | A made-up key at each place text is cut (hook, approval, tool line, title), and at the end of growing text | Never sent unmasked, also not its first part |
| S7 | A command sent anyway after a key warning, with the owner online and offline | Online: delivered, never written to an outbox, the hub's database or its log. Offline: refused |
| S5 | Git remotes with a user name, token or odd form | Only host and path, or nothing |

### 12.3 Records, chats and commands

| # | Test | Expected |
|---|---|---|
| R1 | Thousands of random changes with random disconnects, repeats and restarts | The copy equals the owner's filtered records; `rev` never goes back |
| R2 | Stop the process at each step of a write, a batch and a snapshot | No half-applied state; the next session completes it |
| R3 | Restore an older backup, then make more changes than it had missed | A snapshot, not a wrong continuation |
| R4 | Schedules, task keys and worktrees in a replica | Nothing starts, no prompt is routed, nothing is cleaned |
| R5 | Two computers create tasks for one repository, offline | Different keys and branches |
| R6 | Reload a chat, compact it, and disconnect while its last message grows | No missing, repeated, cut or mixed messages |
| R7 | Two PCs in one profile; one is away while the other sends a snapshot | The first ends with the same copy as the hub |
| R8 | Change and delete records while a snapshot is being sent | The copy ends equal to the owner's |
| R9 | Insert and delete a row before it's sent; rows made by the previous build while paired | Each is sent, or deleted, exactly once |
| R10 | Write in a chat with the hub away, close the pane, restart SkreetOs, then reconnect | The hub gets the whole chat once |
| R11 | Projects `app` and `apple` on one computer; then *Replace hub* and re-pair two PCs in the other order | Every new task gets a key; no key or branch is used twice, also against remote branches |
| C1 | Deliver each command three times, also after a restart | It runs once; the same answer each time |
| C2 | Stop the process between "started" and the result, and while a message is still queued | Unknown, no second run; the queued one runs once later |
| C10 | Ask for a PC task's changes and a diff, with the PC online, offline, and disconnecting halfway | Shown when online; a clear refusal otherwise; nothing about it in the hub's files, database, logs or replica afterwards |
| C9 | A message queued behind a turn, then *Stop*, a failed turn, or a lost connection past its lifetime | Not sent, and never delivered again; the owner's result is what the phone shows |
| C3 | Each command with the owner offline: just before and just after its lifetime, and cancelled | As in the table in 7.6 |
| C4 | `task.move` after the task changed on the PC | Refused with the reason |
| C5 | Approval answered on PC and phone together, late, and after the turn ended | One answer counts; the other says it has ended |
| C6 | A command with a path, permission mode or unknown field | Refused |
| C7 | Attachment cut short, changed, or over the limit | Not passed to the agent; removed from the hub |
| C8 | A first sync of a large history while an approval is waiting | The approval reaches the phone within the target in 7.5 |

### 12.4 Existing behaviour

| # | Test | Expected |
|---|---|---|
| W1 | Full Windows and Linux test runs, unpaired | All pass, and no new port or connection |
| W2 | Migrate a copy of a version 4 database, then open it with the previous build | All rows intact; the old build works |
| W3 | Hub unreachable, very slow, or answering nonsense | The window stays responsive; agents, tasks and the direct phone access work |
| W4 | New hub with the previous protocol, and the other way round | Works, or says what to update |

### 12.5 On the real machines

Automated tests can't show these. Use a throwaway project and write down the result of each:

1. Two Linux users on the Steam Machine: neither can list or read the other's home or database, or use `sudo` without a
   password.
2. Pair the Home PC, then try a Work link on it. Pair the Work PC, then try a Personal link on it.
3. From the Work PC, try the Personal instance's address. Without a Personal pairing it gets nothing but a refusal.
4. Watch a chat on the Home PC from the phone, over mobile data. Compare with the targets in 7.5.
5. Answer an approval from the phone. Stop an agent from the phone.
6. Put the PC to sleep while it's idle, send a message from the phone, wake the PC. The message runs once. Do it again with
   the PC asleep in the middle of a turn, and note what the CLI does.
7. Restart the Steam Machine without signing in. Both instances return, and both PCs reconnect by themselves.
8. Unplug the Steam Machine for an hour of work on the PC. Afterwards everything is there once.
9. Remove a PC on the hub while it's connected. It's cut off at once.
10. Switch the phone between the profiles ten times. The header is always right, and nothing from the other appears.

## 13. Decisions

All ten are settled, and the document above follows your answers.

| # | Question | Recommendation |
|---|---|---|
| **D1** | You message a PC that's off. Should it run when the PC wakes? | **Settled: yes.** It waits up to 24 hours, shown as waiting and cancellable |
| **D2** | May Work chats and tasks be stored on your own Steam Machine at all? | **Settled: yes.** Your employer is fine with pairing the Work PC to the Steam Machine |
| **D3** | Should a task be able to move from a PC to the Steam Machine, so it runs while the PC is off? | **Settled: not in the first version.** Later: a *Continue on Steam Machine* button that makes a linked new task from a pushed branch |
| **D4** | Which chats are copied, and for how long? | **Settled:** chats in SkreetOs only, newest 500 messages, 30 days after last use, deleted from the hub when the PC is removed |
| **D5** | Should some settings follow you within a profile, such as appearance, "About me" facts and agent definitions? | **Settled: not in the first version.** Later, one at a time, owned by the hub, with a warning if both sides changed |
| **D6** | May the phone view a PC task's diff through the hub? It's code, and code moves through git only | **Settled: yes**, view-only, passed through live and never stored, only while the PC is online ([7.9](#79-viewing-a-tasks-changes)) |
| **D7** | Are number blocks fine, so tasks made on the Steam Machine start at 5001? | **Settled: yes** |
| **D8** | Where does the hub keep its own private key? | **Settled: a file only that profile's Linux user can read (0600).** That's what keeps the hub working by itself after a restart; a keyring would need unlocking each time. The rule "keys never appear in files" covers CLI sign-ins and your API keys, and this key only proves which hub it is |
| **D9** | Should Tailscale rules keep the Work PC away from everything except the Work instance? | **Settled: not required.** For ease, SkreetOs relies on its own protections (separate ports and sockets, pinned key, tokens, profile checks), which hold without extra Tailscale setup. You can still add such rules later as extra protection; nothing in SkreetOs depends on them |
| **D10** | Should a PC ever be able to change profile? | **Settled: no.** Use a separate Windows account |

Two technical points were open:
- **Keeping the phone's two tokens apart** is settled by design: no cookie on the hub, with a token per address
  ([5.1](#51-the-phone)). It doesn't depend on Tailscale.
- **A pinned certificate with the app's small Kestrel setup** works on Windows and, with the server on Linux, on the
  Steam Machine ([7.1](#71-connection)).

## 14. Order of work

Each step works and can be tested by itself:

1. **Foundation.** Profile and device identity in place, uids, `sync_changes`, the sync types, the filter, and per-prefix
   task numbers. No network. Tests S1, S3–S6, R9, R11 (first half) and W2.
2. **Pairing and refusal.** Sync port, sockets, hub key, binding, all of section 9. No real records yet; the tests send
   made-up ones. Tests P2–P8, P10–P13 and W4.
3. **Records to the hub, read-only,** with snapshots and reconnecting. Tests P1, S2, R1–R5, R7, R8, R11 and W3.
4. **Chat text and live state** on the phone, and `/api/v2`. Tests R6, R10 and C8. The phone's two-profile access needs P9
   and P11 first.
5. **Commands,** approvals, attachments, and viewing a task's changes. Tests C1–C7, C9, C10 and S7.
6. **Hub records in Windows.** Then the whole plan again, and 12.5 on the real machines.

P1 and the W tests run again at every later step. Pair the Work PC only after P1–P13 pass.

## 15. What step 2 built

`src/Sync/` holds both sides (`SyncHub`, `SyncPc`), the shared rules and sentences (`SyncRules`) and the hub's key (`HubKey`).
`src/Store.Pairing.cs` has the tables (database version 6), `src/MainWindow.Sync.cs` the card in Settings, and
`linux/app/SystemdSocket.cs` takes the port from systemd. `tests/SyncPairingTests.cs` covers P2 to P8, P10, P12, P13 and W4, on
Windows and in the Linux checks.

The Linux checks for steps 1 and 2 passed on the Steam Machine on 2026-12-21, as both hub users and with no group skipped. The checks by
hand in [12.5](#125-on-the-real-machines) are separate, and each later step needs its own run there.

Where this document left something open, or step 2 does less than it says:

- **Ports.** The sync port is the phone's port plus 10: 8387 for Personal, 8388 for Work.
- **No socket, no sync port.** A hub service never opens the port itself. Until its socket unit is installed, `--pair-pc` says so and
  no PC can connect. The *phone's* ports came with step 4 ([section 17](#17-what-step-4-built)).
- **`--sync-port N`** accepts PCs from the same computer only (127.0.0.1), for trying pairing out.
- **Task number blocks, change tracking and *Replace hub*** came with step 3 ([section 16](#16-what-step-3-built)).
- **Pausing a cloned PC** (8.3) isn't built. The newest connection replaces the older one.
- **An unconfirmed pairing** ends on the hub after an hour.
- **Refusals are logged** in each side's `events` table: time and code, and on the hub the PC's id, at most 60 an hour.
- **A lost hub key**: the hub doesn't make a new one while it has paired PCs, because they would all refuse it.

## 16. What step 3 built

A paired PC keeps a read-only copy of its records on its hub, and the hub passes them on to the profile's other PCs.

| File in `src/` | What it does |
|---|---|
| `Sync/SyncOwner.cs` | Reads this computer's own records: changes after a position, or a snapshot |
| `Sync/SyncReplica.cs` | `sync/replica.db`: the copies, stamped with kind and profileId |
| `Sync/SyncFlow.cs` | One session's records, the same code on both sides |
| `Sync/SyncWire.cs` | The shapes and limits of the messages |
| `Store.Numbers.cs` | Task numbers in blocks |

The database is at version 7. `tests/SyncOwnerTests.cs`, `SyncReplicaTests.cs` and `SyncRecordsTests.cs` cover P1, S2, R1 to R5, R7, R8,
R11, W3 and the `replica.db` part of P8, on Windows and in the Linux checks. The Linux checks passed on the
Steam Machine on 2026-12-21.

**What is copied:** the fields in the table of [4.1](#41-stored-records), and nothing else. Text goes through the filter for keys
([4.5](#45-secrets-inside-text)) on the PC, before it's sent. Chat messages, files, diffs, sign-ins and settings stay where they are.

**A PC that was paired with an earlier version starts copying by itself** once it and its hub both have this version. It isn't asked
again. The card then shows *Syncing*.

**On the wire.** The protocol is 1.1. A 1.0 hub or PC still connects, but no records go either way; the card says the hub needs an
update. After `ready`:

| Message | Meaning |
|---|---|
| `computers {owners[]}` | From the hub: whose records it passes on. The PC deletes copies of anyone else |
| `have {owners[], keys}` | Where the sender's copies end. From the hub also the highest number it knows in this PC's block, for each prefix: from its copies and its own tasks |
| `changes`, `snapshot.begin`, `snapshot.records`, `snapshot.end`, `ack` | As in [7.3](#73-records). `changes`, `snapshot.end` and `have` also carry `seen` |
| `synced {owner}` | The sender's own records are all there. Sent after changes, and once a minute |
| `block {start, end, low, blocks[]}` | From the PC: its block of task numbers, whether it's nearly used up, and every block it has numbers in. The hub answers with a block when the PC needs another |
| `problem` | The hub couldn't save or read its copy, for example because its disk is full. The PC tries again later |

Where this document left something open, or step 3 does less than it says:

- **Pruning** keeps only the newest line older than 30 days, not one for each receiver.
- **`repo`** is read from git in the background each time the PC connects, not when the remote changes.
- **A project in a folder of the other profile** is sent without its folder and `repo`. Its name and prefix are this profile's own data and do go.
- **A record over about 1 MB** isn't accepted, because it couldn't be passed on. This version never makes one that large.
- **Long text** is cut to just under 20,000 characters, and short fields such as names to 1,000.
- **A record type an older version doesn't know** is skipped, and isn't fetched again after that version is updated. A new type needs a
  fresh snapshot.
- **Task numbers after *Replace hub*.** The first PC tells the new hub the highest number it knows of any computer, from its copies. If a PC
  turns out to have had a block that someone else was given since, the other one moves to a new block. Two PCs that never had each
  other's copies can still repeat a key made before the second one came. Their uids differ, so nothing is overwritten.
- **A hub restored from a backup** has forgotten blocks it gave out. Each PC keeps its own when it connects again, and whoever was
  given the same one meanwhile moves to a new block.
- **A restored backup**: the hub tells the PC the highest numbers it has seen. Tasks made before the PC reconnects can still repeat one.
- **The status bar** doesn't show the hub's state; the card in Settings does.
- **Pausing a cloned PC** (8.3) still isn't built.
- **Other computers' records** are kept on each PC but shown nowhere yet. That's step 6.

## 17. What step 4 built

The hub's phone page shows every computer of the profile: its tasks, its chats, what they're doing now, and what waits for you there.
Other computers' items are read-only.

| File | What it does |
|---|---|
| `src/Sync/SyncChats.cs` | The PC's side: live state, and the messages of its chats |
| `src/Sync/SyncReplica.cs` | Also keeps the messages, in `sync/replica.db` on the hub (its version 2) |
| `src/Sync/SyncView.cs` | The hub's side: what the phone sees of other computers |
| `src/Web/connection.js` | The phone's sign-in with a hub, and the live stream |
| `linux/skreetos-phone@*.socket` | The phone's ports, opened by systemd |

The database is at version 8. `tests/SyncChatsTests.cs` covers R6, R10 and C8, and P1, S2, S3, S6 and W1 to W4 again with chat messages.
P9 is in `linux/tests`, and `tests/web` has the page's own checks. The Linux checks passed on the Steam Machine on 2026-12-21, as both hub users and
with no group skipped. P11 passed there the same day, by hand: with a hub stopped, the other user could take neither its phone port nor its sync port.

### Chat messages are copied only after a yes

- Until you click **Also copy chat messages** on the SkreetOs hub card, no message leaves the PC. That also goes for a PC paired with an
  earlier version. Records and live state don't wait for it.
- The answer is kept with the pairing (`sync_binding.chat_text`), so it isn't asked again after a restart or an update. *Unpair* and
  *Replace hub* forget it.
- **Stop copying chat messages** deletes them on the hub, at once or as soon as the PC reaches it.
- **What goes:** the newest 500 messages of each chat held in a SkreetOs pane and used in the last 30 days: role, speaker, time and text,
  up to 20,000 characters a message. A tool call is one line of up to 300 characters, at most 200 of them a message, and never what it
  returned. Where a CLI's history keeps such a result as a message of yours, a short note goes instead. Of a CLI that stopped with an
  error, its log lines stay on the PC. All of it goes through the filter for keys first ([4.5](#45-secrets-inside-text)). Files and pictures don't go.
- **When it goes:** the messages with *Remove*, *Unpair*, *Replace hub* and *Stop copying*, and those of a chat 30 days after it was last
  used.

**Live state goes without that yes**, because it's part of what a paired PC shows. An approval carries its summary and detail, such as the
command an agent wants to run, through the same filter. The hub keeps it in memory only.

### On the wire

The protocol is 1.2. A 1.1 PC or hub keeps syncing records with a 1.2 one.

| Message | Meaning |
|---|---|
| `live {chats[], approvals[], orchestrator}` | From the PC: all of its live state, whenever it changed. Looked at four times a second |
| `chat.copy {on}` | From the PC, when a session starts and when the answer changes. `on: false` deletes the messages the hub has |
| `chat.have {chats[]}` | From the hub: `load` and `next` of each chat it has messages of |
| `chat.copied {on: false}` | From the hub: the messages are deleted |
| `chat.text {chat, load, first, start, more, active, messages[]}` | From the PC. A new `load` replaces the copy only once all of it has arrived |
| `chat.ack {chat, load, next}` | From the hub: saved up to here. The PC sends one part at a time |

### The phone's sign-in

- A hub takes the token from the `Authorization` header only. It sets no cookie, accepts none, and deletes the ones older versions set.
  That includes the plain `skreetos` cookie, so a browser that also uses an ordinary SkreetOs at the same host name is signed out there.
- **Each phone has to pair once more with each hub**, because its old sign-in was a cookie.
- The page keeps the token in the browser's storage for that address and asks the browser to keep it. iOS may still delete it when a page
  that isn't on the Home Screen goes unused for a week; the phone then pairs again. Adding the page to the Home Screen avoids that.
- Phone access straight to a Windows PC is unchanged.

### The phone's ports

`skreetos-phone@personal.socket` (8377) and `skreetos-phone@work.socket` (8378) keep the ports taken while a hub is down. A hub without them
opens its port itself, as before, and says what's missing on the page and in `--pair` and `--list-pcs`.

### Where this document left something open, or step 4 does less than it says

- **Live state and messages go from a PC to its hub only.** The hub doesn't pass them on to other PCs. That comes with step 6, which shows them.
- **`/api/v2` sits next to today's interface.** `state`, `events`, `tasks/<uid>` and `chats/<uid>/messages` name other computers' items by
  uid. The hub's own items keep today's interface until step 5 makes them all actionable the same way.
- **The phone shows** each computer's open tasks and 30 newest closed ones, and up to 60 chats that are open or were used in the last 30 days.
- **Approvals on a PC** show on the phone but can't be answered there. That's step 5.
- **The switch between Personal and Work** ([5.1](#51-the-phone)) isn't built. Use a bookmark for each.
- **Unpairing or *Replace hub* while the old hub can't be reached** (the card says so) leaves its copies there, messages included, until you remove the PC on the hub or the
  messages are 30 days old.
- **A chat without messages** sends nothing, so the hub keeps what it has of that chat.
- **An older SkreetOs that opens a newer `replica.db`** makes a new one, and the copies are fetched again.

## 18. What step 5 built

The phone can use a paired PC through the hub. What was read-only on the hub's page became buttons, and each thing you ask for shows what
became of it.

| File | What it does |
|---|---|
| `src/Sync/SyncCommand.cs` | The list of commands and what each may hold. Phone, hub and PC all read a command here |
| `src/Sync/SyncHubCommands.cs` | The hub's side: the saved list, delivery, lifetimes, cancelling, files and views of changes |
| `src/Sync/SyncCommands.cs` | The side that carries them out, on a PC and on the hub for its own things: the checks, at most once, results |
| `src/Store.Commands.cs` | The tables, in database version 9 |
| `src/MainWindow.Sync.cs`, `linux/app/WebHost.cs` | What each command does in the app (`ICommandHost`) |
| `src/Web/commands.js` | The page's side: ids, sending again after a lost answer, and the wording |

`tests/SyncCommandsTests.cs` covers C1 to C7, C9, C10 and S7, and P1, S2, S3 and W4 again with commands, on Windows and in the Linux checks.
`linux/tests` also runs the hub's real agents behind a pretend CLI, and `tests/web` the page's side. The Linux checks passed on the Steam
Machine on 2026-12-21. Checks 4, 5, 6 and 9 by hand ([12.5](#125-on-the-real-machines)) are still to do.

### Control is allowed on the PC, once

- **Allow control from my phone** on the SkreetOs hub card is off until you click it, also on a PC that was paired by an earlier version.
  Until then the PC refuses every command, file and view of changes by itself, whatever the hub sends, and the phone says where to allow it.
- **It allows:** starting, messaging and stopping agents, answering permission requests (once, never for the whole chat), creating and
  changing tasks, and looking at the code that tasks changed. It's separate from the yes for chat messages.
- **It never allows:** choosing a model or a permission mode, naming a folder, passing arguments to a CLI, or changing a setting. Agents use the
  model and permission mode saved on that PC.
- Each yes has an id of its own (`sync_binding.control`), and every command carries the one it was asked under. So a command from before
  you turned control off never runs under a later yes. *Unpair* and *Replace hub* forget the yes.
- **Stop control from my phone** works at once, also when the hub can't be reached. What waits on the PC ends as *Not sent*, and what waits on
  the hub is cancelled when the PC next connects. Something that has already started goes on, except an agent that still waits behind others in
  that PC's launch queue: it doesn't start.
- **Removing a phone on the hub** cancels what it still had waiting there.

### On the wire

The protocol is 1.3. A 1.2 PC or hub keeps syncing with a 1.3 one; the phone or the card then says which to update.

| Message | Meaning |
|---|---|
| `control {on, grant}` | From the PC: first thing in a session, and when the answer changes |
| `command {id, target, command, control, ttl, sent, args, expect, anyway, files[]}` | From the hub. Again after each new connection until there's a result. Without `args` it only asks what became of that id |
| `result {id, state, message}` | From the PC, once it's saved there |
| `view {id, view, task, file, control}` and `view.result` | A task's changes or one diff, passed through |
| `GET /sync/files/<id>` | A command's file, over the same pinned connection, only for the PC it was sent to and only until its result |

### Text and files

- The hub keeps the text of a command in its database until the command has ended, then deletes it from the files too. The phone's page keeps what
  it sent in memory, so *Edit and send again* works until the page is closed.
- Text that looks like a key goes only after *Send anyway*, only while the PC is connected, and is never written down on either side's list.
  The chat it goes to keeps it, as with a message you type there.
- Files wait in `sync/files` in the hub's data folder. The PC checks each one's size and SHA-256 before an agent gets it.

### Where this document left something open, or step 5 does less than it says

- **A chat has to be open on the PC** to get a message. The phone says so, and offers no box for a closed one.
- **The hub's own tasks and agents** can be reached by uid through the same commands, but the page still uses today's interface for them.
- **Behind a turn:** a message waits on the PC for at most its lifetime too. After that it's *Not sent*.
- **The mark "from your phone"** and its time are part of the open chat. After SkreetOs reads the chat again from the CLI's own history it's an
  ordinary message. What you write to a PC's orchestrator isn't marked.
- **A failed start** of a new task leaves the task there, and the phone says so: start its agent from the task.
- **At most 100 commands** wait for one computer.
- **Finished commands** are listed for 24 hours. The PC keeps ids and results for 30 days.

## 19. What step 6 built

The Windows app shows the tasks and chats of every computer in the profile, and can use the hub.

| Computer | In Windows |
|---|---|
| This PC | As before |
| The hub | See its tasks, chats, approvals and questions. Use it once you've allowed this PC there |
| Your other PCs of the profile | See them. Only the phone can control them |

Nothing moves by itself. A new task runs on this PC unless you pick the hub in **New task**.

| File | What it does |
|---|---|
| `src/Sync/SyncPeers.cs` | The hub: passes on what it and its PCs are doing, and the messages of a chat someone opened |
| `src/Sync/SyncOthers.cs` | The PC: keeps what it hears in memory, reads the copies, and sends orders to the hub |
| `src/Sync/SyncShown.cs` | Puts one computer's copies and live state together, for the phone's page and for Windows |
| `src/Sync/SyncHubCommands.cs` | The hub: takes an order from a PC, or refuses it |
| `src/OthersPage*.cs`, `src/MainWindow.Others.cs`, `src/Others*.cs` | The Windows screens |

`tests/SyncPeersTests.cs` covers the protocol with a real connection, also in the Linux checks, and `tests/OthersTests.cs` and
`tests/OthersLive.cs` the screens. `linux/tests` runs a PC's orders against the hub's real agents behind a pretend CLI.

### A PC may use the hub after your yes there

- **On the hub's phone page: the Control section, below Usage** (in the sidebar on a computer, in the round menu button on a phone). Each paired PC is listed by name with **Allow…** or **Take back**. It's off until
  you say yes, also for PCs that were paired before. `--allow-pc ID` and `--forbid-pc ID` in the hub's terminal do the same.
- **It allows** whoever is at that PC to start, message and stop agents on the hub, answer their permission requests (once, never for the
  whole chat), create and change its tasks, attach files, and look at the code its tasks changed.
- **It never allows** choosing a model or permission mode, naming a folder, passing arguments to a CLI, changing a setting, using the hub's
  orchestrator, or reaching another PC through the hub.
- **The hub decides.** Only the phone's page and the hub's terminal can give the yes; no message from a PC can. Each yes has an id of its own
  (`sync_computers.allowed`), every order carries it, and the hub checks it when the order arrives and again right before it's carried out.
- **Taking it back** works at once, also for an answer that's still waiting to be sent. What that PC asked for and hasn't started ends as cancelled or *Not sent*, and its waiting files are
  deleted. An agent that already works goes on. Removing the PC, or pairing it again, forgets the yes.
- **An order that names any other computer than the hub** is refused, whatever yes it carries.

### Seeing the other computers

- **Messages** are asked for when someone opens a chat, and while it stays open. They're never written down on the PC that looks.
- **A PC's messages** go to the other PCs only after a yes there that says so (`sync_binding.chat_others`). A PC that had said yes to the
  phone alone is asked again, and nothing goes to other PCs until then. It can be turned off for the other PCs alone.
- **The rest** (records, live state) goes to every PC of the profile, as section [4](#4-what-syncs-and-what-never-does) lists it. The question at pairing says so.
- **Taken back.** When a PC says no, its messages leave the other PCs' windows at once, and so do a hub's changes when its yes ends.
- **Kept apart.** What belongs to another computer is never in this PC's database, so it can't count towards the agent limit, schedules,
  worktree cleanup, alerts for this PC's panes, prompt routing or the orchestrator.

### On the wire

The protocol is 1.4, and the database version 10. A 1.3 PC or hub keeps syncing with a 1.4 one, and the app says which to update.

| Message | Meaning |
|---|---|
| `allowed {on, grant}` | Hub to PC: whether you let it use the hub. First thing in a session, and when that changes |
| `peer {owner, name, online, since, seen, copied, text, old, worked[], live}` | Hub to PC: one other computer, or the hub, as it is now. `text`: its messages may be asked for |
| `chat.copy {owner, on, share}` | PC to hub: `share` is new, and says whether its messages may go to other PCs |
| `chat.open {id, owner, chat, before, have}` and `chat.page` | PC to hub, when someone looks at a chat. `have`: what's already there, so nothing is sent twice |
| `order {id, target, command, grant, args, expect, anyway, files[], draft}` and `ordered` | PC to hub: one command for the hub's own things, and whether it was taken. `unsure`: the hub is still on it or had a problem of its own, so the PC goes on asking what became of it |
| `order.ask {id}` | PC to hub: what became of that id. Without its text |
| `orders {list[]}` | Hub to PC: what that PC asked for and what became of it, without texts |
| `view {id, view, task, file, control}` and `view.result` | As from the hub to a PC in step 5, now also from an allowed PC for the hub's tasks |
| `POST /sync/files` | A file that goes with an order, over the same pinned connection. Refused without the yes |

### Offline, and lost answers

- **While the hub can't be reached** nothing can be sent to it, and the app says so. There's no waiting list on the PC.
- **A lost answer:** the PC keeps the id and asks for its result when the hub is back. It never sends the order again by itself, and the hub
  runs an id once. Until it's known, the window doesn't let you send the same thing again either. What you wrote stays where it is.
- **What you asked for stays known until the app closes**, in memory, also when the hub's list dropped it after 24 hours. One that ended without
  this PC hearing how is asked for by its id. If the hub doesn't know it any more either, it's shown as not known, with a way back to its text.
- **Text that looks like a key** asks **Edit** or **Send anyway** before it leaves the PC, and the hub looks again. The command is never on a list, in a file or in a log with that text. What it's for keeps it, though: a chat its
  message, and a new task its prompt, because an agent starts from it. That's the same as from the phone, or typed on the hub itself.
- **What you write for the hub** and don't send stays in memory only if it looks like it holds a key. Any other new task you close is kept as
  a draft on this PC, as always.

### Where this document left something open, or step 6 does less than it says

- **The hub's orchestrator** and those of your other PCs are on the phone only. Windows doesn't show them.
- **A chat has to be open on the hub** to get a message, as on a PC.
- **Files** can be attached to a message to a chat on the hub, not to a new task there. Attach them once its agent runs.
- **The mark "You, from" a PC** and its time are part of the open chat, like the phone's: after the hub starts again it's an ordinary message.
- **The list of what a PC asked** is that PC's own. The phone doesn't show it, and the PC doesn't show the phone's.
- **Whoever can use the hub's terminal as that profile's user** can also allow a PC. That user could already do anything on the hub.
- **By hand** ([12.5](#125-on-the-real-machines)): checks 4, 5, 6 and 9 were skipped by choice. The ones worth doing now are 7 and 8, and trying a
  PC that isn't allowed, then allowed, then taken back.

## 20. Usage per PC

Each PC sends what Settings → Usage measures, so the hub knows every PC's usage and a page can show it (the web app's Usage tab).

- **What goes.** The `usage` record ([4.1](#41-stored-records)): the same numbers as that PC's own `GET /api/usage` (`UsageReport.ForPhone`). Plan
  windows are a percentage and a reset time; the rest are token counts by tool and period, by day (14 days) and by model (top 8). No account
  name, email or plan name. Text goes through `SecretFilter` like any record, lists are capped at 100, and numbers can't be negative.
- **When.** After each scan, while the PC is paired (`SyncPc.ShareUsage`, from `MainWindow.ShareUsage`). A change is listed only when the numbers
  changed, or their time is 15 minutes newer, so an idle PC adds next to nothing. The PC keeps it in memory only (`SkreetStore.SaveUsage`): each
  scan makes it again, so it needs no table, and after a start it goes with the first scan.
- **On the hub.** It's kept in that PC's copy like any record, so it stays while the PC is away and after the hub starts again, and goes when the
  PC is removed. The profile's other PCs get it in their copies too; Windows doesn't show it yet.
- **For a page**, on the hub's phone port, with the same bearer token as the rest of `/api/v2`:
  - `GET /api/v2/usage`: one entry per PC, in the order of `state`'s computers:
    `[{ computer, name, online, lastSeenUtc, usage }]`, where `usage` has the form of `GET /api/usage`:
    `{ available, reason, updated, plan: [{tool, name, usedPercent, resetsAt}], tokens: [{tool, period, tokens}], daily: [{date, tokens}], models: [{model, tokens}] }`.
  - `GET /api/v2/computers/<uid>/usage`: one PC's `usage`. 404 for a uid that isn't one of the hub's PCs.
  - The hub's own usage is its `GET /api/usage`. The Linux app measures none, and says so.
- **Older versions.** A PC that doesn't send it (an older SkreetOs, or no scan yet) shows `available: false` with the reason *That PC hasn't sent
  its usage yet*. An older hub doesn't know the type and skips it ([7.7](#77-versions)), so the protocol stays 1.4.

## 21. Tasks that wait on other tasks

A task can wait on tasks of the same project (SKR-051). What it waits on is part of its `task` record, so it has the same owner and nothing
else about sync changes: no merges, no new message, no new record type.

- **In the owner's database** (migration 12): `task_dependencies(task_id, depends_on)`. A trigger on it writes a `task` line, so adding or
  removing a link sends that task again. A deleted task takes its links with it.
- **In the record:** `waitsOn`, the uids of all tasks it depends on, also resolved ones. Whoever shows the task works out the line from those
  tasks' own records. So resolving, reopening or cancelling one is one changed record, not one for each task that waits.
- **Any order.** A uid may name a task that isn't in the copy yet. It's kept, and the line says *a task that isn't here yet* until it arrives.
  Loops, other projects and duplicates are refused where the link is made, by the owner. A copy never follows links from task to task, so
  it can't get stuck in one.
- **Starting an agent** is decided by the owner, with its own records. `task.launch` on a waiting task is refused and names what it waits on.
  `startWaiting: true` starts it anyway. The page sends it only after your yes, and only for a task whose record says that it waits. A closed task
  shows no line, but asks the same, because an agent would reopen it.
- **Read-only from elsewhere.** The phone and other PCs show the line. Links are changed on the computer that owns the task.

### While only one side is updated

The protocol stays **1.4**. By the rule in [7.7](#77-versions), a field a receiver doesn't know is ignored, and that's all an older version meets. No
message changed.

| Hub | PC | What happens |
|---|---|---|
| older | newer | The hub drops the field, so the phone and the other PCs show no line. The PC still knows: a launch from the phone is refused with the reason. There's no *Start anyway* on the phone until the hub is updated; start it on the PC |
| newer | older | The PC sends no field, because it has no dependencies. Nothing to show, everything else as before. An older PC refuses `startWaiting` as an unknown field, and never gets it, since none of its tasks wait |
| older hub, newer PC | another PC, any version | The other PC gets the tasks through the hub, so without the field |

**After the update nobody has to do anything.** What an older version dropped has to be sent again, although nothing changed since:

- **A PC that is updated** has other triggers than before, so its change list starts over and the hub gets a snapshot.
- **A hub or PC whose copies were written by an older version** (`replica.db` version 1 or 2, now 3) keeps showing them, but marks where each one
  ends with an id its owner doesn't know. So the owner, or the hub for another PC's records, sends a snapshot.
- **A PC that was updated before its hub** has a copy in the new format, though without the field. When the hub then gets its new snapshot,
  that one has a position of its own, so the PC's old position isn't in the hub's list and it gets a snapshot too. That's why each snapshot
  has its own line ([7.3](#73-records)). Any other PC that's connected then gets one `changes` message without records, for the new position.

An older SkreetOs that opens a version 12 database keeps working: the migration only adds a table. It ignores the links, and starts agents without
asking. An older version that finds a `replica.db` of version 3 makes a new one and gets everything again. What it can't get again are the numbers
of tasks that were deleted before: a hub that goes back to an older version forgets them. That only matters for a PC whose database is then restored
from an old backup; it could give such a number out again.

Tests: `tests/DependencyTests.cs` (any order, both update orders, an older PC, the record as an older version reads it) and
`tests/SyncCommandsTests.cs` (the phone's launch). The older side is imitated by dropping the field; no older build is run.

