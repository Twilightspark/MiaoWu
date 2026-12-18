param([string]$Payload, [string]$Evidence)
$ErrorActionPreference = 'Stop'
$Payload = (Resolve-Path -LiteralPath $Payload).Path
$Evidence = (Resolve-Path -LiteralPath $Evidence).Path
$project = 'p-23b7284e721a43fab514d1fb359587ad'
$state = Join-Path $Payload ('check-data\profiles\mw-work-' + $project.Substring(2))
$controls = Join-Path $state ("controls\$project")
$journal = Join-Path $state ("sessions\v1\$project\main.jsonl")
$ledger = Join-Path $state ("tasks\v1\$project\task-journal.jsonl")
$goal = 'F20-local-task: list two ways to organize synthetic notes.'
$utf8 = New-Object Text.UTF8Encoding($false)
$report = Join-Path $Evidence 'F20-checks.txt'
$env:QT_QPA_PLATFORM = 'windows'
if (Test-Path -LiteralPath $state) { throw 'The QA package must be a fresh extraction' }
[void][IO.Directory]::CreateDirectory((Split-Path -Parent $controls))

function Get-Digest([string]$Path) {
    $inputFile = [IO.File]::OpenRead($Path)
    $hash = [Security.Cryptography.SHA256]::Create()
    try { ([BitConverter]::ToString($hash.ComputeHash($inputFile))).Replace('-','').ToLowerInvariant() }
    finally { $inputFile.Close(); $hash.Clear() }
}

function Test-Desktop([string]$Mode, [string]$Run, [string[]]$Commands) {
    $name = "f20-$Mode-task-win7-$Run"
    $base = Join-Path $Payload "profile-f20-$Mode-check.json"
    $descriptor = Join-Path $Payload "profile-$name.json"
    $content = [IO.File]::ReadAllText($base, $utf8)
    $content = $content.Replace('"mode": "check"', '"mode": "interactive-check"')
    $content = $content.Replace('"auto-page": {', '"check-dir": {"type":"data-directory","value":"controls"},"auto-page": {')
    [IO.File]::WriteAllText($descriptor, $content, $utf8)
    $pin = Get-Digest $descriptor
    $ready = "$controls.ready"
    $request = "$controls.page-test"
    $reply = "$controls.page-match"
    $close = "$controls.command-close"
    foreach($marker in @($ready, $request, $reply, $close)) { [IO.File]::Delete($marker) }
    $stdout = Join-Path $Evidence "F20-$Run-$Mode-stdout.txt"
    $stderr = Join-Path $Evidence "F20-$Run-$Mode-stderr.txt"
    $process = Start-Process (Join-Path $Payload 'MiaoWu.exe') -WorkingDirectory $Payload `
        -ArgumentList @('--check-profile', $name, $pin) -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
    [void]$process.Handle
    try {
        $deadline = (Get-Date).AddSeconds(55)
        while (!(Test-Path -LiteralPath $ready) -and !$process.HasExited -and (Get-Date) -lt $deadline) {
            Start-Sleep -Milliseconds 150
        }
        if (!(Test-Path -LiteralPath $ready)) { throw "Native chat did not open in $Mode" }
        foreach($command in $Commands) {
            [IO.File]::Delete($request)
            [IO.File]::Delete($reply)
            [IO.File]::WriteAllText("$request.pending", $command, $utf8)
            [IO.File]::Move("$request.pending", $request)
            $seen = $false
            $deadline = (Get-Date).AddSeconds(40)
            while (!$process.HasExited -and (Get-Date) -lt $deadline) {
                if ((Test-Path -LiteralPath $reply) -and [IO.File]::ReadAllText($reply, $utf8) -ceq $command) {
                    $seen = $true
                    break
                }
                Start-Sleep -Milliseconds 150
            }
            if (!$seen) { throw "Qt action did not finish: $command" }
            "PASS $Run $Mode $command" | Add-Content -LiteralPath $report -Encoding UTF8
        }
    } finally {
        [IO.File]::Delete($request)
        if (!$process.HasExited) {
            [IO.File]::WriteAllText($close, 'close', $utf8)
            if (!$process.WaitForExit(20000)) { $process.Kill(); $process.WaitForExit() }
        }
    }
    if ($process.ExitCode -ne 0 -or !((Get-Content -LiteralPath $stdout) -contains 'stopped residual=0')) {
        throw "Unclean shutdown in $Mode"
    }
    "PASS $Run $Mode exit=0 residual=0" | Add-Content -LiteralPath $report -Encoding UTF8
}

Test-Desktop 'chat' '01' @("input|page|message|send|$goal", 'observe|page|status|已保存')
$first = @(Get-Content -LiteralPath $journal -Encoding UTF8)
if ($first.Count -ne 2 -or $first[0] -notlike "*$goal*" -or $first[1] -notlike '*"kind":"assistant"*') {
    throw 'Original chat turn was not persisted'
}
Test-Desktop 'joint' '02' @("observe|page|history|$goal", 'input|page|message|taskOpen|',
    'observe|page|taskStatus|F20-local-task', 'observe|page|taskList|暂无任务',
    'input|page|message|taskStart|', 'observe|page|taskStatus|任务已受理',
    'observe|page|taskDetail|已完成', 'observe|page|taskDetail|已确认 2/2')
$accepted = @(Get-Content -LiteralPath $journal -Encoding UTF8)
if ($accepted.Count -ne 4 -or $accepted[0] -cne $first[0] -or $accepted[1] -cne $first[1] -or
    $accepted[2] -notlike "*$goal*" -or $accepted[3] -notlike '*已受理任务 task*') { throw 'Unexpected task receipt' }
$chatPin = Get-Digest $journal
$taskPin = Get-Digest $ledger
Test-Desktop 'joint-solo' '03' @('input|page|message|taskOpen|', 'observe|page|taskDetail|已完成',
    'input|page|message|taskStart|', 'observe|page|taskDetail|已确认 2/2')
if ((Get-Digest $journal) -ne $chatPin -or (Get-Digest $ledger) -ne $taskPin) { throw 'Duplicate task changed the logs' }
Test-Desktop 'chat' '04' @("observe|page|history|$goal")
if ((Get-Digest $journal) -ne $chatPin -or (Get-Digest $ledger) -ne $taskPin) { throw 'Rollback changed the logs' }
@("journal_sha256=$chatPin", "task_journal_sha256=$taskPin", 'offline tasks PASS') | Add-Content -LiteralPath $report -Encoding UTF8
