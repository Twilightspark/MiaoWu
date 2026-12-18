param([switch]$WithLlama)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$id = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
$log = Join-Path $root "build/logs/debian-vm/$id"
New-Item -ItemType Directory $log | Out-Null
$options = @('-i', "$HOME/.ssh/miaowu_debian13", '-o', 'IdentitiesOnly=yes',
    '-o', 'BatchMode=yes', '-o', 'StrictHostKeyChecking=yes', '-o', 'ConnectTimeout=10')
$target = 'mw@127.0.0.1'
$remote = "runs/$id"
$files = @('CMakeLists.txt','LICENSE','README.md','assets','cmake','resources','scripts','src','tests')
$envLine = ''
if ($WithLlama) {
    $files += 'build/deps/llama.cpp-b4514'
    $envLine = 'export MW_LLAMA_SOURCE=build/deps/llama.cpp-b4514'
}
tar.exe -czf "$log/source.tgz" -C $root --exclude=__pycache__ --exclude=.git @files
if ($LASTEXITCODE) { throw 'Source archive failed' }
$sha = (Get-FileHash "$log/source.tgz").Hash.ToLowerInvariant()
$sha | Set-Content "$log/source.sha256" -Encoding ascii
ssh.exe @options -p 22213 $target "mkdir -p runs && mkdir $remote"
if ($LASTEXITCODE) { throw 'Check debian13 and its SSH host key' }
scp.exe @options -P 22213 "$log/source.tgz" "${target}:$remote/"
if ($LASTEXITCODE) { throw 'Upload failed' }
$cmd = @"
set -e
cd $remote
echo '$sha  source.tgz' | sha256sum -c -
tar xzf source.tgz
cat /etc/debian_version
uname -a
qmake -v
$envLine
export CMAKE_BUILD_PARALLEL_LEVEL=2
if [ -f "`$HOME/toolchain/zlib-dev/usr/include/zlib.h" ] &&
   [ -f "`$HOME/toolchain/zlib-dev/usr/lib/x86_64-linux-gnu/libz.a" ]; then
    cmake -S . -B build/debian -G Ninja \
        "-DZLIB_INCLUDE_DIR=`$HOME/toolchain/zlib-dev/usr/include" \
        "-DZLIB_LIBRARY_RELEASE=`$HOME/toolchain/zlib-dev/usr/lib/x86_64-linux-gnu/libz.a"
fi
bash scripts/build.sh --test
"@
ssh.exe @options -p 22213 $target ($cmd.Replace("`r",'')) 2>&1 |
    Tee-Object -FilePath "$log/build.log"
$result = $LASTEXITCODE
$result | Set-Content "$log/exit.txt"
scp.exe @options -P 22213 -r "${target}:$remote/build/debian/test-reports" $log
Write-Host "Evidence: $log"
if ($result -or $LASTEXITCODE) { throw "Build, tests or report transfer failed ($result)" }

# Only rotate completed runs whose original source digest and reports are on this host.
$completed = Get-ChildItem (Split-Path $log) -Directory | Where-Object {
    $_.Name -match '^\d{8}-\d{6}-\d{3}$' -and $_.Name -lt $id -and
    (Test-Path "$($_.FullName)/exit.txt") -and
    (Get-Content "$($_.FullName)/exit.txt" -First 1) -eq '0' -and
    (Test-Path "$($_.FullName)/source.sha256") -and
    (Get-ChildItem "$($_.FullName)/test-reports" -File -Recurse -ErrorAction SilentlyContinue)
}
$inventory = foreach ($run in $completed) {
    $digest = Get-Content "$($run.FullName)/source.sha256" -First 1
    if ($digest -match '^[a-f0-9]{64}$') { "$($run.Name) $digest" }
}
if ($inventory) {
    $rotate = @'
import hashlib, pathlib, re, shutil, sys
root = pathlib.Path.home() / "runs"
assert root.resolve() == root
for line in sys.stdin:
    name, digest = line.split()
    if not re.fullmatch(r"[0-9]{8}-[0-9]{6}-[0-9]{3}", name):
        raise ValueError(name)
    path = root / name
    if not path.exists():
        continue
    if path.resolve() != path or not (path / "build/debian/test-reports").is_dir():
        raise RuntimeError(path)
    with (path / "source.tgz").open("rb") as archive:
        if hashlib.file_digest(archive, "sha256").hexdigest() != digest:
            raise RuntimeError(path)
    shutil.rmtree(path)
'@
    $inventory | ssh.exe @options -p 22213 $target "python3 -c '$($rotate.Replace("`r",''))'"
    if ($LASTEXITCODE) { throw 'Check previous Debian run directories' }
}
