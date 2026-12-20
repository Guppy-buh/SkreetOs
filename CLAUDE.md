# SkreetOs

Native Windows app (WPF, .NET 10) for watching and driving AI agent chats. See README.md for features.

## Layout

- `src/` – the app (`SkreetOs.csproj`)
- `hook/` – `SkreetOs.Hook.exe`, the Claude Code hook that reports pane status to the app over a named pipe
- `tests/` – `Discovery.csproj`, a console test runner (`dotnet run --project tests`)
- `linux/` – SkreetOs for Linux (docs/LINUX.md): the engine files from `src/` behind the web interface, its hook and its tests
  (`dotnet run --project linux/tests`). An engine file it needs must be listed in `linux/app/SkreetOs.Linux.csproj` and stay free of WPF.
- `scripts/` – `make-portable.ps1` / `.sh` make the flash drive folder `dist-portable/SkreetOs`
- `App/` – the installed, self-contained app that is actually running. Build output only; never edit by hand.
- `SkreetOs.slnx` – open this in Visual Studio / Rider, or `dotnet build SkreetOs.slnx`

## Building and applying changes

- Compile check (nothing in `App/` changes): `powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -Check`
- Build into the app: `powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1` (or `Build SkreetOs.cmd`)
  - SkreetOs closed: goes straight into `App/`.
  - SkreetOs running: goes into `App/.update/`, and SkreetOs shows **Restart to apply changes** in its bottom-left corner.

## Rules

- **Never stop, kill or restart SkreetOs**, and never start it yourself to "apply" a build. You may be running inside one of
  its chat panes. The user applies a build by clicking **Restart to apply changes**. After building, tell them to do that.
- Never copy files into `App/` by hand or write `App/.update/ready` yourself: only `build.ps1` does that, after a
  successful build.
- Build with `build.ps1` after source changes, and report whether it succeeded.
