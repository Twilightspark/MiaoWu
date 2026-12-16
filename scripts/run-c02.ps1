param([string]$ProfileDigests = "digests.txt", [switch]$Installed)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location -LiteralPath $root
$log = Join-Path $root 'C02-result.txt'
function Write-Report($line) { Add-Content -LiteralPath $log -Value $line -Encoding UTF8 }
Set-Content -LiteralPath $log -Value ([Environment]::OSVersion.VersionString) -Encoding UTF8
Write-Report ([Environment]::GetEnvironmentVariable('PROCESSOR_ARCHITECTURE'))
$env:LOCALAPPDATA = Join-Path $root 'profile-data'
$env:PATH = "$root;$env:SystemRoot\System32;$env:SystemRoot"
$env:QT_QPA_PLATFORM = 'windows'
$env:MW_TEST_BUS = Join-Path $root 'mw_system_bus.exe'
$env:MW_TEST_GUARD = Join-Path $root 'mw_process_guard.exe'
$digests = @{}
Get-Content -LiteralPath $ProfileDigests | ForEach-Object {
    $entry = $_ -split ' ',2
    $digests[$entry[0]] = $entry[1]
}
function Start-Profile($name,$label,$hash,$mode = '--check-profile') {
    $process = Start-Process -FilePath (Join-Path $root 'MiaoWu.exe') -ArgumentList @($mode,$name,$hash) `
        -RedirectStandardOutput "$label.out" -RedirectStandardError "$label.err" -PassThru
    $null = $process.Handle
    $process
}
function Confirm-Process($process,$label,$expected) {
    if (!$process.WaitForExit(60000)) { throw "$label timed out" }
    Write-Report "$label exit=$($process.ExitCode)"
    Get-Content -LiteralPath "$label.out","$label.err" | ForEach-Object { Write-Report $_ }
    if ($process.ExitCode -ne $expected) { throw "$label returned $($process.ExitCode)" }
}
try {
    $first = Start-Profile 'check-echo' 'echo' $digests['check-echo']
    $deadline = [DateTime]::Now.AddSeconds(20)
    do {
        Start-Sleep -Milliseconds 20
        $activated = Select-String -Path 'echo.out' -Pattern 'activated epoch 1' -Quiet
    } until ($activated -or $first.HasExited -or [DateTime]::Now -gt $deadline)
    if (!$activated -or $first.HasExited) {
        Get-Content -LiteralPath 'echo.out','echo.err' | ForEach-Object { Write-Report $_ }
        throw 'first profile failed to activate'
    }
    $duplicate = Start-Profile 'check-echo' 'duplicate' $digests['check-echo']
    Confirm-Process $duplicate 'duplicate' 3
    if (!(Select-String -Path 'duplicate.err' -Pattern 'Profile already running' -Quiet)) {
        throw 'duplicate failure did not come from runtime lock'
    }
    Confirm-Process $first 'echo' 0
    Confirm-Process (Start-Profile 'check-desktop' 'desktop' $digests['check-desktop']) 'desktop' 0
    foreach ($label in @('echo','desktop')) {
        foreach ($marker in @('activated epoch 2','stopped residual=0')) {
            if (!(Select-String -Path "$label.out" -Pattern $marker -Quiet)) { throw "$label missing $marker" }
        }
    }
    foreach ($name in @('bad-config','missing-package')) {
        Confirm-Process (Start-Profile $name $name $digests[$name]) $name 3
    }
    Confirm-Process (Start-Profile 'check-echo' 'wrong-hash' ('0'*64)) 'wrong-hash' 3
    Confirm-Process (Start-Profile 'check-echo' 'mode' $digests['check-echo'] '--profile') 'mode' 3
    function Start-Skill($label) {
        $process = Start-Process -FilePath (Join-Path $root 'test_skill.exe') -ArgumentList @('-o',"$label.txt,txt") `
            -RedirectStandardOutput "$label.out" -RedirectStandardError "$label.err" -PassThru
        $null = $process.Handle
        $process
    }
    foreach ($i in 1..5) {
        $label = "skill-sequential-$i"
        Confirm-Process (Start-Skill $label) $label 0
        Get-Content "$label.txt" | ForEach-Object { Write-Report $_ }
    }
    $parallel = @()
    foreach ($i in 1..5) { $parallel += (Start-Skill "skill-parallel-$i") }
    foreach ($i in 1..5) {
        $label = "skill-parallel-$i"
        Confirm-Process $parallel[$i-1] $label 0
        Get-Content "$label.txt" | ForEach-Object { Write-Report $_ }
    }
    if ($Installed) {
        $normal = Start-Profile 'c02-installed' 'installed' $digests['c02-installed'] '--profile'
        $deadline = [DateTime]::Now.AddSeconds(20)
        $window = $null
        do {
            $window = Get-Process mw_desktop -ErrorAction SilentlyContinue | Where-Object {
                $_.Path -eq (Join-Path $root 'mw_desktop.exe') -and $_.MainWindowHandle
            }
            if ($window -and (Select-String 'activated epoch 1' -Path 'installed.out' -Quiet)) { break }
            Start-Sleep -Milliseconds 50
        } until ($normal.HasExited -or [DateTime]::Now -gt $deadline)
        if ($window) { $null = $window.CloseMainWindow() }
        Confirm-Process $normal 'installed' 0
        if (!(Select-String -Path 'installed.out' -Pattern 'stopped residual=0' -Quiet)) {
            throw 'installed profile did not stop cleanly'
        }
    }
    Write-Report 'C02 PASS'
    exit 0
} catch {
    Write-Report $_.ToString()
    Write-Report $_.InvocationInfo.PositionMessage
    exit 1
}
