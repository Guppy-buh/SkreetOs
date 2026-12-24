# Gaps: unfinished work found in the SKR-5006 sweep

Sweep of `main` at 1f8c71d (22 Dec 2026). What was looked for: TODO/FIXME/stub/not implemented markers, swallowed or
unhandled errors, buttons and menu items with no handler, settings that are saved but never read, and core logic
(task queue, agent launching, orchestrator actions) without tests.

## What was clean

- **Markers**: there are no TODO, FIXME, HACK, stub or `NotImplementedException` in `src/`, `hook/`, `linux/` or the web UI.
- **Buttons and menu items**: every `Button`, `MenuItem`, `ToggleButton`, `CheckBox` and `RadioButton` in the XAML has a
  `Click`/`Checked` handler or is wired up in code. (`ProfileWindow.xaml`'s `QuitBtn` has no handler because it's
  `IsCancel`, which closes the dialog.) Every command the web app sends has a `case` in a host.
- **Settings**: every property in `src/Config.cs` is read somewhere besides where it's saved. (`Terminal.LineHeight` is
  read through `LineHeightValue`.)
- **Swallowed errors**: the empty `catch { }` blocks are on best-effort paths (clipboard, history writes, naming,
  file probing), and most have a comment saying why. The ones in the web UI (`localStorage`, badges, service worker) are
  deliberate too.

## Fixed in this sweep

1. **The orchestrator's `schedule` action said ✓ even when nothing was saved** (`src/MainWindow.Orchestrator.cs`, the
   `Schedule` case of `Execute`). It wrote through `SkreetStore.Try`, which drops failures, then reported
   "✓ SKR-n scheduled for …". It now writes to the store directly, so a failure is reported as "✗ schedule failed: …"
   and "✗ The task database is unavailable" when there isn't one. This is what the Linux host
   (`linux/app/WebHost.cs`) already did.
2. **The orchestrator and launch queue tests now run on Linux too.** `tests/OrchestratorTests.cs` and
   `tests/TaskLaunchTests.cs` covered `Orchestrator.cs` and `TaskLaunchQueue.cs`, both of which build into SkreetOs for
   Linux, but they ran only in the Windows suite. They're now linked into `linux/tests/SkreetOs.Linux.Tests.csproj` and
   run from `linux/tests/Program.cs`, before `Database()`, because the orchestrator's in-memory check needs
   `SkreetStore.Shared` to still be unset.

## Left open (larger, or the right behaviour isn't clear)

### 1. A sync chats check is on the edge of its time limit
- **Where**: `tests/SyncChatsTests.cs` `ApprovalFirst()` (line ~723) waits through `SyncPairingTests.Until`
  (`tests/SyncPairingTests.cs:31`), which allows 20 s.
- **What**: copying 40 chats × 500 messages to the hub took 19.9 s on this machine when it passed, and it timed out
  ("and then all the rest") in 3 of 4 runs. One of those was on clean `main`; the other two had other agents'
  uncommitted changes in the tree. When it fails, every later group in the Linux suite is
  skipped.
- **Why it's not fixed here**: it's in the hub chat copying area, where other work is going on.
- **Suggested approach**: give `Until` an optional timeout and allow this one wait about 60 s, or make the data
  smaller (for example 40 × 200). Either way, keep the "an approval within a second" check, which is the actual point
  of the test. If the copy should be faster, profile `SyncPc` chat copying under load.

### 2. The WPF app has no last-resort exception handler
- **Where**: `src/App.xaml.cs`. There is no `DispatcherUnhandledException`, `AppDomain.UnhandledException` or
  `TaskScheduler.UnobservedTaskException` handler anywhere.
- **What**: there are 46 `async void` methods. Most catch their own errors, but these don't open with a `try`, and they call into
  IO, git or the network, so each should be checked: `MainWindow.Review.cs` (`RefreshReview`, `ReviewMerge_Click`,
  `ReviewDiscard_Click`, `MaybeAutoCleanWorktrees`), `MainWindow.TaskCare.cs` (`RefreshCleaner`, `DoCleanup`,
  `RestoreFromNotice`), `OthersPage.*.cs` (`LoadChanges`, `LoadTask`, `Poll`, `SendMessage`) and
  `ChatPane.xaml.cs` (`OpenSession`, `Send`). An exception escaping any of them closes SkreetOs, along with every chat
  pane in it.
- **Why it's not fixed here**: whether to keep running after an unknown error, and how to tell the person, is a product
  decision. It also needs checking on Windows, which this sweep couldn't build or run.
- **Suggested approach**: in `App.OnStartup`, handle `DispatcherUnhandledException`: write the exception to a crash log
  next to the config, show a non-modal notice and set `e.Handled = true`. Then audit the methods above one by one and
  give each its own `try` with a message where it makes sense.

### 3. The two hosts each carry their own copy of the orchestrator's action code, and the copies have drifted
- **Where**: `src/MainWindow.Orchestrator.cs` `Execute` (Windows) and `linux/app/WebHost.cs`
  `IOrchestratorHost.Execute` / `CreateFor` (Linux).
- **Differences**:
  - `create_task` falls back to `Config.ChatFolder` on Windows but must have a known folder on Linux.
  - `message_agent` is fire-and-forget on Windows, with the result arriving later through `Note`, but synchronous on
    Linux.
- **Settled since (SKR-046)**: both give `create_task` a worktree by the same rule (`TaskWorktrees.ForOrchestrator`), and
  both report the launch queue's error.
- **Tests**: worktrees and missing worktrees are tested through both real `Execute`s (`Worktrees()` in
  `linux/tests/Program.cs`, and `tests/WorktreeLive.cs`, run with `--worktrees`). The rest isn't, including `KnownFolder`,
  which is the safety check that stops a model from pointing an agent at an arbitrary folder.
- **Suggested approach**: move the shared rules into one WPF-free `OrchestratorExecutor` in `src/`: task lookup,
  provider fallback, folder vetting, time parsing and result wording. It would sit behind a small interface (find task,
  find agent, enqueue launch, send, move, add schedule), and both hosts would implement that interface. Test it in both
  suites, with cases for unknown folders, relative paths, `..` paths and a past or unreadable `when`. Settle the
  differences listed above first; they need a decision about how it should behave.

### 4. Agent launching is tested only with fake steps
- **Where**: `TaskLaunchTests` drives `TaskLaunchQueue` with fake `LaunchSteps`. The real steps aren't covered:
  `MainWindow.Tasks.cs` (filing, making the worktree, opening the pane) and `linux/app/WebHost.cs` (`FileTask`,
  `MakeWorktree`, `StartAgent`). The exceptions are in `linux/tests/Program.cs`: one queue case, and `Worktrees()`, which
  runs the hub's real steps against temporary git repositories with a pretend CLI. On Windows, opening the pane isn't.
- **Suggested approach**: on Linux, a test that runs `WebHost`'s real steps against a temporary git repository with a
  fake CLI on `PATH` (as `ServerChecks` does for Codex). It would check that the task is filed, the worktree and branch
  are made, the agent starts with the right folder, model and permission, and that a failure in each step leaves the
  job `Failed` with a readable error and can be retried.

### 5. Orchestrator message ids can collide after a failed history write (minor)
- **Where**: `src/Orchestrator.cs` `Add()`.
- **What**: when `store.AddOrchestratorMessage` throws, the message gets an in-memory id (`nextId`). A later write that
  succeeds gets its id from SQLite and can reuse that number, so two messages in `History` would share an id. Anything
  keyed by message id, such as the UI or the phone's view, could then show one and drop the other until a reload.
- **Suggested approach**: give in-memory fallbacks negative ids (count down from -1) so they can never meet a database
  id.

### 6. The Windows test suite wasn't run in this sweep
- `tests/Discovery.csproj` targets `net10.0-windows`. This sweep ran on Linux, so it compiled the WPF app with
  `EnableWindowsTargeting` (0 errors, 0 warnings) and ran `linux/tests`, but it didn't run `dotnet run --project tests`
  or `build.ps1`. Run both on Windows before merging.
