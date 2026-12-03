param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    # 生成自带 .NET Framework 4.8 离线安装程序的全量包（约 105 MB）。
    [switch]$BundleDotNet,
    # 离线安装程序路径；留空则依次找 redist\、.artifacts\redist\。
    [string]$DotNetRedist = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) {
    $dotnet = "C:\Program Files\dotnet\dotnet.exe"
}

$appProject = Join-Path $repoRoot "src\MiaoWu.App\MiaoWu.App.csproj"
& $dotnet build $appProject -c $Configuration -m:1
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$output = Join-Path $repoRoot "src\MiaoWu.App\bin\$Configuration\net48"
Write-Host "APP_OUTPUT=$output"

# ProgramFiles(x86) 在 32 位系统上不存在，直接 Join-Path 会在 Stop 策略下参数绑定失败。
$isccCandidates = @()
if (-not [string]::IsNullOrWhiteSpace(${env:ProgramFiles(x86)})) {
    $isccCandidates += (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe")
}

if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
    $isccCandidates += (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe")
}

if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
    $isccCandidates += (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
}

# 允许把 Inno Setup 装在非默认目录（目录或 ISCC.exe 路径均可）。
if (-not [string]::IsNullOrWhiteSpace($env:INNO_SETUP_DIR)) {
    $custom = $env:INNO_SETUP_DIR
    if (Test-Path $custom -PathType Container) {
        $custom = Join-Path $custom "ISCC.exe"
    }

    $isccCandidates += $custom
}

$iscc = ""
foreach ($candidate in $isccCandidates) {
    if (Test-Path $candidate) {
        $iscc = $candidate
        break
    }
}

if ([string]::IsNullOrEmpty($iscc)) {
    Write-Host "Inno Setup 6 (ISCC.exe) was not found."
    Write-Host "Install it from https://jrsoftware.org/isdl.php then rerun scripts\publish.ps1."
    exit 2
}

$version = ""
$props = Join-Path $repoRoot "Directory.Build.props"
if (Test-Path $props) {
    $match = Select-String -Path $props -Pattern "<VersionPrefix>([^<]+)</VersionPrefix>" | Select-Object -First 1
    if ($match) {
        $version = $match.Matches[0].Groups[1].Value.Trim()
    }
}

# 版本只有一个来源：Directory.Build.props。读不到就直接失败，别用 0.0.0 拼一个假产物名
# （那样 ISCC 会照 .iss 的版本产出别的文件，后面的补丁与哈希全部静默跳过，脚本还报成功）。
if ([string]::IsNullOrWhiteSpace($version)) {
    Write-Host "VERSION_UNKNOWN Directory.Build.props 里没有可解析的 VersionPrefix，拒绝产出安装包。"
    exit 3
}

$installerDir = Join-Path $repoRoot ".artifacts\installer"
$setupSuffix = "-setup"
if ($BundleDotNet) {
    $setupSuffix = "-setup-offline"
}

$setup = Join-Path $installerDir "MiaoWu-$version$setupSuffix.exe"

# 全量包需要 ndp48-x86-x64-allos-enu.exe（约 105 MB）。这里做三件事：
# 定位文件、确认它是微软签名的原件、保证路径里没有空格（ISCC 的 /D 值不带引号）。
if ($BundleDotNet) {
    if ([string]::IsNullOrWhiteSpace($DotNetRedist)) {
        $candidates = @(
            (Join-Path $repoRoot "redist\ndp48-x86-x64-allos-enu.exe"),
            (Join-Path $repoRoot ".artifacts\redist\ndp48-x86-x64-allos-enu.exe")
        )
        foreach ($candidate in $candidates) {
            if (Test-Path $candidate) {
                $DotNetRedist = $candidate
                break
            }
        }
    }

    if ([string]::IsNullOrWhiteSpace($DotNetRedist) -or -not (Test-Path $DotNetRedist)) {
        Write-Host "DOTNET_REDIST_MISSING 需要 ndp48-x86-x64-allos-enu.exe"
        Write-Host "先运行 scripts\fetch-dotnet-redist.ps1，或手动放到 redist\ 再重试。"
        exit 3
    }

    $DotNetRedist = (Resolve-Path $DotNetRedist).Path
    $redistSignature = Get-AuthenticodeSignature -LiteralPath $DotNetRedist
    if (($null -eq $redistSignature.SignerCertificate) -or
        ($redistSignature.SignerCertificate.Subject -notmatch "Microsoft")) {
        Write-Host ("DOTNET_REDIST_UNTRUSTED 需要微软签名的原版，当前签名者：" +
            $(if ($null -eq $redistSignature.SignerCertificate) { "无" } else { $redistSignature.SignerCertificate.Subject }))
        exit 3
    }

    if ($DotNetRedist -match "\s") {
        # ISCC 的 /Dname=value 不能带引号，所以把带空格的路径复制到命名干净的目录。
        $stagedRedist = Join-Path $repoRoot ".artifacts\redist\ndp48-x86-x64-allos-enu.exe"
        if ($stagedRedist -match "\s") {
            Write-Host "DOTNET_REDIST_PATH 仓库路径含空格，无法作为 ISCC 宏值传入。"
            exit 3
        }

        New-Item -ItemType Directory -Path (Split-Path $stagedRedist -Parent) -Force | Out-Null
        Copy-Item $DotNetRedist $stagedRedist -Force
        $DotNetRedist = $stagedRedist
    }

    Write-Host ("DOTNET_REDIST=" + $DotNetRedist)
    Write-Host ("DOTNET_REDIST_SIZE=" + (Get-Item $DotNetRedist).Length)
}

$iss = Join-Path $repoRoot "installer\MiaoWu.iss"

# 版本只有一个来源：props 通过 /D 覆盖 .iss 里的默认值，AppVersion 与产物名不再各自为政。
$isccArgs = @("/DMyAppVersion=" + $version)

if ($BundleDotNet) {
    # 这两个宏只影响 [Files]/[Code] 与产物名，小包不受影响。
    $isccArgs += "/DBUNDLE_DOTNET"
    $isccArgs += ("/DDotNetRedist=" + $DotNetRedist)
}

# 先删掉同名的旧产物：否则这一轮没产出时，上一轮的包会被 Test-Path 当成新产物。
if (Test-Path $setup) {
    Remove-Item -LiteralPath $setup -Force
}

& $iscc @isccArgs $iss

if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

# 让 Windows 在进程创建时就提权：把 SetupLdr 的清单改成 requireAdministrator。
# 不改的话提权由 SetupLdr 运行时发起，低完整性入口会在解包 %TEMP% 那一步先失败（Error 5）。
# 产物必须真的存在：版本漂移时 ISCC 会产出另一个文件名，以前这里直接 exit 0 报成功。
if (-not (Test-Path $setup)) {
    Write-Host "SETUP_MISSING $setup"
    Write-Host "ISCC 产出的文件名与版本不一致：检查 Directory.Build.props 的 VersionPrefix 与 /DMyAppVersion。"
    exit 4
}

$patchScript = Join-Path $repoRoot "scripts\patch-setup-manifest.ps1"
if (-not (Test-Path $patchScript)) {
    Write-Host "MANIFEST_PATCH_MISSING $patchScript"
    exit 1
}

& powershell -NoProfile -ExecutionPolicy Bypass -File $patchScript -Path $setup
if ($LASTEXITCODE -ne 0) {
    Write-Host "MANIFEST_PATCH_FAILED"
    exit 1
}

Write-Host ("BUNDLE_DOTNET=" + $(if ($BundleDotNet) { "yes" } else { "no" }))
if (-not $BundleDotNet) {
    # 提醒一句：本地已经有离线安装程序时，加个开关就能顺带出全量包。
    foreach ($candidate in @(
            (Join-Path $repoRoot "redist\ndp48-x86-x64-allos-enu.exe"),
            (Join-Path $repoRoot ".artifacts\redist\ndp48-x86-x64-allos-enu.exe"))) {
        if (Test-Path $candidate) {
            Write-Host "DOTNET_REDIST_AVAILABLE $candidate"
            Write-Host "HINT 加 -BundleDotNet 可同时产出内嵌 .NET 4.8 的全量包"
            break
        }
    }
}

# 只产出管理员安装包；不再生成便携 zip（解压即用会绕开 UAC 与安装目录约定）。
# 走到这里产物一定存在（上面已断言），所以哈希与大小无条件打印。
$hash = (Get-FileHash $setup -Algorithm SHA256).Hash
Write-Host "SETUP=$setup"
Write-Host "SHA256=$hash"
Write-Host ("SIZE=" + (Get-Item $setup).Length)

exit 0
