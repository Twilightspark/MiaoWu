cmake_minimum_required(VERSION 3.24)

if(NOT IS_ABSOLUTE "${LAUNCHER}" OR NOT EXISTS "${LAUNCHER}" OR NOT IS_ABSOLUTE "${TEST_ROOT}")
    message(FATAL_ERROR "LAUNCHER must be an existing absolute path and TEST_ROOT must be absolute.")
endif()
if(NOT DEFINED EXPECTED_VERSION OR EXPECTED_VERSION STREQUAL "")
    message(FATAL_ERROR "EXPECTED_VERSION is required.")
endif()

string(RANDOM LENGTH 16 ALPHABET "0123456789abcdef" run_id)
set(sandbox "${TEST_ROOT}/launcher-${run_id}")
set(empty_dirs home roaming local config data cache state runtime temp cwd)
foreach(dir IN LISTS empty_dirs)
    file(MAKE_DIRECTORY "${sandbox}/${dir}")
endforeach()

function(check_cli label expected_code expected_stdout expected_stderr)
    execute_process(
        COMMAND "${CMAKE_COMMAND}" -E env
            "HOME=${sandbox}/home" "USERPROFILE=${sandbox}/home"
            "APPDATA=${sandbox}/roaming" "LOCALAPPDATA=${sandbox}/local"
            "XDG_CONFIG_HOME=${sandbox}/config" "XDG_DATA_HOME=${sandbox}/data"
            "XDG_CACHE_HOME=${sandbox}/cache" "XDG_STATE_HOME=${sandbox}/state"
            "XDG_RUNTIME_DIR=${sandbox}/runtime"
            "TMP=${sandbox}/temp" "TEMP=${sandbox}/temp" "TMPDIR=${sandbox}/temp"
            "QT_QPA_PLATFORM=offscreen" "${LAUNCHER}" ${ARGN}
        WORKING_DIRECTORY "${sandbox}/cwd"
        RESULT_VARIABLE code OUTPUT_VARIABLE out ERROR_VARIABLE err TIMEOUT 10)
    if(NOT code STREQUAL "${expected_code}" OR NOT out MATCHES "${expected_stdout}"
        OR NOT err MATCHES "${expected_stderr}")
        message(FATAL_ERROR "${label}: exit=${code}; stdout=[${out}]; stderr=[${err}]")
    endif()
    message(STATUS "${label}: exit=${code}")
endfunction()

string(REPLACE "." "[.]" version_pattern "${EXPECTED_VERSION}")
check_cli(version 0 "^MiaoWu ${version_pattern}[\r\n]+$" "^$" --version)
check_cli(version_alias 0 "^MiaoWu ${version_pattern}[\r\n]+$" "^$" -v)
check_cli(help 0 "^Usage: MiaoWu" "^$" --help)
check_cli(help_alias 0 "^Usage: MiaoWu" "^$" -h)
check_cli(smoke 0 "^MiaoWu smoke test passed[\r\n]+$" "^$" --smoke-test)
check_cli(missing_kernel 3 "^$" "^MiaoWu: kernel is not installed[.][\r\n]+$")
check_cli(unknown_option 2 "^$" "^MiaoWu: invalid arguments" --invalid)
check_cli(extra_arguments 2 "^$" "^MiaoWu: invalid arguments" --smoke-test --version)

file(GLOB_RECURSE created LIST_DIRECTORIES TRUE RELATIVE "${sandbox}" "${sandbox}/*")
list(SORT created)
list(SORT empty_dirs)
if(NOT created STREQUAL empty_dirs)
    message(FATAL_ERROR "Launcher changed the isolated directories: ${created}")
endif()
message(STATUS "Isolated working, profile and temporary directories unchanged.")
