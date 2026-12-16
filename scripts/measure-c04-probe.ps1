param([Parameter(Mandatory=$true)][string]$Directory,
      [Parameter(Mandatory=$true)][string]$Weights,
      [Parameter(Mandatory=$true)][string]$LogBase)
$ErrorActionPreference = 'Stop'
$Directory = (Resolve-Path -LiteralPath $Directory).Path
$Weights = (Resolve-Path -LiteralPath $Weights).Path
$env:Path = "$Directory;$env:Path"
$proc = Start-Process -FilePath (Join-Path $Directory 'mw_model_local.exe') `
    -ArgumentList @('--probe',('"' + $Weights + '"')) -PassThru `
    -RedirectStandardOutput "$LogBase.out" -RedirectStandardError "$LogBase.err"
$null = $proc.Handle
$peak = 0L
while (!$proc.HasExited) {
    $proc.Refresh()
    if ($proc.PeakWorkingSet64 -gt $peak) { $peak = $proc.PeakWorkingSet64 }
    Start-Sleep -Milliseconds 100
}
"peak_working_set_bytes=$peak exit=$($proc.ExitCode)" | Set-Content -LiteralPath "$LogBase.txt"
exit $proc.ExitCode
