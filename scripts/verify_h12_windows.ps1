param([string]$Payload)
$ErrorActionPreference = 'Stop'
$Payload = (Resolve-Path -LiteralPath $Payload).Path
$portable = Join-Path $Payload 'h12_portable_win.ps1'
$base = Join-Path $Payload 'runtime'
$update = Join-Path $Payload 'update'
$root = Join-Path $Payload 'maintenance'
$report = Join-Path $Payload 'H12-checks.txt'
$project = Join-Path $Payload 'user-project'
[void][IO.Directory]::CreateDirectory($root)
[void][IO.Directory]::CreateDirectory($project)
Add-Type -AssemblyName System.Web.Extensions
$serializer = New-Object System.Web.Script.Serialization.JavaScriptSerializer

function Fingerprint([string]$Path) {
    $hash = [Security.Cryptography.SHA256]::Create()
    $file = [IO.File]::OpenRead($Path)
    try { return [BitConverter]::ToString($hash.ComputeHash($file)).Replace('-','').ToLowerInvariant() }
    finally { $file.Dispose(); $hash.Clear() }
}

$userFile = Join-Path $project 'retained.txt'
[IO.File]::WriteAllText($userFile,'H12 retained fixture',[Text.Encoding]::UTF8)
$userPin = Fingerprint $userFile
$snapshot = Join-Path $Payload 'retained-before.txt'
[IO.File]::Copy($userFile,$snapshot)
$os = Get-WmiObject Win32_OperatingSystem
$prefix = if ($os.Version -eq '6.1.7601') { 'win7-' } else { '' }
$policy = @{Root=$root; PlatformVersion=$os.Version; Matrix=(Join-Path $Payload 'compatibility.json')
    MatrixSha256=(Get-Content -LiteralPath (Join-Path $Payload 'matrix.sha256')); Grant=@('local-resource-read')}
function Selection {
    return $serializer.DeserializeObject((& $portable -Action status -Root $root))
}
function Apply-Step([string]$Verb,[hashtable]$Parameters) {
    $plan = $serializer.DeserializeObject((& $portable -Action $Verb @Parameters))
    return $serializer.DeserializeObject((& $portable -Action $Verb @Parameters -Apply -Approve $plan['operationSha256']))
}
function Check-Launch {
    $log = @(& $portable -Action run @policy -Check)
    if ($LASTEXITCODE -ne 0 -or !($log -contains 'stopped residual=0')) { throw 'Native diagnostic failed' }
    $log | Add-Content -LiteralPath $report
}

$initial = $policy.Clone()
$initial.Candidate=$base
$initial.CatalogSha256=Fingerprint (Join-Path $base 'candidate.json')
$initial.Row=$prefix+'baseline'
$later = $policy.Clone()
$later.Candidate=$update
$later.CatalogSha256=Fingerprint (Join-Path $update 'candidate.json')
$later.Row=$prefix+'resident'
"Windows $($os.Version) SP$($os.ServicePackMajorVersion)" | Set-Content -LiteralPath $report
if ((Selection)['generation'] -ne 0) { throw 'Test installation is not clean' }
$declined = $false
try { & $portable -Action stage @initial -Apply -Approve ('0'*64) | Out-Null }
catch { if ($_.Exception.Message -notmatch 'approval') { throw }; $declined=$true }
if (!$declined -or (Selection)['generation'] -ne 0) { throw 'Invalid approval changed selection' }
$first = Apply-Step 'stage' $initial
if ($first['active']['catalog'] -ne $initial.CatalogSha256 -or $first['generation'] -ne 1) { throw 'Initial selection failed' }
Check-Launch
$second = Apply-Step 'stage' $later
if ($second['active']['catalog'] -ne $later.CatalogSha256 -or $second['previous']['catalog'] -ne $initial.CatalogSha256 -or
    $second['generation'] -ne 2) { throw 'Upgrade selection failed' }
$declined = $false
try { & $portable -Action run @policy -Check | Out-Null }
catch { if ($_.Exception.Message -notmatch 'resident status') { throw }; $declined=$true }
if (!$declined) { throw 'Resident composition accepted a one-shot diagnostic' }
$third = Apply-Step 'rollback' $policy
if ($third['active']['catalog'] -ne $initial.CatalogSha256 -or $third['generation'] -ne 3) { throw 'Rollback selection failed' }
Check-Launch
$fourth = Apply-Step 'remove' $policy
if ($fourth['active'] -or $fourth['generation'] -ne 4 -or (Fingerprint $userFile) -ne $userPin -or
    (Fingerprint $snapshot) -ne $userPin) { throw 'Removal or data preservation failed' }
$declined = $false
try { & $portable -Action run @policy -Check | Out-Null }
catch { if ($_.Exception.Message -notmatch 'No active release') { throw }; $declined=$true }
if (!$declined) { throw 'Removed composition still launches' }
'install, upgrade, rollback, removal, and retained data PASS' | Add-Content -LiteralPath $report
