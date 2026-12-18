param(
    [Parameter(Mandatory=$true)][ValidateSet('probe','roundtrip')][string]$Action,
    [ValidateSet('docx','xlsx','pptx')][string]$Format,
    [string]$InputFile,
    [string]$OutputFile
)
$ErrorActionPreference = 'Stop'
$registered = [ordered]@{}
foreach ($kind in @('docx','xlsx','pptx')) {
    $prog = @{docx='Word.Application';xlsx='Excel.Application';pptx='PowerPoint.Application'}[$kind]
    $registered[$kind] = ($null -ne [type]::GetTypeFromProgID($prog))
}
if ($Action -eq 'probe') {
    $build = (Get-ItemProperty -ErrorAction SilentlyContinue -Path 'HKLM:\SOFTWARE\Microsoft\Office\ClickToRun\Configuration').VersionToReport
    [pscustomobject]@{suite='microsoft';version=$build;formats=$registered} | ConvertTo-Json -Compress
    exit 0
}
if (!$registered[$Format]) { throw 'Microsoft Office application is unavailable' }
if (!$InputFile -or !$OutputFile -or (Test-Path -LiteralPath $OutputFile) -or
    (Split-Path -Parent $InputFile) -ne (Split-Path -Parent $OutputFile)) {
    throw 'Choose a new local copy in the private work directory'
}
$identifier = @{docx='Word.Application';xlsx='Excel.Application';pptx='PowerPoint.Application'}[$Format]
$processName = @{docx='WINWORD';xlsx='EXCEL';pptx='POWERPNT'}[$Format]
if (@(Get-Process -Name $processName -ErrorAction SilentlyContinue).Count -ne 0) {
    throw 'The application already has a process in this Windows session'
}
$previous = $null
$app = $null
$document = $null
$owned = $null
try {
    $start = [DateTime]::Now.AddSeconds(-2)
    $app = New-Object -ComObject $identifier
    $officeVersion = [string]$app.Version
    for ($attempt=0; $attempt -lt 16; $attempt++) {
        $current = @(Get-Process -Name $processName -ErrorAction SilentlyContinue)
        if ($current.Count -ne 0) { break }
        Start-Sleep -Milliseconds 125
    }
    if ($current.Count -ne 1 -or $current[0].StartTime -lt $start -or $current[0].SessionId -ne (Get-Process -Id $PID).SessionId) {
        throw "The new Office process could not be attributed to this operation. Process count: $($current.Count)"
    }
    $owned = $current[0].Id
    $previous = $app.AutomationSecurity
    $app.AutomationSecurity = 3
    if ($Format -eq 'docx') {
        if ($app.Documents.Count -ne 0) { throw 'Word already owns a document' }
        $app.Visible = $false
        $app.DisplayAlerts = 0
        $document = $app.Documents.Open($InputFile,$false,$true,$false)
        $document.SaveAs2($OutputFile,16)
    } elseif ($Format -eq 'xlsx') {
        if ($app.Workbooks.Count -ne 0) { throw 'Excel already owns a workbook' }
        $app.Visible = $false
        $app.DisplayAlerts = $false
        $document = $app.Workbooks.Open($InputFile,0,$true)
        $document.SaveAs($OutputFile,51)
    } else {
        if ($app.Presentations.Count -ne 0) { throw 'PowerPoint already owns a presentation' }
        $document = $app.Presentations.Open($InputFile,-1,0,0)
        $document.SaveCopyAs($OutputFile,24)
    }
    $saved = [IO.File]::Exists($OutputFile)
    $version = $officeVersion + '.' + [string]$app.Build
    if (!$saved) { throw 'No round-trip copy was produced' }
    [pscustomobject]@{suite='microsoft';version=$version;format=$Format;action='roundtrip'} | ConvertTo-Json -Compress
} finally {
    if ($document) {
        try {
            if ($Format -eq 'pptx') { $document.Close() } else { $document.Close(0) }
        } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($document) }
    }
    if ($app) {
        try {
            if ($null -ne $previous) { $app.AutomationSecurity = $previous }
            if ($owned) {
                $count = if ($Format -eq 'docx') { $app.Documents.Count } elseif ($Format -eq 'xlsx') { $app.Workbooks.Count } else { $app.Presentations.Count }
                $current = @(Get-Process -Name $processName -ErrorAction SilentlyContinue)
                if ($count -eq 0 -and $current.Count -eq 1 -and $current[0].Id -eq $owned) { $app.Quit() }
            }
        } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($app) }
    }
}
