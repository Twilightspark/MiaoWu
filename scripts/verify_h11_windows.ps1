param([string]$Payload)
$ErrorActionPreference = 'Stop'
$Payload = (Resolve-Path -LiteralPath $Payload).Path
$tools = Join-Path $Payload 'h12_portable_win.ps1'
$runtime = Join-Path $Payload 'runtime'
$matrix = Join-Path $Payload 'compatibility.json'
$directory = Join-Path $Payload 'preflight'
[void][IO.Directory]::CreateDirectory($directory)
function Get-Digest([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    $hash = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-','').ToLowerInvariant() }
    finally { $stream.Dispose(); $hash.Clear() }
}
$os = if (Get-Command Get-WmiObject -ErrorAction SilentlyContinue) { Get-WmiObject Win32_OperatingSystem } else { Get-CimInstance Win32_OperatingSystem }
$row = if ($os.Version -eq '6.1.7601') { 'win7-baseline' } else { 'baseline' }
$pin = Get-Content -LiteralPath (Join-Path $Payload 'matrix.sha256')
$options = @{Root=$directory;Candidate=$runtime;CatalogSha256=(Get-Digest (Join-Path $runtime 'candidate.json'));Profile='headless'
    PlatformVersion=$os.Version;Matrix=$matrix;MatrixSha256=$pin;Row=$row;Grant=@('local-resource-read')}
$transcript = Join-Path $Payload 'H11-checks.txt'
function Reject([string]$Name,[hashtable]$Data) {
    $failed = $false
    try { & $tools -Action stage @Data | Out-Null } catch { $failed = $true; "$Name denied" | Add-Content -LiteralPath $transcript }
    if (!$failed) { throw "$Name accepted" }
}
"windows_version=$($os.Version) platform=$($os.OSArchitecture) service_pack=$($os.ServicePackMajorVersion)" | Set-Content -LiteralPath $transcript -Encoding utf8
& $tools -Action stage @options | Add-Content -LiteralPath $transcript
$test = $options.Clone(); $test.PlatformVersion='9.9.9999'; Reject 'wrong_version' $test
$test = $options.Clone(); $test.Grant=@(); Reject 'missing_grant' $test
$test = $options.Clone(); $test.MatrixSha256=('0'*64); Reject 'modified_matrix' $test
$dll = Join-Path $runtime 'Qt5Core.dll'
$away = Join-Path $runtime 'Qt5Core.dll.test-missing'
if (Test-Path -LiteralPath $away) { throw 'Missing library fixture already exists' }
[IO.File]::Move($dll,$away)
try { Reject 'missing_runtime' $options } finally { [IO.File]::Move($away,$dll) }
if (Test-Path -LiteralPath (Join-Path $directory 'active.json')) { throw 'Preflight changed the active state' }
foreach($attempt in 1..3) {
    $watch=[Diagnostics.Stopwatch]::StartNew()
    $boot = @(& (Join-Path $runtime 'check-headless.cmd'))
    if ($LASTEXITCODE -ne 0 -or !($boot -contains 'stopped residual=0')) { throw "Cold attempt $attempt failed" }
    $watch.Stop()
    "cold=$attempt elapsed_ms=$($watch.ElapsedMilliseconds) residual=0" | Add-Content -LiteralPath $transcript
}
'preflight PASS' | Add-Content -LiteralPath $transcript
