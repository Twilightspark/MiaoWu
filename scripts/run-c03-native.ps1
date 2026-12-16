param([switch]$LocalModel)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location -LiteralPath $root
$launcher = Join-Path $root 'MiaoWu.exe'
$profile = if ($LocalModel) { 'c04-local' } else { 'c03-chat-check' }
$fingerprint = (Get-Content -LiteralPath (Join-Path $root 'profile.sha256') -TotalCount 1).Trim()
$userData = [Environment]::GetFolderPath('LocalApplicationData')
$journal = Join-Path $userData "MiaoWu\profiles\$profile\sessions\v1\personal\main.jsonl"
$env:QT_QPA_PLATFORM = 'windows'
$env:PATH = "$root;$env:SystemRoot\System32;$env:SystemRoot"
Add-Type -AssemblyName System.Windows.Forms
$shell = New-Object -ComObject WScript.Shell

function Read-Conversation {
    if (Test-Path -LiteralPath $journal) { Get-Content -LiteralPath $journal -Encoding UTF8 }
}

function Wait-ForCondition([scriptblock]$Condition,$Failure) {
    $deadline = [DateTime]::Now.AddSeconds($(if ($LocalModel) { 130 } else { 25 }))
    while ([DateTime]::Now -lt $deadline) {
        if (& $Condition) { return }
        Start-Sleep -Milliseconds 100
    }
    throw $Failure
}

function Start-ChatWindow($run) {
    $process = Start-Process -FilePath $launcher -ArgumentList @('--profile',$profile,$fingerprint) `
        -PassThru -RedirectStandardOutput "native-$run.out" -RedirectStandardError "native-$run.err"
    $null = $process.Handle
    $process
}

function Find-ChatWindow {
    Get-Process mw_desktop -ErrorAction SilentlyContinue | Where-Object {
        $_.Path -eq (Join-Path $root 'mw_desktop.exe') -and $_.MainWindowHandle
    } | Select-Object -First 1
}

function Close-ChatWindow($process,$window) {
    if (!$window.CloseMainWindow() -or !$process.WaitForExit(20000) -or $process.ExitCode -ne 0) {
        throw 'Chat window did not stop cleanly'
    }
}

$before = @(Read-Conversation).Count
$prompts = if ($LocalModel) { @(Get-Content -LiteralPath prompts.txt -Encoding UTF8) } else {
    @(([string][char]0x9A8C+[char]0x6536+'-0'), ([string][char]0x9A8C+[char]0x6536+'-1'))
}
$durations = @()
try {
    $first = Start-ChatWindow 1
    Wait-ForCondition { (Find-ChatWindow) -and (Select-String 'activated epoch' -Path native-1.out -Quiet) } 'Chat window missing'
    Start-Sleep -Seconds 3
    $window = Find-ChatWindow
    $copy = [Windows.Forms.Clipboard]::GetDataObject()
    try {
        foreach ($i in 0,1) {
            if (!$shell.AppActivate($window.Id)) { throw 'Cannot activate chat window' }
            $message = $prompts[$i]
            [Windows.Forms.Clipboard]::SetText($message)
            if ($i -eq 1) { $shell.SendKeys('+{TAB}') }
            $timer = [Diagnostics.Stopwatch]::StartNew()
            $shell.SendKeys('^a^v{TAB} ')
            $count = $before + 2 * ($i + 1)
            Wait-ForCondition { @(Read-Conversation).Count -eq $count } "Turn $i did not commit"
            $durations += $timer.ElapsedMilliseconds
        }
    } finally {
        if ($copy) { [Windows.Forms.Clipboard]::SetDataObject($copy,$true) }
    }
    $after = @(Read-Conversation)
    for ($i=0; $i -lt 2; $i++) {
        $message = $prompts[$i]
        $user = $after[$before+2*$i]
        $assistant = $after[$before+2*$i+1]
        if (!$user.Contains($message) -or (!$LocalModel -and !$assistant.Contains($message)) -or
            $user -notmatch '"kind":"user"' -or $assistant -notmatch '"kind":"assistant"') {
            throw "Unexpected native journal rows for turn $i"
        }
    }
    if ($LocalModel) {
        $fact = [string][char]0x5C0F+[char]0x6A58
        if (!$after[$before+3].Contains($fact)) { throw 'Second answer missed the supplied cat name' }
        $utf8 = New-Object System.Text.UTF8Encoding($false)
        [IO.File]::WriteAllLines((Join-Path $root 'C04-chat.jsonl'),[string[]]($after | Select-Object -Skip $before),$utf8)
        'C04 native roundtrip_ms=' + ($durations -join ',')
    }
    Close-ChatWindow $first $window
    $second = Start-ChatWindow 2
    Wait-ForCondition { (Find-ChatWindow) -and (Select-String 'activated epoch' -Path native-2.out -Quiet) } 'Chat reopen failed'
    Start-Sleep -Seconds 2
    if ((@(Read-Conversation) -join "`n") -ne ($after -join "`n")) { throw 'Reopen changed journal' }
    Close-ChatWindow $second (Find-ChatWindow)
    Get-Content native-1.out,native-2.out
    $after | Select-Object -Skip $before
    if ($LocalModel) { 'C04 native PASS' } else { 'C03 native PASS' }
} finally {
    $window = Find-ChatWindow
    if ($window) { $null = $window.CloseMainWindow() }
}
