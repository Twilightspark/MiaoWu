[CmdletBinding()]
param(
    [string]$QtRoot = 'D:\Software\IDE\QT',
    [string]$LlamaSource = '',
    [switch]$Test
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$build = Join-Path $repo 'build/windows'
$stage = Join-Path $build 'stage'
$qt = Join-Path $QtRoot '5.15.2/mingw81_64'
$mingw = Join-Path $QtRoot 'Tools/mingw810_64/bin'
$cmakeBin = Join-Path $QtRoot 'Tools/CMake_64/bin'
$ninjaBin = Join-Path $QtRoot 'Tools/Ninja'
$cmake = Join-Path $cmakeBin 'cmake.exe'
$ctest = Join-Path $cmakeBin 'ctest.exe'
$previousPath = $env:Path
$testing = if ($Test) { 'ON' } else { 'OFF' }

function Invoke-BuildTool {
    param([string]$File, [string[]]$Arguments)
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$File failed with exit code $LASTEXITCODE"
    }
}

try {
    $env:Path = "$(Join-Path $qt 'bin');$mingw;$cmakeBin;$ninjaBin;$previousPath"
    $configure = @(
        '-S', $repo, '-B', $build, '-G', 'Ninja',
        '-DCMAKE_BUILD_TYPE=Release', "-DBUILD_TESTING=$testing",
        "-DQt5_DIR=$(Join-Path $qt 'lib/cmake/Qt5')",
        "-DCMAKE_CXX_COMPILER=$(Join-Path $mingw 'g++.exe')",
        "-DCMAKE_MAKE_PROGRAM=$(Join-Path $ninjaBin 'ninja.exe')",
        "-DCMAKE_C_COMPILER=$(Join-Path $mingw 'gcc.exe')",
        "-DMW_LLAMA_SOURCE=$LlamaSource"
    )
    Invoke-BuildTool $cmake $configure
    Invoke-BuildTool $cmake @('--build', $build)

    if ($Test) {
        Invoke-BuildTool $ctest @('--test-dir', $build, '--output-on-failure', '--verbose')
        Invoke-BuildTool $cmake @('--install', $build, '--prefix', $stage)
        Copy-Item -LiteralPath (Join-Path $qt 'bin/Qt5Core.dll') -Destination $stage -Force
        foreach ($dll in @('libgcc_s_seh-1.dll', 'libstdc++-6.dll', 'libwinpthread-1.dll')) {
            Copy-Item -LiteralPath (Join-Path $mingw $dll) -Destination $stage -Force
        }

        foreach ($name in @('Qt5Network.dll','Qt5Gui.dll','Qt5Widgets.dll')) {
            Copy-Item -LiteralPath (Join-Path $qt "bin/$name") -Destination $stage -Force
        }
        $stagePlatforms = Join-Path $stage 'platforms'
        New-Item -ItemType Directory -Path $stagePlatforms -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $qt 'plugins/platforms/qwindows.dll') -Destination $stagePlatforms -Force
        $bundle = Join-Path $build 'W04'
        New-Item -ItemType Directory -Path $bundle -Force | Out-Null
        $files = @('MiaoWu.exe','mw_kernel.exe','mw_system_bus.exe','mw_process_guard.exe','mw_demo_page.exe','mw_demo_echo.exe',
            'Qt5Core.dll','Qt5Network.dll','libgcc_s_seh-1.dll','libstdc++-6.dll','libwinpthread-1.dll') |
            ForEach-Object { Join-Path $stage $_ }
        $files += @('platform/test_guard_win','core/test_core','protocol/test_protocol',
            'kernel/test_catalog','kernel/test_supervisor','kernel/test_bus','kernel/test_sdk') |
            ForEach-Object { Join-Path $build "src/$_.exe" }
        foreach ($name in @('mw_desktop.exe','test_surface.exe','test_update.exe')) {
            $files += (Join-Path $build "bin/$name")
        }
        foreach ($name in @('Qt5Test.dll','Qt5Gui.dll','Qt5Widgets.dll')) {
            $files += (Join-Path $qt "bin/$name")
        }
        $platforms = Join-Path $bundle 'platforms'
        New-Item -ItemType Directory -Path $platforms -Force | Out-Null
        $winPlatform = Join-Path $platforms 'qwindows.dll'
        Copy-Item -LiteralPath (Join-Path $qt 'plugins/platforms/qwindows.dll') -Destination $winPlatform -Force
        $files += (Join-Path $PSScriptRoot 'run-w04.cmd')
        $files += (Join-Path $build 'bin/verify_w04.exe')
        $files += (Join-Path $build 'launcher-version.txt')
        Copy-Item -LiteralPath $files -Destination $bundle -Force
        $runner = Join-Path $bundle 'run-w04.cmd'
        [IO.File]::WriteAllLines($runner, [IO.File]::ReadAllLines($runner), [Text.Encoding]::ASCII)
        $payload = $files | ForEach-Object { Join-Path $bundle (Split-Path $_ -Leaf) }
        $hashes = Join-Path $bundle 'SHA256.txt'
        Get-FileHash -LiteralPath $payload -Algorithm SHA256 |
            ForEach-Object { "$($_.Hash)  $(Split-Path $_.Path -Leaf)" } |
            Set-Content -LiteralPath $hashes -Encoding ASCII
        $winHash = (Get-FileHash -LiteralPath $winPlatform -Algorithm SHA256).Hash
        Add-Content -LiteralPath $hashes -Value "$winHash  platforms/qwindows.dll" -Encoding ASCII
        Compress-Archive -LiteralPath ($payload + $hashes + $platforms) -DestinationPath (Join-Path $build 'W04-win7-x64.zip') -Force

        $version = (Get-Content -LiteralPath (Join-Path $build 'launcher-version.txt') -Raw).Trim()
        $env:Path = "$(Join-Path $env:SystemRoot 'System32');$env:SystemRoot"
        Invoke-BuildTool $cmake @(
            "-DLAUNCHER=$(Join-Path $stage 'MiaoWu.exe')",
            "-DTEST_ROOT=$(Join-Path $build 'test-reports/stage')",
            "-DEXPECTED_VERSION=$version",
            '-P', (Join-Path $repo 'cmake/VerifyLauncher.cmake')
        )
    }
}
finally {
    $env:Path = $previousPath
}
