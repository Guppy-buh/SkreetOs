# Makes dist-portable\SkreetOs: SkreetOs's editable source, to copy to a flash drive and set up on a Linux computer
# (docs\LINUX.md). No build output, git history, settings or sign-ins go in; a file that looks like it holds a secret
# stops it. make-portable.sh does the same on Linux.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\make-portable.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$parent = Join-Path $root 'dist-portable'
$out = Join-Path $parent 'SkreetOs'

# Keep these four in step with make-portable.sh.
$skipDirs = '^App/|(^|/)(\.git|\.vs|\.claude|node_modules|bin|obj|dist|dist\.new|dist\.old|dist-portable)/'
$secretNames = '(^|/)(\.env(\..*)?|\.npmrc|\.netrc|\.git-credentials|\.?credentials(\.json)?|auth\.json|oauth_creds\.json|secrets?\.(json|ya?ml|toml|txt)|id_(rsa|dsa|ecdsa|ed25519)[^/]*|settings\.local\.json|[^/]*\.(pem|key|pfx|p12|kdbx|db|sqlite3?|user))$'
$secretText = 'sk-ant-[A-Za-z0-9_-]{16,}|sk-(proj-)?[A-Za-z0-9_-]{32,}|gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,}|AIza[0-9A-Za-z_-]{35}|AKIA[0-9A-Z]{16}|xox[baprs]-[A-Za-z0-9-]{10,}|-----BEGIN [A-Z ]*PRIVATE KEY-----'
$madeUp = '^tests/(ContextTests|SecretTests)\.cs$'   # these test the secret filter with made-up keys

function Stop-Bundle([string]$why) { Write-Host $why -ForegroundColor Red; exit 1 }

if (-not (Get-Command git -ErrorAction SilentlyContinue)) { Stop-Bundle 'Git was not found; it lists the files to copy.' }
# What git knows plus new files it doesn't ignore.
[Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
$listed = @(git -C $root -c core.quotePath=false ls-files --cached --others --exclude-standard)
if ($LASTEXITCODE -ne 0) { Stop-Bundle 'Git could not list the files.' }

$leftOut = @()
$files = @(foreach ($file in ($listed | Sort-Object -Unique)) {
    if ($file -cmatch $skipDirs) { continue }
    $item = Get-Item -LiteralPath (Join-Path $root $file) -Force -ErrorAction SilentlyContinue
    if ($null -eq $item -or $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }   # deleted but not committed, or a link
    if ($file -match $secretNames) { $leftOut += $file; continue }
    $file
})

$utf8 = New-Object Text.UTF8Encoding $false
$found = @($files | Where-Object { $_ -notmatch $madeUp -and [IO.File]::ReadAllText((Join-Path $root $_), $utf8) -cmatch $secretText })
if ($found.Count -gt 0) { Stop-Bundle ("Stopped: these files look like they hold a key or token. Nothing was copied.`n  " + ($found -join "`n  ")) }

foreach ($dir in $parent, $out) {
    if ((Test-Path -LiteralPath $dir) -and ((Get-Item -LiteralPath $dir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { Stop-Bundle "$dir is a link; remove it first." }
}
if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
foreach ($file in $files) {
    $from = Join-Path $root $file
    $to = Join-Path $out $file
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $to))
    if ($file -like '*.sh') { [IO.File]::WriteAllText($to, [IO.File]::ReadAllText($from, $utf8).Replace("`r", ''), $utf8) }   # bash can't read CRLF
    else { Copy-Item -LiteralPath $from -Destination $to }
}

foreach ($needed in 'setup-linux.sh', 'run-linux.sh', 'docs/LINUX.md', 'linux/app/packages.lock.json') {
    if (-not (Test-Path -LiteralPath (Join-Path $out $needed))) { Stop-Bundle "The bundle is incomplete: $needed is missing." }
}
foreach ($file in $leftOut) { Write-Host "Left out, because of its name: $file" -ForegroundColor Yellow }
$size = (Get-ChildItem -LiteralPath $out -Recurse -File -Force | Measure-Object Length -Sum).Sum / 1MB
Write-Host ('Made {0}: {1} files, {2:N1} MB.' -f $out, $files.Count, $size) -ForegroundColor Green
Write-Host 'Copy that folder to the flash drive. On the Steam Machine: copy it to your home folder, then bash setup-linux.sh (docs\LINUX.md).'
