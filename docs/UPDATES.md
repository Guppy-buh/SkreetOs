# Updates from GitHub main

Each installation reads only refs/heads/main from Guppy-buh/SkreetOs over HTTPS.
It builds a fresh detached checkout after verifying that the fetched commit
matches the advertised tip. A branch move during fetch defers the build.
A different tip counts as a change, including a deliberate revert or force push.
Anyone who can change main can run build code as the local user. Protect main
accordingly. Each machine needs Git and the .NET 10 SDK to build updates.

For private access inject SKREETOS_GITHUB_TOKEN into the launching process
environment with read-only repository access. Keep it out of commands, service
files, logs and Git URLs. Use separate credentials per account. The updater
disables Git credential helpers and prompts, passes authentication through
the network Git process environment, and discards tool output. It never
uploads local history, settings or sign-ins.

A Linux hub service can instead load the token as the systemd credential
`skreetos-github-token` (LoadCredentialEncrypted= or LoadCredential= in a
root-only drop-in). The environment variable wins when both are set, and both
are removed from the environment before agents start. Steps:
[LINUX-DEPLOY-RUNBOOK.md](LINUX-DEPLOY-RUNBOOK.md) Part 3.

## Windows

The installed App folder checks on launch and every five minutes. Set
SKREETOS_MAIN_UPDATES to 0 to opt out. The candidate build.ps1 must support
-StageFor. It publishes separately, then moves the finished build into
App/.update with its ready marker. An already pending build takes priority.
Only the person using the PC chooses Restart to apply changes. Manual builds
still use the existing build.ps1 workflow.

## Linux hub

Launch the already built linux/dist/skreetos with --hub personal --update-main
or --hub work --update-main (both imply --no-browser)
under the dedicated non-root Linux user for that profile. Use different ports,
private home directories and separate service instances for Personal and Work.
Never share data or release directories. Keep the original executable installed
as the supervisor and first fallback. Service registration is separate.

Every five minutes the supervisor checks that this user's worker is idle.
It checks again before building and immediately before the worker exits.
A turn starting during a build delays the switch. The other profile runs
independently and is never queried. Active agents, queued messages, task
launches, helper calls and the orchestrator block the switch.

Releases live under main-releases in the user's data directory. The candidate
must open the database, start listening and serve a nonempty successful HTTP
response at the loopback root within 60 seconds before it can take work.
The supervisor atomically replaces the current revision pointer on success.
On failed startup, probe or pointer write it launches the previous build.
A rejected revision is skipped until the supervisor restarts or main changes.
Rollback covers executables only. Keep database and settings changes backwards
compatible. A later crash after acceptance is outside this startup check.
