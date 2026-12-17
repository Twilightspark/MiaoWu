# Synthetic state only. The wrapper copies this fixture to a fresh guest directory.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$env:PATH = "$root;$env:SystemRoot\System32;$env:SystemRoot"
$utf8 = New-Object System.Text.UTF8Encoding($false)
Add-Type -AssemblyName System.Web.Extensions
$json = New-Object System.Web.Script.Serialization.JavaScriptSerializer

function Invoke-Receipt([string]$binary, [array]$arguments) {
    $output = & (Join-Path $root $binary) @arguments
    if ($LASTEXITCODE -ne 0) { throw "$binary failed ($LASTEXITCODE)" }
    return $json.DeserializeObject(($output -join ""))
}

function Invoke-NoOutput([string]$binary, [array]$arguments) {
    & (Join-Path $root $binary) @arguments
    if ($LASTEXITCODE -ne 0) { throw "$binary failed ($LASTEXITCODE)" }
}

function Invoke-Rejected([string]$binary, [array]$arguments) {
    $command = Get-Command (Join-Path $root $binary)
    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = $command.Definition
    $startInfo.Arguments = '"' + ($arguments -join '" "') + '"'
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardError = $true
    $process = [System.Diagnostics.Process]::Start($startInfo)
    $failure = $process.StandardError.ReadToEnd()
    $process.WaitForExit()
    if ($process.ExitCode -ne 3) { throw "$binary did not reject input ($($process.ExitCode)) $failure" }
    $process.Dispose()
}

try {
    $state = Join-Path $root 'state'
    $a = Join-Path $root 'a\same'
    $b = Join-Path $root 'b\same'
    New-Item -ItemType Directory $state, $a, $b -Force | Out-Null
    $aReceipt = Invoke-Receipt 'mw_project.exe' @('register',$state,$a)
    $bReceipt = Invoke-Receipt 'mw_project.exe' @('register',$state,$b)
    if ($aReceipt['id'] -eq $bReceipt['id']) { throw 'Same-name projects merged' }
    $id = $aReceipt['id']
    $moved = Join-Path $root 'a\moved'
    Move-Item -LiteralPath $a -Destination $moved
    $receipt = Invoke-Receipt 'mw_project.exe' @('rebind',$state,$id,$a,$moved)
    if ($receipt['id'] -ne $id) { throw 'Project ID changed during rebind' }
    $store = Join-Path $root 'storage'
    $sourceDir = Join-Path $store "v1\$id"
    $personal = Join-Path $store "v1\personal"
    New-Item -ItemType Directory $sourceDir, $personal -Force | Out-Null
    $journal = Join-Path $sourceDir 'main.jsonl'
    $records = @()
    for ($seq=1; $seq -le 4; ++$seq) {
        $kind = if ($seq % 2) { 'user' } else { 'assistant' }
        $turn = [Math]::Ceiling($seq / 2)
        $records += $json.Serialize(@{sessionId='main'; turnId="t$turn"; operationId="op$seq";
            seq=[string]$seq; kind=$kind; text="synthetic $seq"})
    }
    [IO.File]::WriteAllText($journal,($records -join "`n") + "`n",$utf8)
    [IO.File]::WriteAllText((Join-Path $personal 'main.jsonl'),$records[0] + "`n",$utf8)
    $before = [IO.File]::ReadAllText($journal,$utf8)
    $branch = Invoke-Receipt 'mw_session_maintenance.exe' @('fork',$store,$id,'main','branch','2')
    $index = Invoke-Receipt 'mw_session_maintenance.exe' @('list',$store,$id)
    if ($branch['through'] -ne '2' -or $index['sessions'].Length -ne 2 -or
        [IO.File]::ReadAllText($journal,$utf8) -ne $before) { throw 'Branch proof failed' }
    'E01 PASS'

    $summary = Join-Path $root 'summary.txt'
    [IO.File]::WriteAllText($summary,'checkpoint 1',$utf8)
    $plan = Invoke-Receipt 'mw_session_maintenance.exe' @('plan-checkpoint',$store,$id,'main','2')
    $first = Invoke-Receipt 'mw_session_maintenance.exe' @('checkpoint',$store,$id,'main','2','new',$plan['prefixSha256'],$summary)
    [IO.File]::WriteAllText($summary,'checkpoint 2',$utf8)
    $plan = Invoke-Receipt 'mw_session_maintenance.exe' @('plan-checkpoint',$store,$id,'main','4')
    $second = Invoke-Receipt 'mw_session_maintenance.exe' @('checkpoint',$store,$id,'main','4',$first['version'],$plan['prefixSha256'],$summary)
    $read = Invoke-Receipt 'mw_session_maintenance.exe' @('read-checkpoint',$store,$id,'main')
    if ($read['version'] -ne $second['version'] -or $read['summary'] -ne 'checkpoint 2') { throw 'Checkpoint did not survive restart' }
    'E02 checkpoint PASS'

    $long = Join-Path $sourceDir 'longchat.jsonl'
    $records = @()
    $newline = [string][char]10
    for ($seq=1; $seq -le 72; ++$seq) {
        $kind = if ($seq % 2) { 'user' } else { 'assistant' }
        $turn = [Math]::Ceiling($seq / 2)
        $records += $json.Serialize(@{sessionId='longchat'; turnId="long$turn"; operationId="longop$seq";
            seq=[string]$seq; kind=$kind; text="synthetic long $seq"})
    }
    [IO.File]::WriteAllText($long,($records[0..24] -join $newline)+$newline,$utf8)
    $first = Invoke-Receipt 'mw_session_maintenance.exe' @('compact-context',$store,$id,'longchat','25')
    [IO.File]::WriteAllText($long,($records -join $newline)+$newline,$utf8)
    Invoke-Rejected 'mw_session_maintenance.exe' @('compact-context',$store,$id,'longchat','25')
    $second = Invoke-Receipt 'mw_session_maintenance.exe' @('compact-context',$store,$id,'longchat','72')
    if ($first['through'] -ne '12' -or $second['through'] -ne '60' -or
        $first['version'] -eq $second['version']) { throw 'Automatic checkpoint did not advance' }
    'E02 automatic checkpoint PASS'

    $note = Join-Path $root 'note.txt'
    [IO.File]::WriteAllText($note,'fixture_source',$utf8)
    $put = Invoke-Receipt 'mw_knowledge.exe' @('put',$state,$id,'note','new',$note)
    $catalog = Join-Path $state ($id + '.knowledge.json')
    $original = [IO.File]::ReadAllText($catalog,$utf8)
    $edited = $original.Replace('fixture_source','edited_source')
    if ($edited -eq $original) { throw 'Knowledge damage fixture was not applied' }
    [IO.File]::WriteAllText($catalog,$edited,$utf8)
    Invoke-Rejected 'mw_knowledge.exe' @('get',$state,$id,'note',$put['revision'])
    Invoke-Rejected 'mw_knowledge.exe' @('find',$state,$id,'edited_source')
    [IO.File]::WriteAllText($catalog,$original,$utf8)
    $empty = Invoke-Receipt 'mw_knowledge.exe' @('find',$state,$bReceipt['id'],'fixture_source')
    if ($empty['matches'].Length) { throw 'Knowledge crossed project scope' }
    $null = Invoke-Receipt 'mw_knowledge.exe' @('revoke',$state,$id,'note',$put['revision'])
    $empty = Invoke-Receipt 'mw_knowledge.exe' @('find',$state,$id,'fixture_source')
    if ($empty['matches'].Length) { throw 'Revoked source reappeared' }
    'E03 catalog PASS'

    $userMemory = Invoke-Receipt 'mw_memory.exe' @('put',$state,'personal','example','new',$note)
    $projectMemory = Invoke-Receipt 'mw_memory.exe' @('put',$state,$id,'example','new',$note)
    Invoke-Rejected 'mw_memory.exe' @('get',$state,$id,'example',$userMemory['revision'])
    'E03 memory PASS'

    foreach ($pair in @(@('user','personal'),@('project',$id))) {
        $bundle = Join-Path $root ($pair[0]+'.json')
        $restore = Join-Path $root ($pair[0]+'-restored')
        Invoke-NoOutput 'mw_session_backup.exe' @('export',$pair[0],$pair[1],$store,$bundle,$state)
        $damaged = Join-Path $root ($pair[0]+'-missing.json')
        $manifest = $json.DeserializeObject([IO.File]::ReadAllText($bundle,$utf8))
        if (!$manifest['files'].ContainsKey('main.jsonl')) { throw 'Missing-file fixture was not applied' }
        $null = $manifest['files'].Remove('main.jsonl')
        [IO.File]::WriteAllText($damaged,$json.Serialize($manifest),$utf8)
        Invoke-Rejected 'mw_session_backup.exe' @('restore',$pair[0],$pair[1],$damaged,$restore)
        if (Test-Path -LiteralPath $restore) { throw 'Incomplete restore published a directory' }
        Invoke-NoOutput 'mw_session_backup.exe' @('restore',$pair[0],$pair[1],$bundle,$restore)
        $profileRoot = Join-Path $root ($pair[0]+'-profile')
        Invoke-NoOutput 'mw_session_backup.exe' @('restore-profile',$pair[0],$pair[1],$bundle,$profileRoot)
        Invoke-Rejected 'mw_session_backup.exe' @('restore-profile',$pair[0],$pair[1],$bundle,$profileRoot)
        if (!(Test-Path (Join-Path $profileRoot 'sessions\restore-receipt.json')) -or
            !(Test-Path (Join-Path $profileRoot 'state'))) { throw 'Profile not ready' }
        $only = @(Get-ChildItem (Join-Path $restore 'v1') | Where-Object { $_.PSIsContainer })
        if ($only.Length -ne 1 -or $only[0].Name -ne $pair[1]) { throw 'Backup crossed scope' }
        $revision = if ($pair[0] -eq 'project') { $projectMemory['revision'] } else { $userMemory['revision'] }
        $memory = Invoke-Receipt 'mw_memory.exe' @('get',(Join-Path $restore 'state'),$pair[1],'example',$revision)
        if ($memory['content'] -ne 'fixture_source') { throw 'Restored memory does not match' }
        if ($pair[0] -eq 'project') {
            $recoveredRegistry = Join-Path $root 'recovered-registry'
            New-Item -ItemType Directory $recoveredRegistry | Out-Null
            $bound = Invoke-Receipt 'mw_project.exe' @('bind-restored',$recoveredRegistry,$restore,$moved)
            if ($bound['id'] -ne $id) { throw 'Restored project ID changed' }
        }
    }
    'E04 scoped backup PASS'
    $stream = New-Object IO.StreamWriter($long,$true,$utf8)
    try {
        for ($seq=73; $seq -le 20000; ++$seq) {
            $kind = if ($seq % 2) { 'user' } else { 'assistant' }
            $turn = [Math]::Ceiling($seq / 2)
            $stream.Write($json.Serialize(@{sessionId='longchat'; turnId="long$turn"; operationId="longop$seq";
                seq=[string]$seq; kind=$kind; text='interrupt test'})+$newline)
        }
    } finally { $stream.Close() }
    $saved = [IO.File]::ReadAllText($long,$utf8)
    $writer = Start-Process -FilePath (Join-Path $root 'mw_session_maintenance.exe') -WindowStyle Hidden -PassThru -ArgumentList @('compact-context',('"' + $store + '"'),$id,'longchat','20000')
    try {
        Start-Sleep -Milliseconds 200
        Invoke-Rejected 'mw_session_maintenance.exe' @('list',$store,$id)
        if ($writer.HasExited) { throw 'Missed the compaction window' }
    } finally {
        if (!$writer.HasExited) { $writer.Kill() }
        $writer.WaitForExit()
    }
    $prior = Invoke-Receipt 'mw_session_maintenance.exe' @('read-checkpoint',$store,$id,'longchat')
    if ($prior['version'] -ne $second['version'] -or [IO.File]::ReadAllText($long,$utf8) -ne $saved) { throw 'Interrupted state changed' }
    $retry = Invoke-Receipt 'mw_session_maintenance.exe' @('compact-context',$store,$id,'longchat','20000')
    if ($retry['through'] -ne '19988') { throw 'Compaction did not recover' }
    'E02 interruption PASS'
    exit 0
} catch {
    Write-Output $_.ToString()
    exit 1
}
