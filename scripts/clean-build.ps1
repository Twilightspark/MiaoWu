[CmdletBinding(SupportsShouldProcess)]
param([switch]$Apply)
$ErrorActionPreference = 'Stop'
$root = Join-Path (Split-Path -Parent $PSScriptRoot) 'build'
function Assert-RegularPath([System.IO.FileSystemInfo]$Item) {
    if ($Item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Refusing linked build path $($Item.FullName)"
    }
}
Assert-RegularPath (Get-Item -LiteralPath $root)
$windows = Join-Path $root 'windows'
$candidates = @(Get-ChildItem -LiteralPath $root -Directory | Where-Object {
    $_.Name -match '^c\d+-win7-(r\d+-)?check$'
})
if (Test-Path -LiteralPath $windows) {
    Assert-RegularPath (Get-Item -LiteralPath $windows)
    $candidates += Get-ChildItem -LiteralPath $windows -Directory | Where-Object {
        $_.Name -match '^(B\d{2}-(r\d+-)?(check|verified|final|accept)(-[a-f0-9-]{8,36})?|mw-b\d{2}-\d+-\d+)$'
    }
}
$total = 0
foreach ($item in $candidates) {
    Assert-RegularPath $item
    $path = (Resolve-Path -LiteralPath $item.FullName).ProviderPath
    if ((Split-Path -Parent $path) -notin @($root, $windows)) { throw $path }
    $files = Get-ChildItem -Force -LiteralPath $path -Recurse
    foreach ($child in $files) { Assert-RegularPath $child }
    $size = ($files | Where-Object { !$_.PSIsContainer } | Measure-Object Length -Sum).Sum
    $total += $size
    Write-Output ('{0,7:N1} MiB  {1}' -f ($size / 1MB),$item.Name)
    if ($Apply -and $PSCmdlet.ShouldProcess($path,'Remove extracted verification copy')) {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
Write-Output ('Selected {0:N1} MiB. Use -Apply to remove.' -f ($total / 1MB))
