param([Parameter(Mandatory=$true)][string]$PackageRoot,
      [string]$WorkDirectory = (Split-Path -Parent $PackageRoot))

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Web.Extensions
$serializer = New-Object System.Web.Script.Serialization.JavaScriptSerializer
$root = (Resolve-Path -LiteralPath $PackageRoot).ProviderPath
$kernel = Join-Path $root 'mw_kernel.exe'
$tempRoot = (Resolve-Path -LiteralPath $WorkDirectory).ProviderPath
$state = Join-Path $tempRoot ('p-check-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$utf8 = New-Object System.Text.UTF8Encoding($false)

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

function Write-Descriptor($path, [Collections.IDictionary]$value) {
    # Windows PowerShell 2 wraps command results in PSObject.
    $plain = Unwrap-JsonObject $value
    $bytes = $utf8.GetBytes($serializer.Serialize($plain.PSObject.BaseObject))
    [IO.File]::WriteAllBytes($path, $bytes)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Clear() }
}

$result = 0
try {
    New-Item -ItemType Directory -Path $state | Out-Null
    foreach ($entry in Get-ChildItem Env:) {
        if ($entry.Name -like 'MW_MODEL_SECRET_*') {
            Remove-Item -LiteralPath ('Env:' + $entry.Name)
        }
    }
    $env:QT_QPA_PLATFORM = 'windows'
    $paths = @{ 'chat-completions' = '/v1/chat/completions'; 'responses' = '/v1/responses'; 'messages' = '/v1/messages' }
    foreach ($protocol in @('chat-completions', 'responses', 'messages')) {
        $name = 'online-' + [Guid]::NewGuid().ToString('N')
        $directory = Join-Path $state ('connections\' + $name)
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
        $template = Join-Path $root ('workbench-chat-' + $protocol + '.json')
        $plan = $serializer.DeserializeObject([IO.File]::ReadAllText($template))
        $plan['mode'] = 'check'
        $plan['stateProfile'] = 'p-check'
        $adapter = @{ connection = 'selected'; revision = 'r1'; model = 'offline-check' }
        $route = @{ endpoint = 'http://127.0.0.1:9' + $paths[$protocol]; caller = 'model'; scope = 'personal'
            revision = 'r1'; protocol = $protocol; model = 'offline-check'; credentialEnv = ''; fixture = $true
            openCodeGo = $false; maxOutput = 64; timeoutMs = 2000; idleMs = 1000 }
        $adapterDigest = Write-Descriptor (Join-Path $directory 'adapter.json') $adapter
        $routesDigest = Write-Descriptor (Join-Path $directory 'routes.json') @{ selected = $route }
        $plan['packages']['model']['options'] = @{
            config = @{ type = 'resource-file'; value = 'adapter.json'; sha256 = $adapterDigest }
            'config-sha256' = @{ type = 'literal'; value = $adapterDigest }
        }
        $plan['packages']['gateway']['options'] = @{
            profiles = @{ type = 'resource-file'; value = 'routes.json'; sha256 = $routesDigest }
            'profiles-sha256' = @{ type = 'literal'; value = $routesDigest }
        }
        $digest = Write-Descriptor (Join-Path $directory ('profile-' + $name + '.json')) $plan
        Write-Output ('Checking ' + $protocol)
        $homeArgument = '"' + $state.Replace('\', '/') + '"'
        $start = New-Object Diagnostics.ProcessStartInfo
        $start.FileName = $kernel
        $start.WorkingDirectory = $root
        $start.Arguments = '--check-online ' + $name + ' ' + $digest + ' ' + $homeArgument
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $process = [Diagnostics.Process]::Start($start)
        try {
            if (!$process.WaitForExit(45000)) {
                $process.Kill()
                throw ('Kernel check timed out for ' + $protocol)
            }
            $output = $process.StandardOutput.ReadToEnd()
            Write-Output $output
            Write-Output $process.StandardError.ReadToEnd()
            if ($process.ExitCode -ne 0 -or !$output.Contains('stopped residual=0')) {
                throw ('Kernel check failed for ' + $protocol + ', exit=' + $process.ExitCode)
            }
        }
        finally {
            $process.Dispose()
        }
    }
}
catch {
    Write-Output $_.ToString()
    $result = 1
}
exit $result
finally {
    if (Test-Path -LiteralPath $state) {
        $resolved = (Resolve-Path -LiteralPath $state).ProviderPath
        $item = Get-Item -LiteralPath $resolved
        if ($resolved -eq $state -and (Split-Path -Parent $resolved) -eq $tempRoot -and
            ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) {
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}
