# Windows 7 PowerShell 2.0 acceptance. Run from a local copy of the prepared fixture.
param([switch]$Extra)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$utf8 = New-Object System.Text.UTF8Encoding($false)

function Test-ManagedProfile([string]$folder, [string]$seedName, [array]$steps) {
    $stage = Join-Path $root $folder
    $profile = Get-Content (Join-Path $stage 'win7-profile.name') | Select-Object -First 1
    if ($profile -notmatch '^d-w7-[0-9a-f]{16}$') { throw 'Unexpected Win7 fixture profile name' }
    $userData = Join-Path $env:LOCALAPPDATA "MiaoWu/profiles/$profile"
    if (Test-Path $userData) { throw 'Fixture profile already exists' }
    New-Item -ItemType Directory -Path (Split-Path -Parent $userData) -Force | Out-Null
    Copy-Item (Join-Path $stage "check-data/profiles/$seedName") $userData -Recurse
    $controls = Join-Path $userData 'controls'
    $control = Join-Path $controls 'personal.page-test'
    $evidence = Join-Path $controls 'personal.page-match'
    $sha = Get-Content (Join-Path $stage 'win7-profile.sha256') | Select-Object -First 1
    $log = Join-Path $root "$folder-native.txt"
    $errors = Join-Path $root "$folder-errors.txt"
    $oldPath = $env:PATH
    $oldPlatform = $env:QT_QPA_PLATFORM
    $env:PATH = "$stage;$env:SystemRoot\System32;$env:SystemRoot"
    $env:QT_QPA_PLATFORM = 'windows'
    $process = $null
    try {
        $surface = Start-Process (Join-Path $stage 'mw_desktop.exe') -ArgumentList '--check-surface' -WorkingDirectory $stage -RedirectStandardOutput (Join-Path $root "$folder-surface.txt") -Wait -PassThru
        if ($surface.ExitCode -ne 0) { throw "$folder native surface smoke exit $($surface.ExitCode)" }
        $process = Start-Process (Join-Path $stage 'MiaoWu.exe') -ArgumentList '--profile', $profile, $sha -WorkingDirectory $stage -RedirectStandardOutput $log -RedirectStandardError $errors -PassThru
        $null = $process.Handle
        foreach ($step in $steps) {
            if ($step[0]) {
                $published = $false
                for ($attempt=0; $attempt -lt 50 -and !$published; $attempt++) {
                    try {
                        [IO.File]::WriteAllText($control, $step[0], $utf8)
                        $published = $true
                    } catch [IO.IOException] {
                        Start-Sleep -Milliseconds 25
                    }
                }
                if (!$published) { throw "Cannot publish $folder test command" }
            }
            $watch = [Diagnostics.Stopwatch]::StartNew()
            while (!(Test-Path $evidence) -or [IO.File]::ReadAllText($evidence, $utf8) -ne $step[1]) {
                if ($watch.ElapsedMilliseconds -ge 25000 -or $process.HasExited) {
                    throw "Missing $folder evidence for $($step[1])"
                }
                Start-Sleep -Milliseconds 20
            }
            "$folder observed $($step[1])"
        }
        Remove-Item -LiteralPath $control
        [IO.File]::WriteAllText((Join-Path $controls 'personal.command-close'), 'close', $utf8)
        if (!$process.WaitForExit(35000)) { throw "$folder did not exit" }
        "$folder exit=$($process.ExitCode)"
        if ($process.ExitCode -ne 0 -or !(Select-String -SimpleMatch 'stopped residual=0' $log)) {
            throw "$folder did not report a clean managed exit"
        }
        "$folder PASS"
    } finally {
        if ($process -and !$process.HasExited) {
            if (Test-Path $control) { Remove-Item -LiteralPath $control }
            [IO.File]::WriteAllText((Join-Path $controls 'personal.command-close'), 'close', $utf8)
            [void]$process.WaitForExit(35000)
        }
        $env:PATH = $oldPath
        $env:QT_QPA_PLATFORM = $oldPlatform
    }
}

function Test-Provider([string]$folder) {
    $stage = Join-Path $root $folder
    $sha = Get-Content (Join-Path $stage 'profile.sha256') | Select-Object -First 1
    $log = Join-Path $root "$folder-native.txt"
    $env:QT_QPA_PLATFORM = 'windows'
    $process = Start-Process (Join-Path $stage 'MiaoWu.exe') -ArgumentList '--check-profile','d-model',$sha -WorkingDirectory $stage -RedirectStandardOutput $log -RedirectStandardError (Join-Path $root "$folder-errors.txt") -PassThru
    $null = $process.Handle
    if (!$process.WaitForExit(40000) -or $process.ExitCode -ne 0 -or !(Select-String -SimpleMatch 'stopped residual=0' $log)) {
        throw "$folder managed smoke failed"
    }
    "$folder PASS"
}

Push-Location $root
try {
    $query = [string][char]0x84dd + [char]0x732b
    if ($Extra) {
        Test-ManagedProfile 'optional-viewer' 'c05-trial' @(
            @('open|viewer','open|viewer'),
            @("observe|viewer|document|$query","observe|viewer|document|$query")
        )
        foreach ($provider in @('chat','responses','messages')) {
            Test-Provider $provider
        }
        'WIN7 D03 D06 SMOKE PASS'
        exit 0
    }
    Test-ManagedProfile 'search' 'c05-trial' @(
        @('', 'open|search'),
        @("input|search|query|search|$query", "input|search|query|search|$query"),
        @('observe|search|matches|#1','observe|search|matches|#1'),
        @("input|search|query|next|$query", "input|search|query|next|$query"),
        @('observe|search|matches|#9','observe|search|matches|#9')
    )
    Test-ManagedProfile 'viewer' 'd04-viewer' @(
        @("observe|page|document|$query","observe|page|document|$query"),
        @('observe|page|document|1 / 1','observe|page|document|1 / 1')
    )
    'WIN7 D02 D04 PASS'
    exit 0
} catch {
    Write-Output $_.ToString()
    exit 1
} finally {
    Pop-Location
}
