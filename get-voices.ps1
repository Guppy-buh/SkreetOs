# Downloads SkreetOs's own voices (the Kokoro speech model, Apache-2.0) to %LOCALAPPDATA%\SkreetOs\voices, once.
# build.ps1 runs this. The voices then work offline (src\NeuralVoices.cs). The download is about 330 MB and is checked
# against a fixed SHA-256 before it is unpacked.
param([string]$Archive)   # an already downloaded copy of the archive, to skip the download

$ErrorActionPreference = 'Stop'
$name = 'kokoro-multi-lang-v1_0'
$url = "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/$name.tar.bz2"
$sha256 = '60703707BC05CCD48D60E1EB723F38B07D6E474795A0B6A588D7220400E0F7A4'
$voices = Join-Path $env:LOCALAPPDATA 'SkreetOs\voices'
$target = Join-Path $voices $name
if (Test-Path -LiteralPath $target) { exit 0 }   # only ever moved into place complete

$work = Join-Path $voices ('.download-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $work | Out-Null
try {
    if (-not $Archive) {
        Write-Host 'Downloading the SkreetOs voices (about 330 MB, only once)...'
        $Archive = Join-Path $work 'voices.tar.bz2'
        & "$env:SystemRoot\System32\curl.exe" --fail --location --silent --show-error --retry 2 --connect-timeout 20 -o $Archive $url
        if ($LASTEXITCODE -ne 0) { throw "the download failed (curl exit code $LASTEXITCODE)" }
    }
    if ((Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash -ne $sha256) { throw "the download doesn't match its expected SHA-256" }
    # Only what the American English voices need.
    $files = 'model.onnx', 'voices.bin', 'tokens.txt', 'lexicon-us-en.txt', 'espeak-ng-data', 'LICENSE' | ForEach-Object { "$name/$_" }
    & "$env:SystemRoot\System32\tar.exe" -xf $Archive -C $work $files
    if ($LASTEXITCODE -ne 0) { throw "unpacking failed (tar exit code $LASTEXITCODE)" }
    Move-Item -LiteralPath (Join-Path $work $name) -Destination $target
    Write-Host "Voices installed in $target."
} catch {
    Write-Host "The SkreetOs voices were not installed: $($_.Exception.Message). Messages can't be read aloud without them; build again to retry." -ForegroundColor Yellow
    exit 1
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
