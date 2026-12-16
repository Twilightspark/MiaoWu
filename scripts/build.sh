#!/usr/bin/env bash
set -euo pipefail

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
build="$repo/build/debian"

testing=OFF
case "${1:-}" in
    '') ;;
    --test) testing=ON ;;
    *) printf '%s\n' 'Usage: bash scripts/build.sh [--test]' >&2; exit 2 ;;
esac
if (( $# > 1 )) || { (( $# == 1 )) && [[ -z "$1" ]]; }; then
    printf '%s\n' 'Usage: bash scripts/build.sh [--test]' >&2
    exit 2
fi

cmake -S "$repo" -B "$build" -G Ninja -DCMAKE_BUILD_TYPE=Release "-DBUILD_TESTING=$testing" "-DMW_LLAMA_SOURCE=${MW_LLAMA_SOURCE:-}"
cmake --build "$build"

if [[ "$testing" == ON ]]; then
    ctest --test-dir "$build" --output-on-failure --verbose
    xvfb-run -a cmake \
        "-DLAUNCHER=$build/src/app/MiaoWu" \
        "-DTEST_ROOT=$build/test-reports/xvfb" \
        "-DEXPECTED_VERSION=$(<"$build/launcher-version.txt")" \
        -P "$repo/cmake/VerifyLauncher.cmake"
    xvfb-run -a env QT_QPA_PLATFORM=xcb "$build/bin/mw_desktop" --check-surface
    xvfb-run -a env QT_QPA_PLATFORM=xcb "$build/bin/test_surface" -o "$build/test-reports/surface_xcb.txt,txt"
    cmake --install "$build" --prefix "$build/stage"
    (cd "$build/test-reports"; xvfb-run -a env QT_QPA_PLATFORM=xcb "$build/stage/MiaoWu" --check-demo)
fi
