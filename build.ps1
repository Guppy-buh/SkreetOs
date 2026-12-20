# Builds SkreetOs (the app and its Claude Code hook) into App\. Never restarts or stops SkreetOs.
#
#   SkreetOs closed:  the build goes straight into App\.
#   SkreetOs running: the build goes into App\.update\ (the running files are locked) and SkreetOs shows
#                     "Restart to apply changes" in the bottom left. Clicking it copies the update in and restarts.
#
# App\ is self-contained (it carries its own .NET), so it also runs on a PC without .NET installed.
param([switch]$Check, [string]$StageFor, [string]$Revision)   # -Check: compile everything (app, hook, tests) into bin\ only; nothing in App\ changes

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$app = Join-Path $root 'App'
$staged = Join-Path $app '.update'

if ($Check) {
    dotnet build (Join-Path $root 'SkreetOs.slnx') -c Release -nologo -v q
    exit $LASTEXITCODE
}

# The automatic builder publishes in its disposable checkout. Only a complete
# directory can become visible to the app, even if the user quits mid-build.
$destination = if ($StageFor) { $StageFor } else { $app }
if ($StageFor -and ($Revision -cnotmatch '^[0-9a-f]{40}$' -or
    !(Test-Path -LiteralPath (Join-Path $destination 'SkreetOs.exe')))) { throw 'Invalid staging request' }
[IO.Directory]::CreateDirectory($destination) | Out-Null
$lockPath = Join-Path $destination '.build.lock'
$lock = [IO.FileStream]::new($lockPath, 'OpenOrCreate', 'ReadWrite', 'None', 1, 'DeleteOnClose')
try {
if ($StageFor -and (Test-Path -LiteralPath (Join-Path $destination '.update\ready'))) { exit 0 }

# SkreetOs's own voices: downloaded once, kept outside App\. Without them the app still builds, but can't read aloud.
if (!$StageFor) { powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'get-voices.ps1') }

$exe = [IO.Path]::GetFullPath((Join-Path $app 'SkreetOs.exe'))
$running = @(Get-Process SkreetOs -ErrorAction SilentlyContinue | Where-Object {
    try { $_.Path -and [IO.Path]::GetFullPath($_.Path) -ieq $exe } catch { $false } }).Count -gt 0

$out = if ($running) { $staged } else { $app }
# A half-written update must never look ready.
Remove-Item -LiteralPath (Join-Path $staged 'ready') -Force -ErrorAction SilentlyContinue

# The hook first (one self-contained file, staged outside App\), then the app with the hook's SHA-256 built in:
# SkreetOs only lets Claude run a copy of the hook with exactly this hash, kept outside the repo (src\HookGuard.cs).
# The hook goes in last, so a failed build leaves App\ as it was.
$hookStage = Join-Path ([IO.Path]::GetTempPath()) ('SkreetOs-hook-' + [guid]::NewGuid().ToString('N'))
try {
    dotnet publish (Join-Path $root 'hook\SkreetOs.Hook.csproj') -c Release -r win-x64 --self-contained -o $hookStage -nologo -v q
    if ($LASTEXITCODE -ne 0) { Write-Host "Build failed (hook). App\ was not changed." -ForegroundColor Red; exit 1 }
    $hookHash = (Get-FileHash -LiteralPath (Join-Path $hookStage 'SkreetOs.Hook.exe') -Algorithm SHA256).Hash

    if ($StageFor) { $env:SourceRevisionId = $Revision }
    dotnet publish (Join-Path $root 'src\SkreetOs.csproj') -c Release -r win-x64 --self-contained -o $out -nologo -v q "-p:HookSha256=$hookHash"
    if ($LASTEXITCODE -ne 0) { Write-Host "Build failed (app). App\ was not changed." -ForegroundColor Red; exit 1 }

    Copy-Item -LiteralPath (Join-Path $hookStage 'SkreetOs.Hook.exe'), (Join-Path $hookStage 'SkreetOs.Hook.pdb') -Destination $out -Force
    if ((Get-FileHash -LiteralPath (Join-Path $out 'SkreetOs.Hook.exe') -Algorithm SHA256).Hash -ne $hookHash) {
        Write-Host "Build failed: the hook copied into $out doesn't match its build." -ForegroundColor Red; exit 1
    }
    foreach ($stale in 'SkreetOs.Hook.dll', 'SkreetOs.Hook.deps.json', 'SkreetOs.Hook.runtimeconfig.json') {   # from before single-file
        Remove-Item -LiteralPath (Join-Path $out $stale) -Force -ErrorAction SilentlyContinue
    }
} finally {
    Remove-Item -LiteralPath $hookStage -Recurse -Force -ErrorAction SilentlyContinue
}

if ($StageFor) {
    $target = Join-Path $destination '.update'
    if (Test-Path -LiteralPath (Join-Path $target 'ready')) { exit 0 }
    if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force }
    Set-Content -LiteralPath (Join-Path $app 'ready') -Value $Revision -Encoding ASCII
    [IO.Directory]::Move($app, $target)
} elseif ($running) {
    Set-Content -LiteralPath (Join-Path $staged 'ready') -Value (Get-Date -Format o) -Encoding UTF8
    Write-Host 'Built. SkreetOs is running: click "Restart to apply changes" in its bottom-left corner when you are ready.' -ForegroundColor Green
} else {
    Remove-Item -LiteralPath $staged -Recurse -Force -ErrorAction SilentlyContinue   # superseded by this build
    Write-Host "Built into $app. Start it with Open SkreetOs.cmd." -ForegroundColor Green
}

} finally { $lock.Dispose() }
