param(
    [Parameter(Mandatory=$true)][ValidateSet('status','stage','run','rollback','remove')][string]$Action,
    [Parameter(Mandatory=$true)][string]$Root,
    [string]$Candidate,
    [string]$CatalogSha256,
    [string]$Profile = 'headless',
    [string]$PlatformVersion,
    [string]$Matrix,
    [string]$MatrixSha256,
    [string]$Row,
    [string[]]$Grant = @(),
    [string]$Approve,
    [switch]$Apply,
    [switch]$Check
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Web.Extensions
$json = New-Object System.Web.Script.Serialization.JavaScriptSerializer
$json.MaxJsonLength = 1048576
$ascii = [Text.Encoding]::UTF8
function Get-Digest([byte[]]$Bytes) {
    $hash = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($hash.ComputeHash($Bytes)).Replace('-','').ToLowerInvariant() }
    finally { $hash.Clear() }
}
function Get-FileDigest([string]$File) {
    $inputStream = [IO.File]::OpenRead($File)
    $hash = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($hash.ComputeHash($inputStream)).Replace('-','').ToLowerInvariant() }
    finally { $inputStream.Dispose(); $hash.Clear() }
}
function Get-Plain([string]$Base,[string]$Name) {
    if ($Name -notmatch '^[A-Za-z0-9_+.-]+(/[A-Za-z0-9_+.-]+)*$' -or ($Name.Split('/') -contains '..') -or ($Name.Split('/') -contains '.')) {
        throw 'Invalid inventory path'
    }
    $current = $Base
    foreach($part in $Name.Split('/')) {
        $current = Join-Path $current $part
        $item = Get-Item -LiteralPath $current -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Redirected inventory entry' }
    }
    if (!$item -or $item.PSIsContainer) { throw 'Inventory entry is not a file' }
    return $item.FullName
}
function Get-Directory([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force
    if (!$item.PSIsContainer -or ($item.FullName -notmatch '^[A-Za-z]:\\')) { throw 'Choose a local installation directory' }
    $parent = $item
    while ($parent) {
        if ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Redirected directory' }
        $parent = $parent.Parent
    }
    return $item.FullName
}
function Read-Json([string]$File) { return $json.DeserializeObject([IO.File]::ReadAllText($File)) }
function Unwrap-JsonObject([Collections.IDictionary]$Value) {
    $result = @{}
    foreach ($key in $Value.Keys) {
        $member = $Value[$key]
        if ($null -eq $member) { $result[$key] = $null; continue }
        $member = $member.PSObject.BaseObject
        if ($member -is [Collections.IDictionary]) {
            $plain = Unwrap-JsonObject $member
            $result[$key] = $plain.PSObject.BaseObject
        } else {
            $result[$key] = $member
        }
    }
    return $result
}
function Write-Json([Collections.IDictionary]$Value) {
    # Windows PowerShell 2 wraps values returned by commands. Serialize their CLR values.
    $plain = Unwrap-JsonObject $Value
    return $json.Serialize($plain.PSObject.BaseObject)
}
function Test-Inventory([string]$Directory,$Catalog) {
    $allowed = @{}
    foreach($name in $Catalog['programs_and_resources'].Keys) { $allowed[$name] = $true }
    $allowed['candidate.json'] = $true
    $allowed['SHA256SUMS.txt'] = $true
    if ($Catalog.ContainsKey('external')) { $allowed[$Catalog['external']['name']] = $true }
    $queue = New-Object 'Collections.Generic.Queue[string]'
    $queue.Enqueue($Directory)
    while ($queue.Count -gt 0) {
        $parent = $queue.Dequeue()
        foreach($item in Get-ChildItem -LiteralPath $parent -Force) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Redirected file inside the inventory' }
            if ($item.PSIsContainer) { $queue.Enqueue($item.FullName) }
            else {
                $relative = $item.FullName.Substring($Directory.Length+1).Replace('\','/')
                if (!$allowed.ContainsKey($relative)) { throw "Unapproved inventory entry $relative" }
            }
        }
    }
}
function Get-Package([string]$Directory,[string]$Pin,[string]$Name,[bool]$QA) {
    if ($Pin -notmatch '^[a-f0-9]{64}$' -or $Name -notmatch '^[a-z][a-z0-9-]{0,47}$') { throw 'Invalid release pin or profile' }
    $file = Get-Plain $Directory 'candidate.json'
    if ((Get-FileDigest $file) -ne $Pin) { throw 'Candidate catalog digest does not match' }
    $catalog = Read-Json $file
    if ($catalog['wire'] -ne 'MW/2' -or $catalog['platform'] -ne 'windows' -or $catalog['format'] -ne 1) { throw 'Unsupported wire or target architecture' }
    $inventory = $catalog['programs_and_resources']
    foreach($label in $inventory.Keys) {
        if ((Get-FileDigest (Get-Plain $Directory $label)) -ne $inventory[$label]) { throw "Changed inventory entry $label" }
    }
    foreach($essential in @('MiaoWu.exe','mw_kernel.exe','mw_system_bus.exe','mw_process_guard.exe','Qt5Core.dll','Qt5Network.dll')) {
        if (!$inventory.ContainsKey($essential)) { throw "Missing native runtime $essential" }
    }
    if ($catalog.ContainsKey('external')) {
        $addition = $catalog['external']
        if ((Get-FileDigest (Get-Plain $Directory $addition['name'])) -ne $addition['sha256']) { throw 'Approved external resource differs' }
    }
    Test-Inventory $Directory $catalog
    $descriptor = 'profile-' + $Name + '.json'
    if (!$catalog['profiles'].ContainsKey($Name) -or $inventory[$descriptor] -ne $catalog['profiles'][$Name]) { throw 'Profile is outside the catalog' }
    $profileObject = Read-Json (Get-Plain $Directory $descriptor)
    if ($profileObject['platform'] -ne 'windows' -or $profileObject['lock']['format'] -ne 2 -or
        (($profileObject['mode'] -ne 'installed') -and (!$QA -or $profileObject['mode'] -ne 'interactive-check'))) {
        throw 'The profile is outside the maintenance release contract'
    }
    foreach($entry in $profileObject['packages'].Values) {
        $manifest = $entry['manifest']
        if ($manifest['manifest'] -ne 2 -or (@($manifest['wire']).Count -ne 1) -or $manifest['wire'][0] -ne 2) {
            throw 'Mixed wire declaration'
        }
        foreach($feature in $manifest['features']) { if (@('events','stream') -notcontains $feature) { throw 'Unreleased wire feature' } }
        if (!$inventory.ContainsKey($manifest['entry']) -or $inventory[$manifest['entry']] -ne $entry['sha256']) { throw 'Changed plugin identity' }
    }
    return @{ Catalog=$catalog; Profile=$profileObject; ProfilePin=$catalog['profiles'][$Name] }
}
function Assert-ReleaseRow([string]$Pin,[string]$Name,[string]$Id) {
    if ($MatrixSha256 -notmatch '^[a-f0-9]{64}$' -or !$Id -or !$Matrix) { throw 'The approved release matrix is required' }
    $matrixPath = Get-Plain (Get-Directory (Split-Path -Parent $Matrix)) (Split-Path -Leaf $Matrix)
    if ((Get-FileDigest $matrixPath) -ne $MatrixSha256) { throw 'The approved release matrix changed' }
    $catalog = Read-Json $matrixPath
    if ($catalog['format'] -ne 1 -or $catalog['policy'] -ne 'stopped-maintenance') { throw 'Unsupported release matrix' }
    $rowsForId = @($catalog['rows'] | Where-Object { $_['id'] -eq $Id })
    if ($rowsForId.Count -ne 1) { throw 'Missing or conflicting release row' }
    $selected = $rowsForId[0]
    $envFacts = $selected['environment']
    if ($selected['state'] -ne 'tested' -or $selected['profile'] -ne $Name -or $selected['catalogSha256'] -ne $Pin -or
        $envFacts['platform'] -ne 'windows' -or $envFacts['release'] -ne $PlatformVersion -or
        $envFacts['architecture'] -ne 'x86_64' -or $envFacts['runtime'] -ne 'bundle-qt5' -or
        $envFacts['servicePack'] -ne $operating.ServicePackMajorVersion) { throw 'Release row is revoked, unverified or mismatched' }
    foreach($required in $selected['grants']) { if ($Grant -notcontains $required) { throw 'Missing approved local capability' } }
}

$rootPath = Get-Directory $Root
$guardPath = Join-Path $rootPath 'portable.lock'
if ((Test-Path -LiteralPath $guardPath) -and ((Get-Item -LiteralPath $guardPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Redirected maintenance lock'
}
$guard = [IO.File]::Open($guardPath,[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
try {
    $marker = Join-Path $rootPath 'active.json'
    $state = @{format=1;generation=0;active=$null;previous=$null}
    if (Test-Path -LiteralPath $marker) {
        $envelope = Read-Json (Get-Plain $rootPath 'active.json')
        if ((Get-Digest ($ascii.GetBytes($envelope['payload']))) -ne $envelope['sha256']) { throw 'Invalid selection digest' }
        $state = $json.DeserializeObject($envelope['payload'])
        if ($state['format'] -ne 1 -or $state['generation'] -lt 1) { throw 'Invalid selection' }
    }
    $active = $state['active']
    if ($Action -eq 'status') { Write-Json $state; return }
    $operating = if (Get-Command Get-WmiObject -ErrorAction SilentlyContinue) { Get-WmiObject Win32_OperatingSystem } else { Get-CimInstance Win32_OperatingSystem }
    if ($operating.OSArchitecture -notmatch '64' -or $PlatformVersion -ne $operating.Version -or
        ($PlatformVersion -eq '6.1.7601' -and $operating.ServicePackMajorVersion -ne 1)) { throw 'Wrong Windows platform evidence' }
    $slotRoot = Join-Path $rootPath 'releases'
    if (Test-Path -LiteralPath $slotRoot) { [void](Get-Directory $slotRoot) }
    if ($Action -eq 'run') {
        if (!$active) { throw 'No active release' }
        if ($active['catalog'] -notmatch '^[a-f0-9]{64}$') { throw 'Invalid release selection' }
        $runtime = Get-Directory (Join-Path $slotRoot $active['catalog'])
        Assert-ReleaseRow $active['catalog'] $active['profile'] $active['row']
        $name = $active['profile']
        $installed = Get-Package $runtime $active['catalog'] $name $false
        $headlessEntry = $installed['Profile']['packages']['headless']
        if ($Check -and $headlessEntry -and $headlessEntry['options']['mode']['value'] -eq 'resident') {
            throw 'Use the resident status and shutdown receipt for this composition'
        }
        if ($Check) { $name += '-check' }
        $bundle = if ($Check) { Get-Package $runtime $active['catalog'] $name $true } else { $installed }
        $flag = '--profile'
        if ($Check) {
            $flag = '--check-profile'
            $diagnostic = Join-Path $rootPath ('diagnostic-' + [Guid]::NewGuid().ToString('N'))
            [void][IO.Directory]::CreateDirectory($diagnostic)
            $files = @($bundle['Catalog']['programs_and_resources'].Keys) + @('candidate.json')
            if ($bundle['Catalog'].ContainsKey('external')) { $files += $bundle['Catalog']['external']['name'] }
            foreach($file in $files) {
                $target = Join-Path $diagnostic ($file.Replace('/','\'))
                [void][IO.Directory]::CreateDirectory((Split-Path -Parent $target))
                [IO.File]::Copy((Get-Plain $runtime $file),$target,$false)
            }
            $runtime = $diagnostic
        }
        & (Get-Plain $runtime 'MiaoWu.exe') $flag $name $bundle['ProfilePin']
        exit $LASTEXITCODE
    }
    $next = $null
    $source = $null
    if ($Action -eq 'stage') {
        $source = Get-Directory $Candidate
        $bundle = Get-Package $source $CatalogSha256 $Profile $false
        Assert-ReleaseRow $CatalogSha256 $Profile $Row
        $next = @{catalog=$CatalogSha256;profile=$Profile;stateProfile=$bundle['Profile']['stateProfile'];row=$Row}
        if ($active -and ($active['stateProfile'] -ne $next['stateProfile'])) { throw 'Offline rollback cannot read the same state' }
        if ($active) { Assert-ReleaseRow $active['catalog'] $active['profile'] $active['row'] }
    } elseif ($Action -eq 'rollback') {
        $next = $state['previous']
        if (!$next -or $next['catalog'] -notmatch '^[a-f0-9]{64}$') { throw 'No approved earlier release' }
        Assert-ReleaseRow $next['catalog'] $next['profile'] $next['row']
        [void](Get-Package (Get-Directory (Join-Path $slotRoot $next['catalog'])) $next['catalog'] $next['profile'] $false)
    } elseif (!$active) {
        throw 'No active release to remove'
    }
    $pinText = if ($next) { $next['catalog'] + '/' + $next['profile'] } else { 'none' }
    $oldText = if ($active) { $active['catalog'] + '/' + $active['profile'] } else { 'none' }
    $operation = Get-Digest ($ascii.GetBytes("$Action`n$rootPath`n$PlatformVersion`n$MatrixSha256`n$Row`n$($state['generation'])`n$oldText`n$pinText"))
    if (!$Apply) {
        Write-Json @{operationSha256=$operation;operation=$Action;current=$active;next=$next;expectedGeneration=$state['generation']}
        return
    }
    if ($Approve -ne $operation) { throw 'Exact maintenance approval is required' }
    if ($source) {
        if (!(Test-Path -LiteralPath $slotRoot)) { [void][IO.Directory]::CreateDirectory($slotRoot) }
        $slotRoot = Get-Directory $slotRoot
        $destination = Join-Path $slotRoot $CatalogSha256
        if (!(Test-Path -LiteralPath $destination)) {
            $scratch = Join-Path $slotRoot ('.stage-' + [Guid]::NewGuid().ToString('N'))
            [void][IO.Directory]::CreateDirectory($scratch)
            $copy = @($bundle['Catalog']['programs_and_resources'].Keys) + @('candidate.json')
            if ($bundle['Catalog'].ContainsKey('external')) { $copy += $bundle['Catalog']['external']['name'] }
            foreach($name in $copy) {
                $part = Join-Path $scratch ($name.Replace('/','\'))
                [void][IO.Directory]::CreateDirectory((Split-Path -Parent $part))
                [IO.File]::Copy((Get-Plain $source $name),$part,$false)
            }
            [void](Get-Package $scratch $CatalogSha256 $Profile $false)
            if (![IO.Path]::GetFullPath($destination).StartsWith($slotRoot+'\',[StringComparison]::OrdinalIgnoreCase)) {
                throw 'Release target is outside maintenance storage'
            }
            [IO.Directory]::Move($scratch,$destination)
        }
        [void](Get-Package (Get-Directory $destination) $CatalogSha256 $Profile $false)
        $probe = & (Get-Plain $destination 'MiaoWu.exe') --smoke-test
        if ($LASTEXITCODE -ne 0 -or !($probe -contains 'MiaoWu smoke test passed')) { throw 'New launcher failed the stopped health check' }
    }
    $state = @{format=1;generation=($state['generation']+1);active=$next;previous=$active}
    $payload = Write-Json $state
    $jsonText = Write-Json @{payload=$payload;sha256=(Get-Digest ($ascii.GetBytes($payload)))}
    $pending = Join-Path $rootPath ('.active-' + [Guid]::NewGuid().ToString('N'))
    $file = New-Object IO.FileStream($pending,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,
        [IO.FileShare]::None,4096,[IO.FileOptions]::WriteThrough)
    try {
        $raw = $ascii.GetBytes($jsonText)
        $file.Write($raw,0,$raw.Length)
        $file.Flush()
    } finally { $file.Dispose() }
    if ([IO.File]::Exists($marker)) {
        $backup = Join-Path $rootPath ('.selection-' + [Guid]::NewGuid().ToString('N'))
        [IO.File]::Replace($pending,$marker,$backup)
    } else { [IO.File]::Move($pending,$marker) }
    Write-Json $state
} finally { $guard.Dispose() }
