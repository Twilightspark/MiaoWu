# PowerShell 2.0-compatible smoke for the three P01 packages assembled on the host.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$env:QT_QPA_PLATFORM = 'windows'
[Environment]::SetEnvironmentVariable('MW_MODEL_SECRET_P01_FIXTURE', $null, 'Process')

function Get-Sha256([string]$path) {
    $algorithm = [Security.Cryptography.SHA256]::Create()
    $inputStream = [IO.File]::OpenRead($path)
    try {
        return [BitConverter]::ToString($algorithm.ComputeHash($inputStream)).Replace('-', '').ToLowerInvariant()
    } finally {
        $inputStream.Dispose()
        $algorithm.Clear()
    }
}

try {
    Get-WmiObject Win32_OperatingSystem | Select-Object Caption, Version, ServicePackMajorVersion |
        Format-List | Out-String
    $files = @(Get-Content (Join-Path $root 'package.sha256'))
    if (!$files.Count) { throw 'Missing package digests' }
    foreach ($line in $files) {
        if ($line -notmatch '^([a-f0-9]{64})  ((deepseek|opencode\.go|xiaomi\.mimo)/[a-zA-Z0-9_./+-]+)$') {
            throw 'Invalid digest entry'
        }
        $expected = $Matches[1]
        $relative = $Matches[2]
        if ($relative -match '(^|/)\.\.(/|$)' -or (Get-Sha256 (Join-Path $root $relative)) -ne $expected) {
            throw "Invalid package file: $relative"
        }
    }
    "Digest verification PASS ($($files.Count) files)"
    foreach ($provider in @('deepseek', 'opencode.go', 'xiaomi.mimo')) {
        $folder = Join-Path $root $provider
        $profile = Get-Content (Join-Path $folder 'profile.sha256')
        $output = Join-Path $root "$provider.stdout.txt"
        $errors = Join-Path $root "$provider.stderr.txt"
        $process = Start-Process (Join-Path $folder 'MiaoWu.exe') -WorkingDirectory $folder -PassThru `
            -RedirectStandardOutput $output -RedirectStandardError $errors `
            -ArgumentList '--check-profile', 'd-model', $profile
        $null = $process.Handle
        if (!$process.WaitForExit(45000)) {
            $process.Kill()
            throw "$provider timed out"
        }
        if ($process.ExitCode -ne 0 -or !(Select-String -SimpleMatch 'stopped residual=0' $output)) {
            throw "$provider failed with exit code $($process.ExitCode)"
        }
        "$provider PASS exit=$($process.ExitCode) residual=0"
    }
    'P01 PASS'
    exit 0
} catch {
    Write-Output $_.ToString()
    exit 1
}
